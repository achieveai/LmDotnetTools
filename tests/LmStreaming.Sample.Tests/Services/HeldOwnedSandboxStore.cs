using System.Runtime.ExceptionServices;
using LmStreaming.Sample.Services;
using Microsoft.Extensions.DependencyInjection;

namespace LmStreaming.Sample.Tests.Services;

/// <summary>
/// The host's record of each conversation's sandboxes, passed through, with every write it receives noted and the
/// ability to hold writes (to act while a release records its retirement) or reads (to act while a conversation
/// delete reads its records), or fail either. A release route
/// sends the gateway nothing now, so its record write is where a test catches one in flight.
/// </summary>
internal sealed class HeldOwnedSandboxStore(IOwnedSandboxStore inner) : IOwnedSandboxStore
{
    private static readonly TimeSpan S_patience = TimeSpan.FromSeconds(10);

    /// <summary>How long a hold that blocks its caller blocks the thread at most.</summary>
    private static readonly TimeSpan S_blockedBound = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly List<string> _writes = [];
    private readonly SemaphoreSlim _writesStarted = new(0);
    private readonly SemaphoreSlim _loadsStarted = new(0);
    private TaskCompletionSource? _hold;
    private bool _writeBlocksCaller;
    private TaskCompletionSource? _loadHold;
    private bool _loadHoldOnce;
    private LoadHold _loadHoldMode;

    /// <summary>When set, every write fails, writing nothing.</summary>
    public volatile bool FailWrites;

    /// <summary>When set, every read fails.</summary>
    public volatile bool FailLoads;

    /// <summary>The thread of every write that reached the store, held, failed or done, in order.</summary>
    public IReadOnlyList<string> Writes
    {
        get
        {
            lock (_gate)
            {
                return [.. _writes];
            }
        }
    }

    /// <summary>Installs this over the host's own store; read it back from the host's services.</summary>
    public static void Install(IServiceCollection services)
    {
        _ = services.AddSingleton(sp => new HeldOwnedSandboxStore(sp.GetRequiredService<ConversationOwnedSandboxes>()));
        _ = services.AddSingleton<IOwnedSandboxStore>(sp => sp.GetRequiredService<HeldOwnedSandboxStore>());
    }

    /// <summary>Holds every write from now on until the returned gate is completed; with
    /// <paramref name="blocksCaller"/>, on the writer's thread before any task is returned, as a synchronous store open
    /// does.</summary>
    public TaskCompletionSource HoldWrites(bool blocksCaller = false)
    {
        _writeBlocksCaller = blocksCaller;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Only writes from now on count: earlier ones (a create's own record) must not satisfy the next wait.
        while (_writesStarted.Wait(0)) { }

        Volatile.Write(ref _hold, gate);
        return gate;
    }

    /// <summary>Waits until one more write has reached the store (held or not).</summary>
    public async Task WaitForWriteStartedAsync() =>
        (await _writesStarted.WaitAsync(S_patience)).Should().BeTrue("a sandbox record write was expected");

    /// <summary>Holds every read from now on (only the next one when <paramref name="once"/>) until the returned gate
    /// is completed; the read then sees the store as it is at that moment, or fails as the gate does.
    /// <paramref name="mode"/> says how a held read waits.</summary>
    public TaskCompletionSource HoldLoads(bool once = false, LoadHold mode = LoadHold.Cooperative)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        while (_loadsStarted.Wait(0)) { }

        Volatile.Write(ref _loadHoldOnce, once);
        _loadHoldMode = mode;
        Volatile.Write(ref _loadHold, gate);
        return gate;
    }

    /// <summary>Waits until one more read has reached the store (held or not): a held one has taken its gate and is
    /// past its cancellation check by then.</summary>
    public async Task WaitForLoadStartedAsync() =>
        (await _loadsStarted.WaitAsync(S_patience)).Should().BeTrue("a sandbox record read was expected");

    public async Task<IReadOnlyList<OwnedSandboxRecord>> LoadAsync(string threadId, CancellationToken ct = default)
    {
        var hold = Volatile.Read(ref _loadHoldOnce)
            ? Interlocked.Exchange(ref _loadHold, null)
            : Volatile.Read(ref _loadHold);
        if (hold is not null)
        {
            ct.ThrowIfCancellationRequested();
            _ = _loadsStarted.Release();
            switch (_loadHoldMode)
            {
                case LoadHold.Cooperative:
                    await hold.Task.WaitAsync(ct);
                    break;
                case LoadHold.IgnoresCancellation:
                    await hold.Task;
                    break;
                case LoadHold.BlocksCaller:
                    BlockCaller(hold);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(_loadHoldMode), _loadHoldMode, null);
            }
        }
        else
        {
            _ = _loadsStarted.Release();
        }

        return FailLoads
            ? throw new IOException("The sandbox record store failed.")
            : await inner.LoadAsync(threadId, ct);
    }

    /// <summary>
    /// Blocks the calling thread until <paramref name="hold"/> completes, then fails as it did, as an awaited hold would.
    /// Bounded, so a test that never releases it fails instead of pinning a thread.
    /// </summary>
    private static void BlockCaller(TaskCompletionSource hold)
    {
        // Not disposed: the gate's continuation may still be inside Set when Wait returns.
        var released = new ManualResetEventSlim();
        _ = hold.Task.ContinueWith(
            _ => released.Set(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
        if (!released.Wait(S_blockedBound))
        {
            throw new TimeoutException("A hold that blocks its caller was never released.");
        }

        if (hold.Task.Exception is { } failed)
        {
            ExceptionDispatchInfo.Throw(failed.InnerException ?? failed);
        }

        if (hold.Task.IsCanceled)
        {
            throw new OperationCanceledException("The hold's gate was cancelled.");
        }
    }

    public async Task UpdateAsync(
        string threadId,
        Func<IReadOnlyList<OwnedSandboxRecord>, IReadOnlyList<OwnedSandboxRecord>> update,
        CancellationToken ct = default
    )
    {
        lock (_gate)
        {
            _writes.Add(threadId);
        }

        _ = _writesStarted.Release();
        if (Volatile.Read(ref _hold) is { } hold)
        {
            if (_writeBlocksCaller)
            {
                BlockCaller(hold);
            }
            else
            {
                await hold.Task.WaitAsync(ct);
            }
        }

        if (FailWrites)
        {
            throw new IOException("The sandbox record store failed.");
        }

        await inner.UpdateAsync(threadId, update, ct);
    }
}

/// <summary>How a read held by <see cref="HeldOwnedSandboxStore.HoldLoads"/> waits for its gate.</summary>
internal enum LoadHold
{
    /// <summary>Ends early when its caller cancels it.</summary>
    Cooperative,

    /// <summary>Ignores cancellation once started, as a SQLite read does past its cancellation check.</summary>
    IgnoresCancellation,

    /// <summary>Blocks its caller's thread before it returns a task, ignoring cancellation.</summary>
    BlocksCaller,
}

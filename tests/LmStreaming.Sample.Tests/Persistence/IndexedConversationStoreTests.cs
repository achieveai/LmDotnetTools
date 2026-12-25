using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using AchieveAi.LmDotnetTools.LmCore.Models;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence.Sqlite;
using AchieveAi.LmDotnetTools.LmMultiTurn.UsageAccounting;
using AchieveAi.LmDotnetTools.LmTestUtils.Persistence;
using LmStreaming.Sample.Configuration;
using LmStreaming.Sample.Services;
using LmStreaming.Sample.Tests.Controllers;
using LmStreaming.Sample.Tests.TestDoubles;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Serilog.Events;

namespace LmStreaming.Sample.Tests.Persistence;

public sealed class IndexedConversationStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"hierarchy-index-{Guid.NewGuid():N}");

    public void Dispose() => DetachedStoreTeardown.Purge(_directory);

    private IndexedConversationStore Create(IConversationStore store) =>
        new(store, Path.Combine(_directory, ".index.json"));

    private static ThreadMetadata Child(string id, string parent, string? tenant = null) =>
        new()
        {
            ThreadId = id,
            LastUpdated = 0,
            TenantId = tenant,
            Properties = ImmutableDictionary<string, object>
                .Empty.Add(SubAgentProvenance.ParentThreadIdKey, parent)
                .Add(SubAgentProvenance.AgentIdKey, id)
                .Add(SubAgentProvenance.StatusKey, "running"),
        };

    [Fact]
    public async Task PrefixLookup_ForwardsToTheWrappedCapability()
    {
        var inner = new Mock<IConversationStore>(MockBehavior.Strict);
        var lookup = inner.As<IConversationThreadIdLookupStore>();
        lookup
            .Setup(store => store.ListThreadIdsByPrefixAsync("subagent-scope-", It.IsAny<CancellationToken>()))
            .ReturnsAsync(["subagent-scope-agent-1"]);
        var store = Create(inner.Object);

        var ids = await store.ListThreadIdsByPrefixAsync("subagent-scope-");

        ids.Should().Equal("subagent-scope-agent-1");
        lookup.Verify(
            capability => capability.ListThreadIdsByPrefixAsync("subagent-scope-", It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    [Fact]
    public async Task PrefixLookup_FallsBackToListing_WhenTheWrappedStoreLacksTheCapability()
    {
        // A wrapped store without the capability must still answer through the paged listing, or the
        // allocator's first spawn on a counterless root throws instead of falling back.
        var inner = new Mock<IConversationStore>(MockBehavior.Strict);
        inner
            .Setup(store => store.ListThreadsAsync(500, 0, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ThreadMetadata { ThreadId = "subagent-scope-agent-2", LastUpdated = 0 },
                new ThreadMetadata { ThreadId = "thread-unrelated", LastUpdated = 0 },
                new ThreadMetadata { ThreadId = "subagent-scope-agent-1", LastUpdated = 0 },
            ]);
        var wrapper = Create(inner.Object);

        var ids = await wrapper.ListThreadIdsByPrefixAsync("subagent-scope-");

        ids.Should().Equal("subagent-scope-agent-1", "subagent-scope-agent-2");
    }

    [Fact]
    public async Task InitializeAsync_BuildsFromCompactLinks_WithoutListingTheCatalog()
    {
        var inner = new Mock<IConversationStore>(MockBehavior.Strict);
        var relations = inner.As<IConversationRelationStore>();
        using var cancellation = new CancellationTokenSource();
        relations
            .Setup(store => store.ListSubAgentParentLinksAsync(cancellation.Token))
            .ReturnsAsync([new ConversationParentLink("subagent-child", "root")]);
        inner
            .Setup(store => store.LoadMetadataAsync("root", cancellation.Token))
            .ReturnsAsync(new ThreadMetadata { ThreadId = "root", LastUpdated = 0 });
        inner
            .Setup(store => store.LoadMetadataAsync("subagent-child", cancellation.Token))
            .ReturnsAsync(Child("subagent-child", "root"));
        var store = Create(inner.Object);

        await store.InitializeAsync(cancellation.Token);
        var children = await store.ReadChildrenAsync("root", recursive: true, cancellation.Token);

        children.Should().ContainSingle(node => node.ThreadId == "subagent-child" && node.Depth == 1);
        relations.Verify(capability => capability.ListSubAgentParentLinksAsync(cancellation.Token), Times.Once);
        inner.Verify(
            catalog =>
                catalog.ListThreadsAsync(
                    It.IsAny<int>(),
                    It.IsAny<int>(),
                    It.IsAny<ConversationListOptions>(),
                    It.IsAny<CancellationToken>()
                ),
            Times.Never
        );
        inner.VerifyAll();
    }

    [Fact]
    public async Task RelationMethods_ForwardBothReadsAndCancellation()
    {
        var inner = new Mock<IConversationStore>(MockBehavior.Strict);
        var relations = inner.As<IConversationRelationStore>();
        using var cancellation = new CancellationTokenSource();
        IReadOnlyList<ConversationParentLink> links = [new("child", "root")];
        IReadOnlyList<string> forks = ["fork"];
        relations.Setup(store => store.ListSubAgentParentLinksAsync(cancellation.Token)).ReturnsAsync(links);
        relations.Setup(store => store.ListDirectForkThreadIdsAsync("root", cancellation.Token)).ReturnsAsync(forks);
        var store = Create(inner.Object);

        var actualLinks = await store.ListSubAgentParentLinksAsync(cancellation.Token);
        var actualForks = await store.ListDirectForkThreadIdsAsync("root", cancellation.Token);

        actualLinks.Should().BeSameAs(links);
        actualForks.Should().BeSameAs(forks);
        relations.VerifyAll();
        inner.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task InitializeAsync_FallbackWarnsOnlyOnceAcrossStoreInstances()
    {
        typeof(IndexedConversationStore)
            .GetField(
                "s_relationFallbackWarningLogged",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
            )!
            .SetValue(null, 0);
        using var output = new StringWriter();
        using var listener = new TextWriterTraceListener(output);
        Trace.Listeners.Add(listener);
        try
        {
            await Create(new InMemoryConversationStore()).InitializeAsync();
            await Create(new InMemoryConversationStore()).InitializeAsync();
            Trace.Flush();
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }

        output
            .ToString()
            .Split("hierarchy initialization is falling back", StringSplitOptions.None)
            .Should()
            .HaveCount(2, "the warning text should occur exactly once");
    }

    [Fact]
    public async Task StampUnownedThreadsAsync_BlocksHierarchyUntilBulkRepairCompletes()
    {
        var metadata = new Dictionary<string, ThreadMetadata>(StringComparer.Ordinal)
        {
            ["root"] = new ThreadMetadata { ThreadId = "root", LastUpdated = 0 },
            ["subagent-child"] = Child("subagent-child", "root"),
            ["subagent-foreign"] = Child("subagent-foreign", "root", "tenant-b"),
        };
        var inner = new Mock<IConversationStore>(MockBehavior.Strict);
        var relations = inner.As<IConversationRelationStore>();
        var ownership = inner.As<IConversationOwnershipStore>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        relations
            .Setup(store => store.ListSubAgentParentLinksAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ConversationParentLink("subagent-child", "root"), new("subagent-foreign", "root")]);
        inner
            .Setup(store => store.LoadMetadataAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                (string threadId, CancellationToken _) => metadata.TryGetValue(threadId, out var row) ? row : null
            );
        ownership
            .Setup(store => store.StampUnownedThreadsAsync("legacy", It.IsAny<CancellationToken>()))
            .Returns(
                async (string _, CancellationToken ct) =>
                {
                    entered.SetResult();
                    await release.Task.WaitAsync(ct);
                    var unstamped = metadata.Values.Where(row => row.TenantId is null).ToArray();
                    foreach (var row in unstamped)
                    {
                        metadata[row.ThreadId] = row with { TenantId = "legacy" };
                    }

                    return unstamped.Length;
                }
            );
        var store = Create(inner.Object);

        var stamping = store.StampUnownedThreadsAsync("legacy");
        await entered.Task;
        var busy = await Assert.ThrowsAsync<IndexedConversationStore.HierarchyBusyException>(() =>
            store.ReadChildrenAsync("root", recursive: true)
        );
        release.SetResult();
        var stamped = await stamping;
        var children = await store.ReadChildrenAsync("root", recursive: true);

        busy.Reason.Should().Be("pending_publication");
        stamped.Should().Be(2);
        metadata["root"].TenantId.Should().Be("legacy");
        metadata["subagent-child"].TenantId.Should().Be("legacy");
        metadata["subagent-foreign"].TenantId.Should().Be("tenant-b");
        children.Should().ContainSingle(node => node.ThreadId == "subagent-child");
        relations.VerifyAll();
        ownership.VerifyAll();
    }

    [Fact]
    public async Task BackfillAndLiveUpdates_ReadOnlyTheRequestedHierarchyAfterInitialization()
    {
        var inner = new InMemoryConversationStore();
        await inner.SaveMetadataAsync(
            "root",
            new ThreadMetadata
            {
                ThreadId = "root",
                LastUpdated = 0,
                TenantId = "tenant",
            }
        );
        await inner.SaveMetadataAsync("subagent-old", Child("subagent-old", "root", "tenant"));
        for (var i = 0; i < 2000; i++)
            await inner.SaveMetadataAsync(
                $"unrelated-{i}",
                new ThreadMetadata { ThreadId = $"unrelated-{i}", LastUpdated = i + 1 }
            );
        var counting = new CountingConversationStore(inner);
        var store = Create(counting);
        await store.InitializeAsync();
        counting.ListThreadsCallCount.Should().Be(1);
        var scanner = new ConversationDescendantScanner(store, NullLogger<ConversationDescendantScanner>.Instance);
        (await scanner.GetOrScanAsync("root")).Should().ContainSingle();
        await store.SaveMetadataAsync("subagent-new", Child("subagent-new", "root"));
        await store.SaveMetadataAsync("subagent-foreign", Child("subagent-foreign", "root", "foreign"));
        await store.SaveMetadataAsync("subagent-grandchild", Child("subagent-grandchild", "subagent-new"));
        var nodes = await scanner.GetOrScanAsync("root");
        nodes.Should().HaveCount(3);
        nodes.Should().Contain(n => n.ThreadId == "subagent-grandchild" && n.Depth == 2);
        await store.DeleteThreadAsync("subagent-new");
        (await scanner.ScanAsync("root")).Should().ContainSingle(n => n.ThreadId == "subagent-old");
        counting
            .ListThreadsCallCount.Should()
            .Be(1, "normal reads and metadata mutations must not rescan unrelated history");
        var restarted = Create(counting);
        (await restarted.ReadChildrenAsync("root", true)).Should().ContainSingle(n => n.ThreadId == "subagent-old");
        counting.ListThreadsCallCount.Should().Be(2, "every restart rebuilds before trusting derived state");
    }

    [Fact]
    public async Task ChangingEpoch_ReportsRetryExhaustionWithoutPendingPublication()
    {
        var inner = new Mock<IConversationStore>();
        inner
            .Setup(s =>
                s.ListThreadsAsync(
                    It.IsAny<int>(),
                    It.IsAny<int>(),
                    It.IsAny<ConversationListOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync([]);
        inner
            .Setup(s =>
                s.SaveMetadataAsync(It.IsAny<string>(), It.IsAny<ThreadMetadata>(), It.IsAny<CancellationToken>())
            )
            .Returns(Task.CompletedTask);
        inner
            .Setup(s => s.LoadMetadataAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ThreadMetadata?)null);
        var store = Create(inner.Object);
        // Every attempt sees a sub-agent attached somewhere else: only a parent link moves the epoch.
        inner
            .Setup(s => s.LoadMetadataAsync("root", It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await store.SaveMetadataAsync("subagent-elsewhere", Child("subagent-elsewhere", "elsewhere"));
                return new ThreadMetadata { ThreadId = "root", LastUpdated = 0 };
            });

        var busy = await Assert.ThrowsAsync<IndexedConversationStore.HierarchyBusyException>(() =>
            store.ReadChildrenAsync("root", true)
        );

        busy.Reason.Should().Be("retry_exhausted");
        busy.Attempts.Should().Be(3);
        busy.PendingCount.Should().Be(0);
        busy.CurrentEpoch.Should().BeGreaterThan(busy.SnapshotEpoch);
    }

    [Fact]
    public async Task StorageAliases_PreserveCanonicalChildIdentityThroughReparentingAndDeletion()
    {
        var inner = new FileConversationStore(_directory, null, strictMetadataReads: true);
        const string child = "subagent-a_b";
        var alias = "subagent-a" + Path.GetInvalidFileNameChars()[0] + "b";
        await inner.SaveMetadataAsync(child, Child(child, "root"));
        await inner.SaveMetadataAsync("subagent-grandchild", Child("subagent-grandchild", child));
        var store = Create(inner);
        await store.InitializeAsync();
        await store.UpdateMetadataAsync(alias, row => row! with { LastUpdated = 1 });
        (await store.ReadChildrenAsync("root", true)).Should().HaveCount(2);
        await store.UpdateMetadataAsync(
            alias,
            row =>
                row! with
                {
                    Properties = row.Properties!.SetItem(SubAgentProvenance.ParentThreadIdKey, "other-root"),
                }
        );
        (await store.ReadChildrenAsync("other-root", true))
            .Select(n => n.ThreadId)
            .Should()
            .Equal(child, "subagent-grandchild");
        await store.DeleteThreadAsync(alias);
        (await store.ReadChildrenAsync("other-root", true)).Should().BeEmpty();
    }

    // Reads re-check every child against its metadata, so a stale relation only shows in the published index.
    private Dictionary<string, string> PublishedParents(string file = ".index.json") =>
        JsonDocument
            .Parse(File.ReadAllText(Path.Combine(_directory, file)))
            .RootElement.GetProperty("parents")
            .EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetString()!);

    [Fact]
    public async Task ChildThatLosesItsParent_IsDroppedFromThePublishedIndex()
    {
        var store = Create(new InMemoryConversationStore());
        await store.SaveMetadataAsync("subagent-a", Child("subagent-a", "root"));
        PublishedParents().Should().ContainKey("subagent-a");

        await store.SaveMetadataAsync("subagent-a", new ThreadMetadata { ThreadId = "subagent-a", LastUpdated = 1 });

        PublishedParents().Should().BeEmpty();
        (await store.ReadChildrenAsync("root", true)).Should().BeEmpty();
    }

    [Fact]
    public async Task RecordNamingAnotherThread_DropsTheRelationStoredUnderItsSlot()
    {
        var store = Create(new InMemoryConversationStore());
        await store.SaveMetadataAsync("subagent-x", Child("subagent-x", "root-x"));
        await store.SaveMetadataAsync("subagent-y", Child("subagent-y", "root-y"));

        // The record stored under x now names y, under y's own parent: x's old relation must go.
        await store.SaveMetadataAsync("subagent-x", Child("subagent-y", "root-y"));

        PublishedParents().Should().Equal(new Dictionary<string, string> { ["subagent-y"] = "root-y" });
    }

    [Fact]
    [Trait("Category", "Integration")] // Real atomic rename retries intentionally exceed the unit-test budget.
    public async Task FailedPublication_BlocksReadsAndRestartRepairsFromMetadata()
    {
        var inner = new InMemoryConversationStore();
        var store = Create(inner);
        await store.InitializeAsync();
        // This fixture owns the empty snapshot. Replace its target with a directory to force rename failure.
        File.Delete(Path.Combine(_directory, ".index.json"));
        Directory.CreateDirectory(Path.Combine(_directory, ".index.json"));
        var publication = store.SaveMetadataAsync("subagent-child", Child("subagent-child", "root"));
        // The index file is derived state, written after the new link is visible: reads are not held for the
        // ~1 s the rename spends retrying. Before, every read on the host was busy for the whole write.
        var seenWhileWriting = false;
        while (!publication.IsCompleted && !seenWhileWriting)
        {
            try
            {
                seenWhileWriting = (await store.ReadChildrenAsync("root", true)).Any(n =>
                    n.ThreadId == "subagent-child"
                );
            }
            catch (InvalidOperationException)
            {
                // Busy for the instant the link is being published, then faulted once the write gives up.
            }
            await Task.Delay(5);
        }
        seenWhileWriting.Should().BeTrue();
        // Renaming onto a directory is an IOException on Linux but UnauthorizedAccessException on Windows.
        (await Record.ExceptionAsync(() => publication))
            .Should()
            .Match(e => e is IOException || e is UnauthorizedAccessException);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadChildrenAsync("root", true));
        Directory.Delete(Path.Combine(_directory, ".index.json"));
        await store.SaveMetadataAsync("unrelated", new ThreadMetadata { ThreadId = "unrelated", LastUpdated = 0 });
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadChildrenAsync("root", true));
        (await Create(inner).ReadChildrenAsync("root", true)).Should().ContainSingle();
    }

    // A store whose index write has failed: `subagent-child` is linked under `root` in memory, but the index
    // file never recorded it. The returned blocker is a file where the index directory belongs; while it
    // exists every index write fails at once with an IOException, and deleting it lets writes land again.
    private async Task<(
        IndexedConversationStore Store,
        CountingConversationStore Counting,
        InMemoryConversationStore Metadata,
        FakeTimeProvider Time,
        string Blocker
    )> FaultedStoreAsync(FakeTimeProvider? time = null)
    {
        time ??= new FakeTimeProvider();
        var blocker = Path.Combine(_directory, "index-dir");
        var metadata = new InMemoryConversationStore();
        var counting = new CountingConversationStore(metadata);
        var store = new IndexedConversationStore(counting, Path.Combine(blocker, ".index.json"), time);
        await store.InitializeAsync();
        Directory.Delete(blocker, recursive: true);
        File.WriteAllText(blocker, "");
        await Assert.ThrowsAsync<IOException>(() =>
            store.SaveMetadataAsync("subagent-child", Child("subagent-child", "root"))
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadChildrenAsync("root", true));
        return (store, counting, metadata, time, blocker);
    }

    private Dictionary<string, string> PublishedRepairParents() =>
        PublishedParents(Path.Combine("index-dir", ".index.json"));

    /// <summary>
    /// Live, a briefly full disk failed one index write and the host then refused every sub-agent read for
    /// hours, until a restart rebuilt the index. A read now reruns that rebuild itself, once per 30 s, from
    /// metadata rather than from the links it last held, and stays refused while the rebuild still fails.
    /// </summary>
    [Fact]
    public async Task FailedPublication_HealsOnAReadOnceARebuildSucceeds()
    {
        var (store, counting, metadata, time, blocker) = await FaultedStoreAsync();
        // One listing so far: the startup backfill. Each rebuild is one more.
        counting.ListThreadsCallCount.Should().Be(1);

        time.Advance(TimeSpan.FromSeconds(29));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadChildrenAsync("root", true));
        counting.ListThreadsCallCount.Should().Be(1, "no rebuild is due before 30 s");

        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadChildrenAsync("root", true));
        counting.ListThreadsCallCount.Should().Be(2, "the rebuild ran at 30 s, and its write failed");
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadChildrenAsync("root", true));
        counting.ListThreadsCallCount.Should().Be(2, "a failed rebuild waits a full interval before the next");

        // Metadata moves on while faulted, behind the index's back: memory still says `root`.
        await metadata.SaveMetadataAsync("subagent-child", Child("subagent-child", "root-2"));
        File.Delete(blocker);
        time.Advance(TimeSpan.FromSeconds(29));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadChildrenAsync("root", true));
        counting.ListThreadsCallCount.Should().Be(2);

        time.Advance(TimeSpan.FromSeconds(1));
        (await store.ReadChildrenAsync("root", true)).Should().BeEmpty();
        counting.ListThreadsCallCount.Should().Be(3);
        (await store.ReadChildrenAsync("root-2", true)).Should().ContainSingle(n => n.ThreadId == "subagent-child");
        PublishedRepairParents().Should().Equal(new Dictionary<string, string> { ["subagent-child"] = "root-2" });
    }

    /// <summary>
    /// The rebuild lists every link and then installs that snapshot. A link attached after the listing must
    /// survive it, so the rebuild has to hold the same gate as the attachment's reconcile.
    /// </summary>
    [Fact]
    public async Task FailedPublication_RebuildKeepsALinkAttachedWhileItLists()
    {
        var (store, counting, _, time, blocker) = await FaultedStoreAsync();
        File.Delete(blocker);
        time.Advance(TimeSpan.FromSeconds(30));
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        counting.HoldNextListing(() =>
        {
            listed.SetResult();
            return release.Task;
        });

        var read = Task.Run(() => store.ReadChildrenAsync("root", true));
        await listed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var attach = store.SaveMetadataAsync("subagent-late", Child("subagent-late", "root"));
        (await counting.LoadMetadataAsync("subagent-late")).Should().NotBeNull("the attachment has landed");
        // Its reconcile waits for the rebuild. Were it not held, this is the time it would take to publish.
        await Task.WhenAny(attach, Task.Delay(100));
        release.SetResult();

        // The first read may find the attachment still publishing; it must not fault.
        (await Record.ExceptionAsync(() => read))
            .Should()
            .Match(e => e == null || e is IndexedConversationStore.HierarchyBusyException);
        await attach;
        (await store.ReadChildrenAsync("root", true))
            .Select(n => n.ThreadId)
            .Should()
            .Equal("subagent-child", "subagent-late");
        PublishedRepairParents()
            .Should()
            .Equal(new Dictionary<string, string> { ["subagent-child"] = "root", ["subagent-late"] = "root" });
    }

    /// <summary>
    /// A caller that gives up mid-rebuild sees its cancellation, not a fault, and does not spend the attempt:
    /// the next read rebuilds at once rather than 30 s later.
    /// </summary>
    [Fact]
    public async Task FailedPublication_CanceledRebuildRethrowsAndLeavesTheAttemptDue()
    {
        var (store, counting, _, time, blocker) = await FaultedStoreAsync();
        File.Delete(blocker);
        time.Advance(TimeSpan.FromSeconds(30));
        using var cancel = new CancellationTokenSource();
        counting.HoldNextListing(() =>
        {
            cancel.Cancel();
            return Task.CompletedTask;
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.ReadChildrenAsync("root", true, cancel.Token)
        );

        (await store.ReadChildrenAsync("root", true)).Should().ContainSingle(n => n.ThreadId == "subagent-child");
        counting.ListThreadsCallCount.Should().Be(3);
    }

    /// <summary>
    /// A caller canceled once it holds the gate, whose recheck finds the attempt already spent by the reader
    /// before it, sees its cancellation and not that reader's fault.
    /// </summary>
    [Fact]
    public async Task FailedPublication_CanceledAfterTheGateIsGrantedRethrows_WhenNoRebuildIsDue()
    {
        var clock = new ScriptedClock();
        var (store, counting, _, _, _) = await FaultedStoreAsync(clock);
        clock.Advance(TimeSpan.FromSeconds(30));
        using var cancel = new CancellationTokenSource();
        Task? queued = null;
        clock.OnNextReads(
            // The first reader: due, then due again once it holds the gate. Before it spends the attempt, the
            // second reader also finds the repair due and queues for the gate.
            () => { },
            () => queued = store.ReadChildrenAsync("root", true, cancel.Token),
            () => { },
            // The second reader holds the gate and rechecks; the first one's rebuild has failed by now.
            cancel.Cancel
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadChildrenAsync("root", true));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued!);
        counting.ListThreadsCallCount.Should().Be(2, "the startup backfill and the first reader's rebuild");
    }

    /// <summary>
    /// The index write can fail before it looks at the token. A caller canceled while it holds the gate still
    /// sees its cancellation and hands the attempt back, whether it gave up at the recheck or while listing.
    /// </summary>
    [Fact]
    public async Task FailedPublication_CanceledRebuildWhoseWriteFailsRethrowsAndLeavesTheAttemptDue()
    {
        var clock = new ScriptedClock();
        var (store, counting, _, _, blocker) = await FaultedStoreAsync(clock);
        clock.Advance(TimeSpan.FromSeconds(30));

        using var atRecheck = new CancellationTokenSource();
        clock.OnNextReads(() => { }, atRecheck.Cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.ReadChildrenAsync("root", true, atRecheck.Token)
        );

        // Still due, or this read would list nothing, never be canceled and report the fault.
        using var whileListing = new CancellationTokenSource();
        counting.HoldNextListing(() =>
        {
            whileListing.Cancel();
            return Task.CompletedTask;
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.ReadChildrenAsync("root", true, whileListing.Token)
        );

        File.Delete(blocker);
        (await store.ReadChildrenAsync("root", true)).Should().ContainSingle(n => n.ThreadId == "subagent-child");
    }

    // Runs one step before each of the next clock reads, so a test can act between two reads the store makes.
    private sealed class ScriptedClock : FakeTimeProvider
    {
        private readonly ConcurrentQueue<Action> _steps = new();

        public void OnNextReads(params Action[] steps) => Array.ForEach(steps, _steps.Enqueue);

        public override DateTimeOffset GetUtcNow()
        {
            if (_steps.TryDequeue(out var step))
                step();
            return base.GetUtcNow();
        }
    }

    [Fact]
    public async Task PendingLinkChange_BlocksDiscovery_AndAFailedCallbackRethrowsItsOwnError()
    {
        var inner = new HoldingConversationStore(
            new FileConversationStore(_directory, null, strictMetadataReads: true)
        );
        var store = Create(inner);
        await store.SaveMetadataAsync("subagent-child", Child("subagent-child", "root"));
        // Attaching a new child is a real link change: held after it is judged, before it lands.
        var attach = await inner.HoldUpdateAsync(
            "subagent-late",
            () => store.UpdateMetadataAsync("subagent-late", _ => Child("subagent-late", "root"))
        );
        try
        {
            var busy = await Assert.ThrowsAsync<IndexedConversationStore.HierarchyBusyException>(() =>
                store.ReadChildrenAsync("root", true)
            );
            busy.Reason.Should().Be("pending_publication");
            busy.PendingCount.Should().Be(1);
            busy.Attempts.Should().Be(1);
            busy.SnapshotEpoch.Should().Be(busy.CurrentEpoch);
            await using var pool = ConversationsControllerTests.CreatePool();
            var controller = ConversationsControllerTests.CreateController(
                store,
                pool,
                ConversationsControllerTests.ModeStoreResolvingSystemModes()
            );
            controller.ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
            {
                HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext(),
            };
            var response = Assert.IsType<Microsoft.AspNetCore.Mvc.ObjectResult>(
                await controller.ListSubAgents("root", recursive: true)
            );
            response.StatusCode.Should().Be(503);
            JsonSerializer.Serialize(response.Value).Should().Be("{\"code\":\"hierarchy_busy\"}");
            // The poller is told to retry, so its request line is not an Error (which also ran caller info).
            controller.HttpContext.Response.StatusCode = response.StatusCode!.Value;
            HostLogging.RequestLevel(controller.HttpContext, 1, null).Should().Be(LogEventLevel.Information);
        }
        finally
        {
            inner.Release();
            await attach;
        }
        (await store.ReadChildrenAsync("root", true))
            .Select(n => n.ThreadId)
            .Should()
            .Equal("subagent-child", "subagent-late");
        var expected = new InvalidOperationException("callback failed");
        var observed = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.UpdateMetadataAsync("subagent-child", _ => throw expected)
        );
        observed.Should().BeSameAs(expected);
        (await store.ReadChildrenAsync("root", true)).Should().HaveCount(2);
    }

    [Fact]
    public async Task LinkChangeThatLandsThenFails_IsPublished_AndRethrowsItsOwnError()
    {
        var rows = new Dictionary<string, ThreadMetadata>(StringComparer.Ordinal);
        var expected = new IOException("connection lost after the commit");
        var inner = new Mock<IConversationStore>();
        inner
            .Setup(s =>
                s.ListThreadsAsync(
                    It.IsAny<int>(),
                    It.IsAny<int>(),
                    It.IsAny<ConversationListOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync([]);
        inner
            .Setup(s => s.LoadMetadataAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => rows.GetValueOrDefault(id));
        inner
            .Setup(s =>
                s.SaveMetadataAsync(It.IsAny<string>(), It.IsAny<ThreadMetadata>(), It.IsAny<CancellationToken>())
            )
            .Callback((string id, ThreadMetadata row, CancellationToken _) => rows[id] = row)
            .ThrowsAsync(expected);
        var store = Create(inner.Object);

        var observed = await Assert.ThrowsAsync<IOException>(() =>
            store.SaveMetadataAsync("subagent-child", Child("subagent-child", "root"))
        );

        observed.Should().BeSameAs(expected);
        // The write landed despite the error, so the reread publishes it: reads neither stay busy nor miss it.
        (await store.ReadChildrenAsync("root", true))
            .Should()
            .ContainSingle(n => n.ThreadId == "subagent-child");
    }

    /// <summary>
    /// Only a parent link is hierarchy state. Usage, context and status writes land on every conversation
    /// many times a turn; while each of them counted as a hierarchy change, a read of ANY conversation's
    /// sub-agents answered 503 whenever one was in flight anywhere on the host.
    /// </summary>
    [Fact]
    public async Task ContentWrites_DoNotBlockDiscovery()
    {
        Directory.CreateDirectory(_directory);
        await using var sqlite = new SqliteConversationStore(Path.Combine(_directory, "conversations.db"));
        var inner = new HoldingConversationStore(sqlite);
        var store = Create(inner);
        await store.SaveMetadataAsync("subagent-child", Child("subagent-child", "root"));
        await store.SaveMetadataAsync("other", new ThreadMetadata { ThreadId = "other", LastUpdated = 0 });

        // A write to an unrelated conversation, held as it lands. It holds SQLite's one metadata write lock,
        // so a write to the child itself queues behind it, as writes queue on the host.
        var held = await inner.HoldUpdateAsync(
            "other",
            () => store.UpdateMetadataAsync("other", row => row! with { LastUpdated = 1 })
        );
        var queued = store.UpdateMetadataAsync("subagent-child", row => row! with { LastUpdated = 1 });
        await ReadWhileHeld(held, queued);
        // The child's own status write, held as it lands.
        held = await inner.HoldUpdateAsync(
            "subagent-child",
            () =>
                store.UpdateMetadataAsync(
                    "subagent-child",
                    row => row! with { Properties = row.Properties!.SetItem(SubAgentProvenance.StatusKey, "completed") }
                )
        );
        await ReadWhileHeld(held);

        (await store.ReadChildrenAsync("root", true)).Should().ContainSingle(n => n.Status == "completed");
        SqliteConnection.ClearAllPools();

        async Task ReadWhileHeld(params Task[] writes)
        {
            try
            {
                (await store.ReadChildrenAsync("root", true))
                    .Should()
                    .ContainSingle(n => n.ThreadId == "subagent-child" && n.Status == "running");
            }
            finally
            {
                inner.Release();
                await Task.WhenAll(writes);
            }
        }
    }

    /// <summary>
    /// The live index is updated in place rather than rebuilt, so after any mix of writes it must still be
    /// exactly what a restart rebuilds from metadata: every published link, and every parent's children.
    /// </summary>
    [Fact]
    public async Task LiveIndex_MatchesARestartAfterAnyMixOfWrites()
    {
        var inner = new FileConversationStore(_directory, null, strictMetadataReads: true);
        var store = Create(inner);
        var random = new Random(918);
        string[] roots = ["root-a", "root-b"];
        // Two spellings of one storage slot: the index must treat them as the same child.
        string[] children =
        [
            "subagent-0",
            "subagent-1",
            "subagent-2",
            "subagent-a_b",
            "subagent-a" + Path.GetInvalidFileNameChars()[0] + "b",
        ];
        for (var step = 0; step < 120; step++)
        {
            var id = children[random.Next(children.Length)];
            var parents = roots.Concat(children.Where(c => c != id)).ToArray();
            var parent = parents[random.Next(parents.Length)];
            switch (random.Next(5))
            {
                case 0:
                    await store.SaveMetadataAsync(id, Child(id, parent));
                    break;
                case 1:
                    await store.UpdateMetadataAsync(id, _ => Child(id, parent));
                    break;
                case 2:
                    await store.UpdateMetadataAsync(
                        id,
                        row =>
                            (row ?? new ThreadMetadata { ThreadId = id, LastUpdated = 0 }) with
                            {
                                LastUpdated = step,
                            }
                    );
                    break;
                case 3:
                    await store.SaveMetadataAsync(id, new ThreadMetadata { ThreadId = id, LastUpdated = step });
                    break;
                default:
                    await store.DeleteThreadAsync(id);
                    break;
            }

            var restarted = new IndexedConversationStore(inner, Path.Combine(_directory, ".restart.json"));
            await restarted.InitializeAsync();
            PublishedParents().Should().Equal(PublishedParents(".restart.json"), $"step {step}");
            foreach (var node in roots.Concat(children))
                (await store.ReadChildrenAsync(node, recursive: false))
                    .Should()
                    .BeEquivalentTo(await restarted.ReadChildrenAsync(node, recursive: false), $"step {step}");
        }
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    public async Task CorruptMetadata_CannotCertifyAnEmptyBackfill(string content)
    {
        var inner = new FileConversationStore(_directory, null, strictMetadataReads: true);
        var child = Path.Combine(_directory, "subagent-child");
        Directory.CreateDirectory(child);
        await File.WriteAllTextAsync(Path.Combine(child, "metadata.json"), content);
        await Assert.ThrowsAsync<JsonException>(() => Create(inner).ReadChildrenAsync("root", true));
        // Existing callers retain tolerant reads unless the strict option is explicitly enabled.
        (await new FileConversationStore(_directory).LoadMetadataAsync("subagent-child"))
            .Should()
            .BeNull();
    }

    [Fact]
    public async Task Decorators_AnswerRelationAndUsageReads_FromMetadata_WhenTheWrappedStoreLacksTheCapabilities()
    {
        // Both decorators declare the relation and usage capabilities whatever they wrap, so callers that
        // test for a capability take the compact path through them. Over a store without those
        // capabilities the members must read metadata as the callers' own fallbacks do, not throw.
        var inner = new InMemoryConversationStore();
        await inner.SaveMetadataAsync("subagent-b", Child("subagent-b", "root"));
        await inner.SaveMetadataAsync("subagent-a", Child("subagent-a", "root"));
        await inner.SaveMetadataAsync(
            "fork",
            ConversationLineage.Write(
                new ThreadMetadata { ThreadId = "fork", LastUpdated = 0 },
                new ConversationLineage
                {
                    ForkedFrom = new ForkPoint
                    {
                        ThreadId = "root",
                        MessageId = "message-1",
                        Seq = 1,
                    },
                }
            )
        );

        foreach (var store in new IConversationStore[] { Create(inner), new NonOwningConversationStore(inner) })
        {
            var relations = (IConversationRelationStore)store;
            (await relations.ListSubAgentParentLinksAsync())
                .Should()
                .Equal(
                    new ConversationParentLink("subagent-a", "root"),
                    new ConversationParentLink("subagent-b", "root")
                );
            (await relations.ListDirectForkThreadIdsAsync("root")).Should().Equal("fork");
        }

        // A delta writer hands over only the new record, so the metadata write must union it with the
        // records already persisted rather than replace them.
        var first = UsageAttempt("a1", inputTokens: 100, revision: 1);
        var second = UsageAttempt("b1", inputTokens: 50, revision: 2);
        await ConversationUsageProjection.SaveAsync(
            Create(inner),
            ConversationUsageAggregate.Fold("root", [first], foldedRevision: 1),
            [first]
        );
        await ConversationUsageProjection.SaveAsync(
            new NonOwningConversationStore(inner),
            ConversationUsageAggregate.Fold("root", [first, second], foldedRevision: 2),
            [second]
        );

        foreach (var store in new IConversationStore[] { Create(inner), new NonOwningConversationStore(inner) })
        {
            var usage = await ConversationUsageProjection.LoadSnapshotAsync(store, "root");
            usage!.Records.Select(record => record.ProviderAttemptId).Should().BeEquivalentTo(["a1", "b1"]);
            usage.FoldedRevision.Should().Be(2);
        }
    }

    [Fact]
    public async Task Decorators_ForwardUsageCapability_WithoutWritingHierarchyMetadata()
    {
        Directory.CreateDirectory(_directory);
        await using var inner = new SqliteConversationStore(Path.Combine(_directory, "usage.db"));
        var first = UsageAttempt("a1", inputTokens: 100, revision: 1);
        var second = UsageAttempt("b1", inputTokens: 50, revision: 2);

        await ConversationUsageProjection.SaveAsync(
            Create(inner),
            ConversationUsageAggregate.Fold("root", [first], foldedRevision: 1),
            [first]
        );
        await ConversationUsageProjection.SaveAsync(
            new NonOwningConversationStore(inner),
            ConversationUsageAggregate.Fold("root", [first, second], foldedRevision: 2),
            [second]
        );

        (await inner.LoadUsageAsync("root"))!
            .Records.Select(record => record.ProviderAttemptId)
            .Should()
            .BeEquivalentTo(["a1", "b1"]);
        (await inner.LoadMetadataAsync("root")).Should().BeNull();
        SqliteConnection.ClearAllPools();
    }

    /// <summary>
    /// A direct sub-agent read is one store read however many children there are, and a recursive one is one
    /// read per level. A read per child queued 2+N times for the store's few connections behind its writers,
    /// which took 35-143 s for 64 children on a loaded host. Both must find what the per-row walk finds: the
    /// same rows, filters, gaps and order.
    /// </summary>
    [Fact]
    public async Task ReadChildren_ReadsOneLevelPerStoreRead_AndFindsWhatAPerRowWalkFinds()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "batched.db");
        var factory = new CountingConnectionFactory(new SqliteConnectionFactory(path));
        var sqlite = new SqliteConversationStore(factory, ownsFactory: true);
        try
        {
            var memory = new InMemoryConversationStore();
            var batched = new IndexedConversationStore(sqlite, Path.Combine(_directory, "batched.index.json"));
            var walked = new IndexedConversationStore(memory, Path.Combine(_directory, "walked.index.json"));
            foreach (var store in new[] { batched, walked })
            {
                await store.SaveMetadataAsync(
                    "root",
                    new ThreadMetadata
                    {
                        ThreadId = "root",
                        LastUpdated = 0,
                        TenantId = "tenant",
                    }
                );
                for (var i = 0; i < 12; i++)
                    await store.SaveMetadataAsync($"subagent-{i:D2}", Child($"subagent-{i:D2}", "root", "tenant"));
                await store.SaveMetadataAsync("subagent-untenanted", Child("subagent-untenanted", "root"));
                await store.SaveMetadataAsync("subagent-foreign", Child("subagent-foreign", "root", "foreign"));
                await store.SaveMetadataAsync(
                    "subagent-under-foreign",
                    Child("subagent-under-foreign", "subagent-foreign", "tenant")
                );
                await store.SaveMetadataAsync(
                    "subagent-grandchild",
                    Child("subagent-grandchild", "subagent-03", "tenant")
                );
                await store.SaveMetadataAsync("subagent-gone", Child("subagent-gone", "root", "tenant"));
            }

            // Gone from metadata while the index still lists it, as when a delete lands mid-read.
            await sqlite.DeleteThreadAsync("subagent-gone");
            await memory.DeleteThreadAsync("subagent-gone");

            // Recursive: the root with its children, then the one grandchild under an admitted child.
            foreach (var (recursive, count, reads) in new[] { (false, 13, 1), (true, 14, 2) })
            {
                var expected = await walked.ReadChildrenAsync("root", recursive);
                expected.Should().HaveCount(count);
                expected
                    .Select(n => n.ThreadId)
                    .Should()
                    .NotContain(["subagent-foreign", "subagent-under-foreign", "subagent-gone"]);
                factory.Acquisitions = 0;

                var actual = await batched.ReadChildrenAsync("root", recursive);

                factory.Acquisitions.Should().Be(reads, "each level of the walk is one store read");
                actual.Should().BeEquivalentTo(expected, options => options.WithStrictOrdering());
            }
        }
        finally
        {
            await sqlite.DisposeAsync();
            SqliteConnectionFactory.ClearPool(path);
        }
    }

    /// <summary>
    /// A recursive read never reads metadata below a node it rejected, as the per-row walk never did. The
    /// foreign child itself is read, because reading it is how it is rejected; its subtree is not.
    /// </summary>
    [Fact]
    public async Task ReadChildren_NeverReadsBelowARejectedNode()
    {
        var batching = new BatchingConversationStore(new InMemoryConversationStore());
        var store = Create(batching);
        await store.SaveMetadataAsync("root", Root("root", "tenant"));
        await store.SaveMetadataAsync("subagent-kept", Child("subagent-kept", "root", "tenant"));
        await store.SaveMetadataAsync("subagent-under-kept", Child("subagent-under-kept", "subagent-kept", "tenant"));
        await store.SaveMetadataAsync("subagent-foreign", Child("subagent-foreign", "root", "foreign"));
        await store.SaveMetadataAsync(
            "subagent-under-foreign",
            Child("subagent-under-foreign", "subagent-foreign", "tenant")
        );
        await store.SaveMetadataAsync("subagent-deeper", Child("subagent-deeper", "subagent-under-foreign", "tenant"));

        var nodes = await store.ReadChildrenAsync("root", recursive: true);

        nodes.Select(n => n.ThreadId).Should().Equal("subagent-kept", "subagent-under-kept");
        var read = batching.Batches.SelectMany(ids => ids).ToList();
        read.Should().Contain(["subagent-foreign", "subagent-under-kept"]);
        read.Should().NotContain(["subagent-under-foreign", "subagent-deeper"]);
    }

    [Fact]
    public async Task ReadChildren_PassesABatchFailureToTheCaller()
    {
        var batching = new BatchingConversationStore(new InMemoryConversationStore());
        var store = Create(batching);
        await store.SaveMetadataAsync("subagent-child", Child("subagent-child", "root"));
        var failure = new IOException("batch read failed");
        batching.OnBatch = (_, _) => Task.FromException(failure);

        var act = () => store.ReadChildrenAsync("root", recursive: false);

        (await act.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);
        batching.Batches.Should().ContainSingle();
    }

    [Fact]
    public async Task ReadChildren_CancelsAHeldBatchWithTheCallersToken()
    {
        var bound = TimeSpan.FromSeconds(10);
        var batching = new BatchingConversationStore(new InMemoryConversationStore());
        var store = Create(batching);
        await store.SaveMetadataAsync("subagent-child", Child("subagent-child", "root"));
        var held = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        batching.OnBatch = async (_, token) =>
        {
            held.TrySetResult(token);
            await Task.Delay(Timeout.Infinite, token);
        };
        using var cts = new CancellationTokenSource();

        var read = store.ReadChildrenAsync("root", recursive: false, cts.Token);
        (await held.Task.WaitAsync(bound)).Should().Be(cts.Token);
        await cts.CancelAsync();

        await read.Awaiting(pending => pending.WaitAsync(bound)).Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>
    /// A batch held while the child moves to another parent returns rows that are already stale. The read
    /// must notice the move and read again before it returns, so the old root no longer lists the child.
    /// </summary>
    [Fact]
    public async Task ReadChildren_RereadsABatchThatAReparentOverlapped()
    {
        var bound = TimeSpan.FromSeconds(10);
        var batching = new BatchingConversationStore(new InMemoryConversationStore());
        var store = Create(batching);
        await store.SaveMetadataAsync("subagent-child", Child("subagent-child", "root-a"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        batching.OnBatch = async (call, _) =>
        {
            if (call == 1)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(bound);
            }
        };

        var read = store.ReadChildrenAsync("root-a", recursive: false);
        await entered.Task.WaitAsync(bound);
        await store.SaveMetadataAsync("subagent-child", Child("subagent-child", "root-b")).WaitAsync(bound);
        release.TrySetResult();

        (await read.WaitAsync(bound)).Should().BeEmpty("the stale batch is read again before the result returns");
        batching.Batches.Should().HaveCount(2);
        batching.Batches[0].Should().Contain("subagent-child", "the held batch read the child under root-a");
        (await store.ReadChildrenAsync("root-b", recursive: false))
            .Should()
            .ContainSingle(n => n.ThreadId == "subagent-child");
    }

    [Fact]
    public async Task ReadChildren_WithAMissingRoot_FindsWhatAPerRowWalkFinds()
    {
        var memory = new InMemoryConversationStore();
        var batching = new BatchingConversationStore(memory);
        var batched = new IndexedConversationStore(batching, Path.Combine(_directory, "batched.index.json"));
        var walked = new IndexedConversationStore(memory, Path.Combine(_directory, "walked.index.json"));
        await batched.SaveMetadataAsync("subagent-orphan", Child("subagent-orphan", "root-gone", "tenant"));
        (await memory.LoadMetadataAsync("root-gone")).Should().BeNull();

        var expected = await walked.ReadChildrenAsync("root-gone", recursive: false);
        var actual = await batched.ReadChildrenAsync("root-gone", recursive: false);

        expected.Should().ContainSingle(n => n.ThreadId == "subagent-orphan");
        actual.Should().BeEquivalentTo(expected, options => options.WithStrictOrdering());
        batching.Batches.Should().ContainSingle().Which.Should().Equal("root-gone", "subagent-orphan");
    }

    private static ThreadMetadata Root(string id, string tenant) =>
        new()
        {
            ThreadId = id,
            LastUpdated = 0,
            TenantId = tenant,
        };

    private sealed class CountingConnectionFactory(ISqliteConnectionFactory inner) : ISqliteConnectionFactory
    {
        public int Acquisitions { get; set; }

        public Task<SqliteConnection> GetConnectionAsync(CancellationToken ct = default)
        {
            Acquisitions++;
            return inner.GetConnectionAsync(ct);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private static UsageRecord UsageAttempt(string attemptId, int inputTokens, long revision) =>
        new()
        {
            LogicalCallId = attemptId,
            ProviderAttemptId = attemptId,
            RootConversationId = "root",
            RequestedModel = "m",
            InputTokens = inputTokens,
            OutputTokens = 10,
            Revision = revision,
        };
}

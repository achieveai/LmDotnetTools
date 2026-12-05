using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.Versioning;
using LmStreaming.Sample.Services;
using LmStreaming.Sample.Tests.TestDoubles;

namespace LmStreaming.Sample.Tests.Services;

/// <summary>
/// Tests for <see cref="WorkspaceTranscriptRetention"/>: which mirrored transcripts a sweep deletes, run
/// against a REAL directory and a REAL shell, and how often a flush asks for a sweep.
/// </summary>
/// <remarks>
/// The sweep is a shell script, so asserting its argv would prove nothing about what it deletes. The two
/// live tests build a <c>.conversations</c> tree with the writer's own names, age parts of it, and read
/// back what is left.
/// </remarks>
public sealed class WorkspaceTranscriptRetentionTests
{
    private const string ThreadId = "conv-retention-1";
    private const string WorkspaceId = "ws-retention";

    private static readonly DateTime Old = DateTime.UtcNow.AddDays(-20);

    [SkippableFact]
    [UnsupportedOSPlatform("windows")]
    public async Task Sweep_deletes_whole_conversations_idle_past_the_period_and_never_follows_a_link()
    {
        var shell = LiveShell();
        var root = Directory.CreateTempSubdirectory("transcript-retention-").FullName;
        var outside = Directory.CreateTempSubdirectory("transcript-retention-outside-").FullName;
        try
        {
            var dir = Path.Combine(root, ConversationTranscriptWriter.TranscriptDirectory);

            // Idle conversation: main file, a sub-agent file and a sidecar, all old. Deleted together.
            Seed(dir, "review-a-aaaaaaaaaa.jsonl", stale: true);
            Seed(dir, "review-a-aaaaaaaaaa_agents/sub-bbbbbbbbbb.jsonl", stale: true);
            Seed(dir, "review-a-aaaaaaaaaa_blobs/x.json", stale: true);
            // One fresh sub-agent file keeps the whole conversation, including its old main file.
            Seed(dir, "review-b-cccccccccc.jsonl", stale: true);
            Seed(dir, "review-b-cccccccccc_agents/sub.jsonl", stale: false);
            // A title that slugs to nothing leaves the bare short id as the leaf.
            Seed(dir, "dddddddddd.jsonl", stale: true);
            // A retitle leaves old sidecars under the old leaf; a fresh file under the new leaf keeps them.
            Seed(dir, "old-title-eeeeeeeeee_blobs/y.json", stale: true);
            Seed(dir, "new-title-eeeeeeeeee.jsonl", stale: false);
            // ...and both leaves go once the whole conversation is idle.
            Seed(dir, "old-ffffffffff_blobs/y.json", stale: true);
            Seed(dir, "new-ffffffffff.jsonl", stale: true);
            Seed(dir, "live-gggggggggg.jsonl", stale: false);
            // Not the writer's shape: never touched, however old.
            Seed(dir, ".gitignore", stale: true);
            Seed(dir, ".tmp/x.part", stale: true);
            Seed(dir, "notes.txt", stale: true);
            Seed(dir, "UPPER-hhhhhhhhhh.jsonl", stale: true);
            // ...even when it ends in an idle conversation's short id, and is fresh.
            Seed(dir, "Foreign-aaaaaaaaaa.jsonl", stale: false);
            // A dot directory the freshness listing cannot read (the writer's .tmp parts vanish mid-listing the
            // same way) fails nothing, because that listing never enters dot-names.
            var busy = Directory.CreateDirectory(Path.Combine(dir, ".busy")).FullName;
            File.SetUnixFileMode(busy, UnixFileMode.None);
            // Links with the writer's shape: the link goes, what it points at stays.
            File.WriteAllText(Path.Combine(outside, "victim.txt"), "keep\n");
            Directory.CreateDirectory(Path.Combine(outside, "dir"));
            File.WriteAllText(Path.Combine(outside, "dir", "inner.txt"), "keep\n");
            _ = File.CreateSymbolicLink(
                Path.Combine(dir, "link-iiiiiiiiii.jsonl"),
                Path.Combine(outside, "victim.txt")
            );
            _ = Directory.CreateSymbolicLink(Path.Combine(dir, "evil-jjjjjjjjjj_agents"), Path.Combine(outside, "dir"));
            AgeLink(Path.Combine(dir, "link-iiiiiiiiii.jsonl"));
            AgeLink(Path.Combine(dir, "evil-jjjjjjjjjj_agents"));
            foreach (var directory in Directory.EnumerateDirectories(dir).Where(d => !IsLink(d)))
            {
                Directory.SetLastWriteTimeUtc(directory, Old);
            }

            var commands = 0;
            var browser = new LocalShellWorkspaceBrowser(root, shell) { AfterCommand = _ => commands++ };
            using var retention = new WorkspaceTranscriptRetention(
                browser,
                14,
                NullLogger<WorkspaceTranscriptRetention>.Instance,
                groupsPerCall: 2
            );

            var deleted = await retention.SweepAsync("sess-local", CancellationToken.None);
            File.SetUnixFileMode(busy, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            _ = deleted.Should().Be(5);
            _ = commands.Should().Be(3, "five idle conversations at two per command take three commands");
            _ = Directory
                .EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(dir, path).Replace('\\', '/'))
                .Should()
                .BeEquivalentTo(
                    ".busy",
                    ".gitignore",
                    ".tmp",
                    ".tmp/x.part",
                    "Foreign-aaaaaaaaaa.jsonl",
                    "live-gggggggggg.jsonl",
                    "new-title-eeeeeeeeee.jsonl",
                    "notes.txt",
                    "old-title-eeeeeeeeee_blobs",
                    "old-title-eeeeeeeeee_blobs/y.json",
                    "review-b-cccccccccc.jsonl",
                    "review-b-cccccccccc_agents",
                    "review-b-cccccccccc_agents/sub.jsonl",
                    "UPPER-hhhhhhhhhh.jsonl"
                );
            _ = File.Exists(Path.Combine(outside, "victim.txt")).Should().BeTrue();
            _ = File.Exists(Path.Combine(outside, "dir", "inner.txt")).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    [SkippableFact]
    public async Task Sweep_refuses_a_transcript_directory_that_is_a_link()
    {
        var shell = LiveShell();
        var root = Directory.CreateTempSubdirectory("transcript-retention-").FullName;
        var elsewhere = Directory.CreateTempSubdirectory("transcript-retention-elsewhere-").FullName;
        try
        {
            Seed(elsewhere, "zzzzzzzzzz.jsonl", stale: true);
            _ = Directory.CreateSymbolicLink(
                Path.Combine(root, ConversationTranscriptWriter.TranscriptDirectory),
                elsewhere
            );
            using var retention = new WorkspaceTranscriptRetention(
                new LocalShellWorkspaceBrowser(root, shell),
                14,
                NullLogger<WorkspaceTranscriptRetention>.Instance
            );

            var deleted = await retention.SweepAsync("sess-local", CancellationToken.None);

            _ = deleted.Should().BeNull("a redirected directory is refused, not swept");
            _ = File.Exists(Path.Combine(elsewhere, "zzzzzzzzzz.jsonl")).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(elsewhere, recursive: true);
        }
    }

    [Fact]
    public async Task A_flush_queues_a_sweep_once_per_workspace_per_day_and_an_hour_after_a_failure()
    {
        var store = new InMemoryConversationStore();
        await store.SaveMetadataAsync(
            ThreadId,
            new ThreadMetadata
            {
                ThreadId = ThreadId,
                LastUpdated = 0,
                Properties = ImmutableDictionary<string, object>.Empty.Add(
                    MultiTurnAgentPool.WorkspacePropertyKey,
                    WorkspaceId
                ),
            }
        );
        var clock = new Clock();
        var sweeps = new FakeFileBrowser();
        var failNext = true;
        sweeps.ExecuteHandler = _ =>
        {
            var exitCode = failNext ? 70 : 0;
            failNext = false;
            return sweeps.ExecResult with { ExitCode = exitCode, StandardOutput = "stale=0 deleted=0" };
        };
        using var retention = new WorkspaceTranscriptRetention(
            sweeps,
            14,
            NullLogger<WorkspaceTranscriptRetention>.Instance,
            clock
        );
        var writer = new ConversationTranscriptWriter(
            ThreadId,
            store,
            new FakeFileBrowser(),
            new ConversationDescendantScanner(store, NullLogger<ConversationDescendantScanner>.Instance),
            NullLogger<ConversationTranscriptWriter>.Instance,
            TimeSpan.Zero,
            retention: retention
        );

        async Task FlushAtAsync(TimeSpan elapsed, int expectedSweeps)
        {
            clock.Now = Clock.Start + elapsed;
            _ = await writer.FlushAsync();
            await WaitForAsync(() => retention.CompletedSweeps >= expectedSweeps);
        }

        // Each step waits until the loop has FINISHED every sweep it expects, so the next flush sees that
        // sweep's recorded due time. One reader, in order: a sweep queued when it should not have been
        // shows up in a later count.
        await FlushAtAsync(TimeSpan.Zero, 1); // fails
        await FlushAtAsync(TimeSpan.FromMinutes(59), 1);
        await FlushAtAsync(TimeSpan.FromHours(1), 2); // retried, succeeds
        await FlushAtAsync(TimeSpan.FromHours(2), 2);
        await FlushAtAsync(TimeSpan.FromHours(1) + TimeSpan.FromDays(1) - TimeSpan.FromMinutes(1), 2);
        await FlushAtAsync(TimeSpan.FromHours(1) + TimeSpan.FromDays(1), 3);

        _ = sweeps.Commands.Should().HaveCount(3);
        _ = sweeps
            .Commands.Select(command => command.Arguments.Skip(4))
            .Should()
            .AllSatisfy(arguments => arguments.Should().Equal(".conversations", "14", "200"));
    }

    private static string LiveShell()
    {
        Skip.If(OperatingSystem.IsWindows(), "The live sweep tests need POSIX symlinks and GNU touch.");
        var shell = LocalShellWorkspaceBrowser.FindPosixShell();
        Skip.If(shell is null, "No POSIX shell (sh) on this machine.");
        return shell!;
    }

    private static void Seed(string directory, string relative, bool stale)
    {
        var path = Path.Combine(directory, relative);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{}\n");
        if (stale)
        {
            File.SetLastWriteTimeUtc(path, Old);
        }
    }

    /// <summary>Ages the link itself; .NET's setters follow it to the target.</summary>
    private static void AgeLink(string path)
    {
        using var touch = Process.Start("touch", ["-h", "-d", "20 days ago", path])!;
        touch.WaitForExit();
        _ = touch.ExitCode.Should().Be(0);
    }

    private static bool IsLink(string path) => new DirectoryInfo(path).LinkTarget is not null;

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            _ = DateTime.UtcNow.Should().BeBefore(deadline, "the retention loop should have run the queued sweep");
            await Task.Delay(10);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public static readonly DateTimeOffset Start = new(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);

        public DateTimeOffset Now { get; set; } = Start;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}

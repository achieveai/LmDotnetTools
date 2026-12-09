using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using AchieveAi.LmDotnetTools.LmMultiTurn.SubAgents;
using AchieveAi.LmDotnetTools.Sandbox;
using LmStreaming.Sample.Services;
using LmStreaming.Sample.Tests.TestDoubles;
using Microsoft.Extensions.Logging;

namespace LmStreaming.Sample.Tests.Services;

/// <summary>
/// Tests for <see cref="WorkspaceTranscriptRetention"/>: which mirrored transcripts a sweep deletes, run
/// against a REAL directory and a REAL shell, and when a flush asks for a sweep.
/// </summary>
/// <remarks>
/// <para>
/// The sweep is a shell script, so asserting its argv would prove nothing about what it deletes. The live
/// tests build a <c>.conversations</c> tree with the writer's own names, age parts of it, and read back what
/// is left. They skip on Windows; the Linux CI job runs them and fails if any of them skipped.
/// </para>
/// <para>
/// A failure or a race INSIDE one script run cannot be staged between two commands, so those tests put a
/// shim for one tool at the front of the script's <c>PATH</c>: it fails, or changes the tree, when the script
/// reaches that step, then runs the real tool.
/// </para>
/// </remarks>
public sealed class WorkspaceTranscriptRetentionTests
{
    private const string ThreadId = "conv-retention-1";
    private const string WorkspaceId = "ws-retention";
    private const string SentinelWorkspace = "ws-sentinel";
    private const string SentinelSession = "sess-sentinel";
    private const string NothingStale = "stale=0 deleted=0 failed=0 last=-";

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

            var deleted = await retention.SweepAsync(WorkspaceId, "sess-local", CancellationToken.None);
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

            var deleted = await retention.SweepAsync(WorkspaceId, "sess-local", CancellationToken.None);

            _ = deleted.Should().BeNull("a redirected directory is refused, not swept");
            _ = File.Exists(Path.Combine(elsewhere, "zzzzzzzzzz.jsonl")).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(elsewhere, recursive: true);
        }
    }

    [SkippableFact]
    [UnsupportedOSPlatform("windows")]
    public async Task Sweep_removes_only_names_in_the_writers_grammar_whose_type_matches_their_suffix()
    {
        var shell = LiveShell();
        var root = Directory.CreateTempSubdirectory("transcript-retention-").FullName;
        try
        {
            var dir = Path.Combine(root, ConversationTranscriptWriter.TranscriptDirectory);
            // The writer's longest slug is 80 characters: this conversation is the writer's, idle, and goes.
            Seed(dir, new string('b', 80) + "-vvvvvvvvvv.jsonl", stale: true);
            // Not the writer's grammar, however old: a doubled or a leading hyphen, a slug one character too long.
            Seed(dir, "a--b-ssssssssss.jsonl", stale: true);
            Seed(dir, "-tttttttttt.jsonl", stale: true);
            Seed(dir, new string('a', 81) + "-uuuuuuuuuu.jsonl", stale: true);
            // A newline in a name must not split it into a record in the writer's grammar.
            Seed(dir, "ghost-nnnnnnnnnn.jsonl\nx", stale: true);
            Seed(dir, "x\ny-nnnnnnnnnn.jsonl", stale: true);
            // The writer's names on the wrong types: a .jsonl directory, and _agents and _blobs regular files.
            Seed(dir, "dir-oooooooooo.jsonl/inner.json", stale: true);
            Directory.SetLastWriteTimeUtc(Path.Combine(dir, "dir-oooooooooo.jsonl"), Old);
            Seed(dir, "file-pppppppppp_agents", stale: true);
            Seed(dir, "file-pppppppppp_blobs", stale: true);
            using var retention = new WorkspaceTranscriptRetention(
                new LocalShellWorkspaceBrowser(root, shell),
                14,
                NullLogger<WorkspaceTranscriptRetention>.Instance
            );

            var deleted = await retention.SweepAsync(WorkspaceId, "sess-local", CancellationToken.None);

            _ = deleted.Should().Be(1);
            _ = Entries(dir)
                .Should()
                .BeEquivalentTo(
                    "a--b-ssssssssss.jsonl",
                    "-tttttttttt.jsonl",
                    new string('a', 81) + "-uuuuuuuuuu.jsonl",
                    "ghost-nnnnnnnnnn.jsonl\nx",
                    "x\ny-nnnnnnnnnn.jsonl",
                    "dir-oooooooooo.jsonl",
                    "dir-oooooooooo.jsonl/inner.json",
                    "file-pppppppppp_agents",
                    "file-pppppppppp_blobs"
                );
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [SkippableFact]
    [UnsupportedOSPlatform("windows")]
    public async Task Sweep_keeps_a_name_whose_type_changed_after_the_listings_and_removes_the_rest_of_its_group()
    {
        var shell = LiveShell();
        var root = Directory.CreateTempSubdirectory("transcript-retention-").FullName;
        var shims = Directory.CreateTempSubdirectory("transcript-retention-shims-").FullName;
        try
        {
            var dir = Path.Combine(root, ConversationTranscriptWriter.TranscriptDirectory);
            Seed(dir, "x-kkkkkkkkkk.jsonl", stale: true);
            Seed(dir, "x-kkkkkkkkkk_agents/sub.jsonl", stale: true);
            Seed(dir, "x-kkkkkkkkkk_blobs/b.json", stale: true);
            Seed(dir, "y-kkkkkkkkkk.jsonl", stale: true);
            // A second conversation whose only file will turn into a directory too.
            Seed(dir, "z-mmmmmmmmmm.jsonl", stale: true);
            // After the listings, the transcript becomes an empty directory and the agents directory an old
            // regular file. Nothing in the group is fresh, so its check passes: only their types show that
            // those two are no longer what the writer made.
            var jsonl = Path.Combine(dir, "x-kkkkkkkkkk.jsonl");
            var agents = Path.Combine(dir, "x-kkkkkkkkkk_agents");
            var only = Path.Combine(dir, "z-mmmmmmmmmm.jsonl");
            var stamp = Old.ToString("yyyyMMddHHmm.ss", CultureInfo.InvariantCulture);
            Shim(
                shims,
                "sort",
                $"[ -d '{jsonl}' ] || {{ rm -rf '{jsonl}' '{agents}' '{only}' && mkdir '{jsonl}' '{only}'"
                    + $" && : > '{agents}' && TZ=UTC0 touch -t {stamp} '{agents}'; }}"
            );
            using var retention = new WorkspaceTranscriptRetention(
                new LocalShellWorkspaceBrowser(root, shell) { CommandEnvironment = WithShims(shims) },
                14,
                NullLogger<WorkspaceTranscriptRetention>.Instance
            );

            var deleted = await retention.SweepAsync(WorkspaceId, "sess-local", CancellationToken.None);

            // The names of the wrong type are kept, and the group's other names still go. The second
            // conversation had nothing of its expected type left: nothing removed, so it counts as neither
            // deleted nor failed.
            _ = deleted.Should().Be(1, "only the conversation that had names removed counts as deleted");
            _ = Entries(dir).Should().BeEquivalentTo("x-kkkkkkkkkk.jsonl", "x-kkkkkkkkkk_agents", "z-mmmmmmmmmm.jsonl");
            _ = Directory.Exists(jsonl).Should().BeTrue();
            _ = File.Exists(agents).Should().BeTrue();
            _ = Directory.Exists(only).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(shims, recursive: true);
        }
    }

    /// <summary>
    /// A pass left with no names must not run <c>rm</c>: <c>rm -f</c> with no names succeeds, and a conversation
    /// whose every pass did that would count as deleted with nothing removed. That case needs a name to change type
    /// between two shell builtins, where no shim can reach, so this stages the same empty passes where one can: the
    /// first conversation's file pass <c>rm</c> turns its only directory, and the second conversation's only name,
    /// a directory too, into files before their directory passes look. The first then has one empty pass, the
    /// second nothing but empty passes, and that second one must count as nothing.
    /// </summary>
    [SkippableFact]
    [UnsupportedOSPlatform("windows")]
    public async Task A_removal_pass_left_with_no_names_runs_no_rm()
    {
        var shell = LiveShell();
        var root = Directory.CreateTempSubdirectory("transcript-retention-").FullName;
        var shims = Directory.CreateTempSubdirectory("transcript-retention-shims-").FullName;
        try
        {
            var dir = Path.Combine(root, ConversationTranscriptWriter.TranscriptDirectory);
            Seed(dir, "x-kkkkkkkkkk.jsonl", stale: true);
            Seed(dir, "x-kkkkkkkkkk_blobs/b.json", stale: true);
            Seed(dir, "y-mmmmmmmmmm_blobs/c.json", stale: true);
            // Logs every rm call's name count ("rmr" when recursive). The first non-recursive call, the file pass of
            // the first conversation in short-id order, also moves both _blobs directories away and leaves an old
            // regular file at each name.
            var blobs = Path.Combine(dir, "x-kkkkkkkkkk_blobs");
            var otherBlobs = Path.Combine(dir, "y-mmmmmmmmmm_blobs");
            var log = Path.Combine(shims, "rm.log");
            var stamp = Old.ToString("yyyyMMddHHmm.ss", CultureInfo.InvariantCulture);
            Shim(
                shims,
                "rm",
                "n=0 r=; for a in \"$@\"; do case $a in ./*) n=$((n + 1)) ;; -rf) r=r ;; esac; done; "
                    + $"echo \"rm$r $n\" >> '{log}'; "
                    + $"[ -n \"$r\" ] || [ ! -d '{blobs}' ] || {{ mv '{blobs}' '{Path.Combine(shims, "moved")}'"
                    + $" && : > '{blobs}' && TZ=UTC0 touch -t {stamp} '{blobs}'"
                    + $" && mv '{otherBlobs}' '{Path.Combine(shims, "moved-other")}'"
                    + $" && : > '{otherBlobs}' && TZ=UTC0 touch -t {stamp} '{otherBlobs}'; }}"
            );
            using var retention = new WorkspaceTranscriptRetention(
                new LocalShellWorkspaceBrowser(root, shell) { CommandEnvironment = WithShims(shims) },
                14,
                NullLogger<WorkspaceTranscriptRetention>.Instance
            );

            var deleted = await retention.SweepAsync(WorkspaceId, "sess-local", CancellationToken.None);

            _ = File.ReadAllLines(log).Should().Equal(["rm 1"], "every pass left with nothing of its kind ran no rm");
            _ = deleted
                .Should()
                .Be(
                    1,
                    "the first transcript reached rm and was removed, and the conversation whose passes all removed "
                        + "nothing counts as 0 deleted"
                );
            _ = Entries(dir).Should().BeEquivalentTo("x-kkkkkkkkkk_blobs", "y-mmmmmmmmmm_blobs");
            _ = File.Exists(blobs).Should().BeTrue("a regular file at a _blobs name is not the writer's, so it stays");
            _ = File.Exists(otherBlobs).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(shims, recursive: true);
        }
    }

    [SkippableFact]
    [UnsupportedOSPlatform("windows")]
    public async Task Sweep_reads_age_from_files_not_directories_so_a_half_removed_conversation_still_goes()
    {
        var shell = LiveShell();
        var root = Directory.CreateTempSubdirectory("transcript-retention-").FullName;
        try
        {
            var dir = Path.Combine(root, ConversationTranscriptWriter.TranscriptDirectory);
            // Old files in directories whose own mtimes are new: what a removal that failed half way leaves,
            // because removing an entry changes its directory's mtime.
            Seed(dir, "half-qqqqqqqqqq_agents/sub.jsonl", stale: true);
            Seed(dir, "half-qqqqqqqqqq_blobs/x.json", stale: true);
            // The other way round: an old directory holding one new file keeps its whole conversation.
            Seed(dir, "busy-wwwwwwwwww.jsonl", stale: true);
            Seed(dir, "busy-wwwwwwwwww_agents/sub.jsonl", stale: false);
            Directory.SetLastWriteTimeUtc(Path.Combine(dir, "busy-wwwwwwwwww_agents"), Old);
            using var retention = new WorkspaceTranscriptRetention(
                new LocalShellWorkspaceBrowser(root, shell),
                14,
                NullLogger<WorkspaceTranscriptRetention>.Instance
            );

            var deleted = await retention.SweepAsync(WorkspaceId, "sess-local", CancellationToken.None);

            _ = deleted.Should().Be(1);
            _ = Entries(dir)
                .Should()
                .BeEquivalentTo("busy-wwwwwwwwww.jsonl", "busy-wwwwwwwwww_agents", "busy-wwwwwwwwww_agents/sub.jsonl");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [SkippableFact]
    [UnsupportedOSPlatform("windows")]
    public async Task Sweep_keeps_a_conversation_whose_first_agents_directory_appears_after_the_listings()
    {
        var shell = LiveShell();
        var root = Directory.CreateTempSubdirectory("transcript-retention-").FullName;
        var shims = Directory.CreateTempSubdirectory("transcript-retention-shims-").FullName;
        try
        {
            var dir = Path.Combine(root, ConversationTranscriptWriter.TranscriptDirectory);
            Seed(dir, "slow-kkkkkkkkkk.jsonl", stale: true);
            Seed(dir, "other-llllllllll.jsonl", stale: true);
            // The script runs sort once, after both listings and before any conversation is checked again:
            // the window in which a conversation's first sub-agent file lands unseen by either listing.
            var agents = Path.Combine(dir, "slow-kkkkkkkkkk_agents");
            Shim(shims, "sort", $"mkdir -p '{agents}' && echo '{{}}' > '{agents}/new.jsonl'");
            using var retention = new WorkspaceTranscriptRetention(
                new LocalShellWorkspaceBrowser(root, shell) { CommandEnvironment = WithShims(shims) },
                14,
                NullLogger<WorkspaceTranscriptRetention>.Instance
            );

            var deleted = await retention.SweepAsync(WorkspaceId, "sess-local", CancellationToken.None);

            _ = deleted.Should().Be(1, "only the conversation nothing wrote to is idle");
            _ = Entries(dir)
                .Should()
                .BeEquivalentTo("slow-kkkkkkkkkk.jsonl", "slow-kkkkkkkkkk_agents", "slow-kkkkkkkkkk_agents/new.jsonl");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(shims, recursive: true);
        }
    }

    [SkippableFact]
    [UnsupportedOSPlatform("windows")]
    public async Task Sweep_keeps_a_conversation_whose_only_fresh_entry_is_in_its_last_check_chunk()
    {
        var shell = LiveShell();
        var root = Directory.CreateTempSubdirectory("transcript-retention-").FullName;
        var shims = Directory.CreateTempSubdirectory("transcript-retention-shims-").FullName;
        try
        {
            var dir = Path.Combine(root, ConversationTranscriptWriter.TranscriptDirectory);
            // Seventy retitled names of one idle conversation: more than the 64 one check call takes.
            for (var i = 0; i < 70; i++)
            {
                Seed(dir, $"r{i:D2}-kkkkkkkkkk.jsonl", stale: true);
            }

            Seed(dir, "other-llllllllll.jsonl", stale: true);
            // After the listings, a fresh entry lands under a name that sorts after all seventy, so only the
            // last check call sees it.
            var agents = Path.Combine(dir, "zz-kkkkkkkkkk_agents");
            Shim(shims, "sort", $"mkdir -p '{agents}' && echo '{{}}' > '{agents}/new.jsonl'");
            using var retention = new WorkspaceTranscriptRetention(
                new LocalShellWorkspaceBrowser(root, shell) { CommandEnvironment = WithShims(shims) },
                14,
                NullLogger<WorkspaceTranscriptRetention>.Instance
            );

            var deleted = await retention.SweepAsync(WorkspaceId, "sess-local", CancellationToken.None);

            _ = deleted.Should().Be(1, "only the other conversation is idle");
            _ = Entries(dir)
                .Should()
                .HaveCount(72)
                .And.Contain("r00-kkkkkkkkkk.jsonl")
                .And.Contain("r69-kkkkkkkkkk.jsonl")
                .And.Contain("zz-kkkkkkkkkk_agents/new.jsonl")
                .And.NotContain("other-llllllllll.jsonl");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(shims, recursive: true);
        }
    }

    [SkippableFact]
    [UnsupportedOSPlatform("windows")]
    public async Task Sweep_hands_find_and_rm_at_most_64_names_per_call()
    {
        var shell = LiveShell();
        var root = Directory.CreateTempSubdirectory("transcript-retention-").FullName;
        var shims = Directory.CreateTempSubdirectory("transcript-retention-shims-").FullName;
        try
        {
            var dir = Path.Combine(root, ConversationTranscriptWriter.TranscriptDirectory);
            // One idle conversation retitled a hundred times, leaving seventy old sidecar directories: more
            // files, and more directories, than one call may take.
            for (var i = 0; i < 100; i++)
            {
                Seed(dir, $"r{i:D3}-kkkkkkkkkk.jsonl", stale: true);
            }

            for (var i = 0; i < 70; i++)
            {
                Seed(dir, $"r{i:D3}-kkkkkkkkkk_blobs/b.json", stale: true);
            }

            // Each shim records how many names it was handed: find's leading path operands (the listings
            // pass "." and record nothing), and every name rm gets, as "rmr" when it removes recursively.
            var log = Path.Combine(shims, "operands.log");
            Shim(
                shims,
                "find",
                "n=0; for a in \"$@\"; do case $a in ./*) n=$((n + 1)) ;; *) break ;; esac; done; "
                    + $"[ $n -eq 0 ] || echo \"find $n\" >> '{log}'"
            );
            Shim(
                shims,
                "rm",
                "n=0 r=; for a in \"$@\"; do case $a in ./*) n=$((n + 1)) ;; -rf) r=r ;; esac; done; "
                    + $"echo \"rm$r $n\" >> '{log}'"
            );
            using var retention = new WorkspaceTranscriptRetention(
                new LocalShellWorkspaceBrowser(root, shell) { CommandEnvironment = WithShims(shims) },
                14,
                NullLogger<WorkspaceTranscriptRetention>.Instance
            );

            var deleted = await retention.SweepAsync(WorkspaceId, "sess-local", CancellationToken.None);

            _ = deleted.Should().Be(1);
            _ = Entries(dir).Should().BeEmpty();
            var calls = File.ReadAllLines(log)
                .Select(line => line.Split(' '))
                .Select(parts => (Tool: parts[0], Names: int.Parse(parts[1], CultureInfo.InvariantCulture)))
                .ToList();
            foreach (var (tool, expected) in new[] { ("find", 170), ("rm", 100), ("rmr", 70) })
            {
                var names = calls.Where(call => call.Tool == tool).Select(call => call.Names).ToList();
                _ = names.Should().HaveCountGreaterThan(1, "{0} names take more than one {1} call", expected, tool);
                _ = names.Should().OnlyContain(count => count <= 64, "no {0} call takes more than 64 names", tool);
                _ = names.Sum().Should().Be(expected, "every name reaches {0} once", tool);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(shims, recursive: true);
        }
    }

    [SkippableFact]
    [UnsupportedOSPlatform("windows")]
    public async Task A_command_whose_every_selected_conversation_turns_fresh_still_lets_a_later_one_go()
    {
        var shell = LiveShell();
        var root = Directory.CreateTempSubdirectory("transcript-retention-").FullName;
        var shims = Directory.CreateTempSubdirectory("transcript-retention-shims-").FullName;
        try
        {
            var dir = Path.Combine(root, ConversationTranscriptWriter.TranscriptDirectory);
            foreach (var id in new[] { "aaaaaaaaaa", "bbbbbbbbbb", "cccccccccc" })
            {
                Seed(dir, $"g-{id}.jsonl", stale: true);
            }

            // After the first command's listings, both conversations it selected are written to: it deletes
            // nothing, and the sweep must still go on past them.
            Shim(
                shims,
                "sort",
                $"touch '{Path.Combine(dir, "g-aaaaaaaaaa.jsonl")}' '{Path.Combine(dir, "g-bbbbbbbbbb.jsonl")}'"
            );
            var commands = 0;
            var browser = new LocalShellWorkspaceBrowser(root, shell)
            {
                AfterCommand = _ => commands++,
                CommandEnvironment = WithShims(shims),
            };
            using var retention = new WorkspaceTranscriptRetention(
                browser,
                14,
                NullLogger<WorkspaceTranscriptRetention>.Instance,
                groupsPerCall: 2
            );

            var deleted = await retention.SweepAsync(WorkspaceId, "sess-local", CancellationToken.None);

            _ = deleted.Should().Be(1);
            _ = commands.Should().Be(2, "a command that deleted nothing still moves the cursor past what it tried");
            _ = Entries(dir).Should().BeEquivalentTo("g-aaaaaaaaaa.jsonl", "g-bbbbbbbbbb.jsonl");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(shims, recursive: true);
        }
    }

    [SkippableTheory]
    [InlineData("find")]
    [InlineData("rm")]
    [UnsupportedOSPlatform("windows")]
    public async Task A_conversation_whose_last_check_or_removal_fails_is_kept_and_later_ones_still_go(string tool)
    {
        var shell = LiveShell();
        var root = Directory.CreateTempSubdirectory("transcript-retention-").FullName;
        var shims = Directory.CreateTempSubdirectory("transcript-retention-shims-").FullName;
        try
        {
            var dir = Path.Combine(root, ConversationTranscriptWriter.TranscriptDirectory);
            foreach (var id in new[] { "aaaaaaaaaa", "bbbbbbbbbb", "cccccccccc" })
            {
                Seed(dir, $"g-{id}.jsonl", stale: true);
            }

            // Fails for the middle conversation only. Neither listing names it; its own last check (find) and
            // its removal (rm, through xargs) do.
            Shim(shims, tool, "case \"$*\" in *bbbbbbbbbb*) echo refused >&2; exit 1 ;; esac");
            var commands = 0;
            var browser = new LocalShellWorkspaceBrowser(root, shell)
            {
                AfterCommand = _ => commands++,
                CommandEnvironment = WithShims(shims),
            };
            using var retention = new WorkspaceTranscriptRetention(
                browser,
                14,
                NullLogger<WorkspaceTranscriptRetention>.Instance,
                groupsPerCall: 1
            );

            var deleted = await retention.SweepAsync(WorkspaceId, "sess-local", CancellationToken.None);

            _ = deleted.Should().BeNull("a conversation that could not be checked or removed fails the sweep");
            _ = commands.Should().Be(3, "one conversation per command, and the failed one does not stop the next");
            _ = Entries(dir).Should().BeEquivalentTo("g-bbbbbbbbbb.jsonl");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(shims, recursive: true);
        }
    }

    [SkippableFact]
    [UnsupportedOSPlatform("windows")]
    public async Task A_later_sweep_resumes_after_the_conversations_an_earlier_one_could_not_remove()
    {
        var shell = LiveShell();
        var root = Directory.CreateTempSubdirectory("transcript-retention-").FullName;
        var shims = Directory.CreateTempSubdirectory("transcript-retention-shims-").FullName;
        try
        {
            var dir = Path.Combine(root, ConversationTranscriptWriter.TranscriptDirectory);
            foreach (var id in new[] { "aaaaaaaaaa", "bbbbbbbbbb", "cccccccccc" })
            {
                Seed(dir, $"g-{id}.jsonl", stale: true);
            }

            // The first two conversations cannot be removed, and the gateway keeps every command's operation
            // record, so each sweep ends after its first command: two conversations, both failing.
            Shim(shims, "rm", "case \"$*\" in *aaaaaaaaaa* | *bbbbbbbbbb*) echo refused >&2; exit 1 ;; esac");
            var local = new LocalShellWorkspaceBrowser(root, shell) { CommandEnvironment = WithShims(shims) };
            var cursors = new List<string>();
            var browser = new CommandsOnly(
                async (command, ct) =>
                {
                    cursors.Add(command.Arguments[^1]);
                    var result = await local.ExecuteWorkspaceCommandAsync("sess-local", command, ct);
                    return result with { OperationRecordReleased = false };
                }
            );
            using var retention = new WorkspaceTranscriptRetention(
                browser,
                14,
                NullLogger<WorkspaceTranscriptRetention>.Instance,
                groupsPerCall: 2
            );

            var first = await retention.SweepAsync(WorkspaceId, "sess-local", CancellationToken.None);
            var second = await retention.SweepAsync(WorkspaceId, "sess-local", CancellationToken.None);

            _ = first.Should().BeNull();
            _ = second.Should().BeNull();
            _ = cursors
                .Should()
                .Equal(["-", "bbbbbbbbbb"], "the second sweep starts after the last one the first tried");
            // The third conversation goes on the second sweep.
            _ = Entries(dir).Should().BeEquivalentTo("g-aaaaaaaaaa.jsonl", "g-bbbbbbbbbb.jsonl");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(shims, recursive: true);
        }
    }

    [Fact]
    public async Task A_sweep_starts_after_the_last_conversation_its_workspace_tried_and_wraps_once_it_reached_the_end()
    {
        var sweeps = new FakeFileBrowser();
        var outcomes = new Queue<SandboxCommandResult>([
            // Workspace A: two of three stale conversations tried, and the record stays, so the sweep stops.
            sweeps.ExecResult with
            {
                StandardOutput = "stale=3 deleted=1 failed=1 last=bbbbbbbbbb",
                OperationRecordReleased = false,
            },
            // Workspace B keeps its own place: it starts from the first short id.
            sweeps.ExecResult with
            {
                StandardOutput = NothingStale,
            },
            // A resumes after bbbbbbbbbb, and that command fails outright: nothing moves.
            sweeps.ExecResult with
            {
                ExitCode = 70,
            },
            // A resumes there again and reaches the last stale conversation...
            sweeps.ExecResult with
            {
                StandardOutput = "stale=1 deleted=1 failed=0 last=cccccccccc",
            },
            // ...so its next sweep starts from the first again.
            sweeps.ExecResult with
            {
                StandardOutput = NothingStale,
            },
        ]);
        sweeps.ExecuteHandler = _ => outcomes.Dequeue();
        using var retention = new WorkspaceTranscriptRetention(
            sweeps,
            14,
            NullLogger<WorkspaceTranscriptRetention>.Instance,
            groupsPerCall: 2
        );

        int?[] results =
        [
            await retention.SweepAsync("ws-a", "sess-a", CancellationToken.None),
            await retention.SweepAsync("ws-b", "sess-b", CancellationToken.None),
            await retention.SweepAsync("ws-a", "sess-a", CancellationToken.None),
            await retention.SweepAsync("ws-a", "sess-a", CancellationToken.None),
            await retention.SweepAsync("ws-a", "sess-a", CancellationToken.None),
        ];

        _ = results.Should().Equal(null, 0, null, 1, 0);
        _ = sweeps
            .Commands.Select(command => command.Arguments[^1])
            .Should()
            .Equal("-", "-", "bbbbbbbbbb", "bbbbbbbbbb", "-");
    }

    [Fact]
    public async Task A_flush_queues_a_sweep_once_per_workspace_per_day_and_an_hour_after_a_failure()
    {
        var store = new InMemoryConversationStore();
        await SeedConversationAsync(store);
        var clock = new Clock();
        var sweeps = new FakeFileBrowser();
        var failNext = true;
        sweeps.ExecuteHandler = _ =>
        {
            var exitCode = failNext ? 70 : 0;
            failNext = false;
            return sweeps.ExecResult with { ExitCode = exitCode, StandardOutput = NothingStale };
        };
        using var retention = new WorkspaceTranscriptRetention(
            sweeps,
            14,
            NullLogger<WorkspaceTranscriptRetention>.Instance,
            clock
        );
        var writer = NewWriter(store, new FakeFileBrowser(), retention);
        var rows = 0;
        var sentinels = 0;

        async Task FlushAtAsync(TimeSpan elapsed, int expectedWorkspaceSweeps)
        {
            clock.Elapsed = elapsed;
            // Every flush commits a new row: only a committed splice may ask for a sweep.
            rows++;
            await store.AppendMessagesAsync(ThreadId, [Row($"m{rows}", rows)]);
            _ = (await writer.FlushAsync()).Should().Be(TranscriptFlushOutcome.Written);
            // A sweep this flush queued runs before the sentinel queued after it, so the count is final, and
            // the next flush sees that sweep's recorded due time.
            sentinels++;
            await SentinelAsync(retention, sweeps, sentinels);
            _ = WorkspaceSweeps(sweeps).Should().HaveCount(expectedWorkspaceSweeps, "after the flush at {0}", elapsed);
        }

        // The clock stands still during a sweep, so each sweep finishes at the time of the flush that queued it.
        var tick = TimeSpan.FromTicks(1);
        await FlushAtAsync(TimeSpan.Zero, 1); // fails: the retry is due an hour later
        await FlushAtAsync(TimeSpan.FromHours(1) - tick, 1);
        await FlushAtAsync(TimeSpan.FromHours(1), 2); // retried, succeeds: the next is due a day later
        await FlushAtAsync(TimeSpan.FromHours(2), 2);
        await FlushAtAsync(TimeSpan.FromHours(1) + TimeSpan.FromDays(1) - tick, 2);
        await FlushAtAsync(TimeSpan.FromHours(1) + TimeSpan.FromDays(1), 3);

        _ = WorkspaceSweeps(sweeps).Should().HaveCount(3);
        _ = WorkspaceSweeps(sweeps)
            .Should()
            .AllSatisfy(arguments => arguments.Skip(4).Should().Equal(".conversations", "14", "200", "-"));
    }

    [Fact]
    public async Task A_sweep_in_flight_is_never_queued_again_and_its_retry_counts_from_when_it_finished()
    {
        var clock = new Clock();
        var sweeps = new FakeFileBrowser();
        using var started = new SemaphoreSlim(0);
        using var release = new ManualResetEventSlim();
        var first = true;
        sweeps.ExecuteHandler = command =>
        {
            if (!first)
            {
                return sweeps.ExecResult with { StandardOutput = NothingStale };
            }

            first = false;
            _ = started.Release();
            _ = release.Wait(TimeSpan.FromSeconds(10));
            return sweeps.ExecResult with { ExitCode = 70 };
        };
        using var retention = new WorkspaceTranscriptRetention(
            sweeps,
            14,
            NullLogger<WorkspaceTranscriptRetention>.Instance,
            clock
        );

        retention.Note(WorkspaceId, "sess-1");
        _ = (await started.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue("the first sweep should be running");
        // Two days pass while that sweep runs, past both intervals: it is still in flight, so not queued again.
        clock.Elapsed = TimeSpan.FromDays(2);
        retention.Note(WorkspaceId, "sess-1");
        release.Set();
        await WaitForAsync(() => retention.CompletedSweeps >= 1);

        // It failed at day two, so its retry is due an hour after that, not an hour after it started.
        clock.Elapsed = TimeSpan.FromDays(2) + TimeSpan.FromMinutes(59);
        retention.Note(WorkspaceId, "sess-1");
        await SentinelAsync(retention, sweeps);
        _ = WorkspaceSweeps(sweeps)
            .Should()
            .HaveCount(1, "neither the note during the sweep nor one before its retry is due queues another");

        clock.Elapsed = TimeSpan.FromDays(2) + TimeSpan.FromHours(1);
        retention.Note(WorkspaceId, "sess-1");
        await WaitForAsync(() => retention.CompletedSweeps >= 3);

        _ = WorkspaceSweeps(sweeps).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_wall_clock_step_moves_no_due_time_and_only_elapsed_time_does()
    {
        var clock = new Clock();
        var sweeps = new FakeFileBrowser();
        var failNext = true;
        sweeps.ExecuteHandler = _ =>
        {
            var exitCode = failNext ? 70 : 0;
            failNext = false;
            return sweeps.ExecResult with { ExitCode = exitCode, StandardOutput = NothingStale };
        };
        using var retention = new WorkspaceTranscriptRetention(
            sweeps,
            14,
            NullLogger<WorkspaceTranscriptRetention>.Instance,
            clock
        );
        var sentinels = 0;

        async Task NoteAsync(int expectedWorkspaceSweeps, string because)
        {
            retention.Note(WorkspaceId, "sess-1");
            sentinels++;
            await SentinelAsync(retention, sweeps, sentinels);
            _ = WorkspaceSweeps(sweeps).Should().HaveCount(expectedWorkspaceSweeps, because);
        }

        await NoteAsync(1, "the first note sweeps; that sweep fails, so its retry waits an hour");
        clock.Now += TimeSpan.FromDays(2);
        await NoteAsync(1, "the wall clock jumped two days ahead, but no time passed");
        clock.Now -= TimeSpan.FromDays(3);
        clock.Elapsed += TimeSpan.FromHours(1);
        await NoteAsync(2, "an hour passed, though the wall clock reads a day before the failure; the retry succeeds");
        clock.Now += TimeSpan.FromDays(5);
        clock.Elapsed += TimeSpan.FromDays(1) - TimeSpan.FromTicks(1);
        await NoteAsync(2, "a tick short of a day has passed since the retry, whatever the wall clock reads");
        clock.Elapsed += TimeSpan.FromTicks(1);
        await NoteAsync(3, "a day has passed since the retry finished");
    }

    [Fact]
    public async Task A_flush_tells_retention_only_after_a_splice_commits_even_when_a_later_one_fails()
    {
        var store = new InMemoryConversationStore();
        await SeedConversationAsync(store);
        var clock = new Clock();
        var sweeps = new FakeFileBrowser();
        sweeps.ExecResult = sweeps.ExecResult with { StandardOutput = NothingStale };
        using var retention = new WorkspaceTranscriptRetention(
            sweeps,
            14,
            NullLogger<WorkspaceTranscriptRetention>.Instance,
            clock
        );
        var workspace = new FakeFileBrowser();
        var failMain = false;
        var failAgents = false;
        workspace.ExecuteHandler = command =>
            IsSplice(command, out var subAgent) && (subAgent ? failAgents : failMain)
                ? workspace.ExecResult with
                {
                    ExitCode = 1,
                }
                : workspace.ExecResult;
        var writer = NewWriter(store, workspace, retention);
        var session = FakeFileBrowser.LiveSession.SessionId;

        // Nothing to write, then a splice that fails: nothing committed, so neither asks for a sweep.
        _ = (await writer.FlushAsync()).Should().Be(TranscriptFlushOutcome.UpToDate);
        await store.AppendMessagesAsync(ThreadId, [Row("m1", 1)]);
        failMain = true;
        _ = (await writer.FlushAsync()).Should().Be(TranscriptFlushOutcome.Deferred);
        await SentinelAsync(retention, sweeps);
        _ = sweeps.CommandSessions.Should().Equal(SentinelSession);

        // The main splice commits and a sub-agent's then fails: the flush defers, and the workspace it wrote
        // to is still swept.
        failMain = false;
        failAgents = true;
        await SeedSubAgentAsync(store, "agent-1", Row("a1", 2, SubAgentProvenance.ThreadIdPrefix + "agent-1"));
        writer.NoteSubAgentActivity();
        _ = (await writer.FlushAsync()).Should().Be(TranscriptFlushOutcome.Deferred);
        await WaitForAsync(() => retention.CompletedSweeps >= 2);
        _ = sweeps.CommandSessions.Should().Equal(SentinelSession, session);

        // Two days on, only the sub-agent's retried splice commits: a descendant's splice is enough on its own.
        clock.Elapsed = TimeSpan.FromDays(2);
        failAgents = false;
        _ = (await writer.FlushAsync()).Should().Be(TranscriptFlushOutcome.Written);
        await WaitForAsync(() => retention.CompletedSweeps >= 3);
        _ = sweeps.CommandSessions.Should().Equal(SentinelSession, session, session);
    }

    [Fact]
    public async Task A_sweep_stops_at_the_first_command_whose_operation_record_was_not_released()
    {
        var sweeps = new FakeFileBrowser();
        var batches = new Queue<string>([
            "stale=3 deleted=1 failed=0 last=aaaaaaaaaa",
            "stale=2 deleted=1 failed=0 last=bbbbbbbbbb",
            "stale=1 deleted=1 failed=0 last=cccccccccc",
        ]);
        // The first command's record stays on the gateway; every later one would be released.
        sweeps.ExecuteHandler = _ =>
            sweeps.ExecResult with
            {
                StandardOutput = batches.Dequeue(),
                OperationRecordReleased = sweeps.Commands.Count > 1,
            };
        var logger = new CapturingLogger<WorkspaceTranscriptRetention>();
        using var retention = new WorkspaceTranscriptRetention(sweeps, 14, logger, groupsPerCall: 1);

        var deleted = await retention.SweepAsync(WorkspaceId, "sess-1", CancellationToken.None);

        _ = deleted.Should().BeNull("a sweep that leaves records on the gateway fails, so it is retried in an hour");
        _ = sweeps.Commands.Should().HaveCount(1, "no command follows one whose record was not released");
        _ = logger
            .Entries.Where(entry => entry.Level == LogLevel.Warning)
            .Should()
            .ContainSingle()
            .Which.Message.Should()
            .Contain("operation record release could not be confirmed");
    }

    [Fact]
    public async Task Once_the_host_starts_stopping_no_further_command_starts_and_no_sweep_is_queued()
    {
        using var hostStopping = new CancellationTokenSource();
        using var stopped = new SemaphoreSlim(0);
        var sweeps = new FakeFileBrowser();
        var batches = new Queue<string>([
            "stale=3 deleted=1 failed=0 last=aaaaaaaaaa",
            "stale=2 deleted=1 failed=0 last=bbbbbbbbbb",
            "stale=1 deleted=1 failed=0 last=cccccccccc",
        ]);
        // The host starts stopping while the first of three batches runs, and that command still completes.
        sweeps.ExecuteHandler = command =>
        {
            hostStopping.Cancel();
            _ = stopped.Release();
            return sweeps.ExecResult with { StandardOutput = batches.TryDequeue(out var batch) ? batch : NothingStale };
        };
        var retention = new WorkspaceTranscriptRetention(
            sweeps,
            14,
            NullLogger<WorkspaceTranscriptRetention>.Instance,
            groupsPerCall: 1,
            hostStopping: hostStopping.Token
        );
        try
        {
            retention.Note(WorkspaceId, "sess-1");
            _ = (await stopped.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue("the first batch should run");
            retention.Note("ws-after-stop", "sess-after-stop");

            // Not disposed: the host stopping alone ends the loop.
            _ = (await Task.WhenAny(retention.Loop, Task.Delay(TimeSpan.FromSeconds(10))))
                .Should()
                .BeSameAs(retention.Loop, "the loop ends once the host starts stopping");
            _ = sweeps
                .CommandSessions.Should()
                .ContainSingle("no batch starts after the host starts stopping, and no sweep is queued")
                .Which.Should()
                .Be("sess-1");
        }
        finally
        {
            retention.Dispose();
        }
    }

    [Fact]
    public async Task Once_the_host_starts_stopping_the_wait_for_the_command_in_flight_is_abandoned()
    {
        using var hostStopping = new CancellationTokenSource();
        using var started = new SemaphoreSlim(0);
        // Ended only in the finally below, so the command's wait can end early only through the token it was given.
        var never = new TaskCompletionSource<SandboxCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var abandoned = false;
        var retention = new WorkspaceTranscriptRetention(
            new CommandsOnly(
                async (command, ct) =>
                {
                    _ = started.Release();
                    try
                    {
                        return await never.Task.WaitAsync(ct);
                    }
                    catch (OperationCanceledException)
                    {
                        abandoned = true;
                        throw;
                    }
                }
            ),
            14,
            NullLogger<WorkspaceTranscriptRetention>.Instance,
            hostStopping: hostStopping.Token
        );
        try
        {
            retention.Note(WorkspaceId, "sess-1");
            _ = (await started.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue("the sweep's command should run");

            hostStopping.Cancel();

            _ = (await Task.WhenAny(retention.Loop, Task.Delay(TimeSpan.FromSeconds(10))))
                .Should()
                .BeSameAs(retention.Loop, "the loop stops waiting for the command once the host starts stopping");
            _ = abandoned.Should().BeTrue("the wait ended through the token the sweep handed the command");
        }
        finally
        {
            _ = never.TrySetCanceled();
            retention.Dispose();
        }
    }

    [Fact]
    public async Task Stopping_cancels_the_command_in_flight_before_intake_reports_closed()
    {
        using var hostStopping = new CancellationTokenSource();
        using var started = new SemaphoreSlim(0);
        var never = new TaskCompletionSource<SandboxCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        WorkspaceTranscriptRetention retention = null!;
        bool? stoppedWhenCancelled = null;
        retention = new WorkspaceTranscriptRetention(
            new CommandsOnly(
                async (command, ct) =>
                {
                    // Runs inside the cancel, on the thread stopping the host, between Stop's two steps: what
                    // intake reports at the moment the command's token is cancelled.
                    _ = ct.Register(() => stoppedWhenCancelled = retention.IsStopped);
                    _ = started.Release();
                    return await never.Task.WaitAsync(ct);
                }
            ),
            14,
            NullLogger<WorkspaceTranscriptRetention>.Instance,
            hostStopping: hostStopping.Token
        );
        try
        {
            retention.Note(WorkspaceId, "sess-1");
            _ = (await started.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue("the sweep's command should run");

            hostStopping.Cancel();

            // Had intake closed first, a command could pass the loop's token check in between and start with a
            // live token after the host started stopping.
            _ = stoppedWhenCancelled
                .Should()
                .BeFalse("the token is cancelled before intake closes, so no moment has intake closed and it live");
            _ = retention.IsStopped.Should().BeTrue("intake has closed once the host's stopping callbacks return");
        }
        finally
        {
            _ = never.TrySetCanceled();
            retention.Dispose();
        }
    }

    [Theory]
    [InlineData(null, true, 0)]
    [InlineData("0", true, 0)]
    [InlineData("14", true, 14)]
    [InlineData(" 30 ", true, 30)]
    [InlineData("", false, 0)]
    [InlineData("fourteen", false, 0)]
    [InlineData("1.5", false, 0)]
    [InlineData("-3", false, 0)]
    [InlineData("99999999999", false, 0)]
    [InlineData("14\0", false, 0)]
    [InlineData("\t14", false, 0)]
    public void A_retention_setting_reads_as_whole_days_or_as_invalid_and_off_without_throwing(
        string? raw,
        bool valid,
        int days
    )
    {
        var parsed = WorkspaceTranscriptRetention.TryParseRetentionDays(raw, out var read);

        _ = parsed.Should().Be(valid);
        _ = read.Should().Be(days);
    }

    private static string LiveShell()
    {
        Skip.If(OperatingSystem.IsWindows(), "The live sweep tests need a POSIX shell, symlinks and Unix file modes.");
        var shell = LocalShellWorkspaceBrowser.FindPosixShell();
        Skip.If(shell is null, "No POSIX shell (sh) on this machine.");
        return shell;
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

    /// <summary>
    /// Ages the link itself; .NET's setters follow it to the target. POSIX <c>touch -h -t</c>, which reads
    /// local time, so the process runs in UTC to match <see cref="Old"/>.
    /// </summary>
    private static void AgeLink(string path)
    {
        var start = new ProcessStartInfo("touch") { UseShellExecute = false };
        foreach (
            var argument in new[] { "-h", "-t", Old.ToString("yyyyMMddHHmm.ss", CultureInfo.InvariantCulture), path }
        )
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["TZ"] = "UTC0";
        using var touch = Process.Start(start) ?? throw new InvalidOperationException("Could not start touch.");
        touch.WaitForExit();
        _ = touch.ExitCode.Should().Be(0);
    }

    private static bool IsLink(string path) => new DirectoryInfo(path).LinkTarget is not null;

    /// <summary>Every entry under <paramref name="dir"/>, relative to it, with <c>/</c> separators.</summary>
    private static IEnumerable<string> Entries(string dir) =>
        Directory
            .EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(dir, path).Replace('\\', '/'));

    /// <summary>
    /// Writes an executable <paramref name="tool"/> into <paramref name="directory"/> that runs
    /// <paramref name="before"/> and then the real tool, which is resolved now, before the shim is on PATH.
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    private static void Shim(string directory, string tool, string before)
    {
        var real = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, tool))
            .First(File.Exists);
        var path = Path.Combine(directory, tool);
        File.WriteAllText(path, $"#!/bin/sh\n{before}\nexec '{real}' \"$@\"\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static Dictionary<string, string> WithShims(string shims) =>
        new() { ["PATH"] = shims + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH") };

    private static Task SeedConversationAsync(IConversationStore store) =>
        store.SaveMetadataAsync(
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

    /// <summary>Seeds one persisted sub-agent thread stamped as this conversation's child.</summary>
    private static async Task SeedSubAgentAsync(IConversationStore store, string agentId, PersistedMessage row)
    {
        var childThreadId = SubAgentProvenance.ThreadIdPrefix + agentId;
        await store.SaveMetadataAsync(
            childThreadId,
            new ThreadMetadata
            {
                ThreadId = childThreadId,
                LastUpdated = 0,
                Properties = SubAgentProvenance.Build(
                    ThreadId,
                    new SubAgentSnapshot(
                        agentId,
                        Name: "worker",
                        TemplateName: "worker",
                        Task: "do the thing",
                        Status: SubAgentStatus.Completed,
                        ThreadId: childThreadId,
                        LastActivityUtc: DateTimeOffset.UnixEpoch,
                        TerminalAtUtc: DateTimeOffset.UnixEpoch
                    )
                ),
            }
        );
        await store.AppendMessagesAsync(childThreadId, [row]);
    }

    private static PersistedMessage Row(string id, long timestamp, string threadId = ThreadId) =>
        new()
        {
            Id = id,
            ThreadId = threadId,
            RunId = "run-1",
            GenerationId = "run-1",
            Timestamp = timestamp,
            MessageType = "TextMessage",
            Role = "User",
            MessageJson = $"\"opaque-{id}\"",
        };

    private static ConversationTranscriptWriter NewWriter(
        IConversationStore store,
        FakeFileBrowser workspace,
        WorkspaceTranscriptRetention retention
    ) =>
        new(
            ThreadId,
            store,
            workspace,
            new ConversationDescendantScanner(store, NullLogger<ConversationDescendantScanner>.Instance),
            NullLogger<ConversationTranscriptWriter>.Instance,
            TimeSpan.Zero,
            retention: retention
        );

    /// <summary>The writer's splice, <c>sh -c script sh directory staged destination</c>: seven arguments, a transcript last.</summary>
    private static bool IsSplice(SandboxCommand command, out bool subAgent)
    {
        var arguments = command.Arguments;
        var splice =
            arguments.Count == 7
            && arguments[6].EndsWith(ConversationTranscriptWriter.TranscriptExtension, StringComparison.Ordinal);
        subAgent =
            splice
            && arguments[6]
                .Contains(ConversationTranscriptWriter.AgentsDirectorySuffix + "/", StringComparison.Ordinal);
        return splice;
    }

    /// <summary>
    /// Queues a sweep of another workspace and waits for it to finish. The loop has one reader and runs sweeps
    /// in the order they were queued, so once this one has finished, every sweep queued before it has too, and
    /// a count taken then is final. Every sweep in these tests runs one command, so the sentinel has finished
    /// once its command is in and the loop has finished as many sweeps as there are commands. A test that
    /// sends more than one passes 1, 2, 3...: each sentinel is its own workspace, because a workspace once
    /// swept is not due again for a day.
    /// </summary>
    private static async Task SentinelAsync(
        WorkspaceTranscriptRetention retention,
        FakeFileBrowser sweeps,
        int ordinal = 1
    )
    {
        retention.Note($"{SentinelWorkspace}-{ordinal}", SentinelSession);
        await WaitForAsync(() =>
        {
            var sessions = sweeps.CommandSessions.ToArray();
            return sessions.Count(session => session == SentinelSession) >= ordinal
                && retention.CompletedSweeps >= sessions.Length;
        });
    }

    /// <summary>The argv of every sweep command except the sentinel's.</summary>
    private static List<IReadOnlyList<string>> WorkspaceSweeps(FakeFileBrowser sweeps) =>
        [
            .. sweeps
                .Commands.Where((_, index) => sweeps.CommandSessions[index] != SentinelSession)
                .Select(command => command.Arguments),
        ];

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            _ = DateTime.UtcNow.Should().BeBefore(deadline, "the retention loop should have run the queued sweep");
            await Task.Delay(10);
        }
    }

    /// <summary>
    /// Two clocks a test moves apart: <see cref="Now"/> is the wall clock, which a system clock step moves, and
    /// <see cref="Elapsed"/> is the monotonic one behind <see cref="GetTimestamp"/>, which only time passing moves.
    /// </summary>
    private sealed class Clock : TimeProvider
    {
        public static readonly DateTimeOffset Start = new(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);

        public DateTimeOffset Now { get; set; } = Start;

        public TimeSpan Elapsed { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;

        public override long GetTimestamp() => Elapsed.Ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    /// <summary>
    /// A sandbox that only runs commands, each through <paramref name="execute"/> with the token the caller passed;
    /// retention uses nothing else. <see cref="FakeFileBrowser"/> answers a command at once and never reads its
    /// token, and the local shell always confirms the operation record's release, so neither can stand for a
    /// command the host stops waiting on or a gateway that keeps its records.
    /// </summary>
    private sealed class CommandsOnly(Func<SandboxCommand, CancellationToken, Task<SandboxCommandResult>> execute)
        : IWorkspaceFileBrowser
    {
        public Task<SandboxCommandResult> ExecuteWorkspaceCommandAsync(
            string sessionId,
            SandboxCommand command,
            CancellationToken ct = default
        ) => execute(command, ct);

        public Task<SandboxSessionResolution> ResolveThreadWorkspaceSessionAsync(
            string threadId,
            string persistedWorkspaceId,
            SandboxCredential? requestCredential,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<SandboxSessionResolution> ResolveThreadWorkspaceSessionForBackgroundAsync(
            string threadId,
            string persistedWorkspaceId,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<IReadOnlyList<SandboxDirectoryEntry>> ListWorkspaceDirectoryAsync(
            string sessionId,
            string relativePath,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<byte[]> ReadWorkspaceFileBytesAsync(
            string sessionId,
            string relativePath,
            long? maxBytes,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task WriteWorkspaceFileBytesAsync(
            string sessionId,
            string relativePath,
            byte[] bytes,
            CancellationToken ct = default
        ) => throw new NotSupportedException();
    }
}

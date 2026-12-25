extern alias Reviewd;

using System.Text.Json.Nodes;
using AchieveAi.LmDotnetTools.Misc.Storage;
using CodeReviewDaemon.Sample.Tests.Infrastructure;
using Reviewd::Reviewd.Sample;

namespace CodeReviewDaemon.Sample.Tests.Scenarios;

/// <summary>
///     A finished review's cleanup resets the slot even when the reviewer left files in the PR source checkout
///     (AgentWorkBench #331: build output there failed the run after its review was posted, and held the slot until the
///     lapsed-owner reaper wiped it). Before the review is committed, or when the slot was adopted rather than held by
///     this claim, the same files still stop the cleanup. The sandbox script's cleanup phase runs here against plain
///     files, as in <see cref="ReviewdAutoSlotTests" />.
/// </summary>
public sealed class ReviewdCommittedCleanupTests
{
    // The source checkout's state, read by the stubbed kit helpers from state/source.json.
    private const string LeftByReview = """
        {"status": [[" M", "src/App.cs"], ["??", "scratch.txt"]],
         "ignored": ["bin/Debug/App.dll", "node_modules/x/index.js"]}
        """;

    private const string Clean = """{"status": [], "ignored": []}""";

    [SkippableTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A_committed_review_resets_a_source_checkout_it_left_files_in_and_names_them(
        bool committed,
        bool leftFiles
    )
    {
        var python = await RunnablePythonAsync();
        var root = await NativeRootWithSourceAsync(leftFiles ? LeftByReview : Clean);
        try
        {
            var slot = new Slot(root);
            await slot.OwnAsync();

            var (exitCode, stdout, stderr) = await CleanupAsync(python, root, committed);

            if (leftFiles && !committed)
            {
                exitCode.Should().NotBe(0, "files left before the review is committed may still be wanted");
                stderr.Should().Contain("Source checkout has local data; no automatic destructive cleanup allowed.");
                await slot.ShouldBeUntouchedAsync();
                return;
            }

            exitCode.Should().Be(0, stderr);
            (await File.ReadAllLinesAsync(slot.Discards)).Should().Equal("7");
            (await slot.MarkerStateAsync()).Should().Be("released");
            // The review's own files outside the source checkout are archived, and the archive verified, before the
            // reset: the source checkout is the only scope left out of the archive.
            (await File.ReadAllLinesAsync(slot.Calls))
                .Should()
                .Equal(
                    "inspect slots/2 protected=slots/2/src/Nova",
                    "preserve reviewd-A slots/2",
                    "verify slots/2 m g",
                    "reset 7"
                );
            var result = JsonNode.Parse(stdout)!;
            result["evidencePreserved"]!.GetValue<bool>().Should().BeTrue("the review's own files are still kept");
            var dropped = result["droppedFromSource"];
            if (!leftFiles)
            {
                dropped.Should().BeNull("a clean checkout drops nothing");
                return;
            }

            dropped!["count"]!.GetValue<int>().Should().Be(4);
            dropped["paths"]!
                .AsArray()
                .Select(path => path!.GetValue<string>())
                .Should()
                .Equal("bin/Debug/App.dll", "node_modules/x/index.js", "scratch.txt", "src/App.cs");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [SkippableFact]
    public async Task A_failed_archive_verification_resets_nothing_even_after_a_committed_review()
    {
        var python = await RunnablePythonAsync();
        var root = await NativeRootWithSourceAsync(LeftByReview);
        try
        {
            var slot = new Slot(root);
            await slot.OwnAsync();
            await File.WriteAllTextAsync(Path.Combine(root, "state", "verify-fails"), "");

            var (exitCode, _, stderr) = await CleanupAsync(python, root, committed: true);

            exitCode.Should().NotBe(0);
            stderr.Should().Contain("archive does not verify");
            (await File.ReadAllLinesAsync(slot.Calls)).Should().NotContain(call => call.StartsWith("reset"));
            await slot.ShouldBeUntouchedAsync();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // The adopted slot has no native marker of this claim, so its prepared checkout may be a newer preparation of the
    // same PR whose local work is still wanted: the committed flag does not reach it. The refusal also leaves no
    // native marker behind, so when the held claim lapses, the reaper's discard (which skips the dirt check and
    // preservation) finds no claim of its own to reset under.
    [SkippableFact]
    public async Task A_legacy_adoption_of_a_markerless_slot_keeps_refusing_its_local_data()
    {
        var python = await RunnablePythonAsync();
        var root = await NativeRootWithSourceAsync(LeftByReview);
        try
        {
            var slot = new Slot(root);
            await File.WriteAllTextAsync(slot.Prepared, """{"pr": 7}""");

            var (exitCode, _, stderr) = await CleanupAsync(
                python,
                root,
                committed: true,
                new JsonObject { ["adopt"] = true }
            );

            exitCode.Should().NotBe(0, "an adopted slot's local data may belong to a newer preparation");
            stderr.Should().Contain("Source checkout has local data; no automatic destructive cleanup allowed.");
            File.Exists(slot.Discards).Should().BeFalse("nothing is reset");
            File.Exists(slot.Prepared).Should().BeTrue();
            File.Exists(slot.Marker).Should().BeFalse("a refused adoption claims nothing natively");

            foreach (
                var reclaim in (JsonObject[])
                    [
                        [],
                        new JsonObject { ["failedPreparation"] = true },
                    ]
            )
            {
                var (reapExit, _, reapStderr) = await ReviewdAutoSlotTests.NativePhaseAsync(
                    python,
                    root,
                    "cleanup",
                    7,
                    "A",
                    extra: reclaim
                );
                reapExit.Should().NotBe(0, "the lapsed claim's discard has no native claim to reset under");
                reapStderr.Should().MatchRegex("Native claim changed|Unclaimed native predecessor remains");
                File.Exists(slot.Discards).Should().BeFalse("the newer preparation is still not reset");
                File.Exists(slot.Prepared).Should().BeTrue();
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // A file name with a byte that is not UTF-8 reaches Python as a lone surrogate. Written as is, .NET reads it but
    // cannot serialize it again, so saving the receipt after the native release would throw.
    [SkippableFact]
    public async Task A_dropped_file_name_that_is_not_UTF8_is_named_by_its_bytes_and_saves_with_the_receipt()
    {
        var python = await RunnablePythonAsync();
        var root = await NativeRootWithSourceAsync(
            """{"status": [], "ignored": ["obj/bad\udcff.o", "obj/back\\slash.o"]}"""
        );
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-cleanup-{Guid.NewGuid():N}.db");
        try
        {
            var slot = new Slot(root);
            await slot.OwnAsync();

            var (exitCode, stdout, stderr) = await CleanupAsync(python, root, committed: true);

            exitCode.Should().Be(0, stderr);
            var result = JsonNode.Parse(stdout)!.AsObject();
            result["droppedFromSource"]!["paths"]!
                .AsArray()
                .Select(path => path!.GetValue<string>())
                .Should()
                .Equal(@"obj/back\\slash.o", @"obj/bad\xff.o");
            // The runner stores the result on the receipt and releases the claim with it in one transaction.
            const string ownerKey = "reviewd/slot-owner/workspace/nova/2";
            const string attemptKey = "reviewd/review-attempt/nova/7";
            var receipt = new JsonObject
            {
                ["stage"] = "completed-verified",
                ["claimToken"] = "A",
                ["cleanup"] = result,
            };
            using (var connection = PrThreadBindings.Connection(database))
            {
                connection.Open();
                var store = new SqliteKvStore(connection);
                await store.SetAsync(ownerKey, new JsonObject { ["claimToken"] = "A", ["state"] = "owned" });
                await store.SetAsync(attemptKey, receipt);
                await SlotRelease.ReleaseAsync(connection, ownerKey, "A", attemptKey, receipt, CancellationToken.None);

                (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("released");
                var saved = (await store.GetAsync<JsonObject>(attemptKey))!;
                saved["cleanupState"]!.GetValue<string>().Should().Be("released");
                var dropped = saved["cleanup"]!["droppedFromSource"]!;
                dropped["count"]!.GetValue<int>().Should().Be(2);
                dropped["paths"]!
                    .AsArray()
                    .Select(path => path!.GetValue<string>())
                    .Should()
                    .Equal(@"obj/back\\slash.o", @"obj/bad\xff.o");
            }
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
            Directory.Delete(root, recursive: true);
        }
    }

    [SkippableFact]
    public async Task The_dropped_list_names_the_first_fifty_distinct_paths_and_counts_them_all()
    {
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH, so the sandbox script cannot be run");
        // Names sort in index order. Git lists them out of order, and a changed file that is also ignored output
        // appears in both lists, so the first ten are given twice.
        var results = await ReviewdSummaryReplyTests.RunAsync(
            python!,
            ["SOURCE_DROP_SAMPLE", "source_local_data", "cleanup_source_decision", "json_safe_path"],
            """
            (lambda names: (lambda d: d['count'] == c['n'] and d['paths'] == names[:50])(
                cleanup_source_decision(source_local_data([(' M', p) for p in names[:10]], list(reversed(names))),
                                        True)))([f'obj/{i:04}.o' for i in range(c['n'])])
            """,
            """[{"n": 1}, {"n": 50}, {"n": 51}, {"n": 3000}]"""
        );
        results.Should().AllSatisfy(result => result.Should().BeTrue());
    }

    // Issue #1080: a refused legacy adoption leaves the claim held, its lease lapses, and 30 minutes on the sweep forces
    // a discard (SlotReaper.ForceAfterLapse). That reset overrides the missing native marker, so the checkout it wipes
    // may be a newer preparation's: it first commits the changed and untracked files (not ignored build output) under a
    // ref in the source store, keeping the newest 20 saves of the slot, and still frees the slot.
    [SkippableFact]
    public async Task An_aged_forced_sweep_saves_the_source_checkout_under_a_ref_before_it_resets_the_slot()
    {
        var python = await RunnablePythonAsync();
        var root = await NativeRootWithSourceAsync(LeftByReview);
        try
        {
            var slot = new Slot(root);
            await File.WriteAllTextAsync(slot.Prepared, """{"pr": 7}""");
            var source = await SourceCheckoutAsync(root);
            for (var day = 1; day <= 21; day++)
            {
                var old = await GitAsync(
                    source,
                    $"2000-01-{day:00}T00:00:00Z",
                    "commit-tree",
                    "HEAD^{tree}",
                    "-p",
                    "HEAD",
                    "-m",
                    "older save"
                );
                await GitAsync(source, null, "update-ref", $"refs/reviewd/preserved/nova/2/old{day:00}", old);
            }

            var (refused, _, _) = await CleanupAsync(
                python,
                root,
                committed: true,
                new JsonObject { ["adopt"] = true }
            );
            refused.Should().NotBe(0, "the adoption is refused, so the claim stays held until the sweep forces it");

            var (exitCode, stdout, stderr) = await ReviewdAutoSlotTests.NativePhaseAsync(
                python,
                root,
                "cleanup",
                7,
                "A",
                force: true
            );

            exitCode.Should().Be(0, stderr);
            var result = JsonNode.Parse(stdout)!;
            var saved = result["savedSource"]!;
            saved["ref"]!.GetValue<string>().Should().Be("refs/reviewd/preserved/nova/2/A");
            saved["files"]!.GetValue<int>().Should().Be(2);
            var commit = saved["commit"]!.GetValue<string>();
            (await GitAsync(source, null, "rev-parse", "refs/reviewd/preserved/nova/2/A")).Should().Be(commit);
            (await GitAsync(source, null, "show", $"{commit}:tracked.txt")).Should().Be("changed");
            (await GitAsync(source, null, "show", $"{commit}:new.txt")).Should().Be("new");
            (await GitAsync(source, null, "ls-tree", "-r", "--name-only", commit))
                .Split('\n')
                .Should()
                .BeEquivalentTo(".gitignore", "new.txt", "tracked.txt");
            result["forced"]!
                .AsArray()
                .Select(entry => entry!.GetValue<string>())
                .Should()
                .Contain("owner marker missing")
                .And.Contain($"source checkout saved at refs/reviewd/preserved/nova/2/A ({commit[..12]}, 2 file(s))");
            (await File.ReadAllTextAsync(slot.Calls)).Should().Contain("reset 7", "the slot is still reset and freed");
            (await slot.MarkerStateAsync()).Should().Be("released");
            var kept = (
                await GitAsync(source, null, "for-each-ref", "--format=%(refname)", "refs/reviewd/preserved/nova/2/")
            ).Split('\n');
            kept.Should().HaveCount(20).And.Contain("refs/reviewd/preserved/nova/2/A");
            kept.Should()
                .NotContain("refs/reviewd/preserved/nova/2/old01")
                .And.NotContain("refs/reviewd/preserved/nova/2/old02");
            (await GitAsync(source, null, "status", "--porcelain"))
                .Split('\n')
                .Should()
                .BeEquivalentTo(
                    [" M tracked.txt", "?? new.txt"],
                    "the save itself touches neither the worktree nor its index"
                );
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // A save that fails never holds the slot: the forced reset runs as it did before, and its record says the save failed.
    [SkippableFact]
    public async Task A_forced_sweep_whose_save_fails_still_frees_the_slot_and_says_so()
    {
        var python = await RunnablePythonAsync();
        var root = await NativeRootWithSourceAsync(LeftByReview);
        try
        {
            var slot = new Slot(root);
            await File.WriteAllTextAsync(slot.Prepared, """{"pr": 7}""");

            var (exitCode, stdout, stderr) = await ReviewdAutoSlotTests.NativePhaseAsync(
                python,
                root,
                "cleanup",
                7,
                "A",
                force: true
            );

            exitCode.Should().Be(0, stderr);
            var result = JsonNode.Parse(stdout)!;
            result["savedSource"]!["error"]!.GetValue<string>().Should().NotBeNullOrEmpty();
            result["forced"]!
                .AsArray()
                .Select(entry => entry!.GetValue<string>())
                .Should()
                .Contain(entry => entry.StartsWith("source checkout save failed (", StringComparison.Ordinal));
            (await File.ReadAllTextAsync(slot.Calls)).Should().Contain("reset 7");
            (await slot.MarkerStateAsync()).Should().Be("released");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // A real Git checkout at the slot's source path, which is also its own source store: tracked.txt changed, new.txt
    // untracked, and obj/x.o ignored.
    private static async Task<string> SourceCheckoutAsync(string root)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "slots", "2", "src", "Nova")).FullName;
        await GitAsync(source, null, "init", "-q");
        await File.WriteAllTextAsync(Path.Combine(source, ".gitignore"), "obj/\n");
        await File.WriteAllTextAsync(Path.Combine(source, "tracked.txt"), "prepared");
        await GitAsync(source, null, "add", "-A");
        await GitAsync(source, "2000-01-01T00:00:00Z", "commit", "-q", "-m", "prepared");
        await File.WriteAllTextAsync(Path.Combine(source, "tracked.txt"), "changed");
        await File.WriteAllTextAsync(Path.Combine(source, "new.txt"), "new");
        Directory.CreateDirectory(Path.Combine(source, "obj"));
        await File.WriteAllTextAsync(Path.Combine(source, "obj", "x.o"), "build output");
        return source;
    }

    private static async Task<string> GitAsync(string cwd, string? date, params string[] args)
    {
        var start = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in (string[])["-c", "commit.gpgSign=false", .. args])
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in new[] { ("NAME", "test"), ("EMAIL", "test@localhost") })
        {
            start.Environment[$"GIT_AUTHOR_{name}"] = value;
            start.Environment[$"GIT_COMMITTER_{name}"] = value;
        }

        if (date is not null)
        {
            start.Environment["GIT_AUTHOR_DATE"] = date;
            start.Environment["GIT_COMMITTER_DATE"] = date;
        }

        using var process = System.Diagnostics.Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        process.ExitCode.Should().Be(0, $"git {string.Join(' ', args)}: {stderr}");
        return (await stdout).TrimEnd('\n');
    }

    private static async Task<string> RunnablePythonAsync()
    {
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH, so the sandbox script cannot be run");
        Skip.IfNot(OperatingSystem.IsLinux(), "the sandbox script scans /proc, so it runs only on Linux");
        return python;
    }

    private static Task<(int ExitCode, string Stdout, string Stderr)> CleanupAsync(
        string python,
        string root,
        bool committed,
        JsonObject? extra = null
    )
    {
        var args = extra ?? [];
        args["reviewCommitted"] = committed;
        return ReviewdAutoSlotTests.NativePhaseAsync(python, root, "cleanup", 7, "A", discard: false, extra: args);
    }

    private sealed record Slot(string Root)
    {
        public string Marker => Path.Combine(Root, "state", "reviewd-owners", "nova-2.json");
        public string Prepared => Path.Combine(Root, "state", "prepared-nova-2.json");
        public string Discards => Path.Combine(Root, "state", "discards.log");
        public string Calls => Path.Combine(Root, "state", "calls.log");

        // This claim holds the native marker and prepared the slot for PR 7.
        public async Task OwnAsync()
        {
            await File.WriteAllTextAsync(Marker, """{"claimToken": "A", "pr": 7, "state": "owned"}""");
            await File.WriteAllTextAsync(Prepared, """{"pr": 7}""");
        }

        public async Task<string> MarkerStateAsync() =>
            JsonNode.Parse(await File.ReadAllTextAsync(Marker))!["state"]!.GetValue<string>();

        public async Task ShouldBeUntouchedAsync()
        {
            File.Exists(Discards).Should().BeFalse("nothing is reset");
            File.Exists(Prepared).Should().BeTrue();
            (await MarkerStateAsync()).Should().Be("owned", "the slot stays with its owner");
        }
    }

    // The shared native root, with the kit's source checks reading state/source.json, and its preservation helpers and
    // the prepared-slot reset writing each call to state/calls.log. A state/verify-fails file fails the archive check.
    private static async Task<string> NativeRootWithSourceAsync(string source)
    {
        var root = await ReviewdAutoSlotTests.NativeRootAsync();
        await File.WriteAllTextAsync(Path.Combine(root, "state", "source.json"), source);
        var scripts = Path.Combine(root, ".claude/skills/review-setup/scripts");
        await File.AppendAllTextAsync(
            Path.Combine(scripts, "review_common.py"),
            """


            import os


            def _source_state():
                return json.loads((Path.cwd() / 'state' / 'source.json').read_text())


            def _call(line):
                with open(Path.cwd() / 'state' / 'calls.log', 'a') as log:
                    log.write(line + '\n')


            def _rel(path):
                return os.path.relpath(path, Path.cwd())


            def git_status(repo, read_only=False):
                return [tuple(row) for row in _source_state()['status']]


            def git_ignored_paths(repo, protected=None, read_only=False):
                return list(_source_state()['ignored'])


            def inspect_checkout_preservation(outer, protected=None):
                _call(f'inspect {_rel(outer)} protected={_rel(protected)}')
                return {'outer': str(outer)}


            def preserve_checkout_generation(state, inspection, operation_id=None, repository=None):
                _call(f'preserve {operation_id} {_rel(repository)}')
                return {'path': str(repository), 'manifest_sha256': 'm'}


            def preservation_generation(binding):
                return 'g'


            def verify_preservation_archive(path, expected_manifest_sha256=None, expected_generation=None,
                                            expected_binding=None):
                _call(f'verify {_rel(path)} {expected_manifest_sha256} {expected_generation}')
                if (Path.cwd() / 'state' / 'verify-fails').exists():
                    raise ReviewError('Preservation archive does not verify.')
            """
        );
        await File.AppendAllTextAsync(
            Path.Combine(scripts, "review_reset.py"),
            """


            _discard_without_log = _discard_prepared_slot


            def _discard_prepared_slot(state, pool, slot, confirm=None):
                with open(state.directory / 'calls.log', 'a') as log:
                    log.write(f"reset {json.loads(state.prepared_slot_path(pool.repo_key, slot).read_text())['pr']}\n")
                return _discard_without_log(state, pool, slot, confirm=confirm)
            """
        );
        await File.AppendAllTextAsync(
            Path.Combine(scripts, "review_common.py"),
            """


            SourcePool.store = property(lambda self: Path.cwd() / 'slots' / '2' / 'src' / 'Nova')
            """
        );
        return root;
    }
}

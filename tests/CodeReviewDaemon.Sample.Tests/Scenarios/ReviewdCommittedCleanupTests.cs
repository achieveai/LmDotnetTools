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

    private const string SavedRef = "refs/reviewd/preserved/nova/2/A";

    // Issue #1080: a refused legacy adoption leaves the claim held, its lease lapses, and 30 minutes on the sweep forces
    // a discard (SlotReaper.ForceAfterLapse). That reset overrides the missing native marker, so the checkout it wipes
    // may be a newer preparation's. Here the stubbed reset really wipes the checkout (git reset --hard, git clean -ffdx),
    // so the work is recoverable only if it was saved first, under the store lock, into the shared store.
    [SkippableFact]
    public async Task An_aged_forced_sweep_saves_the_source_checkout_before_it_resets_the_slot()
    {
        var python = await RunnablePythonAsync();
        var root = await NativeRootWithSourceAsync(LeftByReview);
        try
        {
            var slot = new Slot(root);
            await File.WriteAllTextAsync(slot.Prepared, """{"pr": 7}""");
            var source = await SourceCheckoutAsync(root);
            await RunAsync(python, source, "-I", "-c", "open(b'bad\\xff.txt', 'wb').write(b'raw name')");
            var store = Path.Combine(root, "store");
            // 21 older saves of this slot, dated after this one (a clock that moved back): this save is still kept.
            for (var day = 1; day <= 21; day++)
            {
                var old = await GitAsync(
                    store,
                    $"2099-01-{day:00}T00:00:00Z",
                    "commit-tree",
                    "HEAD^{tree}",
                    "-p",
                    "HEAD",
                    "-m",
                    "older save"
                );
                await GitAsync(store, null, "update-ref", $"refs/reviewd/preserved/nova/2/old{day:00}", old);
            }

            var (refused, _, _) = await CleanupAsync(
                python,
                root,
                committed: true,
                new JsonObject { ["adopt"] = true }
            );
            refused.Should().NotBe(0, "the adoption is refused, so the claim stays held until the sweep forces it");

            var (exitCode, stdout, stderr) = await ForcedCleanupAsync(python, root);

            exitCode.Should().Be(0, stderr);
            var result = JsonNode.Parse(stdout)!;
            var commit = result["savedSource"]!["commit"]!.GetValue<string>();
            JsonNode
                .DeepEquals(
                    result["savedSource"],
                    new JsonObject
                    {
                        ["ref"] = SavedRef,
                        ["commit"] = commit,
                        ["files"] = 4,
                    }
                )
                .Should()
                .BeTrue(result["savedSource"]!.ToJsonString());
            Forced(result)
                .Should()
                .Equal("owner marker missing", $"source checkout saved at {SavedRef} ({commit[..12]}, 4 file(s))");
            (await File.ReadAllLinesAsync(Path.Combine(root, "state", "owned.log")))
                .Should()
                .Contain(
                    ["add", "write-tree", "commit-tree", "update-ref"],
                    "every Git child of the save is journaled"
                );
            (await File.ReadAllLinesAsync(slot.Calls))
                .Should()
                .Equal(
                    ["store-lock reviewd-forced-save", "shared-writer reviewd-forced-save", "reset 7"],
                    "the save is made under the store lock, before the reset"
                );
            (await GitAsync(source, null, "status", "--porcelain", "--ignored"))
                .Should()
                .BeEmpty("the reset wiped the checkout");
            var marker = JsonNode.Parse(await File.ReadAllTextAsync(slot.Marker))!;
            marker["state"]!.GetValue<string>().Should().Be("released");
            marker["forcedSave"]!["ref"]!.GetValue<string>().Should().Be(SavedRef);

            // Recovery from a sibling checkout of the shared store.
            var sibling = Path.Combine(root, "sibling");
            await GitAsync(store, null, "worktree", "add", "-q", "--detach", sibling, SavedRef);
            (await File.ReadAllTextAsync(Path.Combine(sibling, "tracked.txt"))).Should().Be("changed");
            (await File.ReadAllTextAsync(Path.Combine(sibling, "new.txt"))).Should().Be("new");
            (await File.ReadAllTextAsync(Path.Combine(sibling, "obj", "kept.o")))
                .Should()
                .Be("kept", "a force-added file stays tracked");
            File.Exists(Path.Combine(sibling, "obj", "x.o")).Should().BeFalse("ignored build output is not saved");
            (await GitAsync(store, null, "ls-tree", "--name-only", SavedRef))
                .Split('\n')
                .Should()
                .Contain(name => name.StartsWith("\"bad\\377", StringComparison.Ordinal), "a name that is not UTF-8");
            (await GitAsync(store, null, "show", $"{SavedRef}^:staged.txt"))
                .Should()
                .Be("staged", "a staged edit whose worktree bytes went back to HEAD is the save's parent");

            var kept = (
                await GitAsync(store, null, "for-each-ref", "--format=%(refname)", "refs/reviewd/preserved/nova/2/")
            ).Split('\n');
            kept.Should().HaveCount(20).And.Contain(SavedRef);
            kept.Should().NotContain("refs/reviewd/preserved/nova/2/old01");
        }
        finally
        {
            // .NET cannot delete a file name that is not UTF-8.
            await RunAsync("rm", Path.GetTempPath(), "-rf", root);
        }
    }

    // The forced marker write ends the disagreement, so the pending save is written with it. A run that dies right after
    // that write leaves it pending, and the next cleanup of the claim saves even when it is not forced (its lease was
    // renewed). A run whose reset fails after the save leaves the save recorded, and the retry reports that save again.
    [SkippableFact]
    public async Task A_reset_retried_after_its_forced_marker_write_saves_or_reports_its_save()
    {
        var python = await RunnablePythonAsync();
        var root = await NativeRootWithSourceAsync(LeftByReview);
        try
        {
            var slot = new Slot(root);
            await SourceCheckoutAsync(root);
            await File.WriteAllTextAsync(slot.Prepared, """{"pr": 7}""");
            var store = Path.Combine(root, "store");
            var crash = Path.Combine(root, "state", "crash-in-save");
            await File.WriteAllTextAsync(crash, "");

            var (exitCode, _, _) = await ForcedCleanupAsync(python, root);

            exitCode.Should().Be(3, "the run died after its forced marker write");
            var marker = JsonNode.Parse(await File.ReadAllTextAsync(slot.Marker))!;
            marker["claimToken"]!.GetValue<string>().Should().Be("A");
            marker["forcedSave"]!["state"]!.GetValue<string>().Should().Be("pending");
            (await GitAsync(store, null, "for-each-ref", "refs/reviewd/")).Should().BeEmpty();

            File.Delete(crash);
            var failReset = Path.Combine(root, "state", "fail-reset");
            await File.WriteAllTextAsync(failReset, "");

            string stdout,
                stderr;
            (exitCode, _, stderr) = await ReviewdAutoSlotTests.NativePhaseAsync(python, root, "cleanup", 7, "A");

            exitCode.Should().NotBe(0, "the reset failed after the save");
            marker = JsonNode.Parse(await File.ReadAllTextAsync(slot.Marker))!;
            var record = marker["forcedSave"]!.AsObject();
            record["state"]!.GetValue<string>().Should().Be("saved", stderr);
            record["ref"]!.GetValue<string>().Should().Be(SavedRef);
            var commit = record["commit"]!.GetValue<string>();
            (await GitAsync(store, null, "rev-parse", SavedRef)).Should().Be(commit);
            (await GitAsync(store, null, "show", $"{SavedRef}:tracked.txt")).Should().Be("changed");

            File.Delete(failReset);
            File.Delete(slot.Calls);

            // The replay is not forced either: the recorded save is reported, not made again.
            (exitCode, stdout, stderr) = await ReviewdAutoSlotTests.NativePhaseAsync(python, root, "cleanup", 7, "A");

            exitCode.Should().Be(0, stderr);
            var result = JsonNode.Parse(stdout)!;
            var expected = record.DeepClone().AsObject();
            expected.Remove("state");
            JsonNode.DeepEquals(result["savedSource"], expected).Should().BeTrue(result["savedSource"]!.ToJsonString());
            Forced(result)
                .Should()
                .Equal($"source checkout saved at {SavedRef} ({commit[..12]}, {record["files"]} file(s))");
            (await File.ReadAllLinesAsync(slot.Calls)).Should().Equal(["reset 7"], "nothing is saved twice");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // A checkout that is not of the shared store (a foreign one the reset would repair away) holds the only copy of the
    // save's objects: they are fetched into the store, so its ref resolves there, and the transfer ref is removed.
    [SkippableFact]
    public async Task A_forced_save_of_a_foreign_checkout_lands_its_objects_in_the_shared_store()
    {
        var python = await RunnablePythonAsync();
        var root = await NativeRootWithSourceAsync(LeftByReview);
        try
        {
            var slot = new Slot(root);
            await File.WriteAllTextAsync(slot.Prepared, """{"pr": 7}""");
            var source = await SourceCheckoutAsync(root, worktree: false);
            var store = Path.Combine(root, "store");

            var (exitCode, stdout, stderr) = await ForcedCleanupAsync(python, root);

            exitCode.Should().Be(0, stderr);
            var commit = JsonNode.Parse(stdout)!["savedSource"]!["commit"]!.GetValue<string>();
            (await GitAsync(store, null, "rev-parse", SavedRef)).Should().Be(commit);
            (await GitAsync(store, null, "show", $"{SavedRef}:tracked.txt")).Should().Be("changed");
            (await GitAsync(source, null, "for-each-ref", "refs/reviewd/transfer/")).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // A nested repository cannot be saved by the parent (an unborn one even fails `git add`): it is left out and named,
    // in the save and in the forced report, and an assume-unchanged entry's worktree edit is still saved.
    [SkippableFact]
    public async Task A_forced_save_names_nested_repositories_and_keeps_assume_unchanged_edits()
    {
        var python = await RunnablePythonAsync();
        var root = await NativeRootWithSourceAsync(LeftByReview);
        try
        {
            var slot = new Slot(root);
            await File.WriteAllTextAsync(slot.Prepared, """{"pr": 7}""");
            var source = await SourceCheckoutAsync(root);
            await GitAsync(source, null, "update-index", "--assume-unchanged", "tracked.txt");
            foreach (var name in new[] { "lib", "born", "added" })
            {
                var nested = Directory.CreateDirectory(Path.Combine(source, "vendor", name)).FullName;
                await GitAsync(nested, null, "init", "-q");
                await File.WriteAllTextAsync(Path.Combine(nested, "code.txt"), name);
            }

            foreach (var name in new[] { "born", "added" })
            {
                await GitAsync(Path.Combine(source, "vendor", name), null, "add", "-A");
                await GitAsync(Path.Combine(source, "vendor", name), null, "commit", "-q", "-m", name);
            }

            await GitAsync(source, null, "add", "vendor/added");

            var (exitCode, stdout, stderr) = await ForcedCleanupAsync(python, root);

            exitCode.Should().Be(0, stderr);
            var result = JsonNode.Parse(stdout)!;
            JsonNode
                .DeepEquals(
                    result["savedSource"]!["unsavedNested"],
                    new JsonObject
                    {
                        ["count"] = 3,
                        ["paths"] = new JsonArray("vendor/added", "vendor/born", "vendor/lib"),
                    }
                )
                .Should()
                .BeTrue(result["savedSource"]!.ToJsonString());
            Forced(result).Should().Contain("3 nested repositories not saved: vendor/added, vendor/born, vendor/lib");
            var store = Path.Combine(root, "store");
            (await GitAsync(store, null, "show", $"{SavedRef}:tracked.txt")).Should().Be("changed");
            (await GitAsync(store, null, "ls-tree", "-r", "--name-only", SavedRef))
                .Split('\n')
                .Should()
                .NotContain(name => name.StartsWith("vendor/", StringComparison.Ordinal) && name != "vendor/added");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // More nested repositories than the list shows: all are counted, the first 50 named, and the report says so.
    [SkippableFact]
    public async Task A_forced_save_counts_every_nested_repository_and_names_the_first_fifty()
    {
        var python = await RunnablePythonAsync();
        var root = await NativeRootWithSourceAsync(LeftByReview);
        try
        {
            var slot = new Slot(root);
            await File.WriteAllTextAsync(slot.Prepared, """{"pr": 7}""");
            var source = await SourceCheckoutAsync(root);
            await RunAsync("sh", source, "-c", "for i in $(seq -w 0 50); do git init -q vendor/r$i; done");

            var (exitCode, stdout, stderr) = await ForcedCleanupAsync(python, root);

            exitCode.Should().Be(0, stderr);
            var result = JsonNode.Parse(stdout)!;
            var nested = result["savedSource"]!["unsavedNested"]!;
            nested["count"]!.GetValue<int>().Should().Be(51);
            nested["paths"]!
                .AsArray()
                .Select(path => path!.GetValue<string>())
                .Should()
                .Equal(Enumerable.Range(0, 50).Select(i => $"vendor/r{i:00}"));
            Forced(result)
                .Should()
                .Contain(entry =>
                    entry.StartsWith("51 nested repositories not saved: vendor/r00, ", StringComparison.Ordinal)
                    && entry.EndsWith("vendor/r49 (first 50)", StringComparison.Ordinal)
                );
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // An unmerged index has no tree: the worktree is still saved, and the report says the staged state was not.
    [SkippableFact]
    public async Task A_forced_save_of_an_unmerged_checkout_saves_its_worktree_and_says_so()
    {
        var python = await RunnablePythonAsync();
        var root = await NativeRootWithSourceAsync(LeftByReview);
        try
        {
            var slot = new Slot(root);
            await File.WriteAllTextAsync(slot.Prepared, """{"pr": 7}""");
            var source = await SourceCheckoutAsync(root);
            await File.WriteAllTextAsync(Path.Combine(source, "obj", "kept.o"), "kept edited");
            await File.WriteAllTextAsync(Path.Combine(source, "obj", "conf.o"), "conflicted");
            await RunAsync(
                "sh",
                source,
                "-c",
                "b=$(git hash-object -w tracked.txt); "
                    + "printf '100644 %s 1\\tobj/conf.o\\n100644 %s 2\\tobj/conf.o\\n' $b $b | git update-index --index-info"
            );

            var (exitCode, stdout, stderr) = await ForcedCleanupAsync(python, root);

            exitCode.Should().Be(0, stderr);
            var result = JsonNode.Parse(stdout)!;
            result["savedSource"]!["stagedNotSaved"]!.GetValue<string>().Should().Be("unmerged entries: 1");
            Forced(result).Should().Contain("staged state not saved (unmerged entries: 1)");
            var store = Path.Combine(root, "store");
            (await GitAsync(store, null, "show", $"{SavedRef}:tracked.txt")).Should().Be("changed");
            (await GitAsync(store, null, "show", $"{SavedRef}:obj/kept.o")).Should().Be("kept edited");
            (await GitAsync(store, null, "show", $"{SavedRef}:obj/conf.o"))
                .Should()
                .Be("conflicted", "a conflicted path an ignore rule matches is still saved");
            (await GitAsync(store, null, "show", $"{SavedRef}^:staged.txt")).Should().Be("staged");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // A directory that replaced a conflicted file is not force-added: an unborn repository there is named as nested
    // (the save does not fail), even under an ignore rule, and a plain directory's ignored files stay out of the save.
    // The rest of the worktree is still saved.
    [SkippableFact]
    public async Task A_directory_that_replaced_a_conflicted_file_is_not_force_added()
    {
        var python = await RunnablePythonAsync();
        var root = await NativeRootWithSourceAsync(LeftByReview);
        try
        {
            var slot = new Slot(root);
            await File.WriteAllTextAsync(slot.Prepared, """{"pr": 7}""");
            var source = await SourceCheckoutAsync(root);
            await RunAsync(
                "sh",
                source,
                "-c",
                "b=$(git hash-object -w tracked.txt); "
                    + "printf '100644 %s 1\\tconf.d\\n100644 %s 2\\tconf.d\\n"
                    + "100644 %s 1\\tobj/plain\\n100644 %s 2\\tobj/plain\\n"
                    + "100644 %s 1\\tobj/repo\\n100644 %s 2\\tobj/repo\\n"
                    + "100644 %s 1\\tobj/link\\n100644 %s 2\\tobj/link\\n' $b $b $b $b $b $b $b $b | git update-index --index-info; "
                    + "git init -q conf.d; git init -q obj/repo; mkdir obj/plain; echo built > obj/plain/x.o; "
                    + "ln -s ../conf.d obj/link"
            );

            var (exitCode, stdout, stderr) = await ForcedCleanupAsync(python, root);

            exitCode.Should().Be(0, stderr);
            var result = JsonNode.Parse(stdout)!;
            result["savedSource"]!["ref"]!.GetValue<string>().Should().Be(SavedRef);
            result["savedSource"]!["unsavedNested"]!["paths"]!
                .AsArray()
                .Select(path => path!.GetValue<string>())
                .Should()
                .Equal("conf.d", "obj/repo");
            (await GitAsync(Path.Combine(root, "store"), null, "ls-tree", "-r", "--name-only", SavedRef))
                .Split('\n')
                .Should()
                .NotContain(name =>
                    name.StartsWith("conf.d", StringComparison.Ordinal)
                    || name.StartsWith("obj/plain", StringComparison.Ordinal)
                    || name.StartsWith("obj/repo", StringComparison.Ordinal)
                );
            var store = Path.Combine(root, "store");
            (await GitAsync(store, null, "show", $"{SavedRef}:tracked.txt")).Should().Be("changed");
            (await GitAsync(store, null, "show", $"{SavedRef}:new.txt")).Should().Be("new");
            // A link at a conflicted path is saved as a link, not named as a repository.
            (await GitAsync(store, null, "show", $"{SavedRef}:obj/link"))
                .Should()
                .Be("../conf.d");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // A checkout whose only difference is an unmerged index entry is still saved, so its report keeps the staged-loss note.
    [SkippableFact]
    public async Task A_forced_save_of_a_clean_checkout_with_an_unmerged_entry_keeps_its_note()
    {
        var python = await RunnablePythonAsync();
        var root = await NativeRootWithSourceAsync(LeftByReview);
        try
        {
            var slot = new Slot(root);
            await File.WriteAllTextAsync(slot.Prepared, """{"pr": 7}""");
            var source = await SourceCheckoutAsync(root);
            await GitAsync(source, null, "reset", "--hard", "-q");
            await GitAsync(source, null, "clean", "-ffdxq");
            await RunAsync(
                "sh",
                source,
                "-c",
                "b=$(git rev-parse HEAD:tracked.txt); "
                    + "printf '0 0000000000000000000000000000000000000000\\ttracked.txt\\n"
                    + "100644 %s 1\\ttracked.txt\\n100644 %s 2\\ttracked.txt\\n' $b $b | git update-index --index-info"
            );

            var (exitCode, stdout, stderr) = await ForcedCleanupAsync(python, root);

            exitCode.Should().Be(0, stderr);
            var result = JsonNode.Parse(stdout)!;
            result["savedSource"]!["stagedNotSaved"]!.GetValue<string>().Should().Be("unmerged entries: 1");
            Forced(result).Should().Contain("staged state not saved (unmerged entries: 1)");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // The save writes nothing, objects included, while another shared-store writer is live: the kit's writer journal
    // refuses it first. The reset still frees the slot, and the report says the save failed.
    [SkippableFact]
    public async Task A_forced_save_behind_a_live_shared_writer_writes_nothing_to_the_store()
    {
        var python = await RunnablePythonAsync();
        var root = await NativeRootWithSourceAsync(LeftByReview);
        try
        {
            var slot = new Slot(root);
            await File.WriteAllTextAsync(slot.Prepared, """{"pr": 7}""");
            await SourceCheckoutAsync(root);
            var store = Path.Combine(root, "store");
            var objects = await GitAsync(store, null, "count-objects");
            await File.WriteAllTextAsync(Path.Combine(root, "state", "live-shared-writer"), "");

            var (exitCode, stdout, stderr) = await ForcedCleanupAsync(python, root);

            exitCode.Should().Be(0, stderr);
            var result = JsonNode.Parse(stdout)!;
            result["savedSource"]!["error"]!.GetValue<string>().Should().Contain("live shared writer");
            (await GitAsync(store, null, "count-objects")).Should().Be(objects, "no object was written");
            (await GitAsync(store, null, "for-each-ref", "refs/reviewd/")).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // A legacy pool run is read by the kit's decoder: a schema-2 run names its PR only in its snapshot, as an integer.
    // One for this PR agrees (no save, no override); another PR, a top-level alias that conflicts with the snapshot, or
    // a value that is no PR (a boolean) is a disagreement the forced reset names and saves before.
    [SkippableTheory]
    [InlineData("""{"snapshot": {"pr_number": 7}}""", null)]
    [InlineData("""{"pr": 7}""", null)]
    [InlineData("""{"snapshot": {"pr_number": 9}}""", "legacy pool run for PR 9")]
    [InlineData("""{"pr": 7, "pr_number": 7, "snapshot": {"pr_number": 9}}""", "legacy pool run for PR 9")]
    [InlineData("""{"snapshot": {"pr_number": true}}""", "legacy pool run naming no valid PR")]
    [InlineData("""{"pr": 7, "snapshot": null}""", "legacy pool run naming no valid PR")]
    [InlineData("""{"pr": 7, "snapshot": [7]}""", "legacy pool run naming no valid PR")]
    [InlineData("""{"pr": 7, "schema_version": 2}""", "legacy pool run naming no valid PR")]
    public async Task A_legacy_pool_run_is_read_by_the_kits_decoder(string record, string? disagreement)
    {
        var python = await RunnablePythonAsync();
        var root = await NativeRootWithSourceAsync(LeftByReview);
        try
        {
            var slot = new Slot(root);
            await SourceCheckoutAsync(root);
            await File.WriteAllTextAsync(slot.Marker, """{"claimToken": "A", "pr": 7, "state": "owned"}""");
            await File.WriteAllTextAsync(Path.Combine(root, "state", "pool-run.json"), record);

            var (exitCode, stdout, stderr) = await ForcedCleanupAsync(python, root);

            exitCode.Should().Be(0, stderr);
            var result = JsonNode.Parse(stdout)!;
            if (disagreement is not null)
            {
                result["savedSource"]!["ref"]!.GetValue<string>().Should().Be(SavedRef);
                Forced(result)[0].Should().Be(disagreement);
            }
            else
            {
                result["savedSource"].Should().BeNull();
                Forced(result).Should().BeEmpty();
            }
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

            var (exitCode, stdout, stderr) = await ForcedCleanupAsync(python, root);

            exitCode.Should().Be(0, stderr);
            var result = JsonNode.Parse(stdout)!;
            result["savedSource"]!["error"]!.GetValue<string>().Should().NotBeNullOrEmpty();
            Forced(result)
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

    private static Task<(int ExitCode, string Stdout, string Stderr)> ForcedCleanupAsync(string python, string root) =>
        ReviewdAutoSlotTests.NativePhaseAsync(python, root, "cleanup", 7, "A", force: true);

    private static string[] Forced(JsonNode result) =>
        [.. result["forced"]!.AsArray().Select(entry => entry!.GetValue<string>())];

    // The shared source store (store/) and the slot's source checkout, a worktree of it as the kit sets one up, or an
    // independent clone. The checkout holds a tracked change, an untracked file, ignored build output (obj/x.o), a
    // force-added ignored file (obj/kept.o), and a staged edit whose worktree bytes went back to HEAD (staged.txt).
    private static async Task<string> SourceCheckoutAsync(string root, bool worktree = true)
    {
        var store = Directory.CreateDirectory(Path.Combine(root, "store")).FullName;
        await GitAsync(store, null, "init", "-q");
        await File.WriteAllTextAsync(Path.Combine(store, ".gitignore"), "obj/\n");
        await File.WriteAllTextAsync(Path.Combine(store, "tracked.txt"), "prepared");
        await File.WriteAllTextAsync(Path.Combine(store, "staged.txt"), "prepared");
        await GitAsync(store, null, "add", "-A");
        await GitAsync(store, "2000-01-01T00:00:00Z", "commit", "-q", "-m", "prepared");
        var source = Path.Combine(root, "slots", "2", "src", "Nova");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        if (worktree)
        {
            await GitAsync(store, null, "worktree", "add", "-q", "--detach", source, "HEAD");
        }
        else
        {
            await GitAsync(root, null, "clone", "-q", store, source);
        }

        await File.WriteAllTextAsync(Path.Combine(source, "tracked.txt"), "changed");
        await File.WriteAllTextAsync(Path.Combine(source, "new.txt"), "new");
        Directory.CreateDirectory(Path.Combine(source, "obj"));
        await File.WriteAllTextAsync(Path.Combine(source, "obj", "x.o"), "build output");
        await File.WriteAllTextAsync(Path.Combine(source, "obj", "kept.o"), "kept");
        await GitAsync(source, null, "add", "-f", "obj/kept.o");
        await File.WriteAllTextAsync(Path.Combine(source, "staged.txt"), "staged");
        await GitAsync(source, null, "add", "staged.txt");
        await File.WriteAllTextAsync(Path.Combine(source, "staged.txt"), "prepared");
        return source;
    }

    private static Task<string> GitAsync(string cwd, string? date, params string[] args)
    {
        var env = new Dictionary<string, string>
        {
            ["GIT_AUTHOR_NAME"] = "test",
            ["GIT_AUTHOR_EMAIL"] = "test@localhost",
            ["GIT_COMMITTER_NAME"] = "test",
            ["GIT_COMMITTER_EMAIL"] = "test@localhost",
        };
        if (date is not null)
        {
            env["GIT_AUTHOR_DATE"] = date;
            env["GIT_COMMITTER_DATE"] = date;
        }

        return RunAsync("git", cwd, env, ["-c", "commit.gpgSign=false", .. args]);
    }

    private static Task<string> RunAsync(string file, string cwd, params string[] args) =>
        RunAsync(file, cwd, [], args);

    private static async Task<string> RunAsync(string file, string cwd, Dictionary<string, string> env, string[] args)
    {
        var start = new System.Diagnostics.ProcessStartInfo(file)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in args)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in env)
        {
            start.Environment[name] = value;
        }

        using var process = System.Diagnostics.Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        process.ExitCode.Should().Be(0, $"{file} {string.Join(' ', args)}: {stderr}");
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
    // The installed review-setup kit's review_common.py, whose decoders the fixture uses unchanged.
    internal static string KitReviewCommon()
    {
        var file = Path.Combine(
            "samples",
            "CodeReviewDaemon.Sample",
            "review-host-kit",
            "skills",
            "review-setup",
            "scripts",
            "review_common.py"
        );
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, file)))
            {
                return Path.Combine(dir.FullName, file);
            }
        }

        throw new SkipException("the review-host kit is not in this checkout");
    }

    private static async Task<string> NativeRootWithSourceAsync(string source)
    {
        var root = await ReviewdAutoSlotTests.NativeRootAsync();
        await File.WriteAllTextAsync(Path.Combine(root, "state", "source.json"), source);
        Environment.SetEnvironmentVariable("REVIEWD_KIT_COMMON", KitReviewCommon());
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
                if (state.directory / 'fail-reset').exists():
                    raise ReviewError('reset failed')
                _wipe_source(slot)
                return _discard_without_log(state, pool, slot, confirm=confirm)


            def reset_pool_run_locked(state, repo, slot, **kwargs):
                with open(state.directory / 'calls.log', 'a') as log:
                    log.write('reset pool run\n')
                _wipe_source(slot)
                return {'status': 'reset'}


            # A real checkout is really wiped, as the kit's reset does.
            def _wipe_source(slot):
                import subprocess
                from pathlib import Path
                source = Path.cwd() / 'slots' / str(slot) / 'src' / 'Nova'
                if (source / '.git').exists():
                    subprocess.run(['git', 'reset', '--hard', '-q'], cwd=source, check=True)
                    subprocess.run(['git', 'clean', '-ffdxq'], cwd=source, check=True)
            """
        );
        await File.AppendAllTextAsync(
            Path.Combine(scripts, "review_common.py"),
            """


            # A legacy pool run's PR is read by the installed kit's own decoder, taken from its source.
            import ast as _ast
            exec(compile(_ast.Module([node for node in _ast.parse(Path(os.environ['REVIEWD_KIT_COMMON']).read_text()).body
                                      if isinstance(node, _ast.FunctionDef) and node.name == '_pool_run_pr_number'], []),
                         'review_common', 'exec'))


            # The shared source store is store/ (see SourceCheckoutAsync); its lock and writer journal log each use, and
            # a legacy pool run is read from state/pool-run.json.
            SourcePool.store = property(lambda self: Path.cwd() / 'store' / '.git')


            @contextlib.contextmanager
            def _store_lock(self, *, shared=False, phase='source-store', wait=True, check_ready=True):
                _call(f'store-lock {phase}')
                if (Path.cwd() / 'state' / 'crash-in-save').exists():
                    os._exit(3)  # the process dies after the forced marker write, before anything is saved
                yield


            import contextvars as _contextvars
            _IN_WRITER = _contextvars.ContextVar('in_writer', default=False)


            @contextlib.contextmanager
            def _shared_writer(self, *, phase):
                if (Path.cwd() / 'state' / 'live-shared-writer').exists():
                    raise ReviewError('Refusing: a live shared writer holds the source store.')
                _call(f'shared-writer {phase}')
                token = _IN_WRITER.set(True)
                try:
                    yield
                finally:
                    _IN_WRITER.reset(token)


            # The kit's owned-process runner: a mutating child outside a shared writer is refused, and each journaled
            # Git child's subcommand is logged.
            def run_owned(args, *, timeout, env=None, input_data=None, mutates=False, **kwargs):
                import subprocess
                if mutates and not _IN_WRITER.get():
                    raise ReviewError('Mutating child outside the writer journal.')
                if mutates:
                    with open(Path.cwd() / 'state' / 'owned.log', 'a') as log:
                        log.write(next(a for a in args[1:] if not a.startswith('-') and '/' not in a
                                       and '=' not in a) + '\n')
                # As the kit does: bytes in, output decoded with surrogateescape.
                done = subprocess.run(args, env=env, input=input_data, capture_output=True, timeout=timeout)
                return subprocess.CompletedProcess(args, done.returncode, done.stdout.decode('utf-8', 'surrogateescape'),
                                                   done.stderr.decode('utf-8', 'surrogateescape'))


            def _load_pool_run(self, repo_key, slot, dry_run=False):
                path = self.directory / 'pool-run.json'
                return json.loads(path.read_text()) if path.exists() else None


            SourcePool.store_lock = _store_lock
            SourcePool.shared_writer = _shared_writer
            ReviewState.load_pool_run = _load_pool_run
            """
        );
        return root;
    }
}

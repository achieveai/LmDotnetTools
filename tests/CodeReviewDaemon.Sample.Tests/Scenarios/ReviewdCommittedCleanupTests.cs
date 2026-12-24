using System.Text.Json.Nodes;

namespace CodeReviewDaemon.Sample.Tests.Scenarios;

/// <summary>
///     A finished review's cleanup resets the slot even when the reviewer left files in the PR source checkout
///     (AgentWorkBench #331: build output there failed the run after its review was posted, and held the slot until the
///     lapsed-owner reaper wiped it). Before the review is committed, the same files still stop the cleanup. The
///     sandbox script's cleanup phase runs here against plain files, as in <see cref="ReviewdAutoSlotTests" />.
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
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH, so the sandbox script cannot be run");
        Skip.IfNot(OperatingSystem.IsLinux(), "the sandbox script scans /proc, so it runs only on Linux");
        var root = await NativeRootWithSourceAsync(leftFiles ? LeftByReview : Clean);
        try
        {
            var state = Path.Combine(root, "state");
            var marker = Path.Combine(state, "reviewd-owners", "nova-2.json");
            var prepared = Path.Combine(state, "prepared-nova-2.json");
            var discards = Path.Combine(state, "discards.log");
            await File.WriteAllTextAsync(marker, """{"claimToken": "A", "pr": 7, "state": "owned"}""");
            await File.WriteAllTextAsync(prepared, """{"pr": 7}""");

            var (exitCode, stdout, stderr) = await ReviewdAutoSlotTests.NativePhaseAsync(
                python!,
                root,
                "cleanup",
                7,
                "A",
                discard: false,
                extra: new JsonObject { ["reviewCommitted"] = committed }
            );

            if (leftFiles && !committed)
            {
                exitCode.Should().NotBe(0, "files left before the review is committed may still be wanted");
                stderr.Should().Contain("Source checkout has local data; no automatic destructive cleanup allowed.");
                File.Exists(discards).Should().BeFalse("nothing is reset");
                File.Exists(prepared).Should().BeTrue();
                JsonNode.Parse(await File.ReadAllTextAsync(marker))!["state"]!
                    .GetValue<string>()
                    .Should()
                    .Be("owned", "the slot stays with its owner");
                return;
            }

            exitCode.Should().Be(0, stderr);
            (await File.ReadAllLinesAsync(discards)).Should().Equal("7");
            JsonNode.Parse(await File.ReadAllTextAsync(marker))!["state"]!.GetValue<string>().Should().Be("released");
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
    public async Task The_dropped_list_names_at_most_fifty_paths_but_counts_them_all()
    {
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH, so the sandbox script cannot be run");
        var results = await ReviewdSummaryReplyTests.RunAsync(
            python!,
            ["SOURCE_DROP_SAMPLE", "source_local_data", "cleanup_source_decision"],
            """
            (lambda d: d['count'] == c['n'] and len(d['paths']) == min(c['n'], 50)
                       and d['paths'] == sorted(d['paths']))(
                cleanup_source_decision(source_local_data([], [f'obj/{i:03}.o' for i in range(c['n'])]), True))
            """,
            """[{"n": 1}, {"n": 50}, {"n": 51}, {"n": 3000}]"""
        );
        results.Should().AllSatisfy(result => result.Should().BeTrue());
    }

    // The shared native root, with the kit's source checks reading state/source.json and its preservation helpers
    // reporting a verified archive of the review's own files.
    private static async Task<string> NativeRootWithSourceAsync(string source)
    {
        var root = await ReviewdAutoSlotTests.NativeRootAsync();
        await File.WriteAllTextAsync(Path.Combine(root, "state", "source.json"), source);
        await File.AppendAllTextAsync(
            Path.Combine(root, ".claude/skills/review-setup/scripts/review_common.py"),
            """


            def _source_state():
                return json.loads((Path.cwd() / 'state' / 'source.json').read_text())


            def git_status(repo, read_only=False):
                return [tuple(row) for row in _source_state()['status']]


            def git_ignored_paths(repo, protected=None, read_only=False):
                return list(_source_state()['ignored'])


            def inspect_checkout_preservation(outer, protected=None):
                return {'outer': str(outer)}


            def preserve_checkout_generation(state, inspection, operation_id=None, repository=None):
                return {'path': str(repository), 'manifest_sha256': 'm'}


            def preservation_generation(binding):
                return 'g'


            def verify_preservation_archive(path, expected_manifest_sha256=None, expected_generation=None,
                                            expected_binding=None):
                pass
            """
        );
        return root;
    }
}

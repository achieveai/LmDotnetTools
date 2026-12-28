extern alias Reviewd;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CodeReviewDaemon.Sample.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Reviewd::Reviewd.Sample;

namespace CodeReviewDaemon.Sample.Tests.Scenarios;

/// <summary>These tests swap the process-wide Console writers, so they run on their own, not beside other tests.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConsoleCapturingCollection
{
    public const string Name = "console-capturing";
}

/// <summary>
///     judge close through its CLI entry (<see cref="JudgeClose.RunAsync(CliOptions, CancellationToken, JudgeClose.Phase?)" />):
///     the gate on a temp database and store, the exit codes with scripted phases, and the store left untouched by a
///     real preview and execute.
/// </summary>
[Collection(ConsoleCapturingCollection.Name)]
public sealed class ReviewdJudgeCloseRunTests : IDisposable
{
    private const string Repo = "O365Exchange/Weve_DA/Nova";
    private const string Pr = "5776213";
    private const string ReviewDir = "PRs/nova-5776213";
    private readonly string _dir = Directory.CreateTempSubdirectory("rj-close-run-").FullName;

    private string Store => Path.Combine(_dir, "store");
    private string Db => Path.Combine(_dir, "reviews.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        RealGitFixture.ForceDelete(_dir);
    }

    [Fact]
    public async Task A_named_completed_final_judgment_passes_the_gate()
    {
        Save((4, Judged(Store, ReviewDir, 4)), (5, Judged(Store, ReviewDir, 5)));
        var phases = new Phases(Store);

        var (exit, _, _) = await Close(phases, "--judgment", "4");

        exit.Should().Be(0);
        phases.Prepared.Should().Equal(4);
    }

    [Theory]
    [InlineData("capped", "final", "judgment 4 is not a completed final judgment.")]
    [InlineData("completed", "draft", "judgment 4 is not a completed final judgment.")]
    [InlineData("judge-running", "", "judgment 4 is not a completed final judgment.")]
    public async Task A_judgment_that_is_not_completed_and_final_is_refused(string stage, string output, string reason)
    {
        var receipt = Judged(Store, ReviewDir, 4);
        receipt["stage"] = stage;
        receipt["outputStage"] = output;
        Save((4, receipt));
        var phases = new Phases(Store);

        var (exit, _, err) = await Close(phases, "--judgment", "4");

        exit.Should().Be(1);
        err.Should().Contain($"refused: {reason}");
        phases.Calls.Should().BeEmpty();
    }

    // A shadow review is an experiment arm: its judgment is a score, and the KnowledgeBase never learns from it. Named
    // or picked as the latest final judgment, it is refused before any phase runs.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_judgment_of_a_shadow_review_is_never_closed(bool named)
    {
        var receipt = Judged(Store, ReviewDir, 4);
        receipt["shadow"] = true;
        Save((4, receipt));
        var phases = new Phases(Store);

        var (exit, _, err) = await (named ? Close(phases, "--judgment", "4") : Close(phases));

        exit.Should().Be(1);
        err.Should()
            .Contain("refused: judgment 4 judged a shadow review; a shadow judgment is never closed into the store.");
        phases.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task By_default_a_judgment_that_still_runs_blocks_close()
    {
        var running = Judged(Store, ReviewDir, 5);
        running["stage"] = "judge-running";
        Save((4, Judged(Store, ReviewDir, 4)), (5, running));
        var phases = new Phases(Store);

        var (exit, _, err) = await Close(phases);

        exit.Should().Be(1);
        err.Should().Contain("refused: judgment 5 is still running; close after it ends or pass --judgment.");
        phases.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_judgment_json_that_differs_from_its_receipt_is_refused()
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        File.AppendAllText(Path.Combine(Store, ReviewDir, "judgment-4", "judgment.json"), " ");
        var phases = new Phases(Store);

        var (exit, _, err) = await Close(phases, "--judgment", "4");

        exit.Should().Be(1);
        err.Should()
            .Contain($"refused: {ReviewDir}/judgment-4/judgment.json is missing or differs from the judge receipt.");
        phases.Calls.Should().BeEmpty();
    }

    // A receipt written before judge-outputs listed only the judgment's two files can name a note the judge left in
    // its dir: close checks and files judgment.json and judgment.md, never the note.
    [Fact]
    public async Task Close_files_only_the_judgments_own_two_files()
    {
        var receipt = Judged(Store, ReviewDir, 4);
        File.WriteAllText(Path.Combine(Store, ReviewDir, "judgment-4", "notes.md"), "scratch");
        receipt["outputs"]!.AsArray().Add(new JsonObject { ["path"] = "notes.md", ["sha256"] = Sha("scratch") });
        Save((4, receipt));
        var phases = new Phases(Store);

        var (exit, _, _) = await Close(phases);

        exit.Should().Be(0);
        phases.CommitPaths.Should().Contain($"{ReviewDir}/judgment-4/judgment.json");
        phases.CommitPaths.Should().Contain($"{ReviewDir}/judgment-4/judgment.md");
        phases.CommitPaths.Should().NotContain($"{ReviewDir}/judgment-4/notes.md");
    }

    // A judgment.md that is a link would file its target (any workspace file) into the review store, even with the
    // receipt's hash, since the hash was read through the link: close refuses it before anything runs.
    [SkippableFact]
    public async Task Close_refuses_a_judge_output_that_is_a_link()
    {
        var receipt = Judged(Store, ReviewDir, 4);
        var md = Path.Combine(Store, ReviewDir, "judgment-4", "judgment.md");
        var target = Path.Combine(Store, "elsewhere.md");
        File.Move(md, target);
        try
        {
            File.CreateSymbolicLink(md, target);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Skip.If(true, $"this account cannot create a symbolic link: {e.Message}");
        }
        Save((4, receipt));
        var phases = new Phases(Store);

        var (exit, _, err) = await Close(phases);

        exit.Should().Be(1);
        err.Should().Contain($"refused: {ReviewDir}/judgment-4/judgment.md is a link, not a regular file.");
        phases.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task The_files_prepare_kept_off_main_are_listed_by_round_in_the_CLOSING_md_close_commits()
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        var phases = new Phases(Store)
        {
            KeptOnBranch =
            [
                new JsonObject
                {
                    ["path"] = $"{ReviewDir}/shot.png",
                    ["branch"] = "review/nova-5776213",
                    ["kind"] = "binary",
                    ["bytes"] = 10,
                },
            ],
        };

        var (exit, _, _) = await Close(phases);

        exit.Should().Be(0);
        phases.Closing.Should().Contain("  - shot.png (binary, round 1 at bbbbbbbbb)\n");
    }

    // close-commit refuses to write a file main does not keep. vgagent !5949945's judgment.json listed 262 issues in
    // 1.3 MB: it stays in the store, the rest is filed, and CLOSING.md says where it is.
    [Fact]
    public async Task A_judge_output_over_1_MiB_stays_in_the_store_and_CLOSING_md_says_so()
    {
        var receipt = Judged(Store, ReviewDir, 4);
        var path = Path.Combine(Store, ReviewDir, "judgment-4", "judgment.json");
        var judgment = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        judgment["issues"] = new JsonArray(new string('a', 1024 * 1024));
        File.WriteAllText(path, judgment.ToJsonString());
        receipt["outputs"]![0]!["sha256"] = Sha(judgment.ToJsonString());
        Save((4, receipt));
        var phases = new Phases(Store);

        var (exit, _, _) = await Close(phases);

        exit.Should().Be(0);
        phases
            .CommitPaths.Should()
            .Contain($"{ReviewDir}/judgment-4/judgment.md")
            .And.NotContain($"{ReviewDir}/judgment-4/judgment.json");
        phases
            .Closing.Should()
            .Contain(
                "- Kept off main (over 1 MiB, or binary), only in the judging host's store: judgment-4/judgment.json\n"
            );
    }

    // Prepare read a round from the store (its branch is not on the remote): close tells the commit, which leaves it out
    // of the parents, and CLOSING.md says so.
    [Fact]
    public async Task A_round_prepare_read_from_the_store_reaches_the_commit_and_CLOSING_md()
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        var phases = new Phases(Store) { FromStore = ["review/nova-5776213"] };

        var (exit, _, _) = await Close(phases);

        exit.Should().Be(0);
        phases.CommitFromStore.Should().Equal("review/nova-5776213");
        phases
            .Closing.Should()
            .Contain("- round 1: review/nova-5776213 at bbbbbbbbb (from the store: not on the remote)\n");
    }

    [Fact]
    public async Task The_default_judgment_is_the_only_completed_final_one_Q_C1()
    {
        var capped = Judged(Store, ReviewDir, 6);
        capped["stage"] = "capped";
        Save((4, Judged(Store, ReviewDir, 4)), (6, capped));
        var phases = new Phases(Store);

        var (exit, _, _) = await Close(phases);

        exit.Should().Be(0);
        phases.Prepared.Should().Equal(4);
    }

    [Fact]
    public async Task With_two_completed_final_judgments_close_needs_judgment_and_lists_them_Q_C1()
    {
        // Seen in manual testing: the default picked test judgment 7, and one execute would have locked the PR
        // (no re-closing).
        Save((4, Judged(Store, ReviewDir, 4)), (5, Judged(Store, ReviewDir, 5)), (7, Judged(Store, ReviewDir, 7)));
        var phases = new Phases(Store);

        var (exit, _, err) = await Close(phases);

        exit.Should().Be(1);
        err.Should()
            .Contain("refused: judgments 4, 5, 7 are completed final judgments; pass --judgment <n> to pick one.");
        phases.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_packet_that_differs_from_the_one_the_judge_read_is_refused_D_C4()
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        var packet = Path.Combine(Store, ReviewDir, "judgment-4", "inputs", "packet.json");
        var moved = JsonNode.Parse(File.ReadAllText(packet))!;
        moved["review"]!["rounds"]![0]!["tip"] = new string('e', 40);
        File.WriteAllText(packet, moved.ToJsonString());
        var phases = new Phases(Store);

        var (exit, _, err) = await Close(phases, "--judgment", "4");

        exit.Should().Be(1);
        err.Should()
            .Contain(
                $"refused: {ReviewDir}/judgment-4/inputs/packet.json is not the packet the judge read (judgment.json inputs.packetSha256)."
            );
        phases.Calls.Should().BeEmpty();
    }

    // The judge can write inputs/packet.json and judgment.json alike, so a matching pair proves nothing about
    // which PR the packet names: it must name this PR, the receipt's judgment dir and this PR's review branches.
    [Fact]
    public async Task A_packet_rewritten_to_another_PR_is_refused_before_anything_runs()
    {
        var other = new JsonArray(new JsonObject { ["branch"] = "review/nova-5790778", ["tip"] = new string('b', 40) });
        (Action<JsonObject> Forge, string Says)[] forgeries =
        [
            (
                packet => packet["identity"]!["reviewDirectory"] = "PRs/nova-5790778",
                $"the packet's review dir PRs/nova-5790778 does not hold judgment 4 ({ReviewDir}/judgment-4)."
            ),
            (packet => packet["identity"]!["prId"] = "5790778", "the packet is for PR 5790778, not 5776213."),
            (
                packet => packet["review"]!["rounds"] = other.DeepClone(),
                $"round branch review/nova-5790778 is not a review branch of {ReviewDir}."
            ),
        ];
        foreach (var (forge, says) in forgeries)
        {
            SqliteConnection.ClearAllPools();
            File.Delete(Db);
            Save((4, Judged(Store, ReviewDir, 4, forge: forge)));
            var phases = new Phases(Store);

            var (exit, _, err) = await Close(phases, "--judgment", "4");

            exit.Should().Be(1);
            err.Should().Contain($"refused: {says}");
            phases.Calls.Should().BeEmpty();
        }
    }

    // judge-inputs records the packet's sha256 in the receipt, which the judge cannot write.
    [Fact]
    public async Task A_packet_that_differs_from_the_one_judge_inputs_wrote_is_refused()
    {
        var written = Judged(Store, ReviewDir, 4);
        var packet = File.ReadAllBytes(Path.Combine(Store, ReviewDir, "judgment-4", "inputs", "packet.json"));
        written["inputs"] = new JsonObject { ["packetSha256"] = Convert.ToHexStringLower(SHA256.HashData(packet)) };
        var rewritten = Judged(Store, ReviewDir, 5, forge: packet => packet["cost"]!["totalUsd"] = 0.01m);
        rewritten["inputs"] = written["inputs"]!.DeepClone();
        Save((4, written), (5, rewritten));

        var (kept, _, _) = await Close(new Phases(Store), "--judgment", "4");
        var phases = new Phases(Store);
        var (exit, _, err) = await Close(phases, "--judgment", "5");

        kept.Should().Be(0);
        exit.Should().Be(1);
        err.Should()
            .Contain(
                $"refused: {ReviewDir}/judgment-5/inputs/packet.json is not the packet judge-inputs wrote (the receipt's inputs.packetSha256)."
            );
        phases.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData(
        "already-closed",
        "planned",
        0,
        "already closed: main mmmmmmmmm has judgment 4's CLOSING.md and every round."
    )]
    [InlineData("refused", "planned", 1, "refused: the fake refused")]
    [InlineData("ready", "refused", 1, "refused: PRs/x matches a credential pattern; nothing was committed")]
    [InlineData("ready", "planned", 0, "\"status\":\"planned\"")]
    public async Task Exit_codes_through_RunAsync(string prepare, string commit, int expected, string says)
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        var phases = new Phases(Store) { Prepare = prepare };
        phases.Commits.Enqueue(commit);

        var (exit, output, err) = await Close(phases, "--judgment", "4");

        exit.Should().Be(expected);
        (output + err).Should().Contain(says);
    }

    [Fact]
    public async Task A_close_deletes_the_round_branches_its_commit_holds_and_lists_them_in_its_JSON_line()
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        var phases = new Phases(Store);
        phases.Commits.Enqueue("closed");

        var (exit, output, _) = await Close(phases, "--judgment", "4", "--execute");

        exit.Should().Be(0);
        phases.Calls.Should().Equal("close-sweep", "close-prepare", "close-commit", "close-prune", "close-commit");
        phases.PrunedMain.Should().Be(new string('c', 40), "the close commit holds every round");
        output = output.ReplaceLineEndings("\n");
        output.Should().Contain("deleted review/nova-5776213\n");
        var json = JsonNode.Parse(output.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1])!;
        json["branches"]![0]!["status"]!.GetValue<string>().Should().Be("deleted");
    }

    [Theory]
    [InlineData(false, "would delete review/nova-5776213")]
    [InlineData(true, "deleted review/nova-5776213")]
    public async Task An_already_closed_PR_deletes_the_round_branches_left_behind(bool execute, string says)
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        var phases = new Phases(Store) { Prepare = "already-closed" };

        var (exit, output, _) = await Close(phases, ["--judgment", "4", .. execute ? new[] { "--execute" } : []]);

        exit.Should().Be(0);
        phases.PrunedMain.Should().Be(new string('m', 40), "main already holds every round");
        output.Should().Contain(says);
    }

    [Theory]
    [InlineData("failed", "review/nova-5776213 failed: the fake left it")]
    [InlineData("kept", "review/nova-5776213 kept: the fake left it")]
    [InlineData("throws", "the review branches were not deleted: close step close-prune failed (exit 1)")]
    public async Task A_review_branch_left_after_the_close_exits_7(string prune, string says)
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        var phases = new Phases(Store) { Prune = prune };
        phases.Commits.Enqueue("closed");

        var (exit, output, err) = await Close(phases, "--judgment", "4", "--execute");

        exit.Should().Be(JudgeClose.BranchesLeftExitCode, "the close landed, but GitHub still has a review branch");
        output.Should().Contain("\"status\":\"closed\"");
        err.Should().Contain(says);
    }

    // Exit 7 says a close landed with a branch left. A preview closed nothing: a branch it would keep is only printed,
    // and a prune check that could not run is an ordinary failure.
    [Theory]
    [InlineData(
        "kept",
        0,
        "review/nova-5776213 kept: the fake left it\nThe close would leave a review branch (above)."
    )]
    [InlineData("throws", 1, "could not check the review branches: close step close-prune failed (exit 1)")]
    public async Task A_preview_prints_a_branch_it_would_keep_and_fails_when_it_cannot_check(
        string prune,
        int expected,
        string says
    )
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        var phases = new Phases(Store) { Prune = prune };

        var (exit, output, err) = await Close(phases, "--judgment", "4");

        exit.Should().Be(expected);
        output.Should().Contain("\"status\":\"planned\"");
        err.ReplaceLineEndings("\n").Should().Contain(says).And.NotContain("landed");
    }

    // An already-closed PR previewed closes nothing either: a branch it would keep is printed, and it exits 0.
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, JudgeClose.BranchesLeftExitCode)]
    public async Task An_already_closed_PR_exits_7_for_a_branch_left_only_with_execute(bool execute, int expected)
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        var phases = new Phases(Store) { Prepare = "already-closed", Prune = "kept" };

        var (exit, _, err) = await Close(phases, ["--judgment", "4", .. execute ? new[] { "--execute" } : []]);

        exit.Should().Be(expected);
        err.Should().Contain("review/nova-5776213 kept: the fake left it");
    }

    // A close that filed a credential as REDACTED says where and how many, and prints none of the text it composed
    // (the CLOSING.md, the lesson first lines, what it did not file): that text holds the credential.
    [Theory]
    [InlineData("planned", true)]
    [InlineData("redacted", false)]
    public async Task A_close_that_redacted_prints_the_paths_and_counts_not_its_text(string commit, bool printsText)
    {
        const string Body = "Rotate password=FakeLessonPass99 often.";
        var lesson = ReviewdJudgeCloseTests.Lesson("nova-5776213-k", "write-now", "KnowledgeBase/system/k.md", Body);
        Save((4, Judged(Store, ReviewDir, 4, knowledge: new JsonArray(lesson))));
        var phases = new Phases(Store);
        phases.Commits.Enqueue(commit);

        var (exit, output, _) = await Close(phases, "--judgment", "4");

        exit.Should().Be(0);
        output.Contains($"body: nova-5776213-k: {Body}", StringComparison.Ordinal).Should().Be(printsText);
        output.Contains("FakeLessonPass99", StringComparison.Ordinal).Should().Be(printsText);
        var heading = phases.Closing!.Split('\n').First(l => l.StartsWith('#'));
        output.Contains(heading, StringComparison.Ordinal).Should().Be(printsText);
        output
            .Contains("redacted 2 credential-like value(s) in PRs/x/CLOSING.md", StringComparison.Ordinal)
            .Should()
            .Be(!printsText);
        var json = JsonNode.Parse(
            output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1]
        )!;
        json["notFiled"]!
            .GetValueKind()
            .Should()
            .Be(printsText ? System.Text.Json.JsonValueKind.Array : System.Text.Json.JsonValueKind.Number);
    }

    [Fact]
    public async Task A_main_that_keeps_moving_is_redone_three_times_then_exits_6_with_a_JSON_line()
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        var phases = new Phases(Store);
        foreach (var _ in Enumerable.Range(0, 3))
            phases.Commits.Enqueue("main-moved");

        var (exit, output, err) = await Close(phases, "--judgment", "4");

        exit.Should().Be(6);
        phases.Prepared.Should().Equal(4, 4, 4);
        err.Should().Contain("main kept moving; nothing was pushed. Run close again.");
        var json = JsonNode.Parse(output.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1])!;
        json["status"]!.GetValue<string>().Should().Be("main-kept-moving");
        json["tries"]!.GetValue<int>().Should().Be(3);
    }

    [Fact]
    public async Task A_main_that_moved_once_is_fetched_again_and_closed_in_process()
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        var phases = new Phases(Store);
        phases.Commits.Enqueue("main-moved");
        phases.Commits.Enqueue("closed");

        var (exit, output, err) = await Close(phases, "--judgment", "4", "--execute");

        exit.Should().Be(0);
        phases.Prepared.Should().Equal(4, 4);
        err.Should().Contain("main moved since the fetch (try 1 of 3); fetching the new main");
        output.Should().Contain("\"status\":\"closed\"");
    }

    [Fact]
    public async Task Close_prints_the_leftovers_it_swept_D_C6()
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        var phases = new Phases(Store);
        phases.Removed.Add(
            new JsonObject
            {
                ["nonce"] = "0123456789abcdef0123456789abcdef",
                ["refs"] = 2,
                ["scratch"] = true,
                ["ageMinutes"] = 125,
            }
        );

        var (exit, _, err) = await Close(phases, "--judgment", "4");

        exit.Should().Be(0);
        phases.Calls[0].Should().Be("close-sweep");
        err.Should()
            .Contain("removed a leftover close (01234567…, 125 min old): 2 private refs and its scratch directory");
    }

    [Fact]
    public async Task A_missing_database_gets_a_plain_message()
    {
        var phases = new Phases(Store);

        var (exit, _, err) = await Close(phases);

        exit.Should().Be(1);
        err.Should().Contain($"there is no database at {Db}.").And.NotContain("SQLite Error");
    }

    [Fact]
    public async Task A_wrong_repo_says_no_judgment_exists_for_that_repo_and_PR()
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        var phases = new Phases(Store);

        var (exit, _, err) = await Close(phases, "--judgment", "4", "--repo", "O365Exchange/Weve_DA/NovaClient");

        exit.Should().Be(1);
        err.Should().Contain("refused: no judgment exists for NovaClient !5776213 in this database.");
    }

    [Fact]
    public async Task The_first_line_uses_plain_plurals()
    {
        Save((4, Judged(Store, ReviewDir, 4)));

        var (_, output, _) = await Close(new Phases(Store), "--judgment", "4");

        output
            .ReplaceLineEndings("\n")
            .Split('\n')[0]
            .Should()
            .EndWith("0 knowledge, 1 improvement; 1 round of PRs/nova-5776213");
    }

    [Fact]
    public async Task A_failure_after_prepare_abandons_the_close_and_exits_1()
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        var phases = new Phases(Store) { Prepare = "ready-without-overridden" };

        var (exit, _, err) = await Close(phases, "--judgment", "4");

        exit.Should().Be(1);
        err.Should().StartWith($"{Repo} !{Pr}: ");
        phases.Calls.Should().Equal("close-sweep", "close-prepare", "close-commit");
        phases.Abandoned.Should().Be(1, "the private refs and scratch of a failed close are removed");
    }

    // A Ctrl+C just as prepare's python printed "ready" makes the prepare call throw
    // (dotnet stops waiting), and the abandon did not cover that call: 2 private refs and 101 MB of scratch stayed
    // until a sweep an hour later.
    [Fact]
    public async Task A_cancel_as_prepare_finishes_still_abandons_that_close()
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        using var cancel = new CancellationTokenSource();
        var phases = new Phases(Store) { Prepare = "ready-then-cancelled", Cancel = cancel };

        var close = () => Close(phases, cancel.Token, "--judgment", "4");

        (await close.Should().ThrowAsync<OperationCanceledException>())
            .Which.Message.Should()
            .Be("Cancelled before the commit; nothing was committed or pushed.");
        phases.Calls.Should().Equal("close-sweep", "close-prepare", "close-commit");
        phases.AbandonedNonces.Should().Equal(phases.PreparedNonces);
    }

    // A Ctrl+C after prepare answered and before the commit started was absorbed: close composed, committed and
    // pushed, then said the Ctrl+C "came during the commit". Nothing irreversible has begun there, so it cancels,
    // and the message Program prints says nothing was pushed (it used to say the push "may have landed").
    [Fact]
    public async Task A_cancel_before_the_commit_starts_commits_nothing()
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        using var cancel = new CancellationTokenSource();
        var phases = new Phases(Store) { Prepare = "ready-then-ctrl-c", Cancel = cancel };

        var close = () => Close(phases, cancel.Token, "--judgment", "4", "--execute");

        (await close.Should().ThrowAsync<OperationCanceledException>("Program turns it into exit 130"))
            .Which.Message.Should()
            .Be("Cancelled before the commit; nothing was committed or pushed.");
        phases.Calls.Should().Equal("close-sweep", "close-prepare", "close-commit");
        phases.Abandoned.Should().Be(1, "the one close-commit call is the abandon; no commit ran");
        phases.AbandonedNonces.Should().Equal(phases.PreparedNonces);
    }

    // A SIGINT that reaches only dotnet during the commit said "Cancelled. If the
    // push had started it may have landed", and python then pushed. The commit is now waited for and its real
    // outcome reported.
    [Fact]
    public async Task A_cancel_during_the_commit_waits_for_it_and_reports_the_push()
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        using var cancel = new CancellationTokenSource();
        var phases = new Phases(Store) { Cancel = cancel };
        phases.Commits.Enqueue("closed-despite-cancel");

        var (exit, output, err) = await Close(phases, cancel.Token, "--judgment", "4", "--execute");

        exit.Should().Be(0);
        output.Should().Contain("\"status\":\"closed\"");
        err.Should().NotContain("Cancelled");
        err.Should().Contain("Ctrl+C came during the commit; close waited for it to finish. What it did is below.");
        phases.AbandonedNonces.Should().Equal(phases.PreparedNonces);
    }

    // A Ctrl+C that also stops the commit's python (a terminal sends it to both) leaves the push
    // unknown, so close still ends cancelled, and only this cancel says "if the push had started it may have landed".
    [Fact]
    public async Task A_commit_the_cancel_also_stopped_still_ends_cancelled()
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        using var cancel = new CancellationTokenSource();
        var phases = new Phases(Store) { Cancel = cancel };
        phases.Commits.Enqueue("interrupted");

        var close = () => Close(phases, cancel.Token, "--judgment", "4", "--execute");

        (await close.Should().ThrowAsync<OperationCanceledException>())
            .Which.Message.Should()
            .Be(
                "Cancelled. If the push had started it may have landed; run close again (it says already closed or "
                    + "finishes the close)."
            );
    }

    // A terminal Ctrl+C as the commit starts can kill its python before python's own cleanup runs (manual testing:
    // refs and scratch left in 3 of 6 runs). The abandon runs after every try, whatever the commit did; it removes
    // only that try's nonce.
    [Fact]
    public async Task A_commit_the_cancel_killed_still_abandons_that_close()
    {
        Save((4, Judged(Store, ReviewDir, 4)));
        using var cancel = new CancellationTokenSource();
        var phases = new Phases(Store) { Cancel = cancel };
        phases.Commits.Enqueue("interrupted");

        var close = () => Close(phases, cancel.Token, "--judgment", "4", "--execute");

        await close.Should().ThrowAsync<OperationCanceledException>();
        phases.Calls.Should().Equal("close-sweep", "close-prepare", "close-commit", "close-commit");
        phases.AbandonedNonces.Should().Equal(phases.PreparedNonces);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Preview_and_execute_leave_the_store_untouched(bool execute)
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = ReviewdJudgeCloseTests.Universe.Create();
        var rounds = new JsonArray(
            new JsonObject { ["branch"] = "review/x", ["tip"] = universe.Round1 },
            new JsonObject { ["branch"] = "review/x-2e69ca4b", ["tip"] = universe.Round2 }
        );
        Save("Org/Proj/X", "1", (3, Judged(universe.Store, "PRs/x", 3, rounds, pr: "1")));
        universe.Rebaseline();
        string[] args =
        [
            "judge",
            "close",
            "--repo",
            "Org/Proj/X",
            "--pr",
            "1",
            "--db",
            Db,
            "--store",
            universe.Store,
            "--remote",
            universe.Origin,
            "--judgment",
            "3",
            .. execute ? new[] { "--execute" } : [],
        ];

        var (exit, output, err) = await Captured(() => JudgeClose.RunAsync(CliOptions.Parse(args), default, null));

        exit.Should().Be(0, err);
        output.Should().Contain(execute ? "\"status\":\"closed\"" : "\"status\":\"planned\"");
        universe.AssertClean(
            pushed: execute ? universe.Git(universe.Origin, "rev-parse", "main") : null,
            pruned: execute
        );
        universe
            .Git(universe.Origin, "for-each-ref", "--format=%(refname)", "refs/heads/review")
            .Should()
            .Be(execute ? "" : "refs/heads/review/x\nrefs/heads/review/x-2e69ca4b", "only an execute deletes them");
        if (!execute)
            universe.Git(universe.Origin, "rev-parse", "main").Should().Be(universe.Main, "a preview pushes nothing");
        else
            universe
                .Git(universe.Origin, "rev-list", "--parents", "-n1", "main")
                .Split(' ')
                .Skip(1)
                .Should()
                .Equal(universe.Main, universe.Round1, universe.Round2);
    }

    // The judge reads a round only on the remote by its remote-tracking copy, and the packet names it so (Nova !5592276:
    // origin/review/…, which close refused as no review branch). Close checks and deletes it by its name on the remote.
    [SkippableFact]
    public async Task Close_takes_a_round_the_packet_names_by_its_remote_tracking_copy()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = ReviewdJudgeCloseTests.Universe.Create();
        var rounds = new JsonArray(
            new JsonObject { ["branch"] = "origin/review/x", ["tip"] = universe.Round1 },
            new JsonObject { ["branch"] = "review/x-2e69ca4b", ["tip"] = universe.Round2 }
        );
        Save("Org/Proj/X", "1", (3, Judged(universe.Store, "PRs/x", 3, rounds, pr: "1")));
        universe.Rebaseline();
        string[] args =
        [
            "judge",
            "close",
            "--repo",
            "Org/Proj/X",
            "--pr",
            "1",
            "--db",
            Db,
            "--store",
            universe.Store,
            "--remote",
            universe.Origin,
            "--judgment",
            "3",
            "--execute",
        ];

        var (exit, output, err) = await Captured(() => JudgeClose.RunAsync(CliOptions.Parse(args), default, null));

        exit.Should().Be(0, err);
        output.Should().Contain("\"status\":\"closed\"");
        universe.Git(universe.Origin, "for-each-ref", "--format=%(refname)", "refs/heads/review").Should().BeEmpty();
        universe
            .Git(universe.Origin, "rev-list", "--parents", "-n1", "main")
            .Split(' ')
            .Skip(1)
            .Should()
            .Equal(universe.Main, universe.Round1, universe.Round2);
        universe
            .Git(universe.Origin, "show", "main:PRs/x/CLOSING.md")
            .Should()
            .Contain($"- round 1: review/x at {universe.Round1[..9]}\n");
    }

    // The judge names scopes in its repos' own case. Main holds MCQdbDEV beside mcqdbdev, as the ADO store does (they go
    // in through the index: no Windows checkout holds both), and LmDotnetTools. Through the CLI, a real prepare and a
    // push, each lesson lands at one exact git path: close reads main's entries by git path, never through a checkout
    // of main's paths, where an uppercase-only entry answers for its lowercase name and the two twins are one file.
    [SkippableFact]
    public async Task Close_files_each_lesson_at_mains_exact_git_path_beside_case_variant_folders()
    {
        Skip.If(await ReviewdSummaryReplyTests.FindPythonAsync() is not "python3", "no python3 on PATH");
        using var universe = ReviewdJudgeCloseTests.Universe.Create();
        static string Entry(string body) =>
            $"---\ntitle: E\ntags: [mcq]\nscope: X\nsourcePrs: [1]\nupdated: 2026-01-01\n---\n\n{body}\n";
        universe.CommitOnMainInIndexOnly(
            ("KnowledgeBase/LmDotnetTools/c.md", Entry("Mixed.")),
            ("KnowledgeBase/MCQdbDEV/upper-only.md", Entry("Upper only.")),
            ("KnowledgeBase/MCQdbDEV/twin.md", Entry("Upper twin.")),
            ("KnowledgeBase/mcqdbdev/twin.md", Entry("Lower twin."))
        );
        Dictionary<string, string> Blobs() =>
            universe
                .Git(universe.Origin, "ls-tree", "-r", "main", "KnowledgeBase/")
                .Split('\n')
                .Select(l => l.Split('\t'))
                .ToDictionary(e => e[1], e => e[0].Split(' ')[2], StringComparer.Ordinal);
        string OnMain(string path) => universe.Git(universe.Origin, "show", $"main:{path}");
        var before = Blobs();
        var rounds = new JsonArray(
            new JsonObject { ["branch"] = "review/x", ["tip"] = universe.Round1 },
            new JsonObject { ["branch"] = "review/x-2e69ca4b", ["tip"] = universe.Round2 }
        );
        var knowledge = new JsonArray(
            ReviewdJudgeCloseTests.Lesson("x-1-mixed", "write-now", "KnowledgeBase/lmdotnettools/new.md", op: "create"),
            ReviewdJudgeCloseTests.Lesson("x-1-upper", "write-now", "KnowledgeBase/McqDbDev/upper-only.md"),
            ReviewdJudgeCloseTests.Lesson("x-1-twin", "write-now", "KnowledgeBase/MCQdbDEV/twin.md")
        );
        Save("Org/Proj/X", "1", (3, Judged(universe.Store, "PRs/x", 3, rounds, pr: "1", knowledge: knowledge)));
        universe.Rebaseline();
        string[] args =
        [
            "judge",
            "close",
            "--repo",
            "Org/Proj/X",
            "--pr",
            "1",
            "--db",
            Db,
            "--store",
            universe.Store,
            "--remote",
            universe.Origin,
            "--judgment",
            "3",
            "--execute",
        ];

        var (exit, output, err) = await Captured(() => JudgeClose.RunAsync(CliOptions.Parse(args), default, null));

        exit.Should().Be(0, err);
        output.Should().Contain("\"notFiled\":[]");
        var after = Blobs();
        after
            .Keys.Except(before.Keys)
            .Should()
            .BeEquivalentTo(
                ["KnowledgeBase/LmDotnetTools/new.md", "KnowledgeBase/_toc.md", "KnowledgeBase/mcqdbdev/upper-only.md"],
                "no lowercase lmdotnettools/ is started"
            );
        foreach (var kept in new[] { "KnowledgeBase/MCQdbDEV/upper-only.md", "KnowledgeBase/mcqdbdev/twin.md" })
            after[kept].Should().Be(before[kept], $"{kept} is not the path any lesson names");
        OnMain("KnowledgeBase/LmDotnetTools/new.md").Should().Contain("<!-- judge-lesson x-1-mixed -->");
        OnMain("KnowledgeBase/mcqdbdev/upper-only.md")
            .Should()
            .Contain("<!-- judge-lesson x-1-upper -->")
            .And.NotContain("Upper only.", "main has no mcqdbdev/upper-only.md to append to");
        OnMain("KnowledgeBase/MCQdbDEV/twin.md")
            .Should()
            .Contain("Upper twin.")
            .And.NotContain("Lower twin.")
            .And.Contain("<!-- judge-lesson x-1-twin -->");
        OnMain("KnowledgeBase/_toc.md")
            .Should()
            .Contain("## mcqdbdev\n\n- [Title x-1-upper](mcqdbdev/upper-only.md)")
            .And.Contain("## LmDotnetTools\n\n- [Title x-1-mixed](LmDotnetTools/new.md)")
            .And.NotContain("twin.md", "an appended entry gets no new link");
        universe.AssertClean(pushed: universe.Git(universe.Origin, "rev-parse", "main"), pruned: true);
    }

    // ---- fixture

    /// <summary>Writes judgment <paramref name="n" />'s files under <paramref name="store" /> and returns its receipt.</summary>
    internal static JsonObject Judged(
        string store,
        string reviewDir,
        int n,
        JsonArray? rounds = null,
        string pr = Pr,
        Action<JsonObject>? forge = null,
        JsonArray? knowledge = null
    )
    {
        var dir = $"{reviewDir}/judgment-{n}";
        var packet = ReviewdJudgeCloseTests.Packet();
        packet["identity"]!["reviewDirectory"] = reviewDir;
        packet["identity"]!["prId"] = pr;
        if (rounds is not null)
            packet["review"]!["rounds"] = rounds;
        forge?.Invoke(packet);
        var packetText = packet.ToJsonString();
        var judgment = new JsonObject
        {
            ["stage"] = "final",
            ["verdict"] = "v",
            ["inputs"] = new JsonObject { ["packetSha256"] = Sha(packetText) },
            ["knowledge"] = knowledge ?? [],
            ["improvements"] = new JsonArray(
                new JsonObject
                {
                    ["key"] = $"process-repo/x/{n}",
                    ["category"] = "process-repo",
                    ["change"] = "Do the check.",
                    ["evidence"] = new JsonArray("thread 1/2"),
                    ["writePolicy"] = "count-only",
                }
            ),
        };
        var files = new Dictionary<string, string>
        {
            ["inputs/packet.json"] = packetText,
            ["judgment.json"] = judgment.ToJsonString(),
            ["judgment.md"] = "# Judgment\n",
        };
        foreach (var (path, text) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(store, dir, path))!);
            File.WriteAllText(Path.Combine(store, dir, path), text);
        }
        var receipt = ReviewdJudgeCloseTests.Run(1.5m);
        receipt["judgmentDir"] = dir;
        receipt["outputs"] = new JsonArray(
            new JsonObject { ["path"] = "judgment.json", ["sha256"] = Sha(files["judgment.json"]) },
            new JsonObject { ["path"] = "judgment.md", ["sha256"] = Sha(files["judgment.md"]) }
        );
        return receipt;
    }

    private static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private void Save(params (int N, JsonObject Receipt)[] receipts) => Save(Repo, Pr, receipts);

    private void Save(string repo, string pr, params (int N, JsonObject Receipt)[] receipts)
    {
        using var connection = new SqliteConnection($"Data Source={Db};Pooling=False");
        connection.Open();
        using var create = connection.CreateCommand();
        create.CommandText = "CREATE TABLE IF NOT EXISTS cache (key TEXT PRIMARY KEY, value TEXT NOT NULL)";
        create.ExecuteNonQuery();
        foreach (var (n, receipt) in receipts)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO cache (key, value) VALUES (@key, @value)";
            insert.Parameters.AddWithValue(
                "@key",
                $"reviewd/judge-run/{PrCommands.ParseRepo(repo).NormalizedKey}/{pr}/{n}"
            );
            insert.Parameters.AddWithValue("@value", receipt.ToJsonString());
            insert.ExecuteNonQuery();
        }
    }

    private Task<(int Exit, string Out, string Err)> Close(Phases phases, params string[] extra) =>
        Close(phases, default, extra);

    private Task<(int Exit, string Out, string Err)> Close(Phases phases, CancellationToken ct, params string[] extra)
    {
        var repo = extra.Contains("--repo") ? [] : new[] { "--repo", Repo };
        var options = CliOptions.Parse(["judge", "close", .. repo, "--pr", Pr, "--db", Db, "--store", Store, .. extra]);
        return Captured(() => JudgeClose.RunAsync(options, ct, phases.RunAsync));
    }

    private static async Task<(int Exit, string Out, string Err)> Captured(Func<Task<int>> run)
    {
        var (stdout, stderr) = (Console.Out, Console.Error);
        using var output = new StringWriter();
        using var error = new StringWriter();
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            var exit = await run();
            return (exit, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
    }

    /// <summary>Scripted close phases: prepare answers <see cref="Prepare" />, each commit the next of <see cref="Commits" />.</summary>
    private sealed class Phases(string store)
    {
        public List<string> Calls { get; } = [];
        public List<int> Prepared { get; } = [];
        public string Prepare { get; init; } = "ready";
        public Queue<string> Commits { get; } = new();
        public JsonArray Removed { get; } = [];
        public int Abandoned { get; private set; }
        public List<string> PreparedNonces { get; } = [];
        public List<string> AbandonedNonces { get; } = [];

        /// <summary>What prepare says main did not keep.</summary>
        public JsonArray KeptOnBranch { get; init; } = [];

        /// <summary>The round branches prepare says it read from the store.</summary>
        public JsonArray FromStore { get; init; } = [];

        /// <summary>The fromStore close handed to the last close-commit.</summary>
        public List<string>? CommitFromStore { get; private set; }

        /// <summary>What close-prune says of every round: deleted (would-delete without push), failed, kept, or throws.</summary>
        public string Prune { get; init; } = "deleted";

        /// <summary>The commit close-prune was told holds the rounds.</summary>
        public string? PrunedMain { get; private set; }

        /// <summary>The CLOSING.md close handed to the last close-commit.</summary>
        public string? Closing { get; private set; }

        /// <summary>The paths close handed to the last close-commit to file.</summary>
        public List<string>? CommitPaths { get; private set; }

        /// <summary>The user's Ctrl+C: "ready-then-cancelled" and the cancel commits fire it.</summary>
        public CancellationTokenSource? Cancel { get; init; }

        public Task<JsonObject> RunAsync(string name, JsonObject args, CancellationToken ct)
        {
            Calls.Add(name);
            var main = new string('m', 40);
            if (name == "close-commit" && args["fromStore"] is JsonArray fromStore)
                CommitFromStore = [.. fromStore.Select(b => b!.GetValue<string>())];
            if (name == "close-commit" && args["files"] is JsonArray listed)
                CommitPaths = [.. listed.Select(f => f!["path"]!.GetValue<string>())];
            if (name == "close-commit" && args["files"] is JsonArray files)
                Closing = File.ReadAllText(
                    Path.Combine(
                        store,
                        files.Single(f =>
                            f!["path"]!.GetValue<string>().EndsWith("/CLOSING.md", StringComparison.Ordinal)
                        )!["source"]!.GetValue<string>()
                    )
                );
            return Task.FromResult(
                name switch
                {
                    "close-sweep" => new JsonObject { ["status"] = "swept", ["removed"] = Removed.DeepClone() },
                    "close-prepare" => PrepareFor(args, main, ct),
                    "close-prune" => PruneFor(args),
                    "close-commit" when args["abandon"] is not null => Abandon(args),
                    "close-commit" => (Commits.Count > 0 ? Commits.Dequeue() : "planned") switch
                    {
                        // Like the local python runner: the cancel stops dotnet's wait on the step (when the step
                        // was given the cancelled token); python itself goes on and pushes.
                        "closed-despite-cancel" => CancelThen(
                            ct,
                            () =>
                                new JsonObject
                                {
                                    ["status"] = "closed",
                                    ["commit"] = new string('c', 40),
                                    ["parents"] = new JsonArray(main),
                                    ["files"] = new JsonArray(),
                                }
                        ),
                        // A terminal Ctrl+C reaches python too: the step exits 130.
                        "interrupted" => CancelThen(
                            ct,
                            () =>
                                throw new InvalidOperationException(
                                    "close step close-commit failed (exit 130): KeyboardInterrupt"
                                )
                        ),
                        "main-moved" => new JsonObject
                        {
                            ["status"] = "main-moved",
                            ["detail"] = "! [rejected] main (fetch first)",
                        },
                        "refused" => new JsonObject
                        {
                            ["status"] = "refused",
                            ["reason"] = "PRs/x matches a credential pattern; nothing was committed",
                        },
                        "redacted" => new JsonObject
                        {
                            ["status"] = "planned",
                            ["commit"] = new string('c', 40),
                            ["parents"] = new JsonArray(main),
                            ["files"] = new JsonArray(),
                            ["redacted"] = new JsonArray(
                                new JsonObject { ["path"] = "PRs/x/CLOSING.md", ["count"] = 2 }
                            ),
                        },
                        var status => new JsonObject
                        {
                            ["status"] = status,
                            ["commit"] = new string('c', 40),
                            ["parents"] = new JsonArray(main),
                            ["files"] = new JsonArray(),
                        },
                    },
                    _ => throw new InvalidOperationException($"unexpected phase {name}"),
                }
            );
        }

        private JsonObject PruneFor(JsonObject args)
        {
            PrunedMain = args["main"]!.GetValue<string>();
            if (Prune == "throws")
                throw new InvalidOperationException("close step close-prune failed (exit 1): ls-remote failed");
            var status = Prune == "deleted" && !args["push"]!.GetValue<bool>() ? "would-delete" : Prune;
            return new JsonObject
            {
                ["status"] = "pruned",
                ["branches"] = new JsonArray([
                    .. args["rounds"]!
                        .AsArray()
                        .Select(r =>
                            (JsonNode)
                                new JsonObject
                                {
                                    ["branch"] = r!["branch"]!.DeepClone(),
                                    ["status"] = status,
                                    ["reason"] = Prune == "deleted" ? null : "the fake left it",
                                }
                        ),
                ]),
            };
        }

        private JsonObject Abandon(JsonObject args)
        {
            Abandoned++;
            AbandonedNonces.Add(args["nonce"]!.GetValue<string>());
            return new JsonObject { ["status"] = "abandoned" };
        }

        private JsonObject CancelThen(CancellationToken ct, Func<JsonObject> step)
        {
            Cancel!.Cancel();
            ct.ThrowIfCancellationRequested();
            return step();
        }

        private JsonObject PrepareFor(JsonObject args, string main, CancellationToken ct)
        {
            Prepared.Add(args["judgment"]!.GetValue<int>());
            PreparedNonces.Add(args["nonce"]!.GetValue<string>());
            if (!Prepare.StartsWith("ready", StringComparison.Ordinal))
                return Prepare == "refused"
                    ? new JsonObject { ["status"] = "refused", ["reason"] = "the fake refused" }
                    : new JsonObject { ["status"] = Prepare, ["main"] = main };
            var scratch = $".scratch/reviewd-close/{args["nonce"]}";
            Directory.CreateDirectory(Path.Combine(store, scratch, "main"));
            var ready = new JsonObject
            {
                ["status"] = "ready",
                ["main"] = main,
                ["scratch"] = scratch,
                ["onMain"] = new JsonObject(),
                ["overridden"] = new JsonArray(),
                ["keptOnBranch"] = KeptOnBranch.DeepClone(),
                ["fromStore"] = FromStore.DeepClone(),
            };
            // A malformed answer makes close fail after prepare, before it commits.
            if (Prepare == "ready-without-overridden")
                ready.Remove("overridden");
            // Python printed "ready" and made its refs and scratch, then the cancel stopped dotnet's wait on it.
            if (Prepare == "ready-then-cancelled")
            {
                Cancel!.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            // The Ctrl+C lands just after dotnet read "ready".
            if (Prepare == "ready-then-ctrl-c")
                Cancel!.Cancel();
            return ready;
        }
    }
}

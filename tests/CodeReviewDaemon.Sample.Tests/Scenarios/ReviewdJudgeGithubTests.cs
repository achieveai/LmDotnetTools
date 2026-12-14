using System.Text.Json.Nodes;

namespace CodeReviewDaemon.Sample.Tests.Scenarios;

/// <summary>
///     The judge's GitHub inputs (JudgeSandbox.py): which comments are ours, the post-check compare, the digest and the
///     source store. Each runs the embedded script's functions on recorded GitHub shapes, as ReviewdJudgeTests does.
/// </summary>
public sealed class ReviewdJudgeGithubTests
{
    // LmDotnetTools #1037's verified receipt (reviewd/review-run, 2026-12-09): GitHub keys a comment by type and id, with
    // no thread id. Keyed as ADO comments (threadId, commentId), all five were dropped as not ours. A receipt file also
    // lists GitHub's empty review wrapper, which holds a comment and is none itself.
    [SkippableFact]
    public async Task GitHub_receipt_comments_are_ours_by_type_and_id_and_an_empty_review_wrapper_is_not()
    {
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no python3 on PATH");
        var found = JsonNode.Parse(
            """
            [[{"commentType": "review_comment", "commentId": 4851067836, "kind": "inline", "contentSha256": "a"}, "receipt:latest", "review/x-89f677e9"],
             [{"commentType": "review_comment", "commentId": 4851068061, "kind": "reply", "contentSha256": "b"}, "receipt:latest", "review/x-89f677e9"],
             [{"commentType": "issue_comment", "commentId": 7538941654, "kind": "summary", "contentSha256": "c"}, "receipt:latest", "review/x-89f677e9"],
             [{"commentType": "review", "commentId": 6253163927, "kind": "inline", "content": ""}, "branch:review/x-89f677e9:PRs/x/publication_receipts.json", "review/x-89f677e9"],
             [{"commentType": "issue_comment", "commentId": 7538941654, "kind": "summary", "content": "REQUEST_CHANGES"}, "branch:review/x-89f677e9:PRs/x/publication_receipts.json", "review/x-89f677e9"],
             [{"commentType": "review_comment", "commentId": "x"}, "store-HEAD:PRs/x/publication_receipts.json", "UNKNOWN"]]
            """
        )!;

        var collected = await ReviewdJudgeTests.SandboxAsync(
            python!,
            """
            (lambda lim: {"ours": list(sandbox.collect_ours(data, lim, github=True).values()), "limitations": lim,
                          "ids": sorted(sandbox.publication_ids((f[0] for f in data[:4]), github=True))})([])
            """,
            found
        );

        collected["ours"]!
            .AsArray()
            .Select(e => $"{e!["commentType"]}/{e["commentId"]} {e["kind"]} {e["sources"]!.AsArray().Count}")
            .Should()
            .Equal(
                "review_comment/4851067836 inline 1",
                "review_comment/4851068061 reply 1",
                "issue_comment/7538941654 summary 2"
            );
        collected["limitations"]!
            .AsArray()
            .Select(node => node!.GetValue<string>())
            .Should()
            .Equal(
                "store-HEAD:PRs/x/publication_receipts.json: 1 comment(s) without a commentType and commentId not counted as ours"
            );
        collected["ids"]!
            .ToJsonString()
            .Should()
            .Be(
                """[["issue_comment",7538941654],["review_comment",4851067836],["review_comment",4851068061]]""",
                "the wrapper is left out, so a receipt file and its verified record name the same comments"
            );
    }

    // GitHub drops a deleted comment instead of flagging it, as ADO does, so the post-check counts a missing id as a
    // change. An edited body, a review dismissed, a thread resolved and a new comment are changes too.
    [SkippableFact]
    public async Task GitHub_compare_reports_a_deleted_id_an_edit_a_resolve_and_a_new_comment()
    {
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no python3 on PATH");
        var discussion = Discussion();
        var changed = discussion.DeepClone();
        changed["review_comment"]!.AsArray().RemoveAt(1);
        changed["issue_comment"]![0]!["body"] = "edited summary";
        changed["review"]![1]!["state"] = "DISMISSED";
        changed["reviewThreads"]![0]!["isResolved"] = false;
        changed["issue_comment"]!
            .AsArray()
            .Add(
                new JsonObject
                {
                    ["id"] = 9,
                    ["user"] = new JsonObject { ["login"] = "bob", ["id"] = 2 },
                    ["body"] = "late",
                    ["created_at"] = "2026-12-11T00:00:00Z",
                }
            );

        var compared = await ReviewdJudgeTests.SandboxAsync(
            python!,
            "[sandbox.github_compare(sandbox.github_id_snapshot(data[0]), sandbox.github_id_snapshot(d)) for d in data]",
            new JsonArray(discussion, discussion.DeepClone(), changed)
        );

        compared[1]!.GetValue<string>().Should().Be("unchanged");
        compared[2]!["new"]!.GetValue<int>().Should().Be(1);
        compared[2]!["deleted"]!.GetValue<int>().Should().Be(1);
        compared[2]!["changed"]!.GetValue<int>().Should().Be(3);
        compared[2]!["sample"]!
            .AsArray()
            .Select(line => line!.GetValue<string>().Split(" {")[0])
            .Should()
            .Equal(
                "NEW comment issue_comment/9",
                "DELETED comment review_comment/4851067900",
                "comment issue_comment/7538941654 changed",
                "comment review/101 changed",
                "review thread T1 changed"
            );
    }

    // threads.md and packet-summary.md for a GitHub PR: each comment by type/id with its author class, a review's
    // decision or an inline comment's thread state; GitHub's empty wrapper reviews are counted, not listed; the summary
    // places each round among the PR's commits.
    [SkippableFact]
    public async Task The_GitHub_digests_class_each_comment_and_show_thread_state_and_commit_positions()
    {
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no python3 on PATH");
        var data = new JsonObject
        {
            ["discussion"] = Discussion(),
            ["found"] = JsonNode.Parse(
                """
                [[{"commentType": "review_comment", "commentId": 4851067836, "kind": "inline"}, "receipt:latest", "review/x"],
                 [{"commentType": "issue_comment", "commentId": 7538941654, "kind": "summary"}, "receipt:latest", "review/x"]]
                """
            ),
        };

        var digests = await ReviewdJudgeTests.SandboxAsync(
            python!,
            """
            (lambda ours, lim: (lambda idx: (lambda packet: {
                "unreceipted": idx[2], "manual": idx[3], "limitations": lim,
                "threads": sandbox.github_threads_md(packet, data["discussion"]),
                "summary": sandbox.packet_summary_md(packet, None)})({
                    "identity": {"provider": "github", "repository": "achieveai/LmDotnetTools", "prId": "1037",
                                 "title": "t", "author": "ann", "status": "completed", "creationDate": "c",
                                 "closedDate": "d", "sourceRef": "refs/heads/f", "targetRef": "refs/heads/main",
                                 "lastMergeSourceCommit": "h", "lastMergeCommit": "m", "workItemIds": [],
                                 "reviewDirectory": "PRs/x"},
                    "review": {"commitCount": 8, "reviewedCommits": [5], "commitsAfterReview": ["s7", "s8"],
                               "firstReviewAt": "2026-12-09T00:00:00+00:00",
                               "rounds": [{"round": 1, "branch": "review/x", "headSha": "h5", "commit": 5,
                                           "artifactCommit": "a" * 40, "artifactCommitTime": "t", "layout": {}}]},
                    "ours": {"posted": list(ours.values()), "unreceiptedRevobot": idx[2], "operatorManual": idx[3]},
                    "cost": {"label": "complete", "totalUsd": 1, "totalTokens": 2, "unknownThreads": [], "threads": []},
                    "localAvailability": {}, "limitations": []}))(
                sandbox.github_index(data["discussion"], ours,
                                     sandbox.datetime.datetime(2026, 12, 9, tzinfo=sandbox.datetime.timezone.utc), lim)))(
                sandbox.collect_ours(data["found"], [], github=True), [])
            """,
            data
        );

        digests["unreceipted"]!.AsArray().Select(e => (int)e!["commentId"]!).Should().Equal(5);
        digests["manual"]!.AsArray().Select(e => (int)e!["commentId"]!).Should().Equal(6);
        digests["limitations"]!.AsArray().Should().BeEmpty("every one of ours is on the PR");
        digests["threads"]!
            .GetValue<string>()
            .Split('\n')
            .Where(line => line.Contains(" | ", StringComparison.Ordinal) && !line.StartsWith('`'))
            .Should()
            .Equal(
                "issue_comment/5 | ours-unreceipted | - | PR | - | 2026-12-08T03:00Z | op | [Revobot] older round",
                "issue_comment/6 | operator | - | PR | - | 2026-12-08T04:00Z | op | Fixed, thanks",
                "issue_comment/7538941654 | ours | - | PR | - | 2026-12-09T03:00Z | op | REQUEST_CHANGES fix it",
                "review/101 | human | APPROVED | PR | abc12345 | 2026-12-10T03:00Z | bob | (no text)",
                "review_comment/4851067836 | ours | resolved | a.cs:3 | abcdef12 | 2026-12-09T03:00Z | op | inline finding",
                "review_comment/4851067900 | bot | resolved | a.cs:3 | - | 2026-12-09T04:00Z | ci[bot] | (reply to review_comment/4851067836) noted"
            );
        digests["threads"]!.GetValue<string>().Should().Contain("(1 COMMENTED review(s) with no text not listed");
        digests["summary"]!
            .GetValue<string>()
            .Should()
            .Contain("- Commits: 8; reviewed heads are commits [5]; 2 commit(s) after the last reviewed head.")
            .And.Contain("reviewed head h5 (commit 5 of 8)")
            .And.Contain("- Posted: review_comment/4851067836 (inline), issue_comment/7538941654 (summary)")
            .And.Contain("- Linked issues: none linked.");
    }

    // The source pool names a store after its submodule (review_common SourcePool: repo_slug(name)). The ADO stores'
    // submodules are named repos/<Repo>, but the GitHub store names LmDotnetTools's after the repository alone, so the
    // judge found no "repos-lmdotnettools.git" and measured no round.
    [SkippableFact]
    public async Task A_GitHub_source_store_is_found_by_its_submodule_name()
    {
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no python3 on PATH");
        var store = Directory.CreateTempSubdirectory("judge-gitmodules-").FullName;
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(store, ".gitmodules"),
                """
                [submodule "LmDotnetTools"]
                	path = repos/LmDotnetTools
                	url = https://github.com/achieveai/LmDotnetTools.git
                [submodule "repos/rDB"]
                	path = repos/rDB
                	url = https://github.com/achieveai/rDB.git
                """
            );

            var names = await ReviewdJudgeTests.SandboxAsync(
                python!,
                """
                (setattr(sandbox, "root", sandbox.Path(data[0])),
                 [getattr(sandbox.github_source_store(sandbox.Path("s"), r), "name", None) for r in data[1:]])[1]
                """,
                new JsonArray(store, "LmDotnetTools", "rdb", "NScript")
            );

            names.ToJsonString().Should().Be("""["lmdotnettools.git","repos-rdb.git",null]""");
        }
        finally
        {
            Directory.Delete(store, recursive: true);
        }
    }

    // A merged PR's discussion as GitHub returns it (trimmed): two of ours, an older unreceipted [Revobot] comment and
    // a manual reply by the same operator, a bot reply, a human approval and an empty wrapper review.
    private static JsonNode Discussion() =>
        JsonNode.Parse(
            """
            {"issue_comment": [
               {"id": 7538941654, "user": {"login": "op", "id": 1}, "body": "<p>REQUEST_CHANGES</p> fix it",
                "created_at": "2026-12-09T03:00:00Z", "updated_at": "2026-12-09T03:00:00Z"},
               {"id": 5, "user": {"login": "op", "id": 1}, "body": "[Revobot] older round", "created_at": "2026-12-08T03:00:00Z"},
               {"id": 6, "user": {"login": "op", "id": 1}, "body": "Fixed, thanks", "created_at": "2026-12-08T04:00:00Z"}],
             "review": [
               {"id": 100, "user": {"login": "op", "id": 1}, "body": "", "state": "COMMENTED", "submitted_at": "2026-12-09T03:00:00Z"},
               {"id": 101, "user": {"login": "bob", "id": 2}, "body": "", "state": "APPROVED", "commit_id": "abc12345ff",
                "submitted_at": "2026-12-10T03:00:00Z"}],
             "review_comment": [
               {"id": 4851067836, "user": {"login": "op", "id": 1}, "body": "inline <b>finding</b>", "path": "a.cs", "line": 3,
                "original_commit_id": "abcdef1234", "created_at": "2026-12-09T03:00:00Z", "updated_at": "2026-12-09T03:00:00Z"},
               {"id": 4851067900, "user": {"login": "ci[bot]", "id": 3, "type": "Bot"}, "body": "noted",
                "in_reply_to_id": 4851067836, "path": "a.cs", "line": 3, "created_at": "2026-12-09T04:00:00Z"}],
             "reviewThreads": [{"id": "T1", "isResolved": true, "isOutdated": false, "path": "a.cs", "line": 3,
                                "resolvedBy": "ann", "commentIds": [4851067836, 4851067900]}]}
            """
        )!;
}

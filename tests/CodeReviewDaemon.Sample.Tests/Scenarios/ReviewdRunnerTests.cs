extern alias Reviewd;

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AchieveAi.LmDotnetTools.Misc.Storage;
using AchieveAi.LmDotnetTools.Sandbox;
using CodeReviewDaemon.Sample.Agents;
using CodeReviewDaemon.Sample.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Reviewd::Reviewd.Sample;

namespace CodeReviewDaemon.Sample.Tests.Scenarios;

public sealed class ReviewdRunnerTests
{
    [Fact]
    public void Preparation_recovery_requires_a_new_session_and_no_submission_identifiers()
    {
        var attempt = JsonNode.Parse("""{"stage":"prepare-failed-before-reset","sessionId":"old"}""")!;
        ReviewRunner.CanRetryPreparation(attempt, "new").Should().BeTrue();
        ReviewRunner.CanRetryPreparation(attempt, "old").Should().BeFalse();
        foreach (
            var field in new[]
            {
                "threadId",
                "reviewInputId",
                "confirmationInputId",
                "reviewIdempotencyKey",
                "confirmationIdempotencyKey",
                "initialSend",
                "confirmationSend",
            }
        )
        {
            attempt[field] = "retained";
            ReviewRunner.CanRetryPreparation(attempt, "new").Should().BeFalse();
            attempt.AsObject().Remove(field);
        }
        attempt.AsObject().Remove("sessionId");
        ReviewRunner.CanRetryPreparation(attempt, "new").Should().BeFalse();
    }

    [Fact]
    public void Slot_release_binds_the_exact_attempt_and_never_permits_same_PR_or_session()
    {
        const string attempt =
            """{"repository":"org/project/Nova","prId":"17","workspaceId":"workspace","slot":1,"sessionId":"old"}""";
        var proof = JsonNode.Parse(attempt)!.AsObject();
        proof["schemaVersion"] = 1;
        proof["attemptDigest"] = SlotRelease.Digest(attempt);
        proof["classification"] = "failed-before-review-admission";
        proof["noAdmission"] = true;
        proof["threadQuiescent"] = true;
        proof["nativeQuiescent"] = true;
        proof["evidence"] = new JsonArray(new JsonObject());
        SlotRelease.Allows(proof, attempt, "18", "new").Should().BeTrue();
        SlotRelease.Allows(proof, attempt, "17", "new").Should().BeFalse();
        SlotRelease.Allows(proof, attempt, "18", "old").Should().BeFalse();
        SlotRelease.Allows(proof, attempt + " ", "18", "new").Should().BeFalse();
        proof["noAdmission"] = false;
        SlotRelease.Allows(proof, attempt, "18", "new").Should().BeFalse();
        var admitted = JsonNode.Parse(attempt)!.AsObject();
        admitted["stage"] = "review-completed";
        admitted["reviewInputId"] = "original-input";
        var retired = admitted.DeepClone().AsObject();
        retired["schemaVersion"] = 1;
        retired["attemptDigest"] = SlotRelease.Digest(admitted.ToJsonString());
        retired["classification"] = "operator-retired-after-reset";
        retired["recoverySessionId"] = "old";
        retired["writersRetired"] = true;
        retired["producersStopped"] = true;
        retired["threadQuiescent"] = true;
        retired["nativeQuiescent"] = true;
        retired["resetReceiptPath"] = "reset.json";
        retired["archiveManifestPath"] = "archive.json";
        retired["evidence"] = new JsonArray(new JsonObject());
        SlotRelease.Allows(retired, admitted.ToJsonString(), "18", "old").Should().BeTrue();
        SlotRelease.Allows(retired, admitted.ToJsonString(), "17", "old").Should().BeFalse();
        SlotRelease.Allows(retired, admitted.ToJsonString(), "18", "different").Should().BeFalse();
        retired["slot"] = 2;
        SlotRelease.Allows(retired, admitted.ToJsonString(), "18", "old").Should().BeFalse();
        retired["slot"] = 1;
        admitted["stage"] = "completed-verified";
        retired["attemptDigest"] = SlotRelease.Digest(admitted.ToJsonString());
        SlotRelease.Allows(retired, admitted.ToJsonString(), "18", "old").Should().BeFalse();
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("admitted")]
    [InlineData("send-pending")]
    [InlineData("changed-claim")]
    [InlineData("native-owned")]
    [InlineData("operation-running")]
    [InlineData("missing-operation")]
    [InlineData("dirty-baseline")]
    [InlineData("writers-active")]
    [InlineData("stale-proof")]
    [InlineData("unbound-receipt")]
    [InlineData("existing-certificate")]
    public async Task Never_admitted_reconciliation_atomically_releases_only_a_proven_exact_owner(string scenario)
    {
        var directory = Path.Combine(Path.GetTempPath(), "reviewd-release-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "state.db");
        var repo = PrCommands.ParseRepo("org/project/WeveNova");
        var attemptKey = "reviewd/review-attempt/" + repo.NormalizedKey + "/17";
        var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 3);
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            var attempt = new JsonObject
            {
                ["repository"] = repo.DisplayName,
                ["workspaceId"] = "workspace",
                ["sessionId"] = "session",
                ["prId"] = "17",
                ["slot"] = 3,
                ["stage"] = "prepare-pending",
                ["claimToken"] = "claim",
                ["prepareOperationId"] = "prepare",
                ["cleanupOperationId"] = "cleanup",
                ["cleanupState"] = "pending",
            };
            if (scenario == "admitted")
            {
                attempt["reviewInputId"] = "input";
            }

            if (scenario == "send-pending")
            {
                attempt["initialSend"] = "pending";
            }

            var original = attempt.ToJsonString();
            var owner = attempt.DeepClone().AsObject();
            owner["state"] = "owned";
            if (scenario == "changed-claim")
            {
                owner["claimToken"] = "new-owner";
            }

            await store.SetAsync(attemptKey, attempt);
            await store.SetAsync(ownerKey, owner);
            var native = attempt.DeepClone().AsObject();
            native["schemaVersion"] = 1;
            native["attemptDigest"] = SlotRelease.Digest(original);
            native["nativeOwnerState"] = scenario == "native-owned" ? "owned" : "released";
            native["preparedRunAbsent"] = true;
            native["poolRunAbsent"] = true;
            native["writersQuiescent"] = scenario != "writers-active";
            native["producersStopped"] = true;
            native["cleanBaselineVerified"] = scenario != "dirty-baseline";
            native["baselineSha"] = new string('a', 40);
            native["sourceHeadSha"] = new string('a', 40);
            native["checkedAt"] =
                scenario == "stale-proof" ? DateTimeOffset.UtcNow.AddMinutes(-6) : DateTimeOffset.UtcNow;
            native["operations"] = new JsonArray(
                new JsonObject
                {
                    ["operationId"] = "prepare",
                    ["status"] = scenario == "operation-running" ? "running" : "failed",
                    ["exitCode"] = 1,
                },
                new JsonObject
                {
                    ["operationId"] = scenario == "missing-operation" ? "unrelated" : "cleanup",
                    ["status"] = "failed",
                    ["exitCode"] = 1,
                }
            );
            var nativePath = Path.Combine(directory, "native.json");
            await File.WriteAllTextAsync(nativePath, native.ToJsonString());
            var proof = attempt.DeepClone().AsObject();
            proof["schemaVersion"] = 1;
            proof["attemptDigest"] = SlotRelease.Digest(original);
            proof["classification"] = "preparation-settled-native-idle";
            proof["noAdmission"] = true;
            proof["preparationSettled"] = true;
            proof["threadQuiescent"] = true;
            proof["nativeQuiescent"] = true;
            proof["operatorReason"] = "Never admitted; native baseline independently inspected.";
            proof["nativeIdleReceiptPath"] = nativePath;
            proof["evidence"] = new JsonArray(
                new JsonObject
                {
                    ["path"] = nativePath,
                    ["sha256"] = scenario == "unbound-receipt" ? "changed" : SlotRelease.Digest(native.ToJsonString()),
                }
            );
            var proofPath = Path.Combine(directory, "proof.json");
            await File.WriteAllTextAsync(proofPath, proof.ToJsonString());
            if (scenario == "existing-certificate")
            {
                await store.SetAsync(SlotRelease.Key(original), new JsonObject { ["retained"] = true });
            }

            var options = CliOptions.Parse([
                "review",
                "reconcile-slot",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--db",
                database,
                "--evidence",
                proofPath,
                "--execute",
            ]);
            var run = () => SlotRelease.RunAsync(options, CancellationToken.None);
            if (scenario == "valid")
            {
                (await run()).Should().Be(0);
                (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("released");
                (await store.GetAsync<JsonObject>(SlotRelease.Key(original))).Should().NotBeNull();
                SlotRelease.Allows(proof, original, "18", "session").Should().BeTrue();
                SlotRelease.Allows(proof, original, "17", "session").Should().BeFalse();
                SlotRelease.Allows(proof, original, "18", "other-session").Should().BeFalse();
                var next = attempt.DeepClone().AsObject();
                next["prId"] = "18";
                await SlotRelease.ClaimAsync(
                    connection,
                    ownerKey,
                    next,
                    null,
                    "reviewd/review-attempt/" + repo.NormalizedKey + "/18",
                    CancellationToken.None
                );
            }
            else
            {
                await run.Should().ThrowAsync<Exception>();
                (await store.GetAsync<JsonObject>(ownerKey))!.ToJsonString().Should().Be(owner.ToJsonString());
                var certificate = await store.GetAsync<JsonObject>(SlotRelease.Key(original));
                if (scenario == "existing-certificate")
                {
                    certificate!["retained"]!.GetValue<bool>().Should().BeTrue();
                }
                else
                {
                    certificate.Should().BeNull();
                }
            }
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT value FROM cache WHERE key=@key";
            read.Parameters.AddWithValue("@key", attemptKey);
            (await read.ExecuteScalarAsync()).Should().Be(original);
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Reset_retirement_reconciliation_releases_the_owner_and_allows_a_fresh_claim()
    {
        // Regression: an admitted review that was reset+archived used to keep its SQLite owner at
        // state="owned" (certificate only), so ClaimAsync refused every fresh PR and the slot was
        // permanently stuck. reconcile-slot must now release that owner so the slot is reusable.
        var directory = Path.Combine(Path.GetTempPath(), "reviewd-retire-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "state.db");
        var repo = PrCommands.ParseRepo("org/project/WeveNova");
        var attemptKey = "reviewd/review-attempt/" + repo.NormalizedKey + "/17";
        var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 3);
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            var attempt = new JsonObject
            {
                ["repository"] = repo.DisplayName,
                ["workspaceId"] = "workspace",
                ["sessionId"] = "session",
                ["prId"] = "17",
                ["slot"] = 3,
                ["stage"] = "review-running",
                ["claimToken"] = "claim",
                ["reviewInputId"] = "input",
                ["confirmationInputId"] = "confirm",
            };
            var original = attempt.ToJsonString();
            var owner = attempt.DeepClone().AsObject();
            owner["state"] = "owned";
            await store.SetAsync(attemptKey, attempt);
            await store.SetAsync(ownerKey, owner);

            var digest = SlotRelease.Digest(original);
            var now = DateTimeOffset.UtcNow;
            var reset = new JsonObject
            {
                ["attemptDigest"] = digest,
                ["workspaceId"] = "workspace",
                ["sessionId"] = "recovery",
                ["repository"] = repo.DisplayName,
                ["slot"] = 3,
                ["operationId"] = "reset-op",
                ["status"] = "succeeded",
                ["exitCode"] = 0,
                ["dryRun"] = false,
                ["cleanBaselineVerified"] = true,
                ["writersRetiredAt"] = now.AddMinutes(-3),
                ["startedAt"] = now.AddMinutes(-2),
                ["finishedAt"] = now.AddMinutes(-1),
            };
            var archive = new JsonObject
            {
                ["attemptDigest"] = digest,
                ["files"] = new JsonArray(new JsonObject { ["path"] = "f", ["sha256"] = "h" }),
                ["verified"] = true,
                ["finishedAt"] = now.AddMinutes(-3),
            };
            var resetPath = Path.Combine(directory, "reset.json");
            var archivePath = Path.Combine(directory, "archive.json");
            await File.WriteAllTextAsync(resetPath, reset.ToJsonString());
            await File.WriteAllTextAsync(archivePath, archive.ToJsonString());

            var proof = attempt.DeepClone().AsObject();
            proof["schemaVersion"] = 1;
            proof["attemptDigest"] = digest;
            proof["classification"] = "operator-retired-after-reset";
            proof["recoverySessionId"] = "recovery";
            proof["writersRetired"] = true;
            proof["producersStopped"] = true;
            proof["threadQuiescent"] = true;
            proof["nativeQuiescent"] = true;
            proof["operatorReason"] = "Admitted review reset and archived; owner reclaimed for reuse.";
            proof["resetReceiptPath"] = resetPath;
            proof["archiveManifestPath"] = archivePath;
            proof["evidence"] = new JsonArray(
                new JsonObject { ["path"] = resetPath, ["sha256"] = SlotRelease.Digest(reset.ToJsonString()) },
                new JsonObject { ["path"] = archivePath, ["sha256"] = SlotRelease.Digest(archive.ToJsonString()) }
            );
            var proofPath = Path.Combine(directory, "proof.json");
            await File.WriteAllTextAsync(proofPath, proof.ToJsonString());

            var options = CliOptions.Parse([
                "review",
                "reconcile-slot",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--db",
                database,
                "--evidence",
                proofPath,
                "--execute",
            ]);
            (await SlotRelease.RunAsync(options, CancellationToken.None)).Should().Be(0);

            // Owner released, certificate recorded, retained attempt byte-unchanged.
            (await store.GetAsync<JsonObject>(ownerKey))!["state"]!
                .GetValue<string>()
                .Should()
                .Be("released");
            (await store.GetAsync<JsonObject>(SlotRelease.Key(original))).Should().NotBeNull();
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT value FROM cache WHERE key=@key";
            read.Parameters.AddWithValue("@key", attemptKey);
            (await read.ExecuteScalarAsync()).Should().Be(original);

            // The released slot now accepts a fresh different-PR claim.
            var next = attempt.DeepClone().AsObject();
            next["prId"] = "18";
            await SlotRelease.ClaimAsync(
                connection,
                ownerKey,
                next,
                null,
                "reviewd/review-attempt/" + repo.NormalizedKey + "/18",
                CancellationToken.None
            );
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(503, "hierarchy_busy", 2, true)]
    // Minutes of busy under a full batch are normal and must not abort a live review.
    [InlineData(503, "hierarchy_busy", 120, true)]
    [InlineData(503, "hierarchy_busy", ReviewRunner.MaxConsecutiveBusyReads + 8, false)]
    [InlineData(503, "other", 1, false)]
    [InlineData(500, "hierarchy_busy", 1, false)]
    public async Task Hierarchy_busy_retries_are_bounded_and_require_two_new_idle_snapshots(
        int code,
        string error,
        int busyCount,
        bool succeeds
    )
    {
        var reads = 0;
        var delays = 0;
        var handler = new FakeHttpMessageHandler()
            .OnJson(HttpMethod.Get, "/run-state", """{"threadId":"thread","isInProgress":false,"currentRunId":null}""")
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/subagents", StringComparison.Ordinal),
                _ =>
                {
                    reads++;
                    return reads > 1 && reads <= busyCount + 1
                        ? new HttpResponseMessage((HttpStatusCode)code)
                        {
                            Content = new StringContent($$"""{"code":"{{error}}"}"""),
                        }
                        : Json("""{"schemaVersion":1,"nodes":[]}""");
                }
            );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        var run = () =>
            ReviewRunner.WaitAsync(
                client,
                "thread",
                null,
                _ =>
                {
                    delays++;
                    return Task.CompletedTask;
                },
                CancellationToken.None
            );
        if (succeeds)
        {
            await run();
            reads.Should().Be(busyCount + 3);
            delays.Should().Be(busyCount + 2);
        }
        else
        {
            await run.Should().ThrowAsync<HttpRequestException>();
            reads.Should().Be(error == "hierarchy_busy" && code == 503 ? ReviewRunner.MaxConsecutiveBusyReads + 2 : 2);
        }
        handler.Requests.Should().OnlyContain(r => r.Method == HttpMethod.Get);
    }

    [Fact]
    public async Task A_review_wait_gives_up_after_its_own_busy_budget()
    {
        // A review polls every PollInterval, not every second, so it passes a smaller count to keep the busy budget
        // at about ten minutes; with the 1 s count it would ride out a stuck host for fifty. The budget is time only
        // because each busy read waits one poll, so the delays are counted too.
        var reads = 0;
        var delays = 0;
        var handler = new FakeHttpMessageHandler()
            .OnJson(HttpMethod.Get, "/run-state", """{"threadId":"thread","isInProgress":false,"currentRunId":null}""")
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/subagents", StringComparison.Ordinal),
                _ =>
                {
                    reads++;
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    {
                        Content = new StringContent("""{"code":"hierarchy_busy"}"""),
                    };
                }
            );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);

        var run = () =>
            ReviewRunner.WaitAsync(
                client,
                "thread",
                null,
                _ =>
                {
                    delays++;
                    return Task.CompletedTask;
                },
                CancellationToken.None,
                maxBusyReads: ReviewRunner.ReviewBusyReads
            );

        await run.Should().ThrowAsync<HttpRequestException>();
        reads.Should().Be(ReviewRunner.ReviewBusyReads + 1);
        delays.Should().Be(ReviewRunner.ReviewBusyReads);
        (ReviewRunner.PollInterval * ReviewRunner.ReviewBusyReads).Should().Be(TimeSpan.FromMinutes(10));
    }

    [Fact]
    public async Task Successful_hierarchy_reads_reset_the_consecutive_busy_budget()
    {
        var reads = 0;
        var handler = new FakeHttpMessageHandler()
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/run-state", StringComparison.Ordinal),
                _ =>
                    Json(
                        reads < 40
                            ? """{"threadId":"thread","isInProgress":true,"currentRunId":"run"}"""
                            : """{"threadId":"thread","isInProgress":false,"currentRunId":null}"""
                    )
            )
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/subagents", StringComparison.Ordinal),
                _ =>
                {
                    reads++;
                    return reads <= 40 && reads % 2 == 0
                        ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                        {
                            Content = new StringContent("""{"code":"hierarchy_busy"}"""),
                        }
                        : Json("""{"schemaVersion":1,"nodes":[]}""");
                }
            );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        await ReviewRunner.WaitAsync(client, "thread", null, _ => Task.CompletedTask, CancellationToken.None);
        reads.Should().Be(42);
        handler.Requests.Should().OnlyContain(r => r.Method == HttpMethod.Get);
    }

    // Seen live: a review parked on AskUserQuestion took the confirmation as its answer. The host ran it, but
    // never folded the input into a run, so the input read NotStarted on an idle thread for hours and the
    // batch, its slot and its whole store waited forever. The wait reports it lost, a type the runner catches
    // to go on to confirmation and verify. One clock minute passes per poll.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_input_that_never_runs_on_an_idle_thread_is_reported_lost(bool stays)
    {
        var reads = 0;
        var handler = new FakeHttpMessageHandler()
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/status", StringComparison.Ordinal),
                _ =>
                    Json(
                        stays || reads < 5
                            ? """{"threadId":"thread","runId":null,"status":"NotStarted","response":null}"""
                            : """{"threadId":"thread","runId":"run","status":"Completed","response":null}"""
                    )
            )
            .OnJson(HttpMethod.Get, "/run-state", """{"threadId":"thread","isInProgress":false,"currentRunId":null}""")
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/subagents", StringComparison.Ordinal),
                _ =>
                {
                    reads++;
                    return Json("""{"schemaVersion":1,"nodes":[]}""");
                }
            );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        var now = DateTimeOffset.Parse("2026-10-19T08:00:00Z", CultureInfo.InvariantCulture);
        var run = () =>
            ReviewRunner.WaitAsync(
                client,
                "thread",
                "input",
                _ =>
                {
                    if (reads > 100)
                    {
                        throw new TimeoutException("Still waiting.");
                    }

                    now = now.AddMinutes(1);
                    return Task.CompletedTask;
                },
                CancellationToken.None,
                () => now
            );
        if (stays)
        {
            await run.Should().ThrowAsync<ReviewRunner.LostInputException>().WithMessage("Input input never started*");
            reads.Should().Be((int)ReviewRunner.NeverStartedGrace.TotalMinutes + 1);
        }
        else
        {
            (await run())!.Status.Should().Be("Completed");
        }
        handler.Requests.Should().OnlyContain(r => r.Method == HttpMethod.Get);
    }

    // Seen live: a grader stamped "error" beside a completed publisher. A finished child that did not succeed
    // is not a failed review, so the wait settles instead of throwing. A running child keeps the wait however
    // old its activity time looks: that time is not refreshed per turn (one read four hours "idle" while it
    // was still writing messages).
    [Theory]
    [InlineData("error", 0, true)]
    [InlineData("stopped", 0, true)]
    [InlineData("running", 240, false)]
    [InlineData("running", 0, false)]
    [InlineData("mystery", 2, true)]
    [InlineData("mystery", 0, false)]
    public async Task Terminal_descendant_stamps_settle_the_wait_but_running_ones_keep_it(
        string state,
        int idleMinutes,
        bool settles
    )
    {
        var activity = DateTimeOffset.UtcNow.AddMinutes(-idleMinutes).ToString("O");
        var failure = state == "error" ? ",\"failureCode\":\"model_error\"" : "";
        var handler = new FakeHttpMessageHandler()
            .OnJson(HttpMethod.Get, "/run-state", """{"threadId":"thread","isInProgress":false,"currentRunId":null}""")
            .OnJson(
                HttpMethod.Get,
                "/subagents?",
                $$"""{"schemaVersion":1,"nodes":[{"agentId":"publisher","threadId":"publisher-thread","parentThreadId":"thread","depth":1,"template":"reviewer","status":"completed"},{"agentId":"left","threadId":"left-thread","parentThreadId":"thread","depth":1,"template":"reviewer","status":"{{state}}","lastActivityUtc":"{{activity}}"{{failure}}}]}"""
            );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        var delays = 0;
        var run = () =>
            ReviewRunner.WaitAsync(
                client,
                "thread",
                null,
                _ => ++delays > 20 ? throw new TimeoutException("Descendant still active.") : Task.CompletedTask,
                CancellationToken.None
            );
        if (settles)
        {
            await run();
            delays.Should().Be(1);
        }
        else
        {
            await run.Should().ThrowAsync<TimeoutException>();
        }
    }

    // #956, seen live: the host left a sub-agent stamped running after its run was abandoned, and a whole round
    // waited 13 hours on it. Its last turn had finished (text, then usage) and nothing was written after. Under an
    // idle root with a final input, that child settles once its newest message is 45 minutes old: at once at 45 and
    // past it, at the next due read when it starts just short of it. Anything that could still be a working child
    // keeps the wait: a recent message, or a turn left open on a tool call (a long build writes nothing), on a tool
    // result, on a message sent to it, on a result that answers another call, or on a call whose id cannot be read.
    // A read that finds it abandoned is never reused, so confirming a settle reads it again. One clock minute
    // passes per poll, for at most 20.
    [Theory]
    [InlineData("finished", 46, null, 1, 2)]
    [InlineData("finished", 46, "Completed", 1, 2)]
    [InlineData("finished", 45, null, 1, 2)]
    [InlineData("finished", 44, null, 6, 3)]
    [InlineData("finished", 10, null, null, 1)]
    [InlineData("open-tool-call", 180, null, null, 5)]
    [InlineData("tool-result", 180, null, null, 5)]
    [InlineData("sent-to-it", 180, null, null, 5)]
    [InlineData("result-for-another-call", 180, null, null, 5)]
    [InlineData("unreadable-call-id", 180, null, null, 5)]
    public async Task A_running_child_settles_the_wait_only_once_its_finished_turn_has_gone_quiet(
        string ending,
        int quietMinutes,
        string? inputStatus,
        int? settlesAfterPolls,
        int transcriptReads
    )
    {
        var start = DateTimeOffset.Parse("2026-11-09T12:00:00Z", CultureInfo.InvariantCulture);
        var now = start;
        var handler = GhostHandler(
            rootInProgress: false,
            inputStatus,
            lastActivity: start.AddHours(-5),
            _ => Transcript(start.AddMinutes(-quietMinutes), ending)
        );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        var delays = 0;
        var run = () =>
            ReviewRunner.WaitAsync(
                client,
                "thread",
                inputStatus is null ? null : "input",
                _ =>
                {
                    if (++delays > 20)
                    {
                        throw new TimeoutException("Still waiting on the child.");
                    }

                    now = now.AddMinutes(1);
                    return Task.CompletedTask;
                },
                CancellationToken.None,
                () => now,
                probe: new AbandonedChildProbe("test")
            );

        if (settlesAfterPolls is { } polls)
        {
            await run();
            delays.Should().Be(polls, "the settle is confirmed by the next idle read");
        }
        else
        {
            await run.Should().ThrowAsync<TimeoutException>();
        }
        handler
            .CountRequests("/agents/ghost/transcript")
            .Should()
            .Be(
                transcriptReads,
                "a live child is read at most every five minutes, and not before it could be quiet enough"
            );
        handler.Requests.Should().OnlyContain(r => r.Method == HttpMethod.Get);
    }

    // A confirmation prompt that never starts must still end the wait. A ghost under the idle root settles for the
    // never-started check too, so the input is reported lost after the grace instead of being polled forever.
    [Fact]
    public async Task An_input_that_never_starts_beside_an_abandoned_child_is_reported_lost_after_the_grace()
    {
        var start = DateTimeOffset.Parse("2026-11-09T12:00:00Z", CultureInfo.InvariantCulture);
        var now = start;
        var handler = GhostHandler(
            rootInProgress: false,
            inputStatus: "NotStarted",
            lastActivity: start.AddHours(-5),
            _ => Transcript(start.AddHours(-3), "finished")
        );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        var delays = 0;
        var run = () =>
            ReviewRunner.WaitAsync(
                client,
                "thread",
                "input",
                _ =>
                {
                    if (++delays > (int)ReviewRunner.NeverStartedGrace.TotalMinutes + 10)
                    {
                        throw new TimeoutException("Still polling an input that will never start.");
                    }

                    now = now.AddMinutes(1);
                    return Task.CompletedTask;
                },
                CancellationToken.None,
                () => now,
                probe: new AbandonedChildProbe("test")
            );

        await run.Should().ThrowAsync<ReviewRunner.LostInputException>().WithMessage("Input input never started*");
        delays.Should().Be((int)ReviewRunner.NeverStartedGrace.TotalMinutes);
        handler.Requests.Should().OnlyContain(r => r.Method == HttpMethod.Get);
    }

    // A child that keeps working is never settled by the rule: here it finishes a turn every minute for 30 minutes,
    // then stops. The wait stays open until its last message is 45 minutes old, not 45 minutes after the wait began.
    [Fact]
    public async Task A_child_that_keeps_writing_holds_the_wait_until_45_minutes_after_its_last_message()
    {
        var start = DateTimeOffset.Parse("2026-11-09T12:00:00Z", CultureInfo.InvariantCulture);
        var now = start;
        var lastWrite = start.AddMinutes(30);
        var handler = GhostHandler(
            rootInProgress: false,
            inputStatus: null,
            lastActivity: start.AddHours(-5),
            _ => Transcript(now < lastWrite ? now : lastWrite, "finished")
        );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        var delays = 0;

        await ReviewRunner.WaitAsync(
            client,
            "thread",
            null,
            _ =>
            {
                if (++delays > 120)
                {
                    throw new TimeoutException("Still waiting on the child.");
                }

                now = now.AddMinutes(1);
                return Task.CompletedTask;
            },
            CancellationToken.None,
            () => now,
            probe: new AbandonedChildProbe("test")
        );

        (now - lastWrite).Should().Be(TimeSpan.FromMinutes(46), "settled at 45 quiet minutes, confirmed a poll later");
    }

    // A child judged abandoned can still be woken (a sibling messages it) before the settle is confirmed. The
    // confirming poll reads it again, sees the new message, and the wait stays open.
    [Fact]
    public async Task A_child_judged_abandoned_that_writes_again_before_confirmation_keeps_the_wait()
    {
        var start = DateTimeOffset.Parse("2026-11-09T12:00:00Z", CultureInfo.InvariantCulture);
        var now = start;
        var handler = GhostHandler(
            rootInProgress: false,
            inputStatus: null,
            lastActivity: start.AddHours(-5),
            _ =>
                now == start
                    ? Transcript(start.AddHours(-3), "finished")
                    : Transcript(start.AddMinutes(1), "open-tool-call")
        );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        var delays = 0;

        var run = () =>
            ReviewRunner.WaitAsync(
                client,
                "thread",
                null,
                _ =>
                {
                    if (++delays > 20)
                    {
                        throw new TimeoutException("Still waiting on the child.");
                    }

                    now = now.AddMinutes(1);
                    return Task.CompletedTask;
                },
                CancellationToken.None,
                () => now,
                probe: new AbandonedChildProbe("test")
            );

        await run.Should().ThrowAsync<TimeoutException>();
        handler.CountRequests("/agents/ghost/transcript").Should().BeGreaterThanOrEqualTo(2);
    }

    // The host client gives up a read after its own timeout, which surfaces as a cancellation the caller never asked
    // for. That is a failed read, not a cancelled wait: the child keeps the wait, is read again five minutes later,
    // and then settles.
    [Fact]
    public async Task A_transcript_read_that_times_out_keeps_the_wait_and_is_retried()
    {
        var start = DateTimeOffset.Parse("2026-11-09T12:00:00Z", CultureInfo.InvariantCulture);
        var now = start;
        var reads = 0;
        var handler = GhostHandler(
            rootInProgress: false,
            inputStatus: null,
            lastActivity: start.AddHours(-5),
            _ =>
                ++reads == 1
                    ? throw new TaskCanceledException(
                        "The request was canceled due to the configured HttpClient.Timeout."
                    )
                    : Transcript(start.AddHours(-3), "finished")
        );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        var delays = 0;

        await ReviewRunner.WaitAsync(
            client,
            "thread",
            null,
            _ =>
            {
                if (++delays > 20)
                {
                    throw new TimeoutException("Still waiting on the child.");
                }

                now = now.AddMinutes(1);
                return Task.CompletedTask;
            },
            CancellationToken.None,
            () => now,
            probe: new AbandonedChildProbe("test")
        );

        delays.Should().Be(6, "the failed read is retried after five minutes, and the settle confirmed a poll later");
        reads.Should().Be(3);
    }

    // The transcript read is a full message load on the host's busy store, so it is made only when nothing else can
    // still move the tree. A root still running, an input not yet final, a fresh activity stamp or another child
    // that has not settled keeps the wait without reading the child at all, even when its transcript would read as
    // abandoned. A wait given no probe (the judge and merge waits) keeps the old rule and never reads one.
    [Theory]
    [InlineData("root-running")]
    [InlineData("input-running")]
    [InlineData("recent-stamp")]
    [InlineData("unknown-sibling")]
    [InlineData("no-probe")]
    public async Task The_abandoned_child_read_is_never_made_while_anything_else_can_still_move_the_tree(string blocker)
    {
        var start = DateTimeOffset.Parse("2026-11-09T12:00:00Z", CultureInfo.InvariantCulture);
        var now = start;
        var handler = GhostHandler(
            rootInProgress: blocker == "root-running",
            blocker == "input-running" ? "InProgress" : null,
            lastActivity: blocker == "recent-stamp" ? start.AddMinutes(-5) : start.AddHours(-5),
            _ => Transcript(start.AddHours(-5), "finished"),
            unknownSibling: blocker == "unknown-sibling"
        );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        var delays = 0;

        var run = () =>
            ReviewRunner.WaitAsync(
                client,
                "thread",
                blocker == "input-running" ? "input" : null,
                _ =>
                {
                    if (++delays > 3)
                    {
                        throw new TimeoutException("Still waiting on the child.");
                    }

                    return Task.CompletedTask;
                },
                CancellationToken.None,
                () => now,
                probe: blocker == "no-probe" ? null : new AbandonedChildProbe("test")
            );

        await run.Should().ThrowAsync<TimeoutException>();
        handler.CountRequests("/transcript").Should().Be(0);
    }

    // The ghost is listed first, so a check that read before looking at every node would read it. The unknown
    // sibling carries no activity stamp: it stays unsettled, and only its status (not a recent stamp) can say so.
    private static FakeHttpMessageHandler GhostHandler(
        bool rootInProgress,
        string? inputStatus,
        DateTimeOffset lastActivity,
        Func<HttpRequestMessage, string> transcript,
        bool unknownSibling = false
    ) =>
        new FakeHttpMessageHandler()
            .OnJson(HttpMethod.Get, "/status?", $$"""{"status":"{{inputStatus}}","runId":"run","response":null}""")
            .OnJson(
                HttpMethod.Get,
                "/run-state",
                rootInProgress
                    ? """{"threadId":"thread","isInProgress":true,"currentRunId":"run"}"""
                    : """{"threadId":"thread","isInProgress":false,"currentRunId":null}"""
            )
            .OnJson(
                HttpMethod.Get,
                "/subagents?",
                $$"""{"schemaVersion":1,"nodes":[{"agentId":"publisher","threadId":"publisher-thread","parentThreadId":"thread","depth":1,"template":"reviewer","status":"completed"},{"agentId":"ghost","threadId":"subagent-x-ghost","parentThreadId":"thread","depth":1,"template":"reviewer","status":"running","lastActivityUtc":"{{lastActivity:O}}"}{{(
                    unknownSibling
                        ? """,{"agentId":"other","threadId":"subagent-x-other","parentThreadId":"thread","depth":1,"template":"reviewer","status":"mystery"}"""
                        : ""
                )}}]}"""
            )
            .On(
                request =>
                    request.RequestUri!.AbsolutePath.EndsWith("/agents/ghost/transcript", StringComparison.Ordinal),
                request => Json(transcript(request))
            );

    // A child transcript as the host's agent-transcript route returns it (reasoning already stripped), ending the
    // given way, one second apart, with its newest message at newest.
    internal static string Transcript(DateTimeOffset newest, string ending)
    {
        (string Type, string Role, string? CallId)[] rows = ending switch
        {
            "finished" =>
            [
                ("TextMessage", "User", null),
                ("ToolCallMessage", "Assistant", "call-1"),
                ("ToolCallResultMessage", "User", "call-1"),
                ("TextMessage", "Assistant", null),
                ("UsageMessage", "Assistant", null),
            ],
            "open-tool-call" =>
            [
                ("TextMessage", "User", null),
                ("ToolCallMessage", "Assistant", "call-1"),
                ("UsageMessage", "Assistant", null),
            ],
            "tool-result" =>
            [
                ("TextMessage", "User", null),
                ("ToolCallMessage", "Assistant", "call-1"),
                ("ToolCallResultMessage", "User", "call-1"),
            ],
            "sent-to-it" =>
            [
                ("TextMessage", "User", null),
                ("TextMessage", "Assistant", null),
                ("UsageMessage", "Assistant", null),
                ("AgentMessage", "User", null),
            ],
            // Equal counts, but the stored result answers a call that is not here: call-2 is still open.
            "result-for-another-call" =>
            [
                ("TextMessage", "User", null),
                ("ToolCallMessage", "Assistant", "call-2"),
                ("ToolCallResultMessage", "User", "call-1"),
                ("TextMessage", "Assistant", null),
                ("UsageMessage", "Assistant", null),
            ],
            "unreadable-call-id" =>
            [
                ("TextMessage", "User", null),
                ("ToolCallMessage", "Assistant", ""),
                ("ToolCallResultMessage", "User", ""),
                ("TextMessage", "Assistant", null),
                ("UsageMessage", "Assistant", null),
            ],
            _ => throw new ArgumentOutOfRangeException(nameof(ending), ending, null),
        };
        var array = new JsonArray();
        for (var i = 0; i < rows.Length; i++)
        {
            var payload = new JsonObject { ["role"] = rows[i].Role.ToLowerInvariant() };
            if (rows[i].CallId is { } id)
            {
                payload["tool_call_id"] = id.Length == 0 ? null : id;
            }

            array.Add(
                new JsonObject
                {
                    ["seq"] = i + 1,
                    ["messageType"] = rows[i].Type,
                    ["role"] = rows[i].Role,
                    ["timestamp"] = newest.AddSeconds(i - rows.Length + 1).ToUnixTimeMilliseconds(),
                    ["messageJson"] = payload.ToJsonString(),
                }
            );
        }
        return array.ToJsonString();
    }

    // Seen live on PR 221: the confirmation read NotStarted for four hours on an idle conversation, and the
    // batch never reached the next PR. One clock minute passes per poll.
    [Theory]
    [InlineData(false, "completed", true)]
    [InlineData(true, "completed", false)]
    [InlineData(false, "running", false)]
    public async Task An_input_that_never_starts_on_a_settled_idle_conversation_fails_after_the_grace(
        bool rootInProgress,
        string childStatus,
        bool fails
    )
    {
        var runState = rootInProgress
            ? """{"threadId":"thread","isInProgress":true,"currentRunId":"run"}"""
            : """{"threadId":"thread","isInProgress":false,"currentRunId":null}""";
        var handler = new FakeHttpMessageHandler()
            .OnJson(HttpMethod.Get, "/status?", """{"status":"NotStarted","runId":null,"response":null}""")
            .OnJson(HttpMethod.Get, "/run-state", runState)
            .OnJson(
                HttpMethod.Get,
                "/subagents?",
                $$"""{"schemaVersion":1,"nodes":[{"agentId":"child","threadId":"child-thread","parentThreadId":"thread","depth":1,"template":"reviewer","status":"{{childStatus}}"}]}"""
            );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        var now = DateTimeOffset.Parse("2026-10-19T08:00:00Z", CultureInfo.InvariantCulture);
        var delays = 0;
        var run = () =>
            ReviewRunner.WaitAsync(
                client,
                "thread",
                "input-1",
                _ =>
                {
                    if (++delays > 30)
                    {
                        throw new TimeoutException("Still waiting.");
                    }

                    now = now.AddMinutes(1);
                    return Task.CompletedTask;
                },
                CancellationToken.None,
                () => now
            );

        if (fails)
        {
            (await run.Should().ThrowAsync<InvalidOperationException>())
                .Which.Message.Should()
                .Contain("never started");
            delays.Should().Be((int)ReviewRunner.NeverStartedGrace.TotalMinutes);
        }
        else
        {
            await run.Should().ThrowAsync<TimeoutException>();
        }
    }

    [Fact]
    public async Task An_input_that_starts_inside_the_grace_completes_normally()
    {
        var reads = 0;
        var handler = new FakeHttpMessageHandler()
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/status", StringComparison.Ordinal),
                _ =>
                    ++reads < (int)ReviewRunner.NeverStartedGrace.TotalMinutes
                        ? Json("""{"status":"NotStarted","runId":null,"response":null}""")
                        : Json("""{"status":"Completed","runId":"run","response":{"text":"done"}}""")
            )
            .OnJson(HttpMethod.Get, "/run-state", """{"threadId":"thread","isInProgress":false,"currentRunId":null}""")
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        var now = DateTimeOffset.Parse("2026-10-19T08:00:00Z", CultureInfo.InvariantCulture);

        var status = await ReviewRunner.WaitAsync(
            client,
            "thread",
            "input-1",
            _ =>
            {
                now = now.AddMinutes(1);
                return Task.CompletedTask;
            },
            CancellationToken.None,
            () => now
        );

        status!.ResponseText.Should().Be("done");
    }

    [Fact]
    public async Task A_busy_root_between_two_idle_stretches_restarts_the_grace()
    {
        // Two idle NotStarted stretches of 7 polls each, split by a busy root, then completion.
        // Together they pass the 10-minute grace; each alone does not.
        var polls = 0;
        var handler = new FakeHttpMessageHandler()
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/status", StringComparison.Ordinal),
                _ =>
                    ++polls < 22
                        ? Json("""{"status":"NotStarted","runId":null,"response":null}""")
                        : Json("""{"status":"Completed","runId":"run","response":{"text":"done"}}""")
            )
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/run-state", StringComparison.Ordinal),
                _ =>
                    polls is >= 9 and <= 13
                        ? Json("""{"threadId":"thread","isInProgress":true,"currentRunId":"other"}""")
                        : Json("""{"threadId":"thread","isInProgress":false,"currentRunId":null}""")
            )
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        var now = DateTimeOffset.Parse("2026-10-19T08:00:00Z", CultureInfo.InvariantCulture);

        var status = await ReviewRunner.WaitAsync(
            client,
            "thread",
            "input-1",
            _ =>
            {
                now = now.AddMinutes(1);
                return Task.CompletedTask;
            },
            CancellationToken.None,
            () => now
        );

        status!.ResponseText.Should().Be("done");
        polls.Should().Be(23, "completion is confirmed by a second idle read");
    }

    [Fact]
    public async Task A_busy_hierarchy_between_two_idle_stretches_restarts_the_grace()
    {
        // Seven idle NotStarted polls, two hierarchy_busy polls, then idle again until completion. Counted as
        // one stretch, the second idle run would trip the 10-minute grace on its second poll.
        var polls = 0;
        var handler = new FakeHttpMessageHandler()
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/status", StringComparison.Ordinal),
                _ =>
                    ++polls < 16
                        ? Json("""{"status":"NotStarted","runId":null,"response":null}""")
                        : Json("""{"status":"Completed","runId":"run","response":{"text":"done"}}""")
            )
            .OnJson(HttpMethod.Get, "/run-state", """{"threadId":"thread","isInProgress":false,"currentRunId":null}""")
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/subagents", StringComparison.Ordinal),
                _ =>
                    polls is 8 or 9
                        ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                        {
                            Content = new StringContent("""{"code":"hierarchy_busy"}"""),
                        }
                        : Json("""{"schemaVersion":1,"nodes":[]}""")
            );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        var now = DateTimeOffset.Parse("2026-10-19T08:00:00Z", CultureInfo.InvariantCulture);

        var status = await ReviewRunner.WaitAsync(
            client,
            "thread",
            "input-1",
            _ =>
            {
                now = now.AddMinutes(1);
                return Task.CompletedTask;
            },
            CancellationToken.None,
            () => now
        );

        status!.ResponseText.Should().Be("done");
        polls.Should().Be(17, "completion is confirmed by a second idle read");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/app/CodeReviewDaemon.Sample")]
    [InlineData("dotnet /app/CodeReviewDaemon.Sample.dll")]
    public void Producer_scan_skips_exited_process_and_still_detects_later_competitor(string? competitor)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var reads = new List<string>();
        var scan = () =>
            ReviewBatch.EnsureNoDaemon(
                () => ["/proc/non-process", "/proc/11", "/proc/12"],
                path =>
                {
                    reads.Add(path);
                    if (path == "/proc/11/cmdline")
                    {
                        throw new IOException("No such process", 3);
                    }

                    return CommandLine(competitor ?? "dotnet /app/Reviewd.Sample.dll");
                }
            );
        if (competitor is not null)
        {
            scan.Should().Throw<InvalidOperationException>().WithMessage("Competing daemon producer detected.");
        }
        else
        {
            scan.Should().NotThrow();
        }

        reads.Should().Equal("/proc/11/cmdline", "/proc/12/cmdline");
    }

    // Kay9: only a process running the daemon competes, never a tool that names its folder or file. Seen live: a
    // grep over the daemon's source folder stopped every running batch.
    [Theory]
    [InlineData("grep -rn Lease samples/CodeReviewDaemon.Sample", false)]
    [InlineData("ls samples/CodeReviewDaemon.Sample", false)]
    [InlineData("git -C /repo log -- samples/CodeReviewDaemon.Sample", false)]
    [InlineData("code /x/CodeReviewDaemon.Sample.dll", false)]
    [InlineData("dotnet test tests/CodeReviewDaemon.Sample.Tests/CodeReviewDaemon.Sample.Tests.csproj", false)]
    [InlineData("dotnet /x/Reviewd.Sample.dll /x/CodeReviewDaemon.Sample.dll", false)]
    [InlineData("dotnet /x/CodeReviewDaemon.Sample.dll", true)]
    [InlineData("dotnet exec --depsfile a.json /x/CodeReviewDaemon.Sample.dll", true)]
    [InlineData("/usr/bin/dotnet exec --runtimeconfig b.dll --depsfile a.json /x/CodeReviewDaemon.Sample.dll", true)]
    [InlineData("/x/CodeReviewDaemon.Sample --serve", true)]
    public void Producer_scan_counts_only_a_process_running_the_daemon(string commandLine, bool competes)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var scan = () => ReviewBatch.EnsureNoDaemon(() => ["/proc/12"], _ => CommandLine(commandLine));
        if (competes)
        {
            scan.Should().Throw<InvalidOperationException>().WithMessage("Competing daemon producer detected.");
        }
        else
        {
            scan.Should().NotThrow();
        }
    }

    // /proc/<pid>/cmdline: each argument ends with a NUL.
    private static byte[] CommandLine(string spaced) =>
        System.Text.Encoding.UTF8.GetBytes(string.Concat(spaced.Split(' ').Select(argument => argument + "\0")));

    [Theory]
    [InlineData("Reviewd.Sample", false)]
    [InlineData("CodeReviewDaemon.Sample", true)]
    [InlineData("codereviewdaemon.sample", true)]
    [InlineData("CodeReviewDaemon.Sample.Tests", false)]
    public void Windows_producer_scan_detects_the_daemon_apphost_by_process_name(string name, bool competing)
    {
        var scan = () => ReviewBatch.EnsureNoWindowsDaemon(() => ["svchost", name]);
        if (competing)
        {
            scan.Should().Throw<InvalidOperationException>().WithMessage("Competing daemon producer detected.");
        }
        else
        {
            scan.Should().NotThrow();
        }
    }

    [Theory]
    [InlineData("file")]
    [InlineData("directory")]
    [InlineData("io")]
    [InlineData("eperm")]
    [InlineData("eacces")]
    [InlineData("default-io")]
    [InlineData("windows-path")]
    [InlineData("access")]
    [InlineData("enumeration")]
    public void Producer_scan_only_skips_missing_process_reads_and_fails_closed_otherwise(string failure)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        Exception error = failure switch
        {
            "file" => new FileNotFoundException(),
            "directory" => new DirectoryNotFoundException(),
            "eperm" => new IOException("Operation not permitted", 1),
            "eacces" => new IOException("Permission denied", 13),
            "default-io" => new IOException("Generic I/O failure"),
            "windows-path" => new IOException("Path not found", unchecked((int)0x80070003)),
            "access" => new UnauthorizedAccessException(),
            "enumeration" => new IOException("Enumeration failed", 3),
            _ => new IOException("I/O failure", 5),
        };
        var reads = 0;
        var scan = () =>
            ReviewBatch.EnsureNoDaemon(
                () => failure == "enumeration" ? throw error : new[] { "/proc/11", "/proc/12" },
                _ =>
                {
                    if (++reads == 1)
                    {
                        throw error;
                    }

                    return [];
                }
            );
        if (failure is "file" or "directory")
        {
            scan.Should().NotThrow();
            reads.Should().Be(2);
        }
        else
        {
            scan.Should().Throw<Exception>().Which.Should().BeSameAs(error);
            reads.Should().Be(failure == "enumeration" ? 0 : 1);
        }
    }

    [Fact]
    public async Task Batch_requests_are_write_once_across_connections_and_do_not_replay()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-request-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = PrThreadBindings.Connection(database))
            {
                _ = new SqliteKvStore(connection);
            }

            const string request = "{\"repositories\":{},\"lanes\":{}}";
            var digest = SlotRelease.Digest(request);
            (await ReviewBatch.ClaimAsync(database, digest, request, CancellationToken.None)).Should().BeTrue();
            (await ReviewBatch.ClaimAsync(database, digest, request, CancellationToken.None)).Should().BeFalse();
            (
                await ReviewBatch.ClaimAsync(
                    database,
                    SlotRelease.Digest(request + " "),
                    request + " ",
                    CancellationToken.None
                )
            )
                .Should()
                .BeTrue();
            (await ReviewBatch.ClaimAsync(database, digest, request, CancellationToken.None)).Should().BeFalse();
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task Batch_selection_read_reports_a_locked_or_missing_file_as_a_retry_not_an_exception()
    {
        // Live 2026-11-04: discovery replaced selection.json while the batch read it; the read threw a sharing
        // violation and the batch stopped scheduling for good. Missing and locked must both come back as a retry.
        var path = Path.Combine(Path.GetTempPath(), $"reviewd-selection-{Guid.NewGuid():N}.json");
        try
        {
            var missing = await ReviewBatch.TryReadSelectionAsync(path, CancellationToken.None);
            missing.Text.Should().BeNull();
            missing.Error.Should().NotBeNullOrEmpty();

            await File.WriteAllTextAsync(path, "{\"repositories\":{}}");
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var locked = await ReviewBatch.TryReadSelectionAsync(path, CancellationToken.None);
                locked.Text.Should().BeNull();
                locked.Error.Should().Contain("being used by another process");
            }

            var read = await ReviewBatch.TryReadSelectionAsync(path, CancellationToken.None);
            read.Text.Should().Be("{\"repositories\":{}}");
            read.Error.Should().BeNull();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("xhigh")]
    public async Task Batch_effort_is_optional_forwarded_and_bound_to_execution_scope(string? effort)
    {
        using var batch = new BatchFixture(0) { ReasoningEffort = effort };
        await batch.ExecuteAsync();
        batch.RunEfforts.Should().Equal(effort, effort, effort);
        var scope = batch.Read(batch.StateKey)!["scope"]!.AsObject();
        scope.ContainsKey("reasoningEffort").Should().Be(effort is not null);
        var recordedEffort = scope["reasoningEffort"]?.GetValue<string>();
        recordedEffort.Should().Be(effort);
        batch.Restart();
        await batch.ExecuteAsync();
        batch.Runs.Should().HaveCount(3, "same scope skips verified work");
        batch.ReasoningEffort = effort is null ? "xhigh" : "high";
        var changed = () => batch.ExecuteAsync();
        await changed.Should().ThrowAsync<InvalidOperationException>().WithMessage("*scope changed*");
        batch.Runs.Should().HaveCount(3);
    }

    [Theory]
    [InlineData("low")]
    [InlineData("medium")]
    [InlineData("high")]
    [InlineData("xhigh")]
    [InlineData("extreme")]
    [InlineData("")]
    [InlineData("XHIGH")]
    public void Review_cli_accepts_only_explicit_effort_vocabulary(string effort)
    {
        var parse = () =>
            CliOptions.Parse([
                "review",
                "run",
                "--repo",
                "org/project/Nova",
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                "fixture",
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "test",
                "--reasoning-effort",
                effort,
            ]);
        if (effort is "low" or "medium" or "high" or "xhigh")
        {
            parse().Get("reasoning-effort").Should().Be(effort);
        }
        else
        {
            parse.Should().Throw<ArgumentException>().WithMessage("*reasoning-effort must*");
        }
    }

    [Fact]
    public async Task Batch_requeues_failures_without_releasing_admitted_owners_or_stopping_siblings()
    {
        using var batch = new BatchFixture(0, 1);
        batch.PutAttempt(
            "1",
            new JsonObject
            {
                ["slot"] = 0,
                ["stage"] = "review-running",
                ["reviewInputId"] = "original",
                ["mergeSha"] = new string('b', 40),
            }
        );
        var checks = 0;
        batch.Eligibility = pr =>
        {
            var live = BatchFixture.Live(pr);
            if (pr == "1" && ++checks == 1)
            {
                live.Remove("mergeSha");
            }

            return live;
        };
        await batch.ExecuteAsync();
        batch.Runs.Should().Contain("1:resume").And.Contain("2:fresh").And.Contain("3:fresh");
        // The retried owner keeps its slot through its backoff; the others use the free slot meanwhile.
        batch.RunSlots.Should().Contain(("1", 0));
        batch.RunSlots.TakeWhile(run => run.Pr != "1").Should().NotContain(run => run.Slot == 0);
        batch.Entries().Should().OnlyContain(entry => entry["status"]!.GetValue<string>() == "verified");
    }

    [Fact]
    public async Task Batch_reviews_the_new_head_of_a_pr_this_db_already_reviewed()
    {
        using var batch = new BatchFixture(0);
        batch.PutAttempt(
            "1",
            new JsonObject
            {
                ["slot"] = 0,
                ["stage"] = "completed-verified",
                ["cleanupState"] = "released",
                ["claimToken"] = "earlier-claim",
                ["reviewedHeadSha"] = new string('9', 40),
                ["mergeSha"] = new string('9', 40),
                ["artifactCommit"] = new JsonObject { ["status"] = "committed", ["commit"] = new string('c', 40) },
            }
        );
        await batch.ExecuteAsync();
        batch.Runs.Should().Equal("1:fresh", "2:fresh", "3:fresh");
        batch.Entries().Should().OnlyContain(entry => entry["status"]!.GetValue<string>() == "verified");
    }

    [Fact]
    public async Task Batch_waits_for_a_slot_another_pr_still_owns_instead_of_burning_the_lane()
    {
        using var batch = new BatchFixture(0);
        batch.Put(
            SlotRelease.OwnerKey("workspace", PrCommands.ParseRepo("org/project/Nova").NormalizedKey, 0),
            new JsonObject
            {
                ["prId"] = "99",
                ["state"] = "owned",
                ["claimToken"] = "earlier-batch",
            }
        );
        await batch.ExecuteAsync();
        batch.Runs.Should().BeEmpty();
        batch.Entries().Should().OnlyContain(entry => entry["status"]!.GetValue<string>() == "queued");
    }

    [Fact]
    public async Task Batch_keeps_a_lane_running_past_many_prs_another_run_already_reviewed()
    {
        using var batch = new BatchFixture(0);
        batch.PutSelection(7);
        batch.OnRunAsync = () =>
            batch.Runs[^1] != "7:fresh"
                ? throw new ReviewRunner.ReviewNotAdmittedException(
                    "PR head was already reviewed by another run; skipped."
                )
                : Task.CompletedTask;
        await batch.ExecuteAsync();
        batch.Runs.Should().HaveCount(7).And.EndWith("7:fresh");
        batch.Entries().Last()["status"]!.GetValue<string>().Should().Be("verified");
    }

    [Fact]
    public async Task Batch_keeps_a_lane_running_past_prs_an_enforcing_host_will_not_let_it_replace()
    {
        // On a host that enforces access, a review whose bound conversation the host no longer lists is refused before
        // the claim, its binding kept (ReviewRunner). Those refusals say nothing about the slot, so five stale bindings
        // in a row must not hold the lane against the healthy PR behind them.
        using var batch = new BatchFixture(0);
        batch.PutSelection(6);
        batch.OnRunAsync = () =>
            batch.Runs[^1] != "6:fresh"
                ? throw new ReviewRunner.ReviewNotAdmittedException(
                    "The review host enforces access, so it answers another app's conversation like a deleted one; "
                        + "the bound conversation prior is kept and nothing was sent."
                )
                : Task.CompletedTask;

        await batch.ExecuteAsync();

        batch.Runs.Should().Equal("1:fresh", "2:fresh", "3:fresh", "4:fresh", "5:fresh", "6:fresh");
        batch.RunSlots.Should().OnlyContain(run => run.Slot == 0);
        batch
            .Entries()
            .Select(entry => entry["status"]!.GetValue<string>())
            .Should()
            .Equal("held", "held", "held", "held", "held", "verified");
    }

    [Fact]
    public async Task Batch_skips_a_held_pr_and_keeps_its_lane_running()
    {
        using var batch = new BatchFixture(0);
        batch.OnRunAsync = () =>
            batch.Runs[^1] == "1:fresh"
                ? throw new InvalidOperationException("PR is not eligible for review.")
                : Task.CompletedTask;
        await batch.ExecuteAsync();
        batch.Runs.Should().Equal("1:fresh", "2:fresh", "3:fresh");
        batch
            .Entries()
            .Select(entry => entry["status"]!.GetValue<string>())
            .Should()
            .Equal("held", "verified", "verified");
    }

    [Theory]
    [InlineData(true, 3, "quarantined")]
    [InlineData(false, 5, "held")]
    public async Task Batch_quarantines_a_pr_after_three_identical_failures_on_one_head(
        bool identical,
        int expectedRuns,
        string expectedStatus
    )
    {
        // Seen live: one PR failed setup the same way 88 times, spending a lane each pick. The same failure three
        // times on one head, each a selection apart, will not clear by retrying; a different failure still gets every
        // retry.
        using var batch = new BatchFixture(0);
        batch.PutAttempt(
            "1",
            new JsonObject
            {
                ["slot"] = 0,
                ["stage"] = "failed-released",
                ["cleanupState"] = "released",
                ["claimToken"] = "failed-claim",
            }
        );
        var failures = 0;
        batch.OnRunAsync = () =>
        {
            if (batch.Runs[^1] != "1:fresh")
            {
                return Task.CompletedTask;
            }

            batch.AdvanceSeconds((int)ReviewBatch.QuarantineSpacing.TotalSeconds);
            throw new InvalidOperationException(
                identical || ++failures % 2 == 0
                    ? $"Sandbox prepare failed (exit 1, operation {Guid.NewGuid():N}); Setup stopped with exit 2."
                    : $"Sandbox verify failed (exit 1, operation {Guid.NewGuid():N}); receipt missing."
            );
        };

        await batch.ExecuteAsync();

        batch.Runs.Count(run => run == "1:fresh").Should().Be(expectedRuns);
        batch.Entries()[0]["status"]!.GetValue<string>().Should().Be(expectedStatus);
        batch.Entries().Skip(1).Should().OnlyContain(entry => entry["status"]!.GetValue<string>() == "verified");
    }

    [Fact]
    public async Task Batch_counts_identical_failures_inside_the_spacing_once()
    {
        // A short outage fails every retry of one selection the same way. That says nothing about the PR, so it is one
        // failure, not a quarantine.
        using var batch = new BatchFixture(0);
        batch.PutAttempt(
            "1",
            new JsonObject
            {
                ["slot"] = 0,
                ["stage"] = "failed-released",
                ["cleanupState"] = "released",
                ["claimToken"] = "failed-claim",
            }
        );
        batch.OnRunAsync = () =>
            batch.Runs[^1] == "1:fresh"
                ? throw new InvalidOperationException(
                    $"Sandbox prepare failed (exit 1, operation {Guid.NewGuid():N}); gateway timed out."
                )
                : Task.CompletedTask;

        await batch.ExecuteAsync();

        batch.Runs.Count(run => run == "1:fresh").Should().Be(5);
        batch.Entries()[0]["status"]!.GetValue<string>().Should().Be("held");
        batch.Read(ReviewBatch.FailureKey(BatchFixture.Repo, "1"))!["count"]!.GetValue<int>().Should().Be(1);
    }

    [Theory]
    [InlineData("resume")]
    [InlineData("slot-not-idle")]
    [InlineData("slot-claim-lost")]
    // Cleanup's own claim checks, run for real on a claim a reset fenced: the reset, not the PR, stopped the run.
    [InlineData("cleanup-claim-check")]
    [InlineData("release-claim-check")]
    public async Task Batch_does_not_count_failures_that_say_nothing_about_the_pr(string kind)
    {
        // Seen live: a review whose input was lost re-verified on every resume, five times; only a fresh admission can
        // replace it, so quarantining it would skip a PR that would pass. A held slot fails every PR the same way, and
        // a sweep that reset the slot under a fresh run (a 503 wait outlasting the lease) says nothing about the PR.
        using var batch = new BatchFixture(0);
        batch.PutAttempt(
            "1",
            kind == "resume"
                ? new JsonObject
                {
                    ["slot"] = 0,
                    ["stage"] = "review-running",
                    ["cleanupState"] = "owned",
                    ["claimToken"] = "lost-input",
                    ["reviewInputId"] = "input-never-run",
                }
                : new JsonObject
                {
                    ["slot"] = 0,
                    ["stage"] = "failed-released",
                    ["cleanupState"] = "released",
                    ["claimToken"] = "failed-claim",
                }
        );
        batch.OnRunAsync = async () =>
        {
            if (!batch.Runs[^1].StartsWith("1:", StringComparison.Ordinal))
            {
                return;
            }

            batch.AdvanceSeconds((int)ReviewBatch.QuarantineSpacing.TotalSeconds);
            if (kind is "cleanup-claim-check" or "release-claim-check")
            {
                await FailAFencedClaimCheckAsync(kind == "release-claim-check");
            }
            throw kind switch
            {
                "resume" => new InvalidOperationException(
                    $"Sandbox verify failed (exit 1, operation {Guid.NewGuid():N})."
                ),
                "slot-claim-lost" => new ReviewRunner.SlotClaimLostException(
                    "Slot claim fresh-claim was lost while review send waited out a 503; not resent."
                ),
                _ => new ReviewRunner.SlotUnavailableException("Native slot is not idle: orphaned owner marker."),
            };
        };

        await batch.ExecuteAsync();

        batch.Runs.Should().Contain(kind == "resume" ? "1:resume" : "1:fresh");
        batch.Entries()[0]["status"]!.GetValue<string>().Should().Be("held");
        batch.Read(ReviewBatch.FailureKey(BatchFixture.Repo, "1")).Should().BeNull();
    }

    // Runs cleanup's claim check (or the release's) on an owner a reset has fenced, and lets its exception escape.
    private static async Task FailAFencedClaimCheckAsync(bool release)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        using var seed = connection.CreateCommand();
        seed.CommandText = $$"""
            CREATE TABLE cache(key TEXT PRIMARY KEY, value TEXT);
            INSERT INTO cache VALUES ('owner', '{"claimToken":"lane","state":"owned","{{SlotRelease.ResetFence}}":"reset"}');
            """;
        _ = await seed.ExecuteNonQueryAsync();
        if (release)
        {
            await SlotRelease.ReleaseAsync(connection, "owner", "lane", "attempt", [], CancellationToken.None);
        }
        else
        {
            await SlotRelease.AssertCurrentAsync(connection, "owner", "lane", CancellationToken.None);
        }
    }

    [Fact]
    public async Task Batch_counts_a_failure_that_still_holds_its_slot()
    {
        // Seen live: a prepare that timed out kept its slot each time, so it was held, freed by the reaper, picked
        // again and timed out again. Those failures count too; the pre-launch check skips the head once the slot is free.
        using var batch = new BatchFixture(0);
        batch.OnRunAsync = () =>
        {
            if (batch.Runs[^1] != "1:fresh")
            {
                return Task.CompletedTask;
            }

            batch.PutAttempt(
                "1",
                new JsonObject
                {
                    ["slot"] = 0,
                    ["stage"] = "prepare-pending",
                    ["cleanupState"] = "owned",
                    ["claimToken"] = "timed-out",
                }
            );
            throw new InvalidOperationException(
                "The sandbox gateway's execution timeout elapsed before the command completed."
            );
        };

        await batch.ExecuteAsync();

        batch.Entries()[0]["status"]!.GetValue<string>().Should().Be("held", "its slot is still owned");
        batch.Read(ReviewBatch.FailureKey(BatchFixture.Repo, "1"))!["count"]!.GetValue<int>().Should().Be(1);
    }

    [Theory]
    [InlineData('a', false)]
    [InlineData('c', true)]
    public async Task Batch_skips_a_quarantined_head_without_spending_a_lane(char failedHead, bool runs)
    {
        // The selection's head is 'a'. A quarantine recorded for head 'a' skips it; one for an older head does not.
        using var batch = new BatchFixture(0);
        batch.Put(
            ReviewBatch.FailureKey(BatchFixture.Repo, "1"),
            new JsonObject
            {
                ["head"] = new string(failedHead, 40),
                ["signature"] = "Sandbox prepare failed",
                ["count"] = ReviewBatch.QuarantineAfter,
                ["reason"] = "Sandbox prepare failed",
            }
        );

        await batch.ExecuteAsync();

        batch.Runs.Contains("1:fresh").Should().Be(runs);
        batch.Entries()[0]["status"]!.GetValue<string>().Should().Be(runs ? "verified" : "quarantined");
        // A verified review settles the PR, so its old failure history goes with it.
        (batch.Read(ReviewBatch.FailureKey(BatchFixture.Repo, "1")) is null)
            .Should()
            .Be(runs);
    }

    [Fact]
    public void Failure_signature_ignores_operation_ids_and_numbers()
    {
        ReviewBatch
            .FailureSignature(
                "Sandbox prepare failed (exit 1, operation 7ba6394395f64c58aa9636e5111d7697) at 2026-10-20T15:10:51"
            )
            .Should()
            .Be(
                ReviewBatch.FailureSignature(
                    "Sandbox prepare failed (exit 1, operation 5ad6c1a398e14dd19c4c8196527796cb) at 2026-10-21T01:02:03"
                )
            );
        ReviewBatch
            .FailureSignature("Sandbox prepare failed (exit 1)")
            .Should()
            .NotBe(ReviewBatch.FailureSignature("Sandbox verify failed (exit 1)"));
        // The output tail is cut at a fixed length, so where it starts shifts between tries; its last line does not.
        const string tail = "\n--- sandbox output tail ---\n";
        ReviewBatch
            .FailureSignature(
                "Sandbox prepare failed (exit 1)." + tail + "…N: checking 9.8s\nReviewError: Setup stopped"
            )
            .Should()
            .Be(
                ReviewBatch.FailureSignature(
                    "Sandbox prepare failed (exit 1)." + tail + "…: checking 10.2s\nReviewError: Setup stopped"
                )
            );
        ReviewBatch
            .FailureSignature("Sandbox prepare failed (exit 1)." + tail + "FileNotFoundError: receipts.json")
            .Should()
            .NotBe(
                ReviewBatch.FailureSignature("Sandbox prepare failed (exit 1)." + tail + "ReviewError: Setup stopped")
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Batch_retries_a_host_timeout_before_the_claim_instead_of_holding_the_pr(bool reviewedEarlierHead)
    {
        // The conversation lookup runs before the claim. A host timeout there leaves the attempt row as it was
        // and says nothing about the PR, yet it held nine fresh PRs for good. The row may already hold an
        // earlier head's released review, which must not turn the timeout into a hold either.
        using var batch = new BatchFixture(0);
        if (reviewedEarlierHead)
        {
            batch.PutAttempt(
                "1",
                new JsonObject
                {
                    ["slot"] = 0,
                    ["stage"] = "completed-verified",
                    ["cleanupState"] = "released",
                    ["claimToken"] = "earlier-claim",
                    ["reviewedHeadSha"] = new string('9', 40),
                    ["mergeSha"] = new string('9', 40),
                    ["artifactCommit"] = new JsonObject { ["status"] = "committed", ["commit"] = new string('c', 40) },
                }
            );
        }

        batch.OnRunAsync = () =>
            batch.Runs.Count == 1
                ? throw new TaskCanceledException(
                    "The request was canceled due to the configured HttpClient.Timeout of 30 seconds elapsing.",
                    new TimeoutException()
                )
                : Task.CompletedTask;
        await batch.ExecuteAsync();
        batch.Runs.Should().Equal("1:fresh", "2:fresh", "3:fresh", "1:fresh");
        batch.Entries().Should().OnlyContain(entry => entry["status"]!.GetValue<string>() == "verified");
    }

    [Fact]
    public async Task Batch_retries_a_pr_whose_earlier_conversation_is_still_running_instead_of_holding_it()
    {
        // A busy hierarchy read, or a child still running in an earlier conversation, defers the review before
        // the claim. That passes, yet one transient busy read held the PR for the rest of the selection.
        using var batch = new BatchFixture(0);
        batch.OnRunAsync = () =>
            batch.Runs.Count == 1
                ? throw new ReviewRunner.ReviewDeferredException(
                    "An earlier conversation for this PR is still running; retry deferred."
                )
                : Task.CompletedTask;
        await batch.ExecuteAsync();
        batch.Runs.Should().Equal("1:fresh", "2:fresh", "3:fresh", "1:fresh");
        batch.Entries().Should().OnlyContain(entry => entry["status"]!.GetValue<string>() == "verified");
    }

    [Fact]
    public async Task Batch_shutdown_drains_and_same_request_restart_skips_verified_work()
    {
        using var batch = new BatchFixture(0);
        batch.OnRun = () => batch.Cancellation.Cancel();
        await batch.ExecuteAsync();
        batch.Runs.Should().Equal("1:fresh");
        batch.Restart();
        batch.Eligibility = pr =>
        {
            batch.Cancellation.Cancel();
            return BatchFixture.Live(pr);
        };
        await batch.ExecuteAsync();
        batch.Runs.Should().Equal("1:fresh");
        batch.Restart();
        await batch.ExecuteAsync();
        batch.Runs.Should().Equal("1:fresh", "2:fresh", "3:fresh");
        batch.Entries().Should().OnlyContain(entry => entry["status"]!.GetValue<string>() == "verified");

        // A run the shutdown cancels mid-launch says nothing about the PR: it is not counted as a failure nor held for
        // it, but left launching for the restart to settle as an interrupted launch.
        using var cancelled = new BatchFixture(0);
        cancelled.OnRun = () =>
        {
            cancelled.Cancellation.Cancel();
            throw new OperationCanceledException(cancelled.Cancellation.Token);
        };
        await cancelled.ExecuteAsync();
        cancelled.Runs.Should().Equal("1:fresh");
        var entry = cancelled.Entries().Single(value => value["pr"]!.GetValue<string>() == "1");
        entry["status"]!.GetValue<string>().Should().Be("launching");
        entry["failures"]!.GetValue<int>().Should().Be(0, "a shutdown is not a failure of the PR");
    }

    [Fact]
    public async Task Batch_proc_exit_guard_allows_following_queued_admission()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var batch = new BatchFixture(0);
        var checks = 0;
        batch.CheckProducer = () =>
        {
            checks++;
            ReviewBatch.EnsureNoDaemon(
                () => ["/proc/11", "/proc/12"],
                path => path == "/proc/11/cmdline" ? throw new IOException("No such process", 3) : []
            );
        };
        await batch.ExecuteAsync();
        checks.Should().Be(4);
        batch.Runs.Should().Equal("1:fresh", "2:fresh", "3:fresh");
        batch.Entries().Should().OnlyContain(entry => entry["status"]!.GetValue<string>() == "verified");
    }

    [Fact]
    public async Task Batch_producer_watcher_failure_drains_admitted_run_without_launching_queued_work()
    {
        using var batch = new BatchFixture(0);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        batch.CheckProducer = () =>
        {
            if (++checks < 3)
            {
                return;
            }

            throw new UnauthorizedAccessException("Producer inspection unavailable");
        };
        batch.WatchDelay = token => admitted.Task.WaitAsync(token);
        batch.OnRunAsync = async () =>
        {
            using var registration = batch.SchedulingToken.Register(() => canceled.TrySetResult());
            admitted.SetResult();
            await canceled.Task;
        };
        await batch.ExecuteAsync();
        batch.Runs.Should().Equal("1:fresh");
        batch
            .Entries()
            .Select(entry => entry["status"]!.GetValue<string>())
            .Should()
            .Equal("verified", "queued", "queued");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Batch_restart_holds_unknown_preparation_only_in_its_own_lane(bool retainedAttempt)
    {
        using var batch = new BatchFixture(0, 1);
        batch.Cancellation.Cancel();
        await batch.ExecuteAsync();
        batch.Restart();
        var state = batch.Read(batch.StateKey)!.AsObject();
        state["entries"]![0]!["status"] = "launching";
        state["entries"]![0]!["slot"] = 0;
        batch.Put(batch.StateKey, state);
        if (retainedAttempt)
        {
            batch.PutAttempt("1", new JsonObject { ["slot"] = 0, ["stage"] = "prepare-pending" });
        }

        var execute = () => batch.ExecuteAsync();
        await execute();
        // Slot 0 stays held; PRs 2 and 3 both run on slot 1 rather than wait behind it.
        batch.Runs.Should().Equal("2:fresh", "3:fresh");
        batch.RunSlots.Should().OnlyContain(run => run.Slot == 1);
        batch.LiveReads.Should().Be(2);
        batch.Entries()[0]["status"]!.GetValue<string>().Should().Be("held");
        if (retainedAttempt)
        {
            var ownerKey = "reviewd/review-attempt/" + PrCommands.ParseRepo("org/project/Nova").NormalizedKey + "/1";
            var owner = batch.Read(ownerKey)!.AsObject();
            owner["repository"] = "org/project/Nova";
            owner["prId"] = "1";
            owner["workspaceId"] = "workspace";
            owner["sessionId"] = "session";
            batch.PutAttempt("1", owner);
            var original = owner.ToJsonString();
            var retirement = owner.DeepClone().AsObject();
            retirement["schemaVersion"] = 1;
            retirement["attemptDigest"] = SlotRelease.Digest(original);
            retirement["classification"] = "operator-retired-after-reset";
            retirement["recoverySessionId"] = "session";
            retirement["writersRetired"] = true;
            retirement["producersStopped"] = true;
            retirement["threadQuiescent"] = true;
            retirement["nativeQuiescent"] = true;
            retirement["resetReceiptPath"] = "reset.json";
            retirement["archiveManifestPath"] = "archive.json";
            retirement["evidence"] = new JsonArray(new JsonObject());
            batch.Put(SlotRelease.Key(original), retirement);
            batch.Restart();
            await batch.ExecuteAsync();
            batch.Runs.Should().BeEquivalentTo(["2:fresh", "3:fresh"]);
            batch.Entries()[0]["status"]!.GetValue<string>().Should().Be("retired");
            batch.Read(ownerKey)!.ToJsonString().Should().Be(original);
            batch
                .Read("reviewd/review-run/" + PrCommands.ParseRepo("org/project/Nova").NormalizedKey + "/1")
                .Should()
                .BeNull();
            retirement["attemptDigest"] = "wrong";
            batch.Put(SlotRelease.Key(original), retirement);
            batch.Restart();
            await execute
                .Should()
                .ThrowAsync<InvalidOperationException>()
                .WithMessage("*Retired batch owner lacks*certificate*");
            batch.Runs.Should().BeEquivalentTo(["2:fresh", "3:fresh"]);
        }
    }

    [Theory]
    [InlineData("fresh", "age-excluded", 0)]
    [InlineData("failed-released", "age-excluded", 0)]
    [InlineData("readmitted", "verified", 3)]
    [InlineData("admitted", "verified", 3)]
    [InlineData("prepared", "held", 0)]
    [InlineData("review-send-pending", "held", 0)]
    public async Task Batch_creation_age_excludes_only_fresh_admission_and_preserves_retained_owners(
        string scenario,
        string status,
        int runs
    )
    {
        using var batch = new BatchFixture(0) { MaxAgeHours = "72" };
        batch.SetManifestAge(JsonValue.Create(72));
        if (scenario != "fresh")
        {
            batch.PutAttempt(
                "1",
                new JsonObject
                {
                    ["slot"] = 0,
                    ["stage"] = scenario switch
                    {
                        "admitted" => "review-running",
                        "readmitted" => "failed-released",
                        _ => scenario,
                    },
                    ["cleanupState"] = scenario is "failed-released" or "readmitted" ? "released" : "owned",
                    ["claimToken"] = "token",
                    ["reviewInputId"] = scenario == "admitted" ? "original" : null,
                    ["readmittedHead"] = scenario == "readmitted" ? new string('a', 40) : null,
                    ["readmittedAt"] = scenario == "readmitted" ? batch.Now.AddHours(-1).ToString("O") : null,
                }
            );
        }

        batch.Eligibility = pr =>
        {
            var live = BatchFixture.Live(pr);
            live["createdAt"] = batch.Now.AddHours(pr == "1" ? -73 : -1).ToString("O");
            return live;
        };
        await batch.ExecuteAsync();
        batch.Entries().First()["status"]!.GetValue<string>().Should().Be(status);
        batch.Runs.Should().HaveCount(runs == 0 && (scenario is "fresh" or "failed-released") ? 2 : runs);
        if (scenario is "prepared" or "review-send-pending")
        {
            batch.Read("reviewd/review-attempt/azure-devops/org/project/nova/1")!["cleanupState"]!
                .GetValue<string>()
                .Should()
                .Be("owned");
        }

        if (scenario is "fresh" or "failed-released")
        {
            batch.Runs.Should().NotContain("1:fresh");
        }

        batch.RunAges.Should().NotContain(age => age != "72");
    }

    [Theory]
    [InlineData("pushed-recently", "verified", true)]
    [InlineData("pushed-long-ago", "age-excluded", false)]
    [InlineData("push-was-for-an-earlier-head", "age-excluded", false)]
    public async Task Batch_admits_an_old_pr_only_when_its_current_head_was_pushed_recently(
        string scenario,
        string status,
        bool runs
    )
    {
        using var batch = new BatchFixture(0) { MaxAgeHours = "72" };
        batch.SetManifestAge(JsonValue.Create(72));
        batch.Put(
            "reviewd/pr-snapshot/" + PrCommands.ParseRepo(BatchFixture.Repo).NormalizedKey,
            new JsonObject
            {
                ["1"] = new JsonObject
                {
                    ["PrId"] = "1",
                    ["HeadSha"] =
                        scenario == "push-was-for-an-earlier-head" ? new string('e', 40) : new string('a', 40),
                    ["SourceUpdatedAt"] = batch.Now.AddHours(scenario == "pushed-long-ago" ? -73 : -1).ToString("O"),
                },
            }
        );
        batch.Eligibility = pr =>
        {
            var live = BatchFixture.Live(pr);
            live["createdAt"] = batch.Now.AddHours(pr == "1" ? -500 : -1).ToString("O");
            return live;
        };
        await batch.ExecuteAsync();
        batch.Entries().First()["status"]!.GetValue<string>().Should().Be(status);
        if (runs)
        {
            batch.Runs.Should().Contain("1:fresh");
        }
        else
        {
            batch.Runs.Should().NotContain("1:fresh");
        }
    }

    [Fact]
    public async Task Batch_resumes_an_owner_whose_verification_did_not_finish()
    {
        using var batch = new BatchFixture(0);
        batch.PutAttempt(
            "1",
            new JsonObject
            {
                ["slot"] = 0,
                ["stage"] = "verify-pending",
                ["reviewInputId"] = "original",
                ["confirmationIdempotencyKey"] = "confirm",
                ["confirmationInputId"] = "confirmation",
                ["mergeSha"] = new string('b', 40),
            }
        );
        await batch.ExecuteAsync();
        batch.Runs.Should().Contain("1:resume");
        batch.Entries().Should().OnlyContain(entry => entry["status"]!.GetValue<string>() == "verified");
    }

    // "fresh": a fresh run refused before its claim (a variant run's pin reads come first), so no attempt row exists.
    [Theory]
    [InlineData("eligibility")]
    [InlineData("resume")]
    [InlineData("fresh")]
    public async Task Batch_backs_off_gateway_capacity_without_holding_the_pr(string refusedAt)
    {
        using var batch = new BatchFixture(0);
        if (refusedAt == "resume")
        {
            batch.PutAttempt(
                "1",
                new JsonObject
                {
                    ["slot"] = 0,
                    ["stage"] = "review-running",
                    ["reviewInputId"] = "original",
                    ["mergeSha"] = new string('b', 40),
                }
            );
        }

        var refusals = 0;
        void Refuse(string pr)
        {
            if (pr == "1" && ++refusals <= 7)
            {
                throw new SandboxException(SandboxErrorKind.Unavailable, "operation_concurrency_limit", 503)
                {
                    ErrorCode = "operation_concurrency_limit",
                };
            }
        }
        batch.Eligibility = pr =>
        {
            if (refusedAt == "eligibility")
            {
                Refuse(pr);
            }

            return BatchFixture.Live(pr);
        };
        if (refusedAt is "resume" or "fresh")
        {
            batch.OnRun = () => Refuse(batch.Runs[^1].Split(':')[0]);
        }
        await batch.ExecuteAsync();
        refusals.Should().Be(8);
        batch.Runs.Should().Contain(refusedAt == "resume" ? "1:resume" : "1:fresh");
        batch.Entries().Should().OnlyContain(entry => entry["status"]!.GetValue<string>() == "verified");
        batch.Entries().First()["failures"]!.GetValue<int>().Should().Be(0);
    }

    // A run's other 503 before its claim (a failed workspace restore, not the gateway's capacity limit), fresh or
    // resumed (a variant run's pin reads come first either way), is not held at once, but each one counts, so the PR
    // is held at the retry cap instead of retrying forever.
    [Theory]
    [InlineData("fresh")]
    [InlineData("resume")]
    public async Task Batch_counts_a_runs_other_gateway_503_before_its_claim_and_holds_it_at_the_cap(string run)
    {
        using var batch = new BatchFixture(0);
        if (run == "resume")
        {
            batch.PutAttempt(
                "1",
                new JsonObject
                {
                    ["slot"] = 0,
                    ["stage"] = "review-running",
                    ["reviewInputId"] = "original",
                    ["mergeSha"] = new string('b', 40),
                }
            );
        }
        var refusals = 0;
        batch.OnRun = () =>
        {
            if (batch.Runs[^1] != $"1:{run}")
            {
                return;
            }
            refusals++;
            throw new SandboxException(SandboxErrorKind.Unavailable, "workspace restore failed", 503)
            {
                ErrorCode = "workspace_restore_failed",
            };
        };

        await batch.ExecuteAsync();

        refusals.Should().Be(5, "each refusal counts toward the lane's five retries");
        var entry = batch.Entries().Single(value => value["pr"]!.GetValue<string>() == "1");
        entry["status"]!.GetValue<string>().Should().Be("held");
        entry["capacityRetries"].Should().BeNull("it never backed off as capacity");
    }

    // A commit whose response a plain 503 lost is back at verify-pending with its replay id. Each resume renews the
    // lease, so a gateway that keeps answering 503 must use up the lane's retries and hold the PR, letting the lease
    // lapse, rather than back off forever. A refusal at capacity, or a sandbox_busy refusal from a quiescing gateway,
    // still backs off without counting.
    [Theory]
    [InlineData(null, 5, "held")]
    [InlineData("operation_capacity_exhausted", 8, "verified")]
    [InlineData("sandbox_busy", 8, "verified")]
    public async Task Batch_counts_a_plain_503_on_a_lost_commit_toward_the_lane_retries(
        string? errorCode,
        int runs,
        string status
    )
    {
        using var batch = new BatchFixture(0);
        batch.PutAttempt(
            "1",
            new JsonObject
            {
                ["slot"] = 0,
                ["stage"] = "verify-pending",
                ["reviewInputId"] = "original",
                ["confirmationInputId"] = "confirmation",
                ["mergeSha"] = new string('b', 40),
                [ReviewRunner.CommitReplay] = "lost",
            }
        );
        var refusals = 0;
        batch.OnRun = () =>
        {
            if (++refusals <= 7)
            {
                throw new SandboxException(SandboxErrorKind.Unavailable, "service unavailable", 503)
                {
                    ErrorCode = errorCode,
                };
            }
        };
        await batch.ExecuteAsync();
        batch.Runs.Where(run => run.StartsWith("1:", StringComparison.Ordinal)).Should().HaveCount(runs);
        batch.Runs.Should().NotContain("1:fresh");
        batch.Entries().Single(entry => entry["pr"]!.GetValue<string>() == "1")["status"]!
            .GetValue<string>()
            .Should()
            .Be(status);
    }

    // The same lost commit once its resumed verify step has started: as the runner does, each resume records its
    // verify operation id before the 503, so the row changed and the pre-claim rule above does not decide. Only the
    // replay check decides here: a plain 503 with a lost commit pending counts, one without backs off uncounted.
    [Theory]
    [InlineData(true, null, 5, "held")]
    [InlineData(false, null, 8, "verified")]
    [InlineData(true, "operation_capacity_exhausted", 8, "verified")]
    [InlineData(true, "sandbox_busy", 8, "verified")]
    public async Task Batch_counts_a_plain_503_on_a_lost_commit_after_its_verify_step_started(
        bool lostCommit,
        string? errorCode,
        int runs,
        string status
    )
    {
        using var batch = new BatchFixture(0);
        var key = "reviewd/review-attempt/" + PrCommands.ParseRepo(BatchFixture.Repo).NormalizedKey + "/1";
        batch.PutAttempt(
            "1",
            new JsonObject
            {
                ["slot"] = 0,
                ["stage"] = "verify-pending",
                ["reviewInputId"] = "original",
                ["confirmationInputId"] = "confirmation",
                ["mergeSha"] = new string('b', 40),
                [ReviewRunner.CommitReplay] = lostCommit ? "lost" : null,
            }
        );
        var refusals = 0;
        batch.OnRun = () =>
        {
            if (++refusals > 7)
            {
                return;
            }
            var attempt = batch.Read(key)!.AsObject();
            attempt["verifyOperationId"] = $"verify-{refusals}";
            batch.Put(key, attempt);
            throw new SandboxException(SandboxErrorKind.Unavailable, "service unavailable", 503)
            {
                ErrorCode = errorCode,
            };
        };

        await batch.ExecuteAsync();

        batch.Runs.Where(run => run.StartsWith("1:", StringComparison.Ordinal)).Should().HaveCount(runs);
        batch.Runs.Should().NotContain("1:fresh");
        batch.Entries().Single(entry => entry["pr"]!.GetValue<string>() == "1")["status"]!
            .GetValue<string>()
            .Should()
            .Be(status);
    }

    [Theory]
    [InlineData("failed-released", "1:fresh")]
    [InlineData("review-running", null)]
    public async Task Batch_defers_only_a_resumed_owner_whose_prepared_merge_changed(string stage, string? run)
    {
        using var batch = new BatchFixture(0);
        batch.PutAttempt(
            "1",
            new JsonObject
            {
                ["slot"] = 0,
                ["stage"] = stage,
                ["cleanupState"] = stage == "failed-released" ? "released" : "owned",
                ["claimToken"] = "token",
                ["reviewInputId"] = stage == "review-running" ? "original" : null,
                ["mergeSha"] = new string('9', 40),
            }
        );
        await batch.ExecuteAsync();
        if (run is null)
        {
            batch.Runs.Should().NotContain(value => value.StartsWith("1:", StringComparison.Ordinal));
            batch.Entries().First()["reason"]!.GetValue<string>().Should().Contain("prepared merge");
        }
        else
        {
            batch.Runs.Should().Contain(run);
            batch.Entries().First()["status"]!.GetValue<string>().Should().Be("verified");
        }
    }

    [Theory]
    [InlineData('d', "1:fresh")]
    [InlineData('a', null)]
    public async Task Batch_admits_a_new_head_fresh_after_its_slot_was_released_mid_review(
        char attemptHead,
        string? run
    )
    {
        using var batch = new BatchFixture(0);
        // The reaper released the slot at review-completed and left the stage; its prepared merge is now stale.
        batch.PutAttempt(
            "1",
            new JsonObject
            {
                ["slot"] = 0,
                ["stage"] = "review-completed",
                ["cleanupState"] = "released",
                ["claimToken"] = "token",
                ["reviewInputId"] = "original",
                ["headSha"] = new string(attemptHead, 40),
                ["mergeSha"] = new string('9', 40),
            }
        );
        await batch.ExecuteAsync();
        if (run is null)
        {
            // The same head may already have posted, so it only resumes, and its changed merge defers it.
            batch.Runs.Should().NotContain(value => value.StartsWith("1:", StringComparison.Ordinal));
            batch.Entries().First()["reason"]!.GetValue<string>().Should().Contain("prepared merge");
        }
        else
        {
            batch.Runs.Should().Contain(run);
            batch.Entries().First()["status"]!.GetValue<string>().Should().Be("verified");
        }
    }

    // NScript #151: master moved after the review finished, and the batch deferred the resume until the PR was held
    // and its slot owned for good. A finished review now resumes on the head and merge it reviewed, after a moved
    // target branch or a new push alike; one still reviewing keeps the old rule.
    [Theory]
    [InlineData("review-completed", "merge", "verified")]
    [InlineData("review-completed", "head", "verified")]
    [InlineData("review-completed", "completed", "verified")]
    [InlineData("review-completed", "abandoned", "verified")]
    [InlineData("verify-pending", "head", "verified")]
    [InlineData("review-running", "head", "held")]
    [InlineData("review-running", "completed", "verified")]
    public async Task Batch_finishes_a_finished_review_on_what_it_reviewed_after_the_pr_moved(
        string stage,
        string moved,
        string status
    )
    {
        using var batch = new BatchFixture(0);
        batch.PutAttempt(
            "1",
            new JsonObject
            {
                ["slot"] = 0,
                ["stage"] = stage,
                ["cleanupState"] = "owned",
                ["claimToken"] = "token",
                ["reviewInputId"] = "original",
                ["confirmationIdempotencyKey"] = stage == "verify-pending" ? "confirm" : null,
                ["confirmationInputId"] = stage == "verify-pending" ? "confirmation" : null,
                ["headSha"] = new string('a', 40),
                ["mergeSha"] = new string('b', 40),
            }
        );
        batch.Eligibility = pr =>
        {
            var live = BatchFixture.Live(pr);
            live["mergeSha"] = new string('e', 40);
            if (moved == "head")
            {
                live["headSha"] = new string('d', 40);
            }
            else if (moved is "completed" or "abandoned")
            {
                live["status"] = moved;
                live["headSha"] = new string('d', 40);
                live["mergeSha"] = null;
            }

            return live;
        };
        await batch.ExecuteAsync();
        batch.Entries().First()["status"]!.GetValue<string>().Should().Be(status);
        if (status == "verified")
        {
            batch.Runs.Should().Contain("1:resume");
        }
        else
        {
            batch.Runs.Should().NotContain(value => value.StartsWith("1:", StringComparison.Ordinal));
        }
    }

    // review finish-commit sends a held commit-completed review back to verify-pending, but the batch already holds
    // that PR's entry and does not resume it: the operator runs the resume the command prints
    // (ReviewdFinishCommitTests). Once that resume has written the receipt and released the slot, the batch reconciles
    // the held entry as verified.
    [Fact]
    public async Task Batch_keeps_a_finished_commit_held_until_its_manual_resume_writes_the_receipt()
    {
        using var batch = new BatchFixture(0, 1);
        var finishing = RetainedOwner(0, 'a', "verify-pending");
        finishing["cleanupState"] = "owned";
        finishing["verifiedPublication"] = new JsonObject { ["comments"] = 1 };
        finishing["artifactCommit"] = new JsonObject { ["status"] = "committed", ["commit"] = new string('c', 40) };
        var landed = finishing.DeepClone().AsObject();
        landed["stage"] = "commit-completed";
        batch.PutAttempt("1", landed);
        await batch.ExecuteAsync();
        batch.Entries()[0]["status"]!.GetValue<string>().Should().Be("held", "a landed commit keeps its slot");

        batch.PutAttempt("1", finishing);
        await batch.ExecuteAsync();

        batch.Entries()[0]["status"]!.GetValue<string>().Should().Be("held", "the batch does not resume a held entry");
        batch.Runs.Should().NotContain(run => run.StartsWith("1:", StringComparison.Ordinal));

        var verified = finishing.DeepClone().AsObject();
        verified["stage"] = "completed-verified";
        verified["reviewedHeadSha"] = new string('a', 40);
        verified["finishedAt"] = DateTimeOffset.UtcNow;
        verified["cleanupState"] = "released";
        batch.Put($"reviewd/review-run/{PrCommands.ParseRepo(BatchFixture.Repo).NormalizedKey}/1", verified);
        batch.PutAttempt("1", verified);
        await batch.ExecuteAsync();

        batch.Entries()[0]["status"]!.GetValue<string>().Should().Be("verified", "the resume's receipt reconciles it");
        batch.Runs.Should().NotContain(run => run.StartsWith("1:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Batch_creation_age_is_rolling_forwarded_and_bound_to_immutable_scope()
    {
        using var batch = new BatchFixture(0) { MaxAgeHours = "72" };
        batch.SetManifestAge(JsonValue.Create(72));
        var created = batch.Now.AddHours(-72).ToString("O");
        batch.Eligibility = pr =>
        {
            var live = BatchFixture.Live(pr);
            live["createdAt"] = created;
            return live;
        };
        batch.OnRun = () => batch.AdvanceSeconds(1);
        await batch.ExecuteAsync();
        batch.Runs.Should().Equal("1:fresh");
        batch.RunAges.Should().Equal("72");
        batch
            .Entries()
            .Select(e => e["status"]!.GetValue<string>())
            .Should()
            .Equal("verified", "age-excluded", "age-excluded");
        batch.Read(batch.StateKey)!["scope"]!["maxAgeHours"]!.GetValue<int>().Should().Be(72);
        batch.MaxAgeHours = "24";
        var changed = () => batch.ExecuteAsync();
        await changed.Should().ThrowAsync<InvalidOperationException>().WithMessage("*exactly match*");
        batch.Runs.Should().HaveCount(1);
    }

    [Theory]
    [InlineData(null, "72")]
    [InlineData("72", null)]
    [InlineData("24", "72")]
    [InlineData("\"72\"", "72")]
    [InlineData("72.0", "72")]
    [InlineData("0", "72")]
    public async Task Batch_creation_age_requires_matching_positive_integer_manifest_policy(
        string? manifest,
        string? option
    )
    {
        using var batch = new BatchFixture(0) { MaxAgeHours = option };
        if (manifest is not null)
        {
            batch.SetManifestAge(JsonNode.Parse(manifest));
        }

        var run = () => batch.ExecuteAsync();
        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("*exactly match*");
        batch.Runs.Should().BeEmpty();
        batch.Read(batch.StateKey).Should().BeNull();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("+72")]
    [InlineData("1.5")]
    [InlineData("2147483648")]
    public void Review_cli_creation_age_requires_a_positive_integer(string value)
    {
        var parse = () => CliOptions.Parse(["pr", "pick", "--repo", "org/project/Nova", "--max-age-hours", value]);
        parse.Should().Throw<ArgumentException>().WithMessage("*positive integer*");
        CliOptions
            .Parse(["pr", "pick", "--repo", "org/project/Nova", "--max-age-hours", "072"])
            .Get("max-age-hours")
            .Should()
            .Be("72");
    }

    // #952: reviews ran in rounds. A PR picked while another review ran waited for the whole round to end, though a
    // slot was free (seen live: #946 and #951 waited 15 minutes behind AWB #127 with two slots idle).
    [Fact]
    public async Task Batch_starts_a_pr_picked_while_another_review_runs_on_the_next_tick()
    {
        using var batch = new BatchFixture(0, 1);
        batch.WatchDelay = batch.LiveTick;
        batch.PutSelection(1);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        batch.OnRunPrAsync = async pr =>
        {
            if (pr == "1")
            {
                firstStarted.SetResult();
                await release.Task;
            }
            else
            {
                secondStarted.SetResult();
            }
        };

        var schedule = batch.RunLiveAsync();
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        batch.PutSelection(2);
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        release.Task.IsCompleted.Should().BeFalse("PR 2 started while PR 1 was still running");
        release.SetResult();
        batch.Cancellation.Cancel();
        await schedule;
        batch.RunSlots.Should().Equal(("1", 0), ("2", 1));
        batch.Entries().Should().OnlyContain(entry => entry["status"]!.GetValue<string>() == "verified");
    }

    // ADMISSION-SLOW as doctor.py throttle writes it names when slow mode ends; a missing or unreadable file is none.
    [Theory]
    [InlineData("2026-12-02T23:13:02Z\t3 upstream 429/503 (dev.azure.com)\n", "2026-12-02T23:13:02Z")]
    [InlineData("2026-12-02T23:13:02+01:00\n", "2026-12-02T22:13:02Z")]
    [InlineData("garbage\t3 upstream 429/503 (dev.azure.com)\n", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Slow_mode_file_names_its_end_or_nothing(string? text, string? end)
    {
        var path = Path.Combine(Path.GetTempPath(), $"reviewd-slow-{Guid.NewGuid():N}");
        try
        {
            if (text is not null)
            {
                File.WriteAllText(path, text);
            }

            ReviewBatch
                .SlowUntil(path)
                .Should()
                .Be(end is null ? null : DateTimeOffset.Parse(end, CultureInfo.InvariantCulture));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // #952: a PR kept the slot it ran on before, and waited up to 2 hours when another PR held that slot.
    [Fact]
    public async Task Batch_starts_a_pr_on_a_free_slot_when_its_earlier_slot_is_busy()
    {
        using var batch = new BatchFixture(0, 1);
        batch.PutSelection(1);
        batch.PutAttempt(
            "1",
            new JsonObject
            {
                ["slot"] = 1,
                ["stage"] = "completed-verified",
                ["cleanupState"] = "released",
                ["claimToken"] = "earlier-claim",
                ["reviewedHeadSha"] = new string('9', 40),
                ["mergeSha"] = new string('9', 40),
                ["artifactCommit"] = new JsonObject { ["status"] = "committed", ["commit"] = new string('c', 40) },
            }
        );
        batch.Put(
            SlotRelease.OwnerKey("workspace", PrCommands.ParseRepo(BatchFixture.Repo).NormalizedKey, 1),
            new JsonObject
            {
                ["prId"] = "99",
                ["state"] = "owned",
                ["claimToken"] = "other-run",
            }
        );
        var started = batch.Now;

        await batch.ExecuteAsync();

        batch.RunSlots.Should().Equal(("1", 0));
        batch.Entries()[0]["status"]!.GetValue<string>().Should().Be("verified");
        batch.Now.Should().Be(started, "nothing waited on the busy slot");
    }

    // #952: a held slot held every PR assigned behind it for up to 2 hours.
    [Fact]
    public async Task Batch_held_slot_does_not_delay_prs_on_other_slots()
    {
        using var batch = new BatchFixture(0, 1);
        batch.PutAttempt(
            "1",
            new JsonObject
            {
                ["slot"] = 0,
                ["stage"] = "prepare-pending",
                ["cleanupState"] = "owned",
                ["claimToken"] = "unknown-outcome",
            }
        );
        var started = batch.Now;

        await batch.ExecuteAsync();

        batch.Runs.Should().Equal("2:fresh", "3:fresh");
        batch.RunSlots.Should().OnlyContain(run => run.Slot == 1);
        batch
            .Entries()
            .Select(entry => entry["status"]!.GetValue<string>())
            .Should()
            .Equal("held", "verified", "verified");
        batch.Entries()[0]["slot"]!.GetValue<int>().Should().Be(0, "the held owner still names the slot it owns");
        batch.Now.Should().Be(started, "nothing waited on the held slot");
    }

    [Fact]
    public async Task Batch_restart_resumes_a_retained_attempt_on_its_own_slot()
    {
        using var batch = new BatchFixture(0, 1);
        batch.Cancellation.Cancel();
        await batch.ExecuteAsync();
        batch.Restart();
        // The batch stopped while PR 3 ran on slot 1.
        var state = batch.Read(batch.StateKey)!.AsObject();
        state["entries"]![2]!["status"] = "launching";
        state["entries"]![2]!["slot"] = 1;
        batch.Put(batch.StateKey, state);
        batch.PutAttempt(
            "3",
            new JsonObject
            {
                ["slot"] = 1,
                ["stage"] = "review-running",
                ["claimToken"] = "running",
                ["reviewInputId"] = "original",
                ["mergeSha"] = new string('b', 40),
            }
        );

        await batch.ExecuteAsync();

        batch.Runs.Should().Contain("3:resume").And.Contain("1:fresh").And.Contain("2:fresh");
        batch.RunSlots.Should().Contain(("3", 1));
        batch.RunSlots.First(run => run.Slot == 1).Pr.Should().Be("3", "no new review takes a retained owner's slot");
        batch.Entries().Should().OnlyContain(entry => entry["status"]!.GetValue<string>() == "verified");
    }

    [Fact]
    public async Task Batch_never_admits_the_same_pr_and_head_twice_across_ticks()
    {
        using var batch = new BatchFixture(0, 1);
        batch.WatchDelay = batch.LiveTick;
        batch.PutSelection(1);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        batch.OnRunPrAsync = async pr =>
        {
            if (pr == "1")
            {
                firstStarted.TrySetResult();
                await release.Task;
            }
            else
            {
                secondStarted.TrySetResult();
            }
        };

        var schedule = batch.RunLiveAsync();
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await batch.AfterTicks(6);
        release.SetResult();
        await batch.AfterTicks(6);
        // A new selection that still holds PR 1's head re-checks it, and finds it reviewed.
        batch.PutSelection(2);
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await batch.AfterTicks(6);
        batch.Cancellation.Cancel();
        await schedule;

        batch.Runs.Should().Equal("1:fresh", "2:fresh");
    }

    [Fact]
    public async Task Batch_drops_a_queued_pr_that_left_the_selection_but_never_a_running_one()
    {
        using var batch = new BatchFixture(0);
        batch.WatchDelay = batch.LiveTick;
        batch.PutSelection(2);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        batch.OnRunPrAsync = async pr =>
        {
            if (pr == "1")
            {
                firstStarted.TrySetResult();
                await release.Task;
            }
            else if (pr == "3")
            {
                thirdStarted.TrySetResult();
            }
        };

        var schedule = batch.RunLiveAsync();
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        batch.SelectOnly("3");
        await batch.AfterTicks(6);
        batch.Entries().Select(entry => entry["pr"]!.GetValue<string>()).Should().Equal("3", "1");
        release.SetResult();
        await thirdStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await batch.AfterTicks(6);
        batch.Cancellation.Cancel();
        await schedule;

        batch.Runs.Should().Equal("1:fresh", "3:fresh");
        batch.Entries().Select(entry => entry["pr"]!.GetValue<string>()).Should().Equal("3");
    }

    // The round of the selection a pre-queue batch was running becomes the queue, so an interrupted launch there
    // still holds its slot.
    [Fact]
    public async Task Batch_adopts_the_round_of_the_current_selection_left_by_an_earlier_version()
    {
        using var batch = new BatchFixture(0, 1);
        batch.Cancellation.Cancel();
        await batch.ExecuteAsync();
        batch.Restart();
        var queue = batch.Read(batch.StateKey)!.AsObject();
        batch.Delete(batch.StateKey);
        var entries = queue["entries"]!.AsArray();
        for (var index = 0; index < entries.Count; index++)
        {
            entries[index]!["slot"] = index % 2;
        }

        entries[0]!["status"] = "launching";
        batch.Put(
            batch.RoundKey,
            new JsonObject
            {
                ["schemaVersion"] = 1,
                ["scope"] = queue["scope"]!.DeepClone(),
                ["entries"] = entries.DeepClone(),
            }
        );

        await batch.ExecuteAsync();

        batch.Runs.Should().Equal("2:fresh", "3:fresh");
        batch.RunSlots.Should().OnlyContain(run => run.Slot == 1);
        batch.Entries()[0]["reason"]!.GetValue<string>().Should().StartWith("Interrupted launch");
    }

    // Only the round of this selection in this workspace becomes the queue; any other is already abandoned.
    [Theory]
    [InlineData("another selection")]
    [InlineData("another workspace")]
    public async Task Batch_does_not_adopt_a_round_of_another_selection_or_workspace(string round)
    {
        using var batch = new BatchFixture(0, 1);
        batch.Cancellation.Cancel();
        await batch.ExecuteAsync();
        batch.Restart();
        var queue = batch.Read(batch.StateKey)!.AsObject();
        batch.Delete(batch.StateKey);
        var entries = queue["entries"]!.AsArray();
        entries[0]!["status"] = "launching";
        entries[0]!["slot"] = 0;
        var scope = queue["scope"]!.DeepClone();
        if (round == "another workspace")
        {
            scope["workspace"] = "other";
        }

        batch.Put(
            round == "another selection" ? "reviewd/batch-state/" + SlotRelease.Digest("{}") : batch.RoundKey,
            new JsonObject
            {
                ["schemaVersion"] = 1,
                ["scope"] = scope,
                ["entries"] = entries.DeepClone(),
            }
        );

        await batch.ExecuteAsync();

        batch.Runs.Should().BeEquivalentTo("1:fresh", "2:fresh", "3:fresh");
        batch.Entries().Should().OnlyContain(entry => entry["status"]!.GetValue<string>() == "verified");
    }

    // A restart that finds a new selection starts every PR over: a launch mark with no attempt behind it re-enters
    // fresh, while an attempt that still owns its slot resumes there.
    [Fact]
    public async Task Batch_restart_with_a_new_selection_reenters_an_unproven_launch_but_resumes_a_retained_owner_in_place()
    {
        using var batch = new BatchFixture(0, 1);
        batch.Cancellation.Cancel();
        await batch.ExecuteAsync();
        batch.Restart();
        var state = batch.Read(batch.StateKey)!.AsObject();
        for (var index = 0; index < 2; index++)
        {
            state["entries"]![index]!["status"] = "launching";
            state["entries"]![index]!["slot"] = index;
        }
        batch.Put(batch.StateKey, state);
        batch.PutAttempt("2", RetainedOwner(1, 'a'));
        batch.PutSelection(2);

        await batch.ExecuteAsync();

        batch.Runs.Should().BeEquivalentTo("1:fresh", "2:resume");
        batch.RunSlots.Should().Contain(("2", 1));
        batch.RunSlots.First(run => run.Slot == 1).Pr.Should().Be("2", "no new review takes a retained owner's slot");
    }

    // A retained owner whose repo left the selection keeps that repo's lanes, so it still finishes on its own slot,
    // across a restart too. Fresh work of that repo leaves the queue with the selection.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Batch_keeps_a_retained_owner_of_a_repo_that_left_the_selection_on_its_slot(bool otherRepoSelected)
    {
        const string other = "org/project/Other";
        using var batch = new BatchFixture(0, 1);
        batch.Cancellation.Cancel();
        await batch.ExecuteAsync();
        batch.Restart();
        batch.PutAttempt("1", RetainedOwner(1, 'a'));
        if (otherRepoSelected)
        {
            batch.Select(new JsonObject { [other] = new JsonArray(JsonValue.Create(0)) }, (other, "5", 'a'));
        }
        else
        {
            batch.Select([]);
        }
        // This batch merges the new selection and stops before admitting anything; the next one starts from it.
        batch.Cancellation.Cancel();
        await batch.ExecuteAsync();
        batch.Restart();

        await batch.ExecuteAsync();

        string[] expected = otherRepoSelected ? ["1:resume", "5:fresh"] : ["1:resume"];
        batch.Runs.Should().BeEquivalentTo(expected);
        batch.RunSlots.Should().Contain(("1", 1));
    }

    // Two heads of one PR never run at once: a new head waits, without even an eligibility read, until the head that
    // runs drains, while an unrelated PR takes the other slot.
    [Fact]
    public async Task Batch_starts_a_new_head_of_a_running_pr_only_after_the_old_head_drains()
    {
        using var batch = new BatchFixture(0, 1);
        batch.WatchDelay = batch.LiveTick;
        batch.Select(BatchFixture.Lanes(0, 1), (BatchFixture.Repo, "1", 'a'));
        var liveHead = 'a';
        batch.Eligibility = pr => BatchFixture.LiveAt(pr, pr == "1" ? liveHead : 'a');
        var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        batch.OnRunHeadAsync = async (pr, head) =>
        {
            if (pr == "2")
            {
                otherStarted.TrySetResult();
            }
            else if (head == 'b')
            {
                newStarted.TrySetResult();
            }
            else
            {
                oldStarted.TrySetResult();
                await release.Task;
            }
        };

        var schedule = batch.RunLiveAsync();
        await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        liveHead = 'b';
        batch.Select(BatchFixture.Lanes(0, 1), (BatchFixture.Repo, "1", 'b'), (BatchFixture.Repo, "2", 'a'));
        await otherStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await batch.AfterTicks(6);
        lock (batch.Runs)
        {
            batch.Events.Should().NotContain(e => e.Contains("1@b"), "the new head waits until the old one drains");
        }

        release.SetResult();
        await newStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        batch.Cancellation.Cancel();
        await schedule;

        batch.RunSlots.Should().Contain(("2", 1));
        batch
            .Events.Where(e => e.StartsWith("run", StringComparison.Ordinal))
            .Should()
            .Equal("run 1@a:fresh", "run 2@a:fresh", "run 1@b:fresh");
    }

    // A head replaced by a new selection while it runs keeps its queue entry until it is done. When it fails after
    // posting, it resumes as itself (its head, its slot) before the new head starts fresh.
    [Fact]
    public async Task Batch_finishes_a_replaced_head_as_itself_before_the_new_head_starts()
    {
        using var batch = new BatchFixture(0, 1);
        batch.WatchDelay = batch.LiveTick;
        batch.Select(BatchFixture.Lanes(0, 1), (BatchFixture.Repo, "1", 'a'));
        var liveHead = 'a';
        batch.Eligibility = pr => BatchFixture.LiveAt(pr, pr == "1" ? liveHead : 'a');
        var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldRuns = 0;
        batch.OnRunHeadAsync = async (pr, head) =>
        {
            if (pr == "1" && head == 'b')
            {
                newStarted.TrySetResult();
            }

            if (pr != "1" || head != 'a' || oldRuns++ > 0)
            {
                return;
            }

            oldStarted.TrySetResult();
            await release.Task;
            // Posted, but its verification was lost: the attempt keeps its slot and its head.
            batch.PutAttempt("1", RetainedOwner(0, 'a', "verify-pending"));
            failed.TrySetResult();
            throw new InvalidOperationException("Verification lost.");
        };

        var schedule = batch.RunLiveAsync();
        await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        liveHead = 'b';
        batch.Select(BatchFixture.Lanes(0, 1), (BatchFixture.Repo, "1", 'b'), (BatchFixture.Repo, "2", 'a'));
        await batch.AfterTicks(3);
        release.SetResult();
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await batch.UntilAsync(() =>
            batch
                .Entries()
                .Any(entry => entry["pr"]!.GetValue<string>() == "1" && entry["status"]!.GetValue<string>() == "retry")
        );
        await batch.AfterTicks(6);
        batch.AdvanceSeconds(600);
        await newStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        batch.Cancellation.Cancel();
        await schedule;

        List<string> events;
        lock (batch.Runs)
        {
            events = [.. batch.Events];
        }

        events.Should().ContainInOrder("run 1@a:fresh", "run 1@a:resume", "check 1@b", "run 1@b:fresh");
        events.Should().Contain("run 2@a:fresh");
        events.IndexOf("check 1@b").Should().BeGreaterThan(events.IndexOf("run 1@a:resume"));
    }

    // PR 1 left the selection while it runs, so every tick re-merges the queue. One failed update of it is retried on
    // the next tick, not parked until a new selection arrives.
    [Fact]
    public async Task Batch_retries_a_failed_queue_update_of_the_merged_selection_on_the_next_tick()
    {
        using var batch = new BatchFixture(0);
        batch.WatchDelay = batch.LiveTick;
        batch.PutSelection(1);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        batch.OnRunPrAsync = async pr =>
        {
            if (pr == "1")
            {
                firstStarted.TrySetResult();
                await release.Task;
            }
            else
            {
                secondStarted.TrySetResult();
            }
        };

        var schedule = batch.RunLiveAsync();
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        batch.SelectOnly("2");
        await batch.AfterTicks(3);
        batch.FailQueueWrites(true);
        await batch.AfterTicks(6);
        batch.FailQueueWrites(false);
        release.SetResult();
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        batch.Cancellation.Cancel();
        await schedule;

        batch.Runs.Should().Equal("1:fresh", "2:fresh");
    }

    // Another run claims the slot while this batch reads eligibility for it. The claim's transaction refuses the
    // launch, the other owner stays as it was, and the PR stays queued until a slot is free.
    [Fact]
    public async Task Batch_does_not_launch_on_a_slot_claimed_elsewhere_during_eligibility()
    {
        using var batch = new BatchFixture(0, 1);
        batch.PutSelection(1);
        var ownerKey = SlotRelease.OwnerKey("workspace", PrCommands.ParseRepo(BatchFixture.Repo).NormalizedKey, 0);
        var owner = new JsonObject
        {
            ["prId"] = "99",
            ["state"] = "owned",
            ["claimToken"] = "other-run",
        };
        JsonObject? atRecheck = null;
        var checks = 0;
        batch.Eligibility = pr =>
        {
            if (checks++ == 0)
            {
                batch.Put(ownerKey, owner);
            }
            else
            {
                atRecheck = batch.Entries()[0];
            }

            return BatchFixture.Live(pr);
        };

        await batch.ExecuteAsync();

        batch.RunSlots.Should().Equal(("1", 1));
        JsonNode.DeepEquals(batch.Read(ownerKey), owner).Should().BeTrue("the other owner is untouched");
        atRecheck!["status"]!.GetValue<string>().Should().Be("queued");
        atRecheck["slot"].Should().BeNull();
        batch.Entries()[0]["status"]!.GetValue<string>().Should().Be("verified");
    }

    // An unchanged selection whose preparation fails stays parked without retrying it; a valid new one recovers.
    [Fact]
    public async Task Batch_parks_a_selection_whose_preparation_fails_until_a_valid_new_one_arrives()
    {
        using var batch = new BatchFixture(0);
        batch.WatchDelay = batch.LiveTick;
        batch.PutSelection(1);
        var rejected = batch.SelectionDigest;
        batch.Prepare = text =>
            SlotRelease.Digest(text) == rejected
                ? throw new InvalidOperationException("Daemon configuration is invalid.")
                : Task.CompletedTask;
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        batch.OnRunPrAsync = pr =>
        {
            if (pr == "2")
            {
                secondStarted.TrySetResult();
            }

            return Task.CompletedTask;
        };

        var schedule = batch.RunLiveAsync();
        await batch.AfterTicks(8);
        batch.Runs.Should().BeEmpty();
        batch.LiveReads.Should().Be(0);
        batch.Prepares.Should().Be(1, "an unchanged selection stays parked");
        batch.Read(batch.StateKey).Should().BeNull("a rejected selection is never merged");
        batch.PutSelection(2);
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        batch.Cancellation.Cancel();
        await schedule;

        batch.Runs.Should().Equal("1:fresh", "2:fresh");
        batch.Prepares.Should().Be(2);
    }

    // Every selection reloads the saved queue, so an unusable one is named, with the advice to repair it; nothing
    // is admitted from it.
    [Theory]
    [InlineData("""{"schemaVersion":3,"entries":[],"lanes":{}}""", "schemaVersion is unknown")]
    [InlineData("""{"schemaVersion":"2","entries":[],"lanes":{}}""", "schemaVersion is unknown")]
    [InlineData("""{"schemaVersion":2,"lanes":{}}""", "entries or lanes are missing")]
    [InlineData("""{"schemaVersion":2,""", "not valid JSON")]
    public async Task Batch_names_an_unusable_saved_queue_and_admits_nothing(string saved, string problem)
    {
        using var batch = new BatchFixture(0, 1);
        batch.PutRaw(batch.StateKey, saved);

        var run = () => batch.ExecuteAsync();

        (await run.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should()
            .Contain(batch.StateKey)
            .And.Contain(problem)
            .And.Contain("A new selection alone cannot repair it");
        batch.LiveReads.Should().Be(0);
        batch.Runs.Should().BeEmpty();
    }

    private static JsonObject RetainedOwner(int slot, char head, string stage = "review-running")
    {
        var owner = new JsonObject
        {
            ["slot"] = slot,
            ["stage"] = stage,
            ["claimToken"] = "running",
            ["reviewInputId"] = "original",
            ["mergeSha"] = new string('b', 40),
            ["headSha"] = new string(head, 40),
        };
        if (stage == "verify-pending")
        {
            owner["confirmationIdempotencyKey"] = "confirm";
            owner["confirmationInputId"] = "confirmation";
        }
        return owner;
    }

    internal sealed class BatchFixture : IDisposable
    {
        public const string Repo = "org/project/Nova";
        private readonly ReviewdConfig _config = new(new ConfigurationBuilder().Build());
        private readonly string _database = Path.Combine(Path.GetTempPath(), $"reviewd-batch-{Guid.NewGuid():N}.db");

        // The slow-mode file (SlowUntil writes it as doctor.py throttle does) and the variables the batch finds it by.
        public string SlowFile { get; } = Path.Combine(Path.GetTempPath(), $"reviewd-slow-{Guid.NewGuid():N}");
        public Func<string, string?>? SlowModeEnvironment { get; set; }

        public void SlowUntil(DateTimeOffset until) =>
            File.WriteAllText(
                SlowFile,
                until.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
                    + "\t3 upstream 429/503 (dev.azure.com)\n"
            );

        private string _selection;
        private long _seconds = 1_700_000_000;
        public CancellationTokenSource Cancellation { get; private set; } = new();
        public List<string> Runs { get; } = [];
        public int LiveReads { get; private set; }
        public CancellationToken SchedulingToken { get; private set; }
        public string? ReasoningEffort { get; set; }
        public string? MaxAgeHours { get; set; }

        // The batch's arm flags, as "--shadow --variant x"; empty is the live reviewer.
        public string[] Arm { get; set; } = [];
        public List<string?> RunAges { get; } = [];
        public DateTimeOffset Now => DateTimeOffset.FromUnixTimeSeconds(_seconds);

        public void AdvanceSeconds(int seconds) => _seconds += seconds;

        public void SetManifestAge(JsonNode? value)
        {
            var selection = JsonNode.Parse(_selection)!.AsObject();
            selection["maxAgeHours"] = value;
            _selection = selection.ToJsonString();
        }

        public List<string?> RunEfforts { get; } = [];

        // Each run's arm, as "shadow:<variant>" or "live".
        public List<string> RunArms { get; } = [];
        public Func<string, JsonObject> Eligibility { get; set; } = Live;
        public Action? OnRun { get; set; }
        public Func<Task>? OnRunAsync { get; set; }
        public Action CheckProducer { get; set; } = () => { };
        public Func<CancellationToken, Task> WatchDelay { get; set; } =
            token => Task.Delay(Timeout.InfiniteTimeSpan, token);
        public string StateKey => ReviewBatch.QueueKey("workspace");
        public List<(string Pr, int Slot)> RunSlots { get; } = [];
        public Func<string, Task>? OnRunPrAsync { get; set; }

        // Every eligibility read and run, in order, as "check 1@a" or "run 1@a:resume" (first letter of the head).
        public List<string> Events { get; } = [];
        public Func<string, Task>? Prepare { get; set; }
        public int Prepares { get; private set; }
        public Func<string, char, Task>? OnRunHeadAsync { get; set; }

        public static JsonObject LiveAt(string pr, char head)
        {
            var live = Live(pr);
            live["headSha"] = new string(head, 40);
            return live;
        }

        public static JsonObject Lanes(params int[] slots) =>
            new() { [Repo] = new JsonArray([.. slots.Select(slot => (JsonNode)JsonValue.Create(slot))]) };

        private int _ticks;
        private readonly List<(int At, TaskCompletionSource Done)> _tickWaiters = [];

        // A live tick: real time, 5 ms, so a test sees many scheduling passes quickly.
        public Task LiveTick(CancellationToken token) => Task.Delay(TimeSpan.FromMilliseconds(5), token);

        // A tick is one scheduling pass, counted where the pass starts: reading the selection. The admission watcher
        // waits on the same 5-second delay, so counting delays let a slow pass see none of a short window.
        private void PassStarted()
        {
            lock (_tickWaiters)
            {
                _ticks++;
                foreach (var waiter in _tickWaiters.Where(waiter => waiter.At <= _ticks).ToList())
                {
                    waiter.Done.TrySetResult();
                    _ = _tickWaiters.Remove(waiter);
                }
            }
        }

        // Once `count` more passes have started, the first `count - 1` of them ran whole after this call.
        public Task AfterTicks(int count)
        {
            lock (_tickWaiters)
            {
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _tickWaiters.Add((_ticks + count, done));
                return done.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }

        // Waits, tick by tick, for something a running step does in its own time; a fixed tick count races it.
        public async Task UntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException("The awaited batch state never arrived.");
                }

                await AfterTicks(1);
            }
        }

        public BatchFixture(params int[] slots)
        {
            using (var connection = PrThreadBindings.Connection(_database))
            {
                _ = new SqliteKvStore(connection);
            }

            var rows = new JsonArray();
            foreach (var pr in new[] { "1", "2", "3" })
            {
                rows.Add(
                    new JsonObject
                    {
                        ["repository"] = Repo,
                        ["prId"] = pr,
                        ["headSha"] = new string('a', 40),
                    }
                );
            }

            _selection = new JsonObject
            {
                ["repositories"] = new JsonObject { [Repo] = rows },
                ["lanes"] = new JsonObject
                {
                    [Repo] = new JsonArray([.. slots.Select(slot => (JsonNode)JsonValue.Create(slot))]),
                },
            }.ToJsonString();
        }

        public static JsonObject Live(string pr) =>
            new()
            {
                ["prId"] = pr,
                ["status"] = "active",
                ["isDraft"] = false,
                ["headSha"] = new string('a', 40),
                ["mergeSha"] = new string('b', 40),
            };

        public Task ExecuteAsync() => ScheduleAsync(untilIdle: true);

        public Task RunLiveAsync() => ScheduleAsync(untilIdle: false);

        private Task ScheduleAsync(bool untilIdle) =>
            ReviewBatch.ScheduleAsync(
                CliOptions.Parse([
                    "review",
                    "batch",
                    "--db",
                    _database,
                    "--workspace",
                    "workspace",
                    "--session",
                    "session",
                    "--provider",
                    "test",
                    "--execute",
                    .. ReasoningEffort is null ? [] : new string[] { "--reasoning-effort", ReasoningEffort },
                    .. MaxAgeHours is null ? [] : new string[] { "--max-age-hours", MaxAgeHours },
                    .. Arm,
                ]),
                _config,
                _ =>
                {
                    PassStarted();
                    return Task.FromResult<string?>(_selection);
                },
                async (text, _) =>
                {
                    Prepares++;
                    if (Prepare is not null)
                    {
                        await Prepare(text);
                    }
                },
                (_, pr, _, head, token) =>
                {
                    SchedulingToken = token;
                    LiveReads++;
                    lock (Runs)
                    {
                        Events.Add($"check {pr}@{head[0]}");
                    }

                    return Task.FromResult(Eligibility(pr));
                },
                async options =>
                {
                    var pr = options.Required("pr");
                    var repo = options.Required("repo");
                    var head = options.Required("head");
                    // As the runner does: a finished review resumes only on the head it reviewed. Older fixtures
                    // write attempts without a head, so only a recorded head is checked.
                    var attempt = Read(AttemptKey(repo, pr));
                    if (
                        options.Has("resume")
                        && ReviewRunner.ReviewFinished(attempt)
                        && attempt!["headSha"]?.GetValue<string>() is { } reviewedHead
                        && reviewedHead != head
                    )
                    {
                        throw new InvalidOperationException("Selected PR head changed; no action allowed.");
                    }

                    lock (Runs)
                    {
                        Runs.Add(pr + (options.Has("resume") ? ":resume" : ":fresh"));
                        RunSlots.Add((pr, int.Parse(options.Required("slot"))));
                        RunEfforts.Add(options.Get("reasoning-effort"));
                        RunArms.Add(
                            options.Has("shadow")
                                ? $"shadow:{options.Get("variant")}:{options.Get("post-session")}"
                                : "live"
                        );
                        RunAges.Add(options.Get("max-age-hours"));
                        Events.Add($"run {pr}@{head[0]}" + (options.Has("resume") ? ":resume" : ":fresh"));
                    }
                    await Task.Yield();
                    OnRun?.Invoke();
                    if (OnRunAsync is not null)
                    {
                        await OnRunAsync();
                    }

                    if (OnRunPrAsync is not null)
                    {
                        await OnRunPrAsync(pr);
                    }

                    if (OnRunHeadAsync is not null)
                    {
                        await OnRunHeadAsync(pr, head[0]);
                    }

                    var receipt = new JsonObject
                    {
                        ["slot"] = int.Parse(options.Required("slot")),
                        ["stage"] = "completed-verified",
                        ["cleanupState"] = "released",
                        ["claimToken"] = "fixture-claim",
                        ["reviewedHeadSha"] = head,
                        ["artifactCommit"] = new JsonObject
                        {
                            ["status"] = "committed",
                            ["commit"] = new string('c', 40),
                        },
                    };
                    PutAttempt(repo, pr, receipt);
                    Put("reviewd/review-run/" + PrCommands.ParseRepo(repo).NormalizedKey + "/" + pr, receipt);
                    return 0;
                },
                CheckProducer,
                async (duration, token) =>
                {
                    if (duration == TimeSpan.FromSeconds(5))
                    {
                        await WatchDelay(token);
                    }
                    else
                    {
                        token.ThrowIfCancellationRequested();
                        _seconds += (long)duration.TotalSeconds;
                        await Task.Yield();
                    }
                },
                () => DateTimeOffset.FromUnixTimeSeconds(_seconds),
                SlowModeEnvironment ?? (name => name == "REVIEWD_SLOW_FILE" ? SlowFile : null),
                untilIdle,
                Cancellation.Token
            );

        public void Restart()
        {
            Cancellation.Dispose();
            Cancellation = new();
            OnRun = null;
            Eligibility = Live;
        }

        public void PutSelection(int count)
        {
            var selection = JsonNode.Parse(_selection)!.AsObject();
            selection["repositories"]![Repo] = new JsonArray([
                .. Enumerable
                    .Range(1, count)
                    .Select(pr =>
                        (JsonNode)
                            new JsonObject
                            {
                                ["repository"] = Repo,
                                ["prId"] = pr.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                ["headSha"] = new string('a', 40),
                            }
                    ),
            ]);
            _selection = selection.ToJsonString();
        }

        public string RoundKey => "reviewd/batch-state/" + SlotRelease.Digest(_selection);

        public void SelectOnly(params string[] prs)
        {
            var selection = JsonNode.Parse(_selection)!.AsObject();
            selection["repositories"]![Repo] = new JsonArray([
                .. prs.Select(pr =>
                    (JsonNode)
                        new JsonObject
                        {
                            ["repository"] = Repo,
                            ["prId"] = pr,
                            ["headSha"] = new string('a', 40),
                        }
                ),
            ]);
            _selection = selection.ToJsonString();
        }

        public void Delete(string key)
        {
            using var connection = PrThreadBindings.Connection(_database);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM cache WHERE key=@key";
            command.Parameters.AddWithValue("@key", key);
            command.ExecuteNonQuery();
        }

        public void PutAttempt(string pr, JsonNode value) => PutAttempt(Repo, pr, value);

        public void PutAttempt(string repo, string pr, JsonNode value) => Put(AttemptKey(repo, pr), value);

        private static string AttemptKey(string repo, string pr) =>
            "reviewd/review-attempt/" + PrCommands.ParseRepo(repo).NormalizedKey + "/" + pr;

        public void Put(string key, JsonNode value) => PutRaw(key, value.ToJsonString());

        public void PutRaw(string key, string value) =>
            Execute(
                "INSERT INTO cache(key,value) VALUES(@key,@value) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
                ("@key", key),
                ("@value", value)
            );

        // While on, every write of the queue row fails the way a full disk or a locked file would.
        public void FailQueueWrites(bool on) =>
            Execute(
                on
                    ? "CREATE TRIGGER fail_queue_update BEFORE UPDATE ON cache WHEN NEW.key = '"
                        + StateKey
                        + "' BEGIN SELECT RAISE(ABORT, 'injected queue write failure'); END;"
                    : "DROP TRIGGER fail_queue_update"
            );

        private void Execute(string sql, params (string Name, string Value)[] parameters)
        {
            using var connection = PrThreadBindings.Connection(_database);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value);
            }

            command.ExecuteNonQuery();
        }

        // Selects PRs by repo and head letter, each repo with its lanes. No rows at all is an empty selection.
        public void Select(JsonObject lanes, params (string Repo, string Pr, char Head)[] rows)
        {
            var repositories = new JsonObject();
            foreach (var group in rows.GroupBy(row => row.Repo))
            {
                repositories[group.Key] = new JsonArray([
                    .. group.Select(row =>
                        (JsonNode)
                            new JsonObject
                            {
                                ["repository"] = row.Repo,
                                ["prId"] = row.Pr,
                                ["headSha"] = new string(row.Head, 40),
                            }
                    ),
                ]);
            }

            _selection = new JsonObject { ["repositories"] = repositories, ["lanes"] = lanes }.ToJsonString();
        }

        public string SelectionDigest => SlotRelease.Digest(_selection);

        public JsonNode? Read(string key)
        {
            using var connection = PrThreadBindings.Connection(_database);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM cache WHERE key=@key";
            command.Parameters.AddWithValue("@key", key);
            return command.ExecuteScalar() is string raw ? JsonNode.Parse(raw) : null;
        }

        public JsonObject[] Entries() => [.. Read(StateKey)!["entries"]!.AsArray().Select(entry => entry!.AsObject())];

        public void Dispose()
        {
            Cancellation.Dispose();
            _config.Dispose();
            ReviewdSqlitePools.Clear(_database);
            // A read-only connection that closes last cannot checkpoint, so a WAL database can leave its sidecars.
            foreach (var file in new[] { _database, _database + "-wal", _database + "-shm", SlowFile })
            {
                File.Delete(file);
            }
        }
    }

    [Fact]
    public async Task Parallel_leases_allow_distinct_PRs_and_slots_but_reject_duplicates_and_fence_durable_claims()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-claims-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            _ = new SqliteKvStore(connection);
            await connection.OpenAsync();
            var owner = new JsonObject { ["prId"] = "17", ["sessionId"] = "session" };
            var key = SlotRelease.OwnerKey("workspace", "repo", 0);
            var first = await SlotRelease.ClaimAsync(
                connection,
                key,
                owner,
                null,
                "attempt/17",
                CancellationToken.None
            );
            var duplicate = () =>
                SlotRelease.ClaimAsync(connection, key, owner, null, "attempt/17", CancellationToken.None);
            await duplicate.Should().ThrowAsync<InvalidOperationException>();
            (await SlotRelease.ClaimAsync(connection, key, owner, first, "attempt/17", CancellationToken.None))
                .Should()
                .Be(first);
            await SlotRelease.ReleaseAsync(connection, key, first, "attempt/17", owner, CancellationToken.None);
            var next = await SlotRelease.ClaimAsync(
                connection,
                key,
                new JsonObject { ["prId"] = "18", ["sessionId"] = "session" },
                null,
                "attempt/18",
                CancellationToken.None
            );
            next.Should().NotBe(first);
            var stale = () => SlotRelease.AssertCurrentAsync(connection, key, first, CancellationToken.None);
            await stale.Should().ThrowAsync<InvalidOperationException>();
            var staleRelease = () =>
                SlotRelease.ReleaseAsync(connection, key, first, "attempt/17", owner, CancellationToken.None);
            await staleRelease.Should().ThrowAsync<InvalidOperationException>();
            await SlotRelease.AssertCurrentAsync(connection, key, next, CancellationToken.None);
            using (var failHistory = connection.CreateCommand())
            {
                failHistory.CommandText =
                    "CREATE TRIGGER fail_history BEFORE INSERT ON cache WHEN NEW.key LIKE 'reviewd/legacy-cleaned/%' BEGIN SELECT RAISE(ABORT, 'history persistence failed'); END";
                await failHistory.ExecuteNonQueryAsync();
            }
            var finalAttempt = new JsonObject { ["prId"] = "18", ["stage"] = "failed-released" };
            var releaseWithHistory = () =>
                SlotRelease.ReleaseAsync(
                    connection,
                    key,
                    next,
                    "attempt/18",
                    finalAttempt,
                    CancellationToken.None,
                    ["exact historical receipt"]
                );
            await releaseWithHistory.Should().ThrowAsync<Microsoft.Data.Sqlite.SqliteException>();
            await SlotRelease.AssertCurrentAsync(connection, key, next, CancellationToken.None);
            using (var repairHistory = connection.CreateCommand())
            {
                repairHistory.CommandText = "DROP TRIGGER fail_history";
                await repairHistory.ExecuteNonQueryAsync();
            }
            await releaseWithHistory();
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT value FROM cache WHERE key='attempt/18'";
            JsonNode.Parse((string)(await read.ExecuteScalarAsync())!)!["stage"]!
                .GetValue<string>()
                .Should()
                .Be("failed-released");
            read.CommandText = "SELECT value FROM cache WHERE key=@key";
            read.Parameters.AddWithValue(
                "@key",
                "reviewd/legacy-cleaned/" + SlotRelease.Digest("exact historical receipt")
            );
            JsonNode.Parse((string)(await read.ExecuteScalarAsync())!)!["cleanupState"]!
                .GetValue<string>()
                .Should()
                .Be("released");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task Slot_claim_and_its_attempt_commit_together_or_not_at_all()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-claim-attempt-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            _ = new SqliteKvStore(connection);
            await connection.OpenAsync();
            var key = SlotRelease.OwnerKey("workspace", "repo", 0);
            using (var failAttempt = connection.CreateCommand())
            {
                failAttempt.CommandText =
                    "CREATE TRIGGER fail_attempt BEFORE INSERT ON cache WHEN NEW.key = 'attempt/17' BEGIN SELECT RAISE(ABORT, 'attempt write failed'); END";
                await failAttempt.ExecuteNonQueryAsync();
            }
            var claim = () =>
                SlotRelease.ClaimAsync(
                    connection,
                    key,
                    new JsonObject
                    {
                        ["prId"] = "17",
                        ["sessionId"] = "session",
                        ["stage"] = "selected",
                    },
                    null,
                    "attempt/17",
                    CancellationToken.None
                );
            await claim.Should().ThrowAsync<Microsoft.Data.Sqlite.SqliteException>();
            (await ReadRawAsync(connection, key)).Should().BeNull("a claim whose attempt was not saved must roll back");
            using (var repair = connection.CreateCommand())
            {
                repair.CommandText = "DROP TRIGGER fail_attempt";
                await repair.ExecuteNonQueryAsync();
            }
            var token = await claim();
            var attempt = JsonNode.Parse((await ReadRawAsync(connection, "attempt/17"))!)!;
            attempt["claimToken"]!.GetValue<string>().Should().Be(token);
            attempt["cleanupState"]!.GetValue<string>().Should().Be("owned");
            attempt["stage"]!.GetValue<string>().Should().Be("selected");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconcile_releases_the_exact_certified_claim_so_another_PR_can_take_the_slot(bool newerOwner)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"reviewd-reconcile-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "reviewd.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 2);
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            await connection.OpenAsync();
            // A run that stopped right after claiming: its attempt is still at "selected".
            await SlotRelease.ClaimAsync(
                connection,
                ownerKey,
                new JsonObject
                {
                    ["repository"] = repo.DisplayName,
                    ["prId"] = "17",
                    ["slot"] = 2,
                    ["workspaceId"] = "workspace",
                    ["sessionId"] = "session",
                    ["stage"] = "selected",
                },
                null,
                attemptKey,
                CancellationToken.None
            );
            if (newerOwner)
            {
                var newer = (await store.GetAsync<JsonObject>(ownerKey))!;
                newer["claimToken"] = "newer-claim";
                await store.SetAsync(ownerKey, newer);
            }
            var attempt = (await ReadRawAsync(connection, attemptKey))!;
            var ownerBefore = await ReadRawAsync(connection, ownerKey);
            var evidencePath = Path.Combine(directory, "evidence.txt");
            await File.WriteAllTextAsync(evidencePath, "Runner stopped before prepare was dispatched.");
            var proof = JsonNode.Parse(attempt)!.AsObject();
            proof["schemaVersion"] = 1;
            proof["attemptDigest"] = SlotRelease.Digest(attempt);
            proof["classification"] = "preparation-settled-before-review";
            proof["noAdmission"] = true;
            proof["preparationSettled"] = true;
            proof["threadQuiescent"] = true;
            proof["nativeQuiescent"] = true;
            proof["operatorReason"] = "Runner stopped before prepare.";
            proof["evidence"] = new JsonArray(
                new JsonObject
                {
                    ["path"] = evidencePath,
                    ["sha256"] = Convert.ToHexString(
                        System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(evidencePath))
                    ),
                }
            );
            var proofPath = Path.Combine(directory, "proof.json");
            await File.WriteAllTextAsync(proofPath, proof.ToJsonString());
            var reconcile = () =>
                SlotRelease.RunAsync(
                    CliOptions.Parse([
                        "review",
                        "reconcile-slot",
                        "--repo",
                        repo.DisplayName,
                        "--pr",
                        "17",
                        "--db",
                        database,
                        "--evidence",
                        proofPath,
                        "--execute",
                    ]),
                    CancellationToken.None
                );
            if (newerOwner)
            {
                await reconcile.Should().ThrowAsync<InvalidOperationException>().WithMessage("*different claim*");
                (await ReadRawAsync(connection, ownerKey)).Should().Be(ownerBefore);
                (await ReadRawAsync(connection, SlotRelease.Key(attempt))).Should().BeNull();
            }
            else
            {
                (await reconcile()).Should().Be(0);
                JsonNode.Parse((await ReadRawAsync(connection, ownerKey))!)!["state"]!
                    .GetValue<string>()
                    .Should()
                    .Be("released");
                (await ReadRawAsync(connection, SlotRelease.Key(attempt))).Should().NotBeNull();
                var next = await SlotRelease.ClaimAsync(
                    connection,
                    ownerKey,
                    new JsonObject { ["prId"] = "18", ["sessionId"] = "session" },
                    null,
                    $"reviewd/review-attempt/{repo.NormalizedKey}/18",
                    CancellationToken.None
                );
                next.Should().NotBeNullOrEmpty();
            }
            (await ReadRawAsync(connection, attemptKey)).Should().Be(attempt, "the original attempt is retained as is");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(0, 'd', true)]
    [InlineData(1, 'd', true)]
    [InlineData(1, 'a', false)]
    public async Task Batch_runs_a_new_head_fresh_after_a_released_review_in_any_slot(
        int retainedSlot,
        char reviewedHead,
        bool runs
    )
    {
        using var batch = new BatchFixture(0, 1);
        // PR 1 is assigned slot 0. Its earlier review finished and released whichever slot it used.
        var released = new JsonObject
        {
            ["slot"] = retainedSlot,
            ["stage"] = "completed-verified",
            ["cleanupState"] = "released",
            ["claimToken"] = "earlier-claim",
            ["reviewedHeadSha"] = new string(reviewedHead, 40),
            ["artifactCommit"] = new JsonObject { ["status"] = "committed", ["commit"] = new string('c', 40) },
        };
        batch.PutAttempt("1", released);
        batch.Put("reviewd/review-run/" + PrCommands.ParseRepo("org/project/Nova").NormalizedKey + "/1", released);
        await batch.ExecuteAsync();
        if (runs)
        {
            batch.Runs.Should().Contain("1:fresh");
        }
        else
        {
            batch.Runs.Should().NotContain(run => run.StartsWith("1:", StringComparison.Ordinal));
        }
    }

    private static async Task<string?> ReadRawAsync(Microsoft.Data.Sqlite.SqliteConnection connection, string key)
    {
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT value FROM cache WHERE key=@key";
        read.Parameters.AddWithValue("@key", key);
        return await read.ExecuteScalarAsync() as string;
    }

    [Fact]
    public void Parallel_leases_allow_distinct_PRs_and_slots_but_reject_duplicates()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-lease-{Guid.NewGuid():N}");
        using var first = ReviewRunner.AcquireLease(database, "pr/repo/17");
        using var second = ReviewRunner.AcquireLease(database, "pr/repo/18");
        using var slot = ReviewRunner.AcquireLease(database, "slot/workspace/repo/0");
        using var otherSlot = ReviewRunner.AcquireLease(database, "slot/workspace/other-repo/0");
        var duplicate = () => ReviewRunner.AcquireLease(database, "pr/repo/17");
        duplicate.Should().Throw<IOException>();
        var duplicateSlot = () => ReviewRunner.AcquireLease(database, "slot/workspace/repo/0");
        duplicateSlot.Should().Throw<IOException>();
    }

    [Fact]
    public void Workspace_identity_rejects_a_nested_workspace_with_the_same_leaf()
    {
        ReviewRunner.MatchesWorkspace("app-prefix/nova-reviews", "nova-reviews").Should().BeTrue();
        ReviewRunner.MatchesWorkspace("app-prefix/archive/nova-reviews", "nova-reviews").Should().BeFalse();
        ReviewRunner.MatchesWorkspace(null, "nova-reviews").Should().BeFalse();
    }

    [Theory]
    [InlineData("success")]
    [InlineData("completed-input")]
    [InlineData("running-input")]
    [InlineData("unknown-input")]
    [InlineData("confirmation")]
    [InlineData("confirmation-pending")]
    [InlineData("successful-receipt")]
    [InlineData("wrong-claim")]
    [InlineData("wrong-session")]
    [InlineData("cleanup-failure")]
    [InlineData("terminal-descendants")]
    [InlineData("running-descendant")]
    [InlineData("unknown-descendant")]
    public async Task Failed_owner_cleanup_is_exact_get_only_and_preserves_history_without_inventing_success(
        string scenario
    )
    {
        var succeeds = scenario is "success" or "terminal-descendants";
        static string Child(string id, string state, string? failure = null) =>
            $$"""{"agentId":"{{id}}","threadId":"{{id}}-thread","parentThreadId":"original","depth":1,"template":"reviewer","status":"{{state}}"{{(
                failure is null ? "" : $$""","failureCode":"{{failure}}" """
            )}}}""";
        var descendants = scenario switch
        {
            // A failed review leaves failed children behind; once nothing is running they are settled.
            "terminal-descendants" => Child("errored", "error", "model_error") + "," + Child("stopped", "stopped"),
            "running-descendant" => Child("errored", "error", "model_error") + "," + Child("busy", "running"),
            "unknown-descendant" => Child("errored", "error", "model_error") + "," + Child("odd", "mystery"),
            _ => "",
        };
        var waits = 0;
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-failed-cleanup-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var receiptKey = $"reviewd/review-run/{repo.NormalizedKey}/17";
        var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 2);
        var status = scenario switch
        {
            "completed-input" => "Completed",
            "running-input" => "InProgress",
            "unknown-input" => "Unknown",
            _ => "Errored",
        };
        var handler = new FakeHttpMessageHandler()
            .OnJson(HttpMethod.Get, "/status?", $$"""{"status":"{{status}}","runId":"old-run","response":null}""")
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
            .OnJson(HttpMethod.Get, "/subagents?", $$"""{"schemaVersion":1,"nodes":[{{descendants}}]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        var phases = new List<string>();
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            var attempt = new JsonObject
            {
                ["repository"] = repo.DisplayName,
                ["prId"] = "17",
                ["slot"] = 2,
                ["workspaceId"] = "workspace",
                ["sessionId"] = "session",
                ["providerId"] = "gemini-3.8-flash",
                ["reasoningEffort"] = "high",
                ["headSha"] = new string('a', 40),
                ["stage"] = "review-running",
                ["cleanupState"] = "owned",
                ["claimToken"] = "exact-token",
                ["threadId"] = "original",
                ["reviewInputId"] = "original-input",
                ["prepared"] = new JsonObject { ["mergeSha"] = new string('b', 40) },
            };
            if (scenario == "confirmation")
            {
                attempt["confirmationInputId"] = "confirmation-input";
            }

            if (scenario == "confirmation-pending")
            {
                attempt["confirmationIdempotencyKey"] = "pending-key";
            }

            if (scenario == "wrong-session")
            {
                attempt["sessionId"] = "different-session";
            }

            var original = attempt.ToJsonString();
            await store.SetAsync(attemptKey, attempt);
            await PrThreadBindings.SetAsync(database, repo, "17", "original", CancellationToken.None);
            var claim = attempt.DeepClone().AsObject();
            claim["state"] = "owned";
            if (scenario == "wrong-claim")
            {
                claim["claimToken"] = "other-token";
            }

            await store.SetAsync(ownerKey, claim);
            if (scenario == "successful-receipt")
            {
                await store.SetAsync(receiptKey, new JsonObject { ["stage"] = "completed-verified" });
            }

            var options = CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "gpt-6-luna",
                "--cleanup-only",
                "--execute",
                "--head",
                new string('f', 40),
            ]);
            Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token)
            {
                phases.Add(phase);
                phase.Should().Be("cleanup");
                args["head"]!.GetValue<string>().Should().Be(new string('a', 40));
                // A review that failed before committing never lets cleanup reset a source checkout it left files in.
                args["reviewCommitted"]!.GetValue<bool>().Should().BeFalse();
                if (scenario == "cleanup-failure")
                {
                    throw new InvalidOperationException("Native reset refused");
                }

                return Task.FromResult(
                    new JsonObject
                    {
                        ["claimToken"] = "exact-token",
                        ["cleanBaselineVerified"] = true,
                        ["evidencePreserved"] = true,
                    }
                );
            }
            var run = () =>
                ReviewRunner.RunAsync(
                    options,
                    config,
                    client,
                    Sandbox,
                    CancellationToken.None,
                    // An active descendant never settles; bound the wait so the test sees it keep waiting.
                    _ => ++waits > 20 ? throw new TimeoutException("Descendant still active.") : Task.CompletedTask
                );
            if (succeeds)
            {
                await run();
            }
            else if (scenario is "running-descendant" or "unknown-descendant")
            {
                await run.Should().ThrowAsync<TimeoutException>();
            }
            else
            {
                await run.Should().ThrowAsync<InvalidOperationException>();
            }

            handler.Requests.Should().NotContain(r => r.Method != HttpMethod.Get);
            var after = (await store.GetAsync<JsonObject>(attemptKey))!;
            var owner = (await store.GetAsync<JsonObject>(ownerKey))!;
            if (succeeds)
            {
                phases.Should().Equal("cleanup");
                after["stage"]!.GetValue<string>().Should().Be("failed-released");
                after["cleanupState"]!.GetValue<string>().Should().Be("released");
                owner["state"]!.GetValue<string>().Should().Be("released");
                after["providerId"]!.GetValue<string>().Should().Be("gemini-3.8-flash");
                after["reasoningEffort"]!.GetValue<string>().Should().Be("high");
                (await store.GetAsync<JsonObject>("reviewd/attempt-history/" + SlotRelease.Digest(original)))!
                    .ToJsonString()
                    .Should()
                    .Be(original);
            }
            else if (scenario == "cleanup-failure")
            {
                phases.Should().Equal("cleanup");
                after["stage"]!.GetValue<string>().Should().Be("review-running");
                after["cleanupState"]!.GetValue<string>().Should().Be("pending");
                owner["state"]!.GetValue<string>().Should().Be("owned");
            }
            else
            {
                phases.Should().BeEmpty();
                after.ToJsonString().Should().Be(original);
                if (scenario is "running-descendant" or "unknown-descendant")
                {
                    // The wait runs before the claim is re-taken, so it renews the retained lease itself;
                    // otherwise the reaper reclaims a review that is still finishing.
                    owner["leaseExpiresAt"].Should().NotBeNull();
                    owner.Remove("leaseExpiresAt");
                }
                owner.ToJsonString().Should().Be(claim.ToJsonString());
            }
            if (scenario != "successful-receipt")
            {
                (await store.GetAsync<JsonObject>(receiptKey)).Should().BeNull();
            }

            (await PrThreadBindings.GetAsync(database, repo, "17", CancellationToken.None)).Should().Be("original");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task A_long_owner_cleanup_keeps_its_lease_and_its_agent_mark_so_nothing_stops_it()
    {
        // Seen on the ADO store: a slot reset on a Windows bind mount took over 10 minutes. Owner cleanup renewed no
        // lease, so past the 30-minute lease plus the reaper's 30-minute force wait the reaper could reset the slot
        // under it. And while an agent on the conversation wakes, the step's watchdog must not stop it (Kay9).
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-cleanup-lease-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 2);
        var agentBusy = false;
        var handler = new FakeHttpMessageHandler()
            .OnJson(HttpMethod.Get, "/status?", """{"status":"Errored","runId":"old-run","response":null}""")
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .On(
                request => request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/run-state"),
                _ =>
                    Json(
                        agentBusy
                            ? """{"isInProgress":true,"currentRunId":"woken"}"""
                            : """{"isInProgress":false,"currentRunId":null}"""
                    )
            )
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        var marks = new System.Collections.Concurrent.ConcurrentQueue<string>();
        IReadOnlyList<SlotReaper.ReclaimResult>? swept = null;
        var reaperPhases = new List<string>();
        var previousInterval = ReviewRunner.LeaseRenewInterval;
        ReviewRunner.LeaseRenewInterval = TimeSpan.FromMilliseconds(20);
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            var attempt = new JsonObject
            {
                ["repository"] = repo.DisplayName,
                ["prId"] = "17",
                ["slot"] = 2,
                ["workspaceId"] = "workspace",
                ["sessionId"] = "session",
                ["providerId"] = "gemini-3.8-flash",
                ["reasoningEffort"] = "high",
                ["headSha"] = new string('a', 40),
                ["stage"] = "review-running",
                ["cleanupState"] = "owned",
                ["claimToken"] = "exact-token",
                ["threadId"] = "original",
                ["reviewInputId"] = "original-input",
                ["prepared"] = new JsonObject { ["mergeSha"] = new string('b', 40) },
            };
            await store.SetAsync(attemptKey, attempt);
            await PrThreadBindings.SetAsync(database, repo, "17", "original", CancellationToken.None);
            var claim = attempt.DeepClone().AsObject();
            claim["state"] = "owned";
            await store.SetAsync(ownerKey, claim);
            var options = CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "gpt-6-luna",
                "--cleanup-only",
                "--execute",
                "--head",
                new string('f', 40),
            ]);
            async Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token)
            {
                if (phase == "step-activity")
                {
                    marks.Enqueue(args["operation"]!.GetValue<string>());
                    return [];
                }
                // The watchdog is alive, so a quiet tick's step-stop finds nothing to stop.
                if (phase == "step-stop")
                {
                    return new JsonObject { ["stopped"] = false };
                }

                phase.Should().Be("cleanup");
                // The cleanup has now run for over an hour: the lease it took when it started has lapsed past the
                // reaper's force wait.
                var owner = (await store.GetAsync<JsonObject>(ownerKey))!;
                owner["leaseExpiresAt"] = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(61);
                await store.SetAsync(ownerKey, owner);
                await WaitForAsync(async () =>
                    (await store.GetAsync<JsonObject>(ownerKey))!["leaseExpiresAt"]!.GetValue<DateTimeOffset>()
                    > DateTimeOffset.UtcNow
                );
                using (var sweep = PrThreadBindings.Connection(database))
                {
                    await sweep.OpenAsync(token);
                    swept = await SlotReaper.SweepAsync(
                        sweep,
                        client,
                        (reaperPhase, _, _, _) =>
                        {
                            reaperPhases.Add(reaperPhase);
                            return Task.FromResult(new JsonObject());
                        },
                        "workspace",
                        DateTimeOffset.UtcNow,
                        undatedExpired: false,
                        execute: true,
                        token
                    );
                }
                agentBusy = true;
                await WaitForAsync(() => Task.FromResult(marks.Contains(operation)));
                agentBusy = false;
                return new JsonObject
                {
                    ["claimToken"] = "exact-token",
                    ["cleanBaselineVerified"] = true,
                    ["evidencePreserved"] = true,
                };
            }

            await ReviewRunner.RunAsync(
                options,
                config,
                client,
                Sandbox,
                CancellationToken.None,
                _ => Task.CompletedTask
            );

            swept.Should().BeEmpty("the running cleanup kept its lease, so the reaper did not even consider the slot");
            reaperPhases.Should().BeEmpty();
            marks.Should().NotBeEmpty("an agent woke while the cleanup ran, so the step was marked active");
            (await store.GetAsync<JsonObject>(attemptKey))!["cleanupState"]!.GetValue<string>().Should().Be("released");
        }
        finally
        {
            ReviewRunner.LeaseRenewInterval = previousInterval;
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }

        static async Task WaitForAsync(Func<Task<bool>> condition)
        {
            for (var deadline = DateTime.UtcNow.AddSeconds(5); DateTime.UtcNow < deadline; await Task.Delay(20))
            {
                if (await condition())
                {
                    return;
                }
            }
        }
    }

    [Fact]
    public async Task Runner_renews_the_slot_lease_while_a_long_sandbox_step_runs()
    {
        // A large PR's prepare outlasts the 30-minute lease. Without renewal the reaper reclaims the slot
        // under the live command.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-lease-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 2);
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .On(
                request =>
                    request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/conversations",
                _ => Json("""{"threadId":"thread","dedicatedSandboxAccepted":true}""")
            )
            .OnJson(HttpMethod.Get, "/api/conversations?", "[]")
            .OnJson(HttpMethod.Put, "/metadata", "{}");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        var previousInterval = ReviewRunner.LeaseRenewInterval;
        ReviewRunner.LeaseRenewInterval = TimeSpan.FromMilliseconds(20);
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            async Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token)
            {
                if (phase == "eligibility")
                {
                    return new JsonObject
                    {
                        ["prId"] = "17",
                        ["status"] = "active",
                        ["isDraft"] = false,
                        ["headSha"] = new string('a', 40),
                        ["createdAt"] = DateTimeOffset.UtcNow.ToString("O"),
                    };
                }

                phase.Should().Be("prepare");
                var started = (await store.GetAsync<JsonObject>(ownerKey))![
                    "leaseExpiresAt"
                ]!.GetValue<DateTimeOffset>();
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(20, token);
                    var lease = (await store.GetAsync<JsonObject>(ownerKey))![
                        "leaseExpiresAt"
                    ]!.GetValue<DateTimeOffset>();
                    if (lease > started)
                    {
                        throw new InvalidOperationException("lease renewed during prepare");
                    }
                }
                throw new InvalidOperationException("lease never renewed during prepare");
            }
            await store.SetAsync(
                $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                new JsonObject
                {
                    ["17"] = new JsonObject
                    {
                        ["Lifecycle"] = "Open",
                        ["IsDraft"] = false,
                        ["HeadSha"] = new string('a', 40),
                    },
                }
            );
            var options = CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "test",
                "--execute",
            ]);
            var run = () =>
                ReviewRunner.RunAsync(
                    options,
                    config,
                    client,
                    Sandbox,
                    CancellationToken.None,
                    _ => Task.CompletedTask
                );
            (await run.Should().ThrowAsync<InvalidOperationException>())
                .Which.Message.Should()
                .Be("lease renewed during prepare");
        }
        finally
        {
            ReviewRunner.LeaseRenewInterval = previousInterval;
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Theory]
    [InlineData("old")]
    [InlineData("setup-expired")]
    [InlineData("recent")]
    [InlineData("future")]
    [InlineData("missing")]
    [InlineData("no-offset")]
    [InlineData("wrong-head")]
    [InlineData("old-pushed-recently")]
    [InlineData("old-readmitted")]
    public async Task Runner_creation_age_checks_live_before_claim_and_initial_send_without_releasing_prepared_owner(
        string scenario
    )
    {
        // An old PR whose current head was pushed within the limit is admitted like a recent one.
        var admitted = scenario is "recent" or "old-pushed-recently" or "old-readmitted";
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-age-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var now = DateTimeOffset.Parse("2026-10-07T22:00:00Z");
        var clock = now;
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 2);
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .On(
                request =>
                    request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/conversations",
                _ => Json("""{"threadId":"thread","dedicatedSandboxAccepted":true}""")
            )
            // No prior conversation exists for this PR: the durable host-title lookup finds none.
            .OnJson(HttpMethod.Get, "/api/conversations?", "[]")
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            .OnJson(HttpMethod.Post, "/messages", """{"inputId":"original","idempotencyKeyHonored":true}""")
            .OnJson(HttpMethod.Get, "/status?", """{"status":"Errored","runId":"run","response":null}""")
            .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        var reads = 0;
        var phases = new List<string>();
        Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token)
        {
            phases.Add(phase);
            if (phase == "eligibility")
            {
                reads++;
                var created = scenario switch
                {
                    "old" or "old-pushed-recently" or "old-readmitted" => now.AddHours(-73).ToString("O"),
                    "future" => now.AddSeconds(1).ToString("O"),
                    "missing" => null,
                    "no-offset" => "2026-10-07T21:00:00",
                    _ => now.AddHours(-72).ToString("O"),
                };
                return Task.FromResult(
                    new JsonObject
                    {
                        ["prId"] = "17",
                        ["status"] = "active",
                        ["isDraft"] = false,
                        ["headSha"] = new string(scenario == "wrong-head" ? 'f' : 'a', 40),
                        ["createdAt"] = created,
                    }
                );
            }
            if (phase == "prepare")
            {
                if (scenario == "setup-expired")
                {
                    clock = now.AddSeconds(1);
                }

                return Task.FromResult(
                    new JsonObject
                    {
                        ["mergeSha"] = new string('b', 40),
                        ["contextPath"] = "context",
                        ["reviewDirectory"] = "reviews",
                        ["baselineComments"] = new JsonArray(),
                    }
                );
            }
            return Task.FromResult(new JsonObject());
        }
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            await store.SetAsync(
                $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                new JsonObject
                {
                    ["17"] = new JsonObject
                    {
                        ["Lifecycle"] = "Open",
                        ["IsDraft"] = false,
                        ["HeadSha"] = new string('a', 40),
                        ["SourceUpdatedAt"] = scenario == "old-pushed-recently" ? now.AddHours(-1).ToString("O") : null,
                    },
                }
            );
            if (scenario == "old-readmitted")
            {
                await store.SetAsync(
                    attemptKey,
                    new JsonObject
                    {
                        ["repository"] = repo.DisplayName,
                        ["prId"] = "17",
                        ["slot"] = 2,
                        ["headSha"] = new string('a', 40),
                        ["stage"] = "failed-released",
                        ["cleanupState"] = "released",
                        ["claimToken"] = "earlier",
                        ["readmittedHead"] = new string('a', 40),
                        ["readmittedAt"] = now.AddHours(-1).ToString("O"),
                    }
                );
            }

            var options = CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "test",
                "--max-age-hours",
                "72",
                "--execute",
            ]);
            var run = () =>
                ReviewRunner.RunAsync(
                    options,
                    config,
                    client,
                    Sandbox,
                    CancellationToken.None,
                    _ => Task.CompletedTask,
                    () => clock
                );
            await run.Should().ThrowAsync<InvalidOperationException>();
            var messages = handler.Requests.Count(r =>
                r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
            );
            messages.Should().Be(admitted ? 1 : 0);
            phases.Should().NotContain("cleanup");
            var owner = await store.GetAsync<JsonObject>(ownerKey);
            var attempt = await store.GetAsync<JsonObject>(attemptKey);
            if (admitted || scenario == "setup-expired")
            {
                reads.Should().Be(2);
                owner!["state"]!.GetValue<string>().Should().Be("owned");
                if (scenario == "setup-expired")
                {
                    attempt!["reviewIdempotencyKey"].Should().BeNull();
                }

                if (scenario == "old-readmitted")
                {
                    // Both halves carry over, and the readmit time is kept rather than refreshed, so it still expires.
                    attempt!["readmittedHead"]!.GetValue<string>().Should().Be(new string('a', 40));
                    attempt["readmittedAt"]!.GetValue<string>().Should().Be(now.AddHours(-1).ToString("O"));
                }
            }
            else
            {
                reads.Should().Be(1);
                owner.Should().BeNull();
                attempt.Should().BeNull();
                phases.Should().Equal("eligibility");
            }
            (await store.GetAsync<JsonObject>($"reviewd/review-run/{repo.NormalizedKey}/17")).Should().BeNull();
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    // 2026-10-20: a cold gateway catalog made the host answer the review send with 503, and the PR was held
    // for hours. The send must be retried with the same idempotency key instead.
    [Fact]
    public async Task Runner_retries_a_503_review_send_with_the_same_idempotency_key()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-send503-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var now = DateTimeOffset.Parse("2026-10-07T22:00:00Z");
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .On(
                request =>
                    request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/conversations",
                _ => Json("""{"threadId":"thread","dedicatedSandboxAccepted":true}""")
            )
            .OnJson(HttpMethod.Get, "/api/conversations?", "[]")
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            .OnSequence(
                HttpMethod.Post,
                "/messages",
                (HttpStatusCode.ServiceUnavailable, "{}"),
                (HttpStatusCode.ServiceUnavailable, "{}"),
                (HttpStatusCode.OK, """{"inputId":"original","idempotencyKeyHonored":true}""")
            )
            .OnJson(HttpMethod.Get, "/status?", """{"status":"Errored","runId":"run","response":null}""")
            .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token) =>
            Task.FromResult(
                phase switch
                {
                    "eligibility" => new JsonObject
                    {
                        ["prId"] = "17",
                        ["status"] = "active",
                        ["isDraft"] = false,
                        ["headSha"] = new string('a', 40),
                        ["createdAt"] = now.AddHours(-1).ToString("O"),
                    },
                    "prepare" => new JsonObject
                    {
                        ["mergeSha"] = new string('b', 40),
                        ["contextPath"] = "context",
                        ["reviewDirectory"] = "reviews",
                        ["baselineComments"] = new JsonArray(),
                    },
                    _ => [],
                }
            );
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            await store.SetAsync(
                $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                new JsonObject
                {
                    ["17"] = new JsonObject
                    {
                        ["Lifecycle"] = "Open",
                        ["IsDraft"] = false,
                        ["HeadSha"] = new string('a', 40),
                    },
                }
            );
            var options = CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "test",
                "--max-age-hours",
                "72",
                "--execute",
            ]);
            var delays = 0;
            var run = () =>
                ReviewRunner.RunAsync(
                    options,
                    config,
                    client,
                    Sandbox,
                    CancellationToken.None,
                    _ =>
                    {
                        delays++;
                        return Task.CompletedTask;
                    },
                    () => now
                );

            // The scripted run then errors; this test only cares how the send got there.
            await run.Should().ThrowAsync<InvalidOperationException>();

            var sends = handler
                .Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
                .Select(r => r.Body)
                .ToList();
            sends.Should().HaveCount(3);
            sends.Distinct().Should().ContainSingle("every resend carries the same idempotency key");
            delays.Should().BeGreaterThanOrEqualTo(2 * ReviewRunner.SendRetryPolls);
            var attempt = await store.GetAsync<JsonObject>($"reviewd/review-attempt/{repo.NormalizedKey}/17");
            attempt!["reviewInputId"]!.GetValue<string>().Should().Be("original");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    // A sweep that resets the slot while the send waits out a 503 has handed the slot on: the resend must not go out
    // on it, and the run must not overwrite the attempt the reset recorded, even when the wait is then cancelled
    // and the run stops on that error instead of reaching the claim check before the resend.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_503_resend_is_not_sent_once_a_sweep_reset_the_slot_during_the_wait(bool waitCancelled)
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-send503-lost-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 2);
        var now = DateTimeOffset.Parse("2026-10-07T22:00:00Z");
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .On(
                request =>
                    request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/conversations",
                _ => Json("""{"threadId":"thread","dedicatedSandboxAccepted":true}""")
            )
            .OnJson(HttpMethod.Get, "/api/conversations?", "[]")
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            .OnSequence(
                HttpMethod.Post,
                "/messages",
                (HttpStatusCode.ServiceUnavailable, "{}"),
                (HttpStatusCode.OK, """{"inputId":"original","idempotencyKeyHonored":true}""")
            )
            .OnJson(HttpMethod.Get, "/status?", """{"status":"Completed","runId":"run","response":{"text":"done"}}""")
            .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token) =>
            Task.FromResult(
                phase switch
                {
                    "eligibility" => new JsonObject
                    {
                        ["prId"] = "17",
                        ["status"] = "active",
                        ["isDraft"] = false,
                        ["headSha"] = new string('a', 40),
                        ["createdAt"] = now.AddHours(-1).ToString("O"),
                    },
                    "prepare" => new JsonObject
                    {
                        ["mergeSha"] = new string('b', 40),
                        ["contextPath"] = "context",
                        ["reviewDirectory"] = "reviews",
                        ["baselineComments"] = new JsonArray(),
                    },
                    _ => [],
                }
            );
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            await store.SetAsync(
                $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                new JsonObject
                {
                    ["17"] = new JsonObject
                    {
                        ["Lifecycle"] = "Open",
                        ["IsDraft"] = false,
                        ["HeadSha"] = new string('a', 40),
                    },
                }
            );
            var options = CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "test",
                "--max-age-hours",
                "72",
                "--execute",
            ]);
            var reset = false;
            var run = () =>
                ReviewRunner.RunAsync(
                    options,
                    config,
                    client,
                    Sandbox,
                    CancellationToken.None,
                    async token =>
                    {
                        // The first wait after the 503 is where the sweep resets the slot.
                        if (reset)
                        {
                            return;
                        }

                        reset = true;
                        var attempt = (await store.GetAsync<JsonObject>(attemptKey))!;
                        attempt["stage"] = "failed-released";
                        await SlotRelease.ReleaseAsync(
                            connection,
                            ownerKey,
                            attempt["claimToken"]!.GetValue<string>(),
                            attemptKey,
                            attempt,
                            token
                        );
                        if (waitCancelled)
                        {
                            throw new OperationCanceledException("The wait was cancelled after the reset.");
                        }
                    },
                    () => now
                );

            await run.Should().ThrowAsync<ReviewRunner.SlotClaimLostException>();
            reset.Should().BeTrue();
            handler
                .Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
                .Should()
                .ContainSingle("the resend after the reset is never sent");
            var left = (await store.GetAsync<JsonObject>(attemptKey))!;
            left["stage"]!.GetValue<string>().Should().Be("failed-released", "the run saved nothing over the reset");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    // Boundary case for the retry loop above: success on exactly the LAST allowed send
    // (SendAttempts == 11, so 10 failures then a success on attempt 11). Proves the full retry budget
    // is usable, not just the first couple of retries.
    [Fact]
    public async Task Runner_retries_a_503_review_send_up_to_the_last_allowed_attempt_then_succeeds()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-send503-last-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var now = DateTimeOffset.Parse("2026-10-07T22:00:00Z");
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .On(
                request =>
                    request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/conversations",
                _ => Json("""{"threadId":"thread","dedicatedSandboxAccepted":true}""")
            )
            .OnJson(HttpMethod.Get, "/api/conversations?", "[]")
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            .OnSequence(
                HttpMethod.Post,
                "/messages",
                (HttpStatusCode.ServiceUnavailable, "{}"),
                (HttpStatusCode.ServiceUnavailable, "{}"),
                (HttpStatusCode.ServiceUnavailable, "{}"),
                (HttpStatusCode.ServiceUnavailable, "{}"),
                (HttpStatusCode.ServiceUnavailable, "{}"),
                (HttpStatusCode.ServiceUnavailable, "{}"),
                (HttpStatusCode.ServiceUnavailable, "{}"),
                (HttpStatusCode.ServiceUnavailable, "{}"),
                (HttpStatusCode.ServiceUnavailable, "{}"),
                (HttpStatusCode.ServiceUnavailable, "{}"),
                (HttpStatusCode.OK, """{"inputId":"original","idempotencyKeyHonored":true}""")
            )
            .OnJson(HttpMethod.Get, "/status?", """{"status":"Errored","runId":"run","response":null}""")
            .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token) =>
            Task.FromResult(
                phase switch
                {
                    "eligibility" => new JsonObject
                    {
                        ["prId"] = "17",
                        ["status"] = "active",
                        ["isDraft"] = false,
                        ["headSha"] = new string('a', 40),
                        ["createdAt"] = now.AddHours(-1).ToString("O"),
                    },
                    "prepare" => new JsonObject
                    {
                        ["mergeSha"] = new string('b', 40),
                        ["contextPath"] = "context",
                        ["reviewDirectory"] = "reviews",
                        ["baselineComments"] = new JsonArray(),
                    },
                    _ => [],
                }
            );
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            await store.SetAsync(
                $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                new JsonObject
                {
                    ["17"] = new JsonObject
                    {
                        ["Lifecycle"] = "Open",
                        ["IsDraft"] = false,
                        ["HeadSha"] = new string('a', 40),
                    },
                }
            );
            var options = CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "test",
                "--max-age-hours",
                "72",
                "--execute",
            ]);
            var delays = 0;
            var run = () =>
                ReviewRunner.RunAsync(
                    options,
                    config,
                    client,
                    Sandbox,
                    CancellationToken.None,
                    _ =>
                    {
                        delays++;
                        return Task.CompletedTask;
                    },
                    () => now
                );

            // The scripted run errors AFTER the send succeeds (via the Errored status, same as the
            // sibling test above); this test only cares that the 11th send was still attempted and
            // accepted rather than the loop giving up before the documented budget was exhausted.
            await run.Should().ThrowAsync<InvalidOperationException>();

            var sends = handler
                .Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
                .Select(r => r.Body)
                .ToList();
            sends.Should().HaveCount(ReviewRunner.SendAttempts);
            sends.Distinct().Should().ContainSingle("every resend carries the same idempotency key");
            delays.Should().BeGreaterThanOrEqualTo((ReviewRunner.SendAttempts - 1) * ReviewRunner.SendRetryPolls);
            var attempt = await store.GetAsync<JsonObject>($"reviewd/review-attempt/{repo.NormalizedKey}/17");
            attempt!["reviewInputId"]!.GetValue<string>().Should().Be("original");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    // The other boundary: exhausting the documented 11-send retry budget without ever succeeding. The
    // 11th 503 is NOT retried (`sendAttempt < SendAttempts` is false at that point), so it must escape
    // as the transport failure itself rather than being silently absorbed or retried forever.
    [Fact]
    public async Task Runner_stops_retrying_a_503_review_send_once_the_retry_budget_is_exhausted()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-send503-exhausted-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var now = DateTimeOffset.Parse("2026-10-07T22:00:00Z");
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .On(
                request =>
                    request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/conversations",
                _ => Json("""{"threadId":"thread","dedicatedSandboxAccepted":true}""")
            )
            .OnJson(HttpMethod.Get, "/api/conversations?", "[]")
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            // A single entry; OnSequence repeats the last response once exhausted, so every send gets
            // a 503 — the host never recovers in this scenario.
            .OnSequence(HttpMethod.Post, "/messages", (HttpStatusCode.ServiceUnavailable, "{}"))
            .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token) =>
            Task.FromResult(
                phase switch
                {
                    "eligibility" => new JsonObject
                    {
                        ["prId"] = "17",
                        ["status"] = "active",
                        ["isDraft"] = false,
                        ["headSha"] = new string('a', 40),
                        ["createdAt"] = now.AddHours(-1).ToString("O"),
                    },
                    "prepare" => new JsonObject
                    {
                        ["mergeSha"] = new string('b', 40),
                        ["contextPath"] = "context",
                        ["reviewDirectory"] = "reviews",
                        ["baselineComments"] = new JsonArray(),
                    },
                    _ => [],
                }
            );
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            await store.SetAsync(
                $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                new JsonObject
                {
                    ["17"] = new JsonObject
                    {
                        ["Lifecycle"] = "Open",
                        ["IsDraft"] = false,
                        ["HeadSha"] = new string('a', 40),
                    },
                }
            );
            var options = CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "test",
                "--max-age-hours",
                "72",
                "--execute",
            ]);
            var delays = 0;
            var run = () =>
                ReviewRunner.RunAsync(
                    options,
                    config,
                    client,
                    Sandbox,
                    CancellationToken.None,
                    _ =>
                    {
                        delays++;
                        return Task.CompletedTask;
                    },
                    () => now
                );

            // The 11th attempt is not retried, so the send's own transport failure must escape
            // unchanged rather than the run reporting some other, unrelated terminal error.
            var thrown = await run.Should().ThrowAsync<HttpRequestException>();
            thrown.Which.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

            var sends = handler
                .Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
                .Select(r => r.Body)
                .ToList();
            sends.Should().HaveCount(ReviewRunner.SendAttempts, "no retry follows the last allowed attempt");
            sends.Distinct().Should().ContainSingle("every resend carries the same idempotency key");
            delays.Should().BeGreaterThanOrEqualTo((ReviewRunner.SendAttempts - 1) * ReviewRunner.SendRetryPolls);
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    /// <summary>
    /// A re-review's writes to its prior conversation before the claim, its model switch and then its thaw, load its
    /// agent; a host whose sandbox tools are not ready refuses either with 503 sandbox_unavailable. Each is retried on
    /// the send's bound, then the review is sent; a host that never recovers fails the run with the 503 after the last
    /// attempt and nothing is sent. A binding cleared during a backoff stops the next attempt before it reaches the host.
    /// </summary>
    [Theory]
    [InlineData("unfreeze", 2, false)]
    [InlineData("unfreeze", int.MaxValue, false)]
    [InlineData("unfreeze", 1, true)]
    [InlineData("provider", 2, false)]
    [InlineData("provider", int.MaxValue, false)]
    [InlineData("provider", 1, true)]
    public async Task Runner_retries_a_503_switch_or_thaw_of_the_prior_conversation_until_its_binding_is_cleared(
        string refused,
        int refusals,
        bool unbindInBackoff
    )
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-thaw-503-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var thaws = 0;
        var switches = 0;
        // A "provider" case starts on another model, so the re-review switches it before the thaw.
        var switched = refused != "provider";
        static HttpResponseMessage Unavailable() =>
            new(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("""{"error":"sandbox_unavailable","code":"sandbox_unavailable"}"""),
            };
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .On(
                request =>
                    request.Method == HttpMethod.Get
                    && request.RequestUri!.ToString().Contains("/api/conversations?", StringComparison.Ordinal),
                _ =>
                    Json(
                        $$"""[{"threadId":"prior","title":"Nova-17-99999999","workspace":"workspace","mode":"workspace-agent","provider":"{{(
                            switched ? "test" : "old"
                        )}}","lastUpdated":1,"clientToolsDisabled":true}]"""
                    )
            )
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            .On(
                request =>
                    request.Method == HttpMethod.Post
                    && request.RequestUri!.AbsolutePath.EndsWith("/prior/provider", StringComparison.Ordinal),
                _ =>
                {
                    if (++switches <= (refused == "provider" ? refusals : 0))
                    {
                        return Unavailable();
                    }
                    switched = true;
                    return Json("{}");
                }
            )
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/unfreeze", StringComparison.Ordinal),
                _ =>
                    ++thaws <= (refused == "unfreeze" ? refusals : 0)
                        ? Unavailable()
                        : new HttpResponseMessage(HttpStatusCode.Accepted)
                        {
                            Content = new StringContent("""{"threadId":"prior","frozen":false}"""),
                        }
            )
            .OnJson(HttpMethod.Get, "/prior/messages", Transcript(("User", ReviewPrompt('a')), ("Assistant", "Done.")))
            .OnJson(HttpMethod.Post, "/messages", """{"inputId":"original","idempotencyKeyHonored":true}""")
            .OnJson(HttpMethod.Get, "/status?", """{"status":"Errored","runId":"run","response":null}""")
            .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        static Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token) =>
            Task.FromResult(
                phase switch
                {
                    "eligibility" => new JsonObject
                    {
                        ["prId"] = "17",
                        ["status"] = "active",
                        ["isDraft"] = false,
                        ["headSha"] = new string('a', 40),
                    },
                    "prepare" => new JsonObject
                    {
                        ["mergeSha"] = new string('b', 40),
                        ["contextPath"] = "context",
                        ["reviewDirectory"] = "reviews",
                        ["baselineComments"] = new JsonArray(),
                    },
                    _ => [],
                }
            );
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await new SqliteKvStore(connection).SetAsync(
                $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                new JsonObject
                {
                    ["17"] = new JsonObject
                    {
                        ["Lifecycle"] = "Open",
                        ["IsDraft"] = false,
                        ["HeadSha"] = new string('a', 40),
                    },
                }
            );
            var options = CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "test",
                "--execute",
            ]);
            var delays = 0;
            var cleared = false;
            var run = () =>
                ReviewRunner.RunAsync(
                    options,
                    config,
                    client,
                    Sandbox,
                    CancellationToken.None,
                    async _ =>
                    {
                        delays++;
                        // An operator unbinds the PR while the run waits out the first 503.
                        if (unbindInBackoff && !cleared && (refused == "provider" ? switches : thaws) > 0)
                        {
                            cleared = await PrThreadBindings.ClearAsync(
                                database,
                                repo,
                                "17",
                                "prior",
                                CancellationToken.None
                            );
                            cleared.Should().BeTrue("the title match bound the PR to the prior conversation");
                        }
                    },
                    () => DateTimeOffset.UtcNow
                );

            var sends = () =>
                handler.Requests.Count(r =>
                    r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                );
            var refusedWrites = () => refused == "provider" ? switches : thaws;
            if (unbindInBackoff)
            {
                // The clear is read before the next attempt, so the refused write is not repeated and, after a refused
                // switch, the conversation is never thawed.
                (await run.Should().ThrowExactlyAsync<ReviewRunner.ReviewNotAdmittedException>())
                    .Which.Message.Should()
                    .Contain("binding was cleared");
                refusedWrites().Should().Be(1, "no write follows a clear made during its backoff");
                thaws.Should().Be(refused == "provider" ? 0 : 1);
                sends().Should().Be(0);
            }
            else if (refusals == int.MaxValue)
            {
                // The last attempt is not retried: its 503 escapes unchanged, before anything is sent.
                (await run.Should().ThrowAsync<HttpRequestException>())
                    .Which.StatusCode.Should()
                    .Be(HttpStatusCode.ServiceUnavailable);
                refusedWrites().Should().Be(ReviewRunner.SendAttempts, "no retry follows the last allowed attempt");
                thaws.Should().Be(refused == "provider" ? 0 : ReviewRunner.SendAttempts);
                sends().Should().Be(0, "a review must not be sent into a conversation that never thawed");
                delays.Should().BeGreaterThanOrEqualTo((ReviewRunner.SendAttempts - 1) * ReviewRunner.SendRetryPolls);
            }
            else
            {
                // Past the thaw the run goes on as any admitted review does (the fake's status then fails it).
                (await run.Should().ThrowAsync<InvalidOperationException>())
                    .Which.Message.Should()
                    .NotBe("PR is not eligible for review.");
                refusedWrites().Should().Be(refusals + 1, "each refused write is retried until one is accepted");
                switched.Should().BeTrue();
                thaws.Should().Be(refused == "provider" ? 1 : refusals + 1);
                sends().Should().Be(1, "the thawed conversation gets its review");
                delays.Should().BeGreaterThanOrEqualTo(refusals * ReviewRunner.SendRetryPolls);
            }
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Theory]
    [InlineData(false, "99999999")]
    [InlineData(true, "99999999")]
    [InlineData(false, "aaaaaaaa")]
    public async Task Runner_admits_pr_whose_prior_conversation_is_idle_and_refuses_one_still_running(
        bool running,
        string priorHead
    )
    {
        // The prior review's receipt lives in whichever db ran it; this db only sees the host conversation.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-prior-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .OnJson(
                HttpMethod.Get,
                "/api/conversations?",
                $$"""[{"threadId":"prior","title":"Nova-17-{{priorHead}}","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1,"clientToolsDisabled":true}]"""
            )
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            // A provider that cannot freeze (Copilot, Codex, Claude SDK loops) refuses the thaw; it was never frozen.
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/unfreeze", StringComparison.Ordinal),
                _ => new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("""{"error":"not_freezable","threadId":"prior"}"""),
                }
            )
            .OnJson(HttpMethod.Get, "/prior/messages", Transcript(("User", ReviewPrompt('a')), ("Assistant", "Done.")))
            .OnJson(HttpMethod.Post, "/messages", """{"inputId":"original","idempotencyKeyHonored":true}""")
            .OnJson(HttpMethod.Get, "/status?", """{"status":"Errored","runId":"run","response":null}""")
            .OnJson(
                HttpMethod.Get,
                "/run-state",
                running
                    ? """{"isInProgress":true,"currentRunId":"run"}"""
                    : """{"isInProgress":false,"currentRunId":null}"""
            )
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        static Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token) =>
            Task.FromResult(
                phase switch
                {
                    "eligibility" => new JsonObject
                    {
                        ["prId"] = "17",
                        ["status"] = "active",
                        ["isDraft"] = false,
                        ["headSha"] = new string('a', 40),
                    },
                    "prepare" => new JsonObject
                    {
                        ["mergeSha"] = new string('b', 40),
                        ["contextPath"] = "context",
                        ["reviewDirectory"] = "reviews",
                        ["baselineComments"] = new JsonArray(),
                    },
                    _ => [],
                }
            );
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await new SqliteKvStore(connection).SetAsync(
                $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                new JsonObject
                {
                    ["17"] = new JsonObject
                    {
                        ["Lifecycle"] = "Open",
                        ["IsDraft"] = false,
                        ["HeadSha"] = new string('a', 40),
                    },
                }
            );
            var options = CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "test",
                "--execute",
            ]);
            var run = () =>
                ReviewRunner.RunAsync(
                    options,
                    config,
                    client,
                    Sandbox,
                    CancellationToken.None,
                    _ => Task.CompletedTask,
                    () => DateTimeOffset.UtcNow
                );
            // A conversation that already ran the live head's review means another db reviewed this revision.
            var sameHead = priorHead == "aaaaaaaa";
            if (sameHead)
            {
                await run.Should()
                    .ThrowAsync<InvalidOperationException>()
                    .WithMessage("PR head was already reviewed by another run; skipped.");
            }
            else if (running)
            {
                await run.Should().ThrowAsync<ReviewRunner.ReviewDeferredException>();
            }
            else
            {
                (await run.Should().ThrowAsync<InvalidOperationException>())
                    .Which.Message.Should()
                    .NotBe("PR is not eligible for review.");
            }

            handler
                .Requests.Count(r =>
                    r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                )
                .Should()
                .Be(running || sameHead ? 0 : 1);
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Theory]
    [InlineData("never-sent")]
    [InlineData("prompt-without-output")]
    [InlineData("earlier-head")]
    [InlineData("completed")]
    public async Task Runner_skips_a_head_only_when_its_titled_conversation_shows_the_review_ran(string history)
    {
        // The title is stamped before the review is sent. A send that failed (a 503) left "Nova-17-aaaaaaaa" on a
        // conversation that reviewed nothing, and every later batch skipped the PR as already reviewed.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-titled-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var transcript = history switch
        {
            "never-sent" => Transcript(),
            "prompt-without-output" => Transcript(("User", ReviewPrompt('a'))),
            // An earlier head's review, retitled for the live head just before its own send failed.
            "earlier-head" => Transcript(("User", ReviewPrompt('d')), ("Assistant", "Done.")),
            _ => Transcript(("User", ReviewPrompt('a')), ("Assistant", "Done.")),
        };
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .OnJson(
                HttpMethod.Get,
                "/api/conversations?",
                """[{"threadId":"prior","title":"Nova-17-aaaaaaaa","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1,"clientToolsDisabled":true}]"""
            )
            .OnJson(HttpMethod.Get, "/prior/messages", transcript)
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/unfreeze", StringComparison.Ordinal),
                _ => new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("""{"error":"not_freezable","threadId":"prior"}"""),
                }
            )
            .OnJson(HttpMethod.Post, "/messages", """{"inputId":"original","idempotencyKeyHonored":true}""")
            .OnJson(HttpMethod.Get, "/status?", """{"status":"Errored","runId":"run","response":null}""")
            .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        static Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token) =>
            Task.FromResult(
                phase == "prepare"
                    ? new JsonObject
                    {
                        ["mergeSha"] = new string('b', 40),
                        ["contextPath"] = "context",
                        ["reviewDirectory"] = "reviews",
                        ["baselineComments"] = new JsonArray(),
                    }
                    : []
            );
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await new SqliteKvStore(connection).SetAsync(
                $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                new JsonObject
                {
                    ["17"] = new JsonObject
                    {
                        ["Lifecycle"] = "Open",
                        ["IsDraft"] = false,
                        ["HeadSha"] = new string('a', 40),
                    },
                }
            );
            var options = CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "test",
                "--execute",
            ]);
            var run = () =>
                ReviewRunner.RunAsync(
                    options,
                    config,
                    client,
                    Sandbox,
                    CancellationToken.None,
                    _ => Task.CompletedTask,
                    () => DateTimeOffset.UtcNow
                );
            var failure = (await run.Should().ThrowAsync<InvalidOperationException>()).Which;
            var sends = handler
                .Requests.Where(r =>
                    r.Method == HttpMethod.Post
                    && r.Uri.AbsolutePath.EndsWith("/prior/messages", StringComparison.Ordinal)
                )
                .ToList();
            if (history == "completed")
            {
                failure.Message.Should().Be("PR head was already reviewed by another run; skipped.");
                sends.Should().BeEmpty();
                return;
            }
            // The titled conversation is reused, and the review is sent into it.
            failure.Message.Should().NotBe("PR head was already reviewed by another run; skipped.");
            sends.Should().ContainSingle();
            // Only a conversation that holds an earlier review is told it has one.
            const string reReview = "This conversation already reviewed an earlier revision";
            if (history == "earlier-head")
            {
                sends[0].Body.Should().Contain(reReview);
            }
            else
            {
                sends[0].Body.Should().NotContain(reReview);
            }
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Theory]
    [InlineData(null)]
    // A conversation titled for a head, as rounds were before the head left the title, is continued, not replaced.
    [InlineData("Nova-17-99999999")]
    public async Task Every_round_of_a_pr_continues_one_conversation_under_one_title_whichever_db_runs_it(
        string? earlierTitle
    )
    {
        // Each round runs from a fresh db, as a new batch does, so only the host knows the PR's conversation.
        var databases = new List<string>();
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var titles = new Dictionary<string, string>();
        var previews = new Dictionary<string, string>();
        var prompts = new List<string>();
        var stamped = new List<string>();
        var provisions = 0;
        if (earlierTitle is not null)
        {
            titles["thread"] = earlierTitle;
            prompts.Add(ReviewPrompt('9'));
        }
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .On(
                request =>
                    request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/conversations",
                _ =>
                {
                    provisions++;
                    titles["thread"] = "New conversation";
                    return Json("""{"threadId":"thread","dedicatedSandboxAccepted":true}""");
                }
            )
            .On(
                request =>
                    request.Method == HttpMethod.Get
                    && request.RequestUri!.PathAndQuery.StartsWith("/api/conversations?", StringComparison.Ordinal),
                _ =>
                    Json(
                        new JsonArray(
                            titles
                                .Select(row =>
                                    (JsonNode)
                                        new JsonObject
                                        {
                                            ["threadId"] = row.Key,
                                            ["title"] = row.Value,
                                            ["preview"] = previews.GetValueOrDefault(row.Key),
                                            ["workspace"] = "workspace",
                                            ["mode"] = "workspace-agent",
                                            ["provider"] = "test",
                                            ["lastUpdated"] = 1,
                                            ["clientToolsDisabled"] = true,
                                        }
                                )
                                .ToArray()
                        ).ToJsonString()
                    )
            )
            .OnAsync(
                request => request.Method == HttpMethod.Put,
                async request =>
                {
                    var metadata = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!;
                    titles["thread"] = metadata["title"]!.GetValue<string>();
                    previews["thread"] = metadata["preview"]!.GetValue<string>();
                    stamped.Add($"{titles["thread"]} ({previews["thread"]})");
                    return Json("{}");
                }
            )
            // The host's transcript: every prompt sent, each answered.
            .On(
                request =>
                    request.Method == HttpMethod.Get
                    && request.RequestUri!.AbsolutePath == "/api/conversations/thread/messages",
                _ =>
                    Json(
                        Transcript([
                            .. prompts.SelectMany(prompt => new[] { ("User", prompt), ("Assistant", "Done.") }),
                        ])
                    )
            )
            .OnAsync(
                request =>
                    request.Method == HttpMethod.Post
                    && request.RequestUri!.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal),
                async request =>
                {
                    prompts.Add(
                        JsonNode.Parse(await request.Content!.ReadAsStringAsync())!["text"]!.GetValue<string>()
                    );
                    return Json($$"""{"inputId":"input{{prompts.Count}}","idempotencyKeyHonored":true}""");
                }
            )
            .OnJson(HttpMethod.Post, "/unfreeze", """{"threadId":"thread","frozen":false}""")
            .OnJson(HttpMethod.Get, "/status?", """{"status":"Completed","runId":"run","response":{"text":"done"}}""")
            .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        static Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token) =>
            Task.FromResult(
                phase switch
                {
                    "prepare" => new JsonObject
                    {
                        ["mergeSha"] = new string('b', 40),
                        ["contextPath"] = "context",
                        ["reviewDirectory"] = "reviews",
                        ["baselineComments"] = new JsonArray(),
                    },
                    "commit" => ScriptedReviewRun.Committed(),
                    "cleanup" => new JsonObject
                    {
                        ["claimToken"] = args["claimToken"]!.DeepClone(),
                        ["cleanBaselineVerified"] = true,
                        ["evidencePreserved"] = true,
                    },
                    _ => new JsonObject { ["ok"] = true },
                }
            );
        async Task<string> RoundAsync(char head)
        {
            var database = Path.Combine(Path.GetTempPath(), $"reviewd-rounds-{Guid.NewGuid():N}.db");
            databases.Add(database);
            using (var connection = PrThreadBindings.Connection(database))
            {
                await new SqliteKvStore(connection).SetAsync(
                    $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                    new JsonObject
                    {
                        ["17"] = new JsonObject
                        {
                            ["Lifecycle"] = "Open",
                            ["IsDraft"] = false,
                            ["HeadSha"] = new string(head, 40),
                        },
                    }
                );
            }
            var sent = prompts.Count;
            await ReviewRunner.RunAsync(
                CliOptions.Parse([
                    "review",
                    "run",
                    "--repo",
                    repo.DisplayName,
                    "--pr",
                    "17",
                    "--slot",
                    "2",
                    "--db",
                    database,
                    "--session",
                    "session",
                    "--workspace",
                    "workspace",
                    "--provider",
                    "test",
                    "--execute",
                ]),
                config,
                new LmStreamingS2SClient(http, null, null, null),
                Sandbox,
                CancellationToken.None,
                _ => Task.CompletedTask
            );
            (await PrThreadBindings.GetAsync(database, repo, "17", CancellationToken.None)).Should().Be("thread");
            return prompts[sent];
        }
        try
        {
            var first = await RoundAsync('a');
            var second = await RoundAsync('c');

            provisions.Should().Be(earlierTitle is null ? 1 : 0);
            handler
                .Requests.Where(r =>
                    r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                )
                .Should()
                .OnlyContain(r => r.Uri.AbsolutePath == "/api/conversations/thread/messages");
            stamped.Should().Equal("Nova-17 (head aaaaaaaa)", "Nova-17 (head cccccccc)");
            first.Should().Contain(new string('a', 40));
            second
                .Should()
                .Contain(new string('c', 40))
                .And.Contain("This conversation already reviewed an earlier revision");
            // A third db admitting the head the second round reviewed finds that review in the PR's conversation.
            var again = () => RoundAsync('c');
            await again
                .Should()
                .ThrowAsync<InvalidOperationException>()
                .WithMessage("PR head was already reviewed by another run; skipped.");
            stamped.Should().HaveCount(2);
        }
        finally
        {
            foreach (var database in databases)
            {
                ReviewdSqlitePools.Clear(database);
                File.Delete(database);
            }
        }
    }

    // The persisted-message rows the host's GET api/conversations/{threadId}/messages returns.
    internal static string Transcript(params (string Role, string Text)[] messages) =>
        new JsonArray(
            messages
                .Select(message =>
                    (JsonNode)
                        new JsonObject
                        {
                            ["messageType"] = "text",
                            ["role"] = message.Role,
                            ["timestamp"] = 1,
                            ["messageJson"] = new JsonObject { ["text"] = message.Text }.ToJsonString(),
                        }
                )
                .ToArray()
        ).ToJsonString();

    internal static string ReviewPrompt(char head) =>
        $"Review org/project/Nova PR #17 in slot Nova-2.\nExpected source head {new string(head, 40)}; prepared merge {new string('b', 40)}.";

    [Theory]
    [InlineData('d')]
    [InlineData('a')]
    public async Task Runner_replaces_a_released_attempt_only_when_the_head_moved_on(char attemptHead)
    {
        // The reaper released slot 2 at review-completed; the stage stayed and the conversation is idle.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-released-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .OnJson(
                HttpMethod.Get,
                "/api/conversations?",
                """[{"threadId":"prior","title":"Nova-17-dddddddd","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1,"clientToolsDisabled":true}]"""
            )
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/unfreeze", StringComparison.Ordinal),
                _ => new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("""{"error":"not_freezable","threadId":"prior"}"""),
                }
            )
            .OnJson(HttpMethod.Post, "/messages", """{"inputId":"original","idempotencyKeyHonored":true}""")
            .OnJson(HttpMethod.Get, "/status?", """{"status":"Errored","runId":"run","response":null}""")
            .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        static Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token) =>
            Task.FromResult(
                phase switch
                {
                    "eligibility" => new JsonObject
                    {
                        ["prId"] = "17",
                        ["status"] = "active",
                        ["isDraft"] = false,
                        ["headSha"] = new string('a', 40),
                    },
                    "prepare" => new JsonObject
                    {
                        ["mergeSha"] = new string('b', 40),
                        ["contextPath"] = "context",
                        ["reviewDirectory"] = "reviews",
                        ["baselineComments"] = new JsonArray(),
                    },
                    _ => [],
                }
            );
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            await store.SetAsync(
                $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                new JsonObject
                {
                    ["17"] = new JsonObject
                    {
                        ["Lifecycle"] = "Open",
                        ["IsDraft"] = false,
                        ["HeadSha"] = new string('a', 40),
                    },
                }
            );
            await store.SetAsync(
                attemptKey,
                new JsonObject
                {
                    ["repository"] = repo.DisplayName,
                    ["prId"] = "17",
                    ["slot"] = 2,
                    ["workspaceId"] = "workspace",
                    ["stage"] = "review-completed",
                    ["cleanupState"] = "released",
                    ["claimToken"] = "earlier-claim",
                    ["reviewInputId"] = "earlier-input",
                    ["threadId"] = "prior",
                    ["headSha"] = new string(attemptHead, 40),
                }
            );
            var options = CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "test",
                "--execute",
            ]);
            var run = () =>
                ReviewRunner.RunAsync(
                    options,
                    config,
                    client,
                    Sandbox,
                    CancellationToken.None,
                    _ => Task.CompletedTask,
                    () => DateTimeOffset.UtcNow
                );
            var earlierHead = attemptHead == 'd';
            var failure = (await run.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
            var messages = handler.Requests.Count(r =>
                r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
            );
            using var history = connection.CreateCommand();
            history.CommandText = "SELECT value FROM cache WHERE key LIKE 'reviewd/attempt-history/%'";
            var archived = await history.ExecuteScalarAsync() as string;
            if (earlierHead)
            {
                // The new head is reviewed fresh, and the attempt it overwrites is kept in history.
                failure.Should().NotStartWith("An incomplete review attempt exists");
                messages.Should().Be(1);
                archived.Should().Contain("earlier-claim");
            }
            else
            {
                // The same head may already have posted, so it is never re-sent.
                failure.Should().StartWith("An incomplete review attempt exists");
                messages.Should().Be(0);
                archived.Should().BeNull();
                (await store.GetAsync<JsonObject>(attemptKey))!["claimToken"]!
                    .GetValue<string>()
                    .Should()
                    .Be("earlier-claim");
            }
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Theory]
    [InlineData("prior", 1, null, true, null)]
    [InlineData("other", 1, "PR head was already reviewed by another run; skipped.", true, null)]
    // The batch can admit a failed entry again without a new pick, so the runner holds the reset cap too.
    [InlineData("prior", 3, "PR head was reset 3 times; skipped until a new push.", true, null)]
    // A reset conversation from before headless provisioning is passed over: the retry runs in a new headless one.
    [InlineData("prior", 1, null, false, null)]
    [InlineData("other", 1, "PR head was already reviewed by another run; skipped.", false, null)]
    // That retry was reset in turn before its new conversation got this head's title: the titled one it passed over is
    // still its own, and stays named for the next retry.
    [InlineData("prior", 2, null, false, "fresh")]
    public async Task Runner_reviews_its_own_reset_review_of_the_same_head_again(
        string titledThread,
        int resetCount,
        string? refusal,
        bool headless,
        string? retryThread
    )
    {
        // Kay9: a review the reaper reset before its publication was verified is reviewed again, in its own
        // conversation or a new headless one, told to post only what is missing. A conversation for this head that is
        // not ours still means another run reviewed it.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-reset-retry-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .OnJson(
                HttpMethod.Get,
                "/api/conversations?",
                $$"""[{"threadId":"{{titledThread}}","title":"Nova-17-aaaaaaaa","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1,"clientToolsDisabled":{{(headless ? "true" : "false")}}}{{(retryThread is null ? "" : $$""",{"threadId":"{{retryThread}}","title":"New conversation","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":2,"clientToolsDisabled":true}""")}}]"""
            )
            .On(
                request =>
                    request.RequestUri!.AbsolutePath == "/api/conversations" && request.Method == HttpMethod.Post,
                _ => Json("""{"threadId":"fresh","dedicatedSandboxAccepted":true}""")
            )
            // The titled conversation ran this head's review, so only our own reset is admitted past it.
            .OnJson(
                HttpMethod.Get,
                $"/{titledThread}/messages",
                Transcript(("User", ReviewPrompt('a')), ("Assistant", "Done."))
            )
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/unfreeze", StringComparison.Ordinal),
                _ => new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("""{"error":"not_freezable","threadId":"prior"}"""),
                }
            )
            .OnJson(HttpMethod.Post, "/messages", """{"inputId":"original","idempotencyKeyHonored":true}""")
            .OnJson(HttpMethod.Get, "/status?", """{"status":"Errored","runId":"run","response":null}""")
            .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        static Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token) =>
            Task.FromResult(
                phase switch
                {
                    "eligibility" => new JsonObject
                    {
                        ["prId"] = "17",
                        ["status"] = "active",
                        ["isDraft"] = false,
                        ["headSha"] = new string('a', 40),
                    },
                    "prepare" => new JsonObject
                    {
                        ["mergeSha"] = new string('b', 40),
                        ["contextPath"] = "context",
                        ["reviewDirectory"] = "reviews",
                        ["baselineComments"] = new JsonArray(),
                    },
                    _ => [],
                }
            );
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            await store.SetAsync(
                $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                new JsonObject
                {
                    ["17"] = new JsonObject
                    {
                        ["Lifecycle"] = "Open",
                        ["IsDraft"] = false,
                        ["HeadSha"] = new string('a', 40),
                    },
                }
            );
            await store.SetAsync(
                attemptKey,
                new JsonObject
                {
                    ["repository"] = repo.DisplayName,
                    ["prId"] = "17",
                    ["slot"] = 2,
                    ["workspaceId"] = "workspace",
                    ["stage"] = "failed-released",
                    ["stageBeforeReclaim"] = "review-completed",
                    ["resetCount"] = resetCount,
                    ["cleanupState"] = "released",
                    ["claimToken"] = "earlier-claim",
                    ["reviewInputId"] = "earlier-input",
                    ["threadId"] = retryThread ?? "prior",
                    ["headSha"] = new string('a', 40),
                }
            );
            if (retryThread is not null)
            {
                var stored = (await store.GetAsync<JsonObject>(attemptKey))!;
                stored["resetThreadId"] = "prior";
                await store.SetAsync(attemptKey, stored);
                await PrThreadBindings.SetAsync(database, repo, "17", retryThread, CancellationToken.None);
                // The reset's own attempt, which sent this head's review into the titled conversation. The retry's
                // claim archived it before overwriting it.
                await store.SetAsync(
                    "reviewd/attempt-history/reset",
                    new JsonObject
                    {
                        ["repository"] = repo.DisplayName,
                        ["prId"] = "17",
                        ["slot"] = 2,
                        ["stage"] = "failed-released",
                        ["stageBeforeReclaim"] = "review-completed",
                        ["resetCount"] = 1,
                        ["reviewInputId"] = "reset-input",
                        ["threadId"] = "prior",
                        ["headSha"] = new string('a', 40),
                    }
                );
            }
            var options = CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "test",
                "--execute",
            ]);
            var run = () =>
                ReviewRunner.RunAsync(
                    options,
                    config,
                    client,
                    Sandbox,
                    CancellationToken.None,
                    _ => Task.CompletedTask,
                    () => DateTimeOffset.UtcNow
                );
            var failure = (await run.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
            var sent = handler
                .Requests.Where(r =>
                    r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                )
                .ToList();
            if (refusal is null)
            {
                failure.Should().NotContain("already reviewed by another run");
                // Verify accepts only what this run posts and needs a summary among it, so the retry must post a new
                // summary rather than rely on the one its reset run may already have posted.
                sent.Should()
                    .ContainSingle()
                    .Which.Uri.AbsolutePath.Should()
                    .Contain(headless ? "/prior/" : "/fresh/");
                sent.Single()
                    .Body.Should()
                    .Contain("stopped before its publication was")
                    .And.Contain("Always post a new summary for this run")
                    .And.Contain("only what this run posts")
                    .And.NotContain("post only the findings and summary that are missing");
                using var reread = PrThreadBindings.Connection(database);
                var retried = (await new SqliteKvStore(reread).GetAsync<JsonObject>(attemptKey))!;
                retried["resetCount"]!.GetValue<int>().Should().Be(resetCount);
                (retried["resetThreadId"]?.GetValue<string>()).Should().Be(headless ? null : "prior");
                // The seeded attempt predates the record of sends, so it shows them by its own thread's review input,
                // and the retry's by the archived attempt of the reset it retries. The retry records them, and the
                // send it made, for the next.
                retried[ReviewRunner.SentThreadsKey]!
                    .AsArray()
                    .Select(thread => thread!.GetValue<string>())
                    .Should()
                    .BeEquivalentTo(headless ? ["prior"] : ["prior", "fresh"]);
            }
            else
            {
                failure.Should().Be(refusal);
                sent.Should().BeEmpty();
            }
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Theory]
    [InlineData("not-idle", true)]
    [InlineData("capacity", true)]
    // A reset conversation from before headless provisioning is passed over, and the refusal comes before the retry's
    // new conversation exists.
    [InlineData("not-idle", false)]
    public async Task A_reset_retry_refused_before_review_is_picked_and_retried_without_a_new_push(
        string refusal,
        bool headless
    )
    {
        // The retry of a reset gets a fresh receipt. A slot or capacity refusal at prepare releases that receipt as
        // failed-released, and it must still read as a reset retry: otherwise pick skips the PR behind its bound
        // conversation, and the runner refuses the head that conversation already reviewed, until a new push.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-reset-refused-{Guid.NewGuid():N}.db");
        var selection = database + ".selection.json";
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var head = new string('a', 40);
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .OnJson(
                HttpMethod.Get,
                "/api/conversations?",
                $$"""[{"threadId":"prior","title":"Nova-17-aaaaaaaa","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1,"clientToolsDisabled":{{(headless ? "true" : "false")}}}]"""
            )
            .On(
                request =>
                    request.RequestUri!.AbsolutePath == "/api/conversations" && request.Method == HttpMethod.Post,
                _ => Json("""{"threadId":"fresh","dedicatedSandboxAccepted":true}""")
            )
            .OnJson(HttpMethod.Get, "/prior/messages", Transcript(("User", ReviewPrompt('a')), ("Assistant", "Done.")))
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/unfreeze", StringComparison.Ordinal),
                _ => new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("""{"error":"not_freezable","threadId":"prior"}"""),
                }
            )
            .OnJson(HttpMethod.Post, "/messages", """{"inputId":"retry","idempotencyKeyHonored":true}""")
            .OnJson(HttpMethod.Get, "/status?", """{"status":"Errored","runId":"run","response":null}""")
            .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        var refuse = true;
        Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token)
        {
            if (phase == "prepare" && refuse)
            {
                throw refusal == "not-idle"
                    ? new ReviewRunner.SlotNotIdleException("Native slot retains an owner.")
                    : new SandboxException(SandboxErrorKind.Unavailable, "refused", 503)
                    {
                        ErrorCode = "operation_capacity_exhausted",
                    };
            }

            return Task.FromResult(
                phase == "prepare"
                    ? new JsonObject
                    {
                        ["mergeSha"] = new string('b', 40),
                        ["contextPath"] = "context",
                        ["reviewDirectory"] = "reviews",
                        ["baselineComments"] = new JsonArray(),
                    }
                    : []
            );
        }
        try
        {
            using (var connection = PrThreadBindings.Connection(database))
            {
                var store = new SqliteKvStore(connection);
                await store.SetAsync(
                    $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                    new JsonObject
                    {
                        ["17"] = new JsonObject
                        {
                            ["PrId"] = 17,
                            ["Lifecycle"] = "Open",
                            ["IsDraft"] = false,
                            ["HeadSha"] = head,
                        },
                    }
                );
                await store.SetAsync(
                    attemptKey,
                    new JsonObject
                    {
                        ["repository"] = repo.DisplayName,
                        ["prId"] = "17",
                        ["slot"] = 2,
                        ["workspaceId"] = "workspace",
                        ["stage"] = "failed-released",
                        ["stageBeforeReclaim"] = "review-running",
                        ["resetCount"] = 1,
                        ["cleanupState"] = "released",
                        ["claimToken"] = "reset-claim",
                        ["reviewInputId"] = "earlier-input",
                        ["threadId"] = "prior",
                        ["headSha"] = head,
                    }
                );
            }
            var options = CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "test",
                "--execute",
            ]);
            var run = () =>
                ReviewRunner.RunAsync(
                    options,
                    config,
                    client,
                    Sandbox,
                    CancellationToken.None,
                    _ => Task.CompletedTask,
                    () => DateTimeOffset.UtcNow
                );

            await run.Should().ThrowAsync<Exception>();
            using (var reread = PrThreadBindings.Connection(database))
            {
                var refused = (await new SqliteKvStore(reread).GetAsync<JsonObject>(attemptKey))!;
                refused["admissionRefused"].Should().NotBeNull("prepare refused the retry before it reviewed");
                PrSelection
                    .IsResetForRetry(System.Text.Json.JsonSerializer.SerializeToElement(refused), "prior", head)
                    .Should()
                    .BeTrue();
            }
            await PrSelection.RunAsync(
                CliOptions.Parse([
                    "pr",
                    "pick",
                    "--repo",
                    repo.DisplayName,
                    "--db",
                    database,
                    "--selection-out",
                    selection,
                ]),
                CancellationToken.None,
                DateTimeOffset.UtcNow
            );
            JsonNode.Parse(await File.ReadAllTextAsync(selection))!["repositories"]!
                .AsObject()
                .Should()
                .ContainKey(repo.DisplayName, "the PR is offered again without a new push");

            refuse = false;
            var failure = (await run.Should().ThrowAsync<InvalidOperationException>()).Which.Message;

            failure.Should().NotContain("already reviewed by another run");
            var sent = handler
                .Requests.Where(r =>
                    r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                )
                .Should()
                .ContainSingle()
                .Which;
            sent.Uri.AbsolutePath.Should().Contain(headless ? "/prior/" : "/fresh/");
            sent.Body.Should().Contain("stopped before its publication was");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
            File.Delete(selection);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("xhigh")]
    public async Task Runner_records_and_provisions_optional_effort_and_guards_resume_effort_mismatch(string? effort)
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-effort-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .On(
                request =>
                    request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/conversations",
                _ => Json("""{"threadId":"thread","reasoningEffortAccepted":true}""")
            )
            // No prior conversation exists for this PR: the durable host-title lookup finds none.
            .OnJson(HttpMethod.Get, "/api/conversations?", "[]")
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            .OnJson(HttpMethod.Post, "/messages", """{"inputId":"original","idempotencyKeyHonored":true}""")
            .OnJson(HttpMethod.Get, "/status?", """{"status":"Errored","runId":"run","response":null}""")
            .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        CliOptions Options(string? requested, bool resume = false) =>
            CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "test",
                "--execute",
                .. requested is null ? [] : new string[] { "--reasoning-effort", requested },
                .. resume ? new string[] { "--resume" } : [],
            ]);
        var sandboxCalls = 0;
        Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token)
        {
            sandboxCalls++;
            return Task.FromResult(
                phase == "prepare"
                    ? new JsonObject
                    {
                        ["mergeSha"] = new string('b', 40),
                        ["contextPath"] = "context",
                        ["reviewDirectory"] = "reviews",
                        ["baselineComments"] = new JsonArray(),
                    }
                    : new JsonObject
                    {
                        ["prId"] = "17",
                        ["status"] = "active",
                        ["isDraft"] = false,
                        ["headSha"] = new string('a', 40),
                        ["mergeSha"] = new string('b', 40),
                    }
            );
        }
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            await store.SetAsync(
                $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                new JsonObject
                {
                    ["17"] = new JsonObject
                    {
                        ["Lifecycle"] = "Open",
                        ["IsDraft"] = false,
                        ["HeadSha"] = new string('a', 40),
                    },
                }
            );
            var run = () =>
                ReviewRunner.RunAsync(
                    Options(effort),
                    config,
                    client,
                    Sandbox,
                    CancellationToken.None,
                    _ => Task.CompletedTask
                );
            await run.Should().ThrowAsync<InvalidOperationException>();
            var attempt = (await store.GetAsync<JsonObject>(attemptKey))!;
            attempt.ContainsKey("reasoningEffort").Should().Be(effort is not null);
            var recordedEffort = attempt["reasoningEffort"]?.GetValue<string>();
            recordedEffort.Should().Be(effort);
            var provision = handler.Requests.Single(r =>
                r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/conversations"
            );
            var emittedEffort = JsonNode.Parse(provision.Body!)!["reasoningEffort"]?.GetValue<string>();
            emittedEffort.Should().Be(effort);
            var requestCount = handler.Requests.Count;
            var phaseCount = sandboxCalls;
            var mismatch = () =>
                ReviewRunner.RunAsync(
                    Options(effort is null ? "xhigh" : null, true),
                    config,
                    client,
                    Sandbox,
                    CancellationToken.None
                );
            await mismatch.Should().ThrowAsync<InvalidOperationException>().WithMessage("*effort differs*");
            // The former "effort cannot be verified by the binding API" refusal is gone: a re-review now
            // reuses the existing conversation (switching the model if needed) instead of refusing.
            handler.Requests.Should().HaveCount(requestCount);
            sandboxCalls.Should().Be(phaseCount);
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    private static List<string?> ReleasedDirectories(IEnumerable<FakeHttpMessageHandler.RecordedRequest> requests) =>
        [
            .. requests
                .Where(r =>
                    r.Method == HttpMethod.Post
                    && r.Uri.AbsolutePath.EndsWith("/sandbox/release", StringComparison.Ordinal)
                )
                .Select(r => JsonNode.Parse(r.Body!)!["workingDirectoryRelPath"]?.GetValue<string>()),
        ];

    // Lease renewals that fail for longer than the lease (the step's renewal catch logs and retries them) let a sweep
    // reset the slot under a live step. The run must then stop at its next save: sending the review on a reset slot
    // posts it with missing context. The reset already recorded the attempt as a failed admission, so pick offers the
    // PR again; the stopped run must not save its own stage over that.
    [Theory]
    [InlineData("prepare")] // reset during a long prepare: stops at the save after it, before provisioning
    [InlineData("inspect")] // reset just before the send: stops at the send-pending save
    public async Task Runner_stops_before_sending_once_a_sweep_reset_its_slot(string resetDuring)
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-lost-claim-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 2);
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .On(
                request =>
                    request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/conversations",
                _ => Json("""{"threadId":"thread","dedicatedSandboxAccepted":true}""")
            )
            .OnJson(HttpMethod.Get, "/api/conversations?", "[]")
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            .OnJson(HttpMethod.Post, "/messages", """{"inputId":"input","idempotencyKeyHonored":true}""")
            .OnJson(HttpMethod.Get, "/status?", """{"status":"Completed","runId":"run","response":{"text":"done"}}""")
            .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        var options = CliOptions.Parse([
            "review",
            "run",
            "--repo",
            repo.DisplayName,
            "--pr",
            "17",
            "--slot",
            "2",
            "--db",
            database,
            "--session",
            "session",
            "--workspace",
            "workspace",
            "--provider",
            "test",
            "--execute",
        ]);
        var phases = new List<string>();
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            await store.SetAsync(
                $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                new JsonObject
                {
                    ["17"] = new JsonObject
                    {
                        ["Lifecycle"] = "Open",
                        ["IsDraft"] = false,
                        ["HeadSha"] = new string('a', 40),
                    },
                }
            );
            async Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token)
            {
                phases.Add(phase);
                if (phase == resetDuring)
                {
                    // What the reaper's sweep does to a lapsed slot: the attempt becomes a failed admission and the
                    // owner is released on the exact claim, all while this step still runs.
                    var attempt = (await store.GetAsync<JsonObject>(attemptKey))!;
                    attempt["stageBeforeReclaim"] = attempt["stage"]!.DeepClone();
                    attempt["stage"] = "failed-released";
                    await SlotRelease.ReleaseAsync(
                        connection,
                        ownerKey,
                        args["claimToken"]!.GetValue<string>(),
                        attemptKey,
                        attempt,
                        token
                    );
                }
                return phase == "prepare"
                    ? new JsonObject
                    {
                        ["mergeSha"] = new string('b', 40),
                        ["contextPath"] = "context",
                        ["reviewDirectory"] = "reviews",
                        ["baselineComments"] = new JsonArray(),
                    }
                    : new JsonObject { ["ok"] = true };
            }
            var run = () =>
                ReviewRunner.RunAsync(
                    options,
                    config,
                    client,
                    Sandbox,
                    CancellationToken.None,
                    _ => Task.CompletedTask
                );

            await run.Should().ThrowAsync<ReviewRunner.SlotClaimLostException>();
            handler
                .Requests.Should()
                .NotContain(
                    request => request.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal),
                    "a review sent on a reset slot is posted with missing context"
                );
            phases.Should().EndWith(resetDuring).And.NotContain("cleanup", "the reset already cleaned the slot");
            handler
                .Requests.Any(request =>
                    request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/api/conversations"
                )
                .Should()
                .Be(resetDuring == "inspect", "a reset during prepare stops before provisioning");
            var left = (await store.GetAsync<JsonObject>(attemptKey))!;
            left["stage"]!.GetValue<string>().Should().Be("failed-released", "the run saved nothing over the reset");
            left["cleanupState"]!.GetValue<string>().Should().Be("released");
            (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("released");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    // The sweep resets the slot while the commit runs, and the commit then lands. Its result is final: the attempt and
    // the review-run row both record the verified archive, so its head is never reviewed again. No cleanup follows, since
    // the reset already cleaned the slot and released the owner, and the attempt reads as released so its lane is free.
    [Fact]
    public async Task A_commit_that_lands_after_its_claim_was_lost_keeps_its_result_and_skips_cleanup()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-lost-claim-commit-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 2);
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .On(
                request =>
                    request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/conversations",
                _ => Json("""{"threadId":"thread","dedicatedSandboxAccepted":true}""")
            )
            .OnJson(HttpMethod.Get, "/api/conversations?", "[]")
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            .OnJson(HttpMethod.Post, "/messages", """{"inputId":"input","idempotencyKeyHonored":true}""")
            .OnJson(HttpMethod.Get, "/status?", """{"status":"Completed","runId":"run","response":{"text":"done"}}""")
            .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        var options = CliOptions.Parse([
            "review",
            "run",
            "--repo",
            repo.DisplayName,
            "--pr",
            "17",
            "--slot",
            "2",
            "--db",
            database,
            "--session",
            "session",
            "--workspace",
            "workspace",
            "--provider",
            "test",
            "--execute",
        ]);
        var phases = new List<string>();
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            await store.SetAsync(
                $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                new JsonObject
                {
                    ["17"] = new JsonObject
                    {
                        ["Lifecycle"] = "Open",
                        ["IsDraft"] = false,
                        ["HeadSha"] = new string('a', 40),
                    },
                }
            );
            // Every write of the attempt, so a stop right after any of them is checked, not only the final row.
            using (var log = connection.CreateCommand())
            {
                log.CommandText = $"""
                    CREATE TABLE attempt_writes(value TEXT);
                    CREATE TRIGGER log_attempt_insert AFTER INSERT ON cache WHEN NEW.key = '{attemptKey}'
                    BEGIN INSERT INTO attempt_writes VALUES (NEW.value); END;
                    CREATE TRIGGER log_attempt_update AFTER UPDATE ON cache WHEN NEW.key = '{attemptKey}'
                    BEGIN INSERT INTO attempt_writes VALUES (NEW.value); END;
                    """;
                _ = await log.ExecuteNonQueryAsync();
            }
            async Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token)
            {
                phases.Add(phase);
                if (phase == "commit")
                {
                    var attempt = (await store.GetAsync<JsonObject>(attemptKey))!;
                    attempt["stage"] = "failed-released";
                    await SlotRelease.ReleaseAsync(
                        connection,
                        ownerKey,
                        args["claimToken"]!.GetValue<string>(),
                        attemptKey,
                        attempt,
                        token
                    );
                    return new JsonObject { ["status"] = "committed", ["commit"] = new string('c', 40) };
                }
                return phase == "prepare"
                    ? new JsonObject
                    {
                        ["mergeSha"] = new string('b', 40),
                        ["contextPath"] = "context",
                        ["reviewDirectory"] = "reviews",
                        ["baselineComments"] = new JsonArray(),
                    }
                    : new JsonObject { ["ok"] = true };
            }
            var run = () =>
                ReviewRunner.RunAsync(
                    options,
                    config,
                    client,
                    Sandbox,
                    CancellationToken.None,
                    _ => Task.CompletedTask
                );

            (await run()).Should().Be(0, "the archive landed, so the review is done");
            phases.Should().EndWith("commit").And.NotContain("cleanup", "the reset already cleaned the slot");
            foreach (var key in new[] { attemptKey, $"reviewd/review-run/{repo.NormalizedKey}/17" })
            {
                var row = (await store.GetAsync<JsonObject>(key))!;
                row["stage"]!.GetValue<string>().Should().Be("completed-verified", key);
                row["artifactCommit"]!["commit"]!.GetValue<string>().Should().Be(new string('c', 40), key);
                // Owned would keep the lane from being reused until a later cleanup was refused.
                row["cleanupState"]!.GetValue<string>().Should().Be("released", key);
            }
            (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("released");
            // From the first write after the commit landed, the attempt reads as released: a stop before the completion
            // must not leave it owned, which neither a sweep (its owner is released) nor a resume (its stage) would clear.
            var written = new List<JsonNode>();
            using (var read = connection.CreateCommand())
            {
                read.CommandText = "SELECT value FROM attempt_writes";
                using var rows = await read.ExecuteReaderAsync();
                while (await rows.ReadAsync())
                {
                    written.Add(JsonNode.Parse(rows.GetString(0))!);
                }
            }
            var landed = written.Where(w => w["artifactCommit"] is not null).ToList();
            landed.Should().NotBeEmpty();
            landed[0]["stage"]!.GetValue<string>().Should().Be("commit-completed", "the commit's own save comes first");
            landed
                .Select(w => w["cleanupState"]?.GetValue<string>())
                .Should()
                .AllBe("released", "the first write after the commit landed is already released");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    // Cleanup fails after its renewals extended the lease. The step puts back the lease it found, here lapsed, and the
    // failure path's retained save must not renew it again: a renewed lease would keep the next sweep off a slot that no
    // run is watching for another lease window (Kay9: never hold a slot needlessly).
    [Fact]
    public async Task A_failed_cleanup_retains_its_attempt_without_renewing_the_lease_it_put_back()
    {
        var previousInterval = ReviewRunner.LeaseRenewInterval;
        ReviewRunner.LeaseRenewInterval = TimeSpan.FromMilliseconds(50);
        try
        {
            await using var run = await ScriptedReviewRun.CreateAsync();
            var lapsed = DateTimeOffset.UtcNow.AddHours(-1);
            run.OnPhase = async (phase, _, _, token) =>
            {
                if (phase != "cleanup")
                {
                    return null;
                }
                // The lease had lapsed by the time cleanup ran; cleanup's own renewals then extend it.
                await run.ExecuteAsync(
                    $"UPDATE cache SET value = json_set(value, '$.leaseExpiresAt', '{lapsed:O}') "
                        + $"WHERE key = '{run.OwnerKey}';"
                );
                for (
                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    DateTime.UtcNow < deadline;
                    await Task.Delay(10, token)
                )
                {
                    var lease = (await run.ReadAsync(run.OwnerKey))["leaseExpiresAt"]!.GetValue<DateTimeOffset>();
                    if (lease > DateTimeOffset.UtcNow)
                    {
                        break;
                    }
                }
                throw new ReviewRunner.SettledSandboxException("cleanup", "Sandbox cleanup failed (exit 1).");
            };

            await FluentActions
                .Invoking(() => run.RunAsync())
                .Should()
                .ThrowAsync<ReviewRunner.SettledSandboxException>();

            var owner = await run.ReadAsync(run.OwnerKey);
            owner["state"]!.GetValue<string>().Should().Be("owned");
            owner["leaseExpiresAt"]!
                .GetValue<DateTimeOffset>()
                .Should()
                .Be(lapsed, "the retained save left the lease the failed cleanup put back");
            var attempt = await run.ReadAsync(run.AttemptKey);
            attempt["stage"]!.GetValue<string>().Should().Be("completed-verified");
            attempt["cleanupState"]!.GetValue<string>().Should().Be("pending", "the failure was retained");
        }
        finally
        {
            ReviewRunner.LeaseRenewInterval = previousInterval;
        }
    }

    // The commit runs but its response is lost, and the process stops. A new run resuming the attempt reads the saved
    // operation id from the database and resubmits the commit under it, so the gateway reports the commit that already
    // ran instead of running a second one beside it.
    [Fact]
    public async Task A_lost_commit_is_replayed_by_a_new_run_under_its_saved_id_and_lands_once()
    {
        await using var run = await ScriptedReviewRun.CreateAsync();
        var submitted = new List<string>();
        var ran = new HashSet<string>();
        var loseResponse = true;
        run.OnPhase = (phase, _, operation, _) =>
        {
            if (phase != "commit")
            {
                return Task.FromResult<JsonObject?>(null);
            }
            submitted.Add(operation);
            // The gateway runs an operation id once; a resubmitted id reports that run's outcome.
            ran.Add(operation);
            if (loseResponse)
            {
                loseResponse = false;
                throw new SandboxException(
                    SandboxErrorKind.TransportTimeout,
                    "Sandbox gateway request did not complete within the configured transport timeout (00:00:30)."
                );
            }
            return Task.FromResult<JsonObject?>(ScriptedReviewRun.Committed());
        };

        await FluentActions.Invoking(() => run.RunAsync()).Should().ThrowAsync<SandboxException>();

        var lost = submitted.Should().ContainSingle().Subject;
        var held = await run.ReadAsync(run.AttemptKey);
        held["stage"]!.GetValue<string>().Should().Be("verify-pending");
        held[ReviewRunner.CommitReplay]!.GetValue<string>().Should().Be(lost);
        // A new process: only the database and the host's conversation survive, and no pooled connection of the old one.
        ReviewdSqlitePools.Clear(run.Database);
        run.Phases.Clear();
        run.HostListsThread = true;

        (await run.RunAsync(resume: true)).Should().Be(0);

        submitted.Should().Equal([lost, lost], "the new run resubmitted the saved id");
        ran.Should().ContainSingle("the commit ran once; no second commit started beside it");
        run.Phases.Should().ContainSingle(phase => phase == "commit");
        run.Phases.Should().Contain("cleanup");
        var finished = await run.ReadAsync(run.AttemptKey);
        finished["stage"]!.GetValue<string>().Should().Be("completed-verified");
        finished["commitOperationId"]!.GetValue<string>().Should().Be(lost);
        finished.ContainsKey(ReviewRunner.CommitReplay).Should().BeFalse("the replayed commit settled");
        (await run.ReadAsync(run.RunKey))["artifactCommit"]!["commit"]!
            .GetValue<string>()
            .Should()
            .Be(new string('c', 40));
    }

    [Fact]
    public void Commit_response_lost_is_only_an_ambiguous_transport_failure_never_a_settled_or_caller_one()
    {
        // Lost: the commit may or may not have run, so its id is replayed. Everything else either settled, can never
        // succeed on a resubmit (424), or is the caller's own cancellation. The SDK reports its own HttpClient
        // timeouts as a TransportTimeout, so a raw TaskCanceledException, whatever its inner exception, is not lost.
        var settled = FluentActions
            .Invoking(() => ReviewRunner.Settle("commit", 1, "", "review_common.ReviewError: boom", "op"))
            .Should()
            .Throw<ReviewRunner.SettledSandboxException>()
            .Which;
        var lost = new Exception[]
        {
            new SandboxException(SandboxErrorKind.TransportTimeout, "transport timeout (00:00:30)."),
            new SandboxException(
                SandboxErrorKind.Unavailable,
                "Sandbox gateway returned 503 for operation submit.",
                503
            ),
            // The connection was cut while the SDK read the finished commit's output: the commit ran.
            new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely."),
        };
        var notLost = new Exception[]
        {
            // The gateway restarted and dropped the record: held at commit-pending, since a resubmit would run a
            // fresh commit while the first may still be running.
            new SandboxException(SandboxErrorKind.NotFound, "operation not found", 404)
            {
                ErrorCode = "operation_not_found",
            },
            new SandboxException(SandboxErrorKind.Unavailable, "no operation api", 424)
            {
                ErrorCode = "operation_api_unavailable",
            },
            new SandboxException(SandboxErrorKind.Unavailable, "no operation api", 503)
            {
                ErrorCode = "operation_api_unavailable",
            },
            new SandboxException(SandboxErrorKind.Unavailable, "refused", 503)
            {
                ErrorCode = "operation_capacity_exhausted",
            },
            new SandboxException(SandboxErrorKind.Authorization, "denied", 401),
            // A bare 502 (no error code) is what the SDK builds as a protocol error: held at commit-pending.
            new SandboxException(SandboxErrorKind.Protocol, "Sandbox gateway returned 502 for operation submit.", 502),
            new OperationCanceledException(),
            new TaskCanceledException("caller cancelled"),
            new TaskCanceledException("HttpClient.Timeout of 120 seconds elapsing.", new TimeoutException()),
            settled,
        };
        lost.Should().OnlyContain(failure => ReviewRunner.CommitResponseLost(failure));
        notLost.Should().NotContain(failure => ReviewRunner.CommitResponseLost(failure));
    }

    // A publisher that declined once ended a run asking which publisher to use, and a reused conversation copied an
    // earlier round's comments into the receipt; verify rejected both, so every review prompt carries these lines.
    private static void AssertPublicationPolicy(string prompt)
    {
        prompt
            .Should()
            .Contain("post the same text yourself with the route above")
            .And.Contain("Never end the run to ask which publisher to use")
            .And.Contain("Record every comment/reply this run posts, and only those")
            .And.Contain("Use exactly these key names and one flat comments entry per posted comment")
            .And.Contain("(publication_receipts-<that head>-recovered.json), never in publication_receipts.json");
        AssertReceiptSchema(prompt, "threadId"); // every caller reviews an Azure DevOps PR
    }

    // The receipt example a captured prompt carries has the keys its provider's verify reads: threadId on Azure DevOps,
    // commentType on GitHub. The caller names the key, so a prompt that took the other provider's route fails too.
    private static void AssertReceiptSchema(string prompt, string id) =>
        JsonNode.Parse(prompt.Split("with this schema:")[1].TrimStart().Split('\n')[0])!["comments"]!
            .AsArray()
            .Single()!
            .AsObject()
            .Select(field => field.Key)
            .Should()
            .Equal(id, "commentId", "kind", "content");

    [Fact]
    public async Task Runner_prepares_before_sending_reuses_thread_and_preserves_success_on_publication_failure()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-run-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var key = $"reviewd/review-run/{repo.NormalizedKey}/17";
        var sends = 0;
        var provisions = 0;
        var polls = 0;
        var phases = new List<string>();
        var verifySummaryThreads = new List<string>();
        var verifyRequests = new List<string>();
        string? lostInput = null;
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .On(
                request =>
                    request.RequestUri!.AbsolutePath == "/api/conversations" && request.Method == HttpMethod.Post,
                _ =>
                {
                    provisions++;
                    return Json("""{"threadId":"thread","dedicatedSandboxAccepted":true}""");
                }
            )
            .OnJson(
                HttpMethod.Get,
                "/api/conversations?",
                """[{"threadId":"thread","workspace":"workspace","provider":"test","mode":"workspace-agent","clientToolsDisabled":true}]"""
            )
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal),
                _ =>
                {
                    phases.Should().Contain(p => p == "prepare" || p == "inspect-prepared");
                    sends++;
                    polls = 0;
                    return Json($$"""{"inputId":"input{{sends}}","idempotencyKeyHonored":true}""");
                }
            )
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            .OnJson(HttpMethod.Post, "/unfreeze", """{"threadId":"thread","frozen":false}""")
            .On(
                request =>
                    lostInput is { } lost
                    && request.RequestUri!.Query.EndsWith("inputId=" + lost, StringComparison.Ordinal),
                _ => Json("""{"status":"NotStarted","runId":null}""")
            )
            .OnJson(HttpMethod.Get, "/status?", """{"status":"Completed","runId":"run","response":{"text":"done"}}""")
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/run-state", StringComparison.Ordinal),
                _ =>
                {
                    polls++;
                    return Json(
                        polls == 1
                            ? """{"isInProgress":true,"currentRunId":"next-run"}"""
                            : """{"isInProgress":false,"currentRunId":null}"""
                    );
                }
            )
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        var options = CliOptions.Parse([
            "review",
            "run",
            "--repo",
            repo.DisplayName,
            "--pr",
            "17",
            "--slot",
            "2",
            "--db",
            database,
            "--session",
            "session",
            "--workspace",
            "workspace",
            "--provider",
            "test",
            "--execute",
        ]);
        var failPublication = false;
        var refuseCommit = false;
        string? retryableCommit = null;
        Exception? lostCommit = null;
        var commitOperations = new List<string>();
        var commitRequests = new List<string>();
        var cleanupCommitted = new List<bool?>();
        var verifyThread = 7;
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            await SnapshotAsync('a');
            await ReviewRunner.RunAsync(
                options,
                config,
                client,
                SandboxAsync,
                CancellationToken.None,
                _ => Task.CompletedTask
            );
            var first = (await store.GetAsync<JsonObject>(key))!;
            first["stage"]!.GetValue<string>().Should().Be("completed-verified");
            phases.Should().Equal("prepare", "inspect", "inspect", "verify", "commit", "cleanup");
            // AgentWorkBench #331: a committed review tells cleanup so, and files it left in the source checkout no
            // longer fail the run and hold the slot.
            cleanupCommitted.Should().Equal(true);
            // The review gets a sandbox of its own, jailed to its PR folder, and leaves it to retire when it is done.
            var provision = JsonNode.Parse(
                handler
                    .Requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/conversations")
                    .Body!
            )!;
            provision["dedicatedSandbox"]!.GetValue<bool>().Should().BeTrue();
            provision["workingDirectoryRelPath"]!.GetValue<string>().Should().Be(".worktrees/Nova-2/PRs/nova-17");
            ReleasedDirectories(handler.Requests)
                .Should()
                .BeEmpty("a fresh thread needs no move, and a finished review releases nothing");
            var metadata = handler.Requests.Single(r => r.Method == HttpMethod.Put);
            JsonNode.Parse(metadata.Body!)!["title"]!.GetValue<string>().Should().Be("Nova-17");
            handler
                .Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
                .Should()
                .OnlyContain(r => r.Uri.AbsolutePath == "/api/conversations/thread/messages");
            handler
                .Requests.First(r => r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
                .Body.Should()
                .Contain("setup-context.json")
                .And.Contain("Do not reset or rerun setup")
                .And.Contain("give it only to a history specialist, who writes anything useful into history-notes.md")
                .And.Contain("The rest of the review reads history-notes.md and ignores setup-history files");
            // The judged ratings are split by the rules header in the sent prompt; v1 reviews say "Review quality rules."
            // and v2 reviews "Review quality rules v2. Every".
            var reviewText = JsonNode.Parse(
                handler.Requests.First(r => r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)).Body!
            )!["text"]!.GetValue<string>();
            AssertPublicationPolicy(reviewText);
            reviewText.Should().Contain(ReviewRunner.ReviewQualityRules).And.Contain("Review quality rules v2.1.");
            reviewText.Should().NotContain("Review quality rules.").And.NotContain("Review quality rules v2. ");
            // Checked by content as well, so dropping v2.1's approve-last rule from the block fails here.
            reviewText
                .Should()
                .Contain(
                    "- Approve last: choose APPROVE or APPROVE_WITH_COMMENTS only when no item on that list is still open"
                );
            // A confirmation that sees a blocker the posted summary missed corrects the verdict in the summary thread.
            JsonNode.Parse(
                handler
                    .Requests.Where(r =>
                        r.Method == HttpMethod.Post
                        && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                    )
                    .ElementAt(1)
                    .Body!
            )!["text"]!
                .GetValue<string>()
                .Should()
                .Contain(
                    "If this review verified a medium or high issue, or a failing required check this PR caused, that the summary you posted does not list as a blocker, reply in that summary thread now"
                )
                .And.Contain("\"REQUEST_CHANGES (replaces the verdict above)\"")
                .And.Contain("record the reply in publication_receipts.json.")
                .And.Contain("Waiting for reviewer votes, approvals or policies is not such a blocker.");
            await SnapshotAsync('d');
            var beforeReReview = handler.Requests.Count;
            first["reviewCompletedAt"] = DateTimeOffset.UtcNow.AddHours(-1);
            await store.SetAsync(key, first);
            phases.Clear();
            await ReviewRunner.RunAsync(
                options,
                config,
                client,
                SandboxAsync,
                CancellationToken.None,
                _ => Task.CompletedTask
            );
            provisions.Should().Be(1);
            sends.Should().Be(4);
            // A reclaim leaves the thread frozen; the re-review thaws it before its send, or the run parks.
            var reReview = handler.Requests.Skip(beforeReReview).ToList();
            var thaw = reReview.FindIndex(r =>
                r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/conversations/thread/unfreeze"
            );
            thaw.Should().BeGreaterThan(-1, "a re-review must thaw the conversation it reuses");
            var send = reReview.FindIndex(r => r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal));
            reReview[send].Body.Should().Contain("This conversation already reviewed an earlier revision");
            AssertPublicationPolicy(JsonNode.Parse(reReview[send].Body!)!["text"]!.GetValue<string>());
            reReview
                .FindIndex(thaw, r => r.Uri.AbsolutePath.EndsWith("/run-state", StringComparison.Ordinal))
                .Should()
                .BeInRange(thaw + 1, send - 1, "work queued behind the freeze settles before the review is sent");
            // The continued thread last wrote another review's folder, so it moves to this one with a fresh sandbox
            // before anything is sent, and leaves that sandbox to retire once the run is done.
            ReleasedDirectories(reReview).Should().Equal(".worktrees/Nova-2/PRs/nova-17");
            reReview
                .FindIndex(r => r.Uri.AbsolutePath == "/api/conversations/thread/sandbox/release")
                .Should()
                .BeLessThan(send, "the move happens before the review is sent");
            // The re-review's verify learns the first round's summary thread, where a reply may stand as its summary.
            verifySummaryThreads.Should().Equal("[]", "[7]");
            var last = (await store.GetAsync<JsonObject>(key))!;
            last["reviewCompletedAt"] = DateTimeOffset.UtcNow.AddHours(-1);
            await store.SetAsync(key, last);
            var baseline = last.DeepClone();
            await SnapshotAsync('e');
            failPublication = true;
            phases.Clear();
            var run = () =>
                ReviewRunner.RunAsync(
                    options,
                    config,
                    client,
                    SandboxAsync,
                    CancellationToken.None,
                    _ => Task.CompletedTask
                );
            await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("publication unavailable");
            phases.Should().NotContain("commit");
            JsonNode.DeepEquals(await store.GetAsync<JsonObject>(key), baseline).Should().BeTrue();
            var count = sends;
            await run.Should()
                .ThrowAsync<InvalidOperationException>()
                .WithMessage("An incomplete review attempt exists*");
            sends.Should().Be(count);
            failPublication = false;
            var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
            var verificationPending = (await store.GetAsync<JsonObject>(attemptKey))!;
            verificationPending["stage"]!.GetValue<string>().Should().Be("verify-pending");
            var verificationResume = CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "test",
                "--resume",
                "--execute",
            ]);
            refuseCommit = true;
            var refusedCommit = () =>
                ReviewRunner.RunAsync(
                    verificationResume,
                    config,
                    client,
                    SandboxAsync,
                    CancellationToken.None,
                    _ => Task.CompletedTask
                );
            await refusedCommit.Should().ThrowAsync<SandboxException>();
            refuseCommit = false;
            (await store.GetAsync<JsonObject>(attemptKey))!["stage"]!
                .GetValue<string>()
                .Should()
                .Be("verify-pending", "a refused commit never ran, so verification resumes");
            foreach (
                var refusal in new[]
                {
                    "An existing Git operation or index lock must be resolved first.",
                    "Source changed during artifact capture or commit hook; side effects preserved for inspection.",
                    "Git push failed (exit 1); no state was forcibly cleared.",
                }
            )
            {
                retryableCommit = refusal;
                await refusedCommit
                    .Should()
                    .ThrowAsync<InvalidOperationException>()
                    .WithMessage("*" + refusal[..20] + "*");
                retryableCommit = null;
                (await store.GetAsync<JsonObject>(attemptKey))!["stage"]!
                    .GetValue<string>()
                    .Should()
                    .Be("verify-pending", "the commit stopped short of a verified archive, and a rerun is safe");
            }
            // A commit whose response was lost (the live NScript #148 and ADO !11452 failures) also resumes at
            // verification; held at commit-pending, its slot was reaped and pick never offered the PR again.
            // The lost commit may still be running, so every later commit resubmits its operation id: the gateway
            // then replays that operation instead of starting a second commit beside it.
            async Task<string?> ReplayIdAsync()
            {
                var attempt = (await store.GetAsync<JsonObject>(attemptKey))!;
                attempt["stage"]!
                    .GetValue<string>()
                    .Should()
                    .Be("verify-pending", "the commit's response was lost, so a rerun after re-verifying is safe");
                return attempt[ReviewRunner.CommitReplay]?.GetValue<string>();
            }
            // A lost response followed by a settled failure ends the replay either way: the lost commit has finished,
            // so its id is never resubmitted again. Removed from the durable attempt, not just this run's copy.
            commitOperations.Clear();
            lostCommit = new SandboxException(
                SandboxErrorKind.Unavailable,
                "Sandbox gateway returned 503 for operation submit.",
                503
            );
            await refusedCommit.Should().ThrowAsync<SandboxException>();
            lostCommit = null;
            var settledRetryable = commitOperations.Should().ContainSingle().Subject;
            (await ReplayIdAsync()).Should().Be(settledRetryable);
            retryableCommit = "Git push failed (exit 1); no state was forcibly cleared.";
            await refusedCommit.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Git push failed*");
            retryableCommit = null;
            (await ReplayIdAsync()).Should().BeNull("the replayed commit settled as a retryable failure");
            lostCommit = new SandboxException(
                SandboxErrorKind.Unavailable,
                "Sandbox gateway returned 503 for operation submit.",
                503
            );
            await refusedCommit.Should().ThrowAsync<SandboxException>();
            lostCommit = null;
            commitOperations.Should().HaveCount(3);
            commitOperations[1].Should().Be(settledRetryable, "the lost commit was resubmitted under its id");
            var settledFatal = commitOperations[2];
            settledFatal.Should().NotBe(settledRetryable, "the rerun after a settled failure is a fresh commit");
            (await ReplayIdAsync()).Should().Be(settledFatal);
            // Not one of the retryable messages, so it settles as a plain commit failure, held at commit-pending.
            retryableCommit = "Archive manifest does not match the review folder.";
            await refusedCommit.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Archive manifest*");
            retryableCommit = null;
            commitOperations.Should().HaveCount(4).And.EndWith(settledFatal);
            var held = (await store.GetAsync<JsonObject>(attemptKey))!;
            held["stage"]!.GetValue<string>().Should().Be("commit-pending");
            held.ContainsKey(ReviewRunner.CommitReplay)
                .Should()
                .BeFalse("a replayed commit that settled as a failure is not retried under its id again");
            // An operator who has inspected it sends the attempt back to verification.
            held["stage"] = "verify-pending";
            await store.SetAsync(attemptKey, held);
            (await ReplayIdAsync()).Should().BeNull();
            commitOperations.Clear();
            commitRequests.Clear();
            var verifiesBeforeLoss = verifySummaryThreads.Count;
            // The lost round's verify records a summary thread of its own, so the resume's re-verify is given one more
            // (ADO): the commit's request must not change with it, or the gateway refuses the resubmitted id (409).
            verifyThread = 8;
            lostCommit = new SandboxException(
                SandboxErrorKind.TransportTimeout,
                "Sandbox gateway request to 'api/v1/sandboxes/s/operations/o' did not complete within the "
                    + "configured transport timeout (00:00:30)."
            );
            await refusedCommit
                .Should()
                .ThrowAsync<SandboxException>()
                .Where(failure => failure.Kind == SandboxErrorKind.TransportTimeout);
            var lostOperation = commitOperations.Should().ContainSingle().Subject;
            (await ReplayIdAsync()).Should().Be(lostOperation);
            // The replay ran, but the connection was cut while its output was read: lost again, same id.
            lostCommit = new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely.");
            await refusedCommit.Should().ThrowAsync<HttpIOException>();
            lostCommit = null;
            (await ReplayIdAsync()).Should().Be(lostOperation);
            refuseCommit = true;
            await refusedCommit.Should().ThrowAsync<SandboxException>();
            refuseCommit = false;
            (await ReplayIdAsync())
                .Should()
                .Be(lostOperation, "a refusal at capacity says nothing about the lost commit");
            commitOperations.Should().Equal(lostOperation, lostOperation, lostOperation);
            // The gateway refuses a resubmitted id whose request changed (409 idempotency_conflict). That is not a lost
            // response and settles nothing about the original, so the id is kept and the attempt is held at
            // commit-pending: no fresh commit starts beside one that may still be running, and a rerun is refused.
            lostCommit = new SandboxException(
                SandboxErrorKind.Conflict,
                "Sandbox gateway returned 409 for operation submit (error_code idempotency_conflict).",
                409
            )
            {
                ErrorCode = "idempotency_conflict",
            };
            await refusedCommit
                .Should()
                .ThrowAsync<SandboxException>()
                .Where(failure => failure.Kind == SandboxErrorKind.Conflict);
            lostCommit = null;
            var conflicted = (await store.GetAsync<JsonObject>(attemptKey))!;
            conflicted["stage"]!.GetValue<string>().Should().Be("commit-pending");
            conflicted[ReviewRunner.CommitReplay]
                ?.GetValue<string>()
                .Should()
                .Be(lostOperation, "a refused resubmit says nothing about the lost commit");
            phases.Clear();
            var requestsBeforeHeld = handler.Requests.Count;
            await refusedCommit.Should().ThrowAsync<InvalidOperationException>();
            phases.Should().BeEmpty("a commit-pending attempt is never resumed automatically");
            handler.Requests.Should().HaveCount(requestsBeforeHeld);
            commitOperations.Should().HaveCount(4).And.OnlyContain(operation => operation == lostOperation);
            // An operator who has inspected it sends the attempt back to verification; the id still stands.
            conflicted["stage"] = "verify-pending";
            await store.SetAsync(attemptKey, conflicted);
            (await ReplayIdAsync()).Should().Be(lostOperation);
            // The gateway restarted and dropped the lost commit's record, so the resubmit reads 404
            // operation_not_found. A missing record does not prove the first commit stopped, and a resubmit would run
            // a fresh commit beside it, so the attempt is held at commit-pending with the id kept: a rerun is refused.
            lostCommit = new SandboxException(
                SandboxErrorKind.NotFound,
                "Sandbox gateway returned 404 for operation poll (error_code operation_not_found).",
                404
            )
            {
                ErrorCode = "operation_not_found",
            };
            await refusedCommit
                .Should()
                .ThrowAsync<SandboxException>()
                .Where(failure => failure.Kind == SandboxErrorKind.NotFound);
            lostCommit = null;
            var dropped = (await store.GetAsync<JsonObject>(attemptKey))!;
            dropped["stage"]!
                .GetValue<string>()
                .Should()
                .Be("commit-pending", "a dropped record is not a lost response");
            dropped[ReviewRunner.CommitReplay]
                ?.GetValue<string>()
                .Should()
                .Be(lostOperation, "a dropped record settles nothing about the lost commit");
            phases.Clear();
            var requestsBeforeDropped = handler.Requests.Count;
            await refusedCommit.Should().ThrowAsync<InvalidOperationException>();
            phases.Should().BeEmpty("a commit-pending attempt is never resumed automatically");
            handler.Requests.Should().HaveCount(requestsBeforeDropped);
            commitOperations.Should().HaveCount(5).And.OnlyContain(operation => operation == lostOperation);
            // An operator who has inspected it sends the attempt back to verification; the id still stands.
            dropped["stage"] = "verify-pending";
            await store.SetAsync(attemptKey, dropped);
            (await ReplayIdAsync()).Should().Be(lostOperation);
            // The first verification found the confirmation lost (the host never ran it); a retry must not
            // wait on it again, or every retry stalls the lane for the whole lost-input bound.
            var lost = (await store.GetAsync<JsonObject>(attemptKey))!;
            lost["confirmationLost"] = true;
            await store.SetAsync(attemptKey, lost);
            lostInput = lost["confirmationInputId"]!.GetValue<string>();
            var requestsBeforeResume = handler.Requests.Count;
            phases.Clear();
            await ReviewRunner.RunAsync(
                verificationResume,
                config,
                client,
                SandboxAsync,
                CancellationToken.None,
                _ => Task.CompletedTask
            );
            sends.Should().Be(count, "verification recovery must not resend either retained input");
            provisions.Should().Be(1);
            // A verification resume sends nothing and writes nothing: the finished review's sandbox is left to retire.
            handler
                .Requests.Skip(requestsBeforeResume)
                .Should()
                .OnlyContain(request => request.Method == HttpMethod.Get);
            ReleasedDirectories(handler.Requests.Skip(requestsBeforeResume))
                .Should()
                .BeEmpty("a resume after the send moves nothing and releases nothing");
            handler
                .Requests.Skip(requestsBeforeResume)
                .Should()
                .NotContain(request => request.Uri.Query.EndsWith("inputId=" + lostInput, StringComparison.Ordinal));
            lostInput = null;
            phases.Should().Equal("inspect-prepared", "verify", "commit", "cleanup");
            var recovered = (await store.GetAsync<JsonObject>(attemptKey))!;
            recovered["stage"]!.GetValue<string>().Should().Be("completed-verified");
            commitOperations.Should().HaveCount(6).And.OnlyContain(operation => operation == lostOperation);
            recovered.ContainsKey(ReviewRunner.CommitReplay).Should().BeFalse("the replayed commit settled");
            verifySummaryThreads
                .Skip(verifiesBeforeLoss)
                .Should()
                .Equal("[7]", "[7,8]", "[7,8]", "[7,8]", "[7,8]", "[7,8]");
            commitRequests.Should().HaveCount(6).And.OnlyContain(request => request == commitRequests[0]);
            commitRequests[0].Should().NotContain("summaryThreads", "only verify reads them");
            // Each verify is given exactly the commit's request plus the summary threads, so dropping the org, the
            // project or the claim from the verify request fails here, not only a change to the threads.
            var committed = JsonNode.Parse(commitRequests[0])!.AsObject();
            committed["org"]!.GetValue<string>().Should().Be("org");
            committed["project"]!.GetValue<string>().Should().Be("project");
            committed["claimToken"]!.GetValue<string>().Should().Be(recovered["claimToken"]!.GetValue<string>());
            var verified = verifyRequests.Skip(verifiesBeforeLoss).ToList();
            verified.Should().HaveCount(6);
            for (var round = 0; round < verified.Count; round++)
            {
                var verifyRequest = JsonNode.Parse(verified[round])!.AsObject();
                verifyRequest.Remove("summaryThreads").Should().BeTrue();
                JsonNode
                    .DeepEquals(verifyRequest, JsonNode.Parse(commitRequests[round]))
                    .Should()
                    .BeTrue($"verify round {round} must carry the commit's whole request: {verified[round]}");
            }
            verifyThread = 7;
            foreach (var input in new[] { "reviewInputId", "confirmationInputId" })
            {
                recovered[input]!.GetValue<string>().Should().Be(verificationPending[input]!.GetValue<string>());
            }

            foreach (var refusal in new[] { "missing-confirmation", "commit-pending", "changed-head" })
            {
                var refused = verificationPending.DeepClone().AsObject();
                if (refusal == "missing-confirmation")
                {
                    refused.Remove("confirmationInputId");
                    refused.Remove("confirmationIdempotencyKey");
                }
                else if (refusal == "commit-pending")
                {
                    refused["stage"] = "commit-pending";
                }
                else
                {
                    // A finished review now resumes on the head it reviewed (see
                    // Runner_finishes_a_finished_review_on_the_revision_it_reviewed); one still reviewing does not.
                    refused["stage"] = "review-running";
                    refused["headSha"] = new string('f', 40);
                }
                await store.SetAsync(attemptKey, refused);
                phases.Clear();
                var requestsBeforeRefusal = handler.Requests.Count;
                var retry = () =>
                    ReviewRunner.RunAsync(
                        verificationResume,
                        config,
                        client,
                        SandboxAsync,
                        CancellationToken.None,
                        _ => Task.CompletedTask
                    );
                await retry.Should().ThrowAsync<InvalidOperationException>();
                phases.Should().BeEmpty();
                handler.Requests.Should().HaveCount(requestsBeforeRefusal);
                sends.Should().Be(count);
            }
            var interrupted = baseline.DeepClone().AsObject();
            using (var removeClaim = connection.CreateCommand())
            {
                removeClaim.CommandText = "DELETE FROM cache WHERE key=@key";
                removeClaim.Parameters.AddWithValue("@key", SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 2));
                await removeClaim.ExecuteNonQueryAsync();
            }
            interrupted.Remove("claimToken");
            interrupted.Remove("cleanupState");
            interrupted["headSha"] = new string('e', 40);
            interrupted["stage"] = "review-running";
            foreach (var field in new[] { "confirmationInputId", "confirmationIdempotencyKey", "confirmationResponse" })
            {
                interrupted.Remove(field);
            }

            await store.SetAsync(attemptKey, interrupted);
            phases.Clear();
            var resume = CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "test",
                "--resume",
                "--execute",
            ]);
            await ReviewRunner.RunAsync(
                resume,
                config,
                client,
                SandboxAsync,
                CancellationToken.None,
                _ => Task.CompletedTask
            );
            sends.Should().Be(count + 1, "resume sends only confirmation, never the admitted review");
            provisions.Should().Be(1);
            phases.Should().Equal("inspect-prepared", "inspect", "verify", "commit", "cleanup");
            (await store.GetAsync<JsonObject>(attemptKey))!["stage"]!
                .GetValue<string>()
                .Should()
                .Be("completed-verified");
            // A review input the host swallowed may still have been reviewed by the run that answered the parked
            // question (seen live), so it is confirmed and verify decides, rather than failing the review.
            using (var removeClaim = connection.CreateCommand())
            {
                removeClaim.CommandText = "DELETE FROM cache WHERE key=@key";
                removeClaim.Parameters.AddWithValue("@key", SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 2));
                await removeClaim.ExecuteNonQueryAsync();
            }
            await store.SetAsync(attemptKey, interrupted);
            lostInput = interrupted["reviewInputId"]!.GetValue<string>();
            phases.Clear();
            var clock = DateTimeOffset.UtcNow;
            await ReviewRunner.RunAsync(
                resume,
                config,
                client,
                SandboxAsync,
                CancellationToken.None,
                _ =>
                {
                    clock = clock.AddMinutes(1);
                    return Task.CompletedTask;
                },
                () => clock
            );
            lostInput = null;
            sends.Should().Be(count + 2, "a lost review is confirmed, never resent");
            phases.Should().Equal("inspect-prepared", "inspect", "verify", "commit", "cleanup");
            var confirmed = (await store.GetAsync<JsonObject>(attemptKey))!;
            confirmed["stage"]!.GetValue<string>().Should().Be("completed-verified");
            confirmed["reviewLost"]!.GetValue<bool>().Should().BeTrue();

            Task SnapshotAsync(char head) =>
                store.SetAsync(
                    $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                    new Dictionary<string, object>
                    {
                        ["17"] = new
                        {
                            Lifecycle = "Open",
                            IsDraft = false,
                            HeadSha = new string(head, 40),
                        },
                    }
                );
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
            File.Delete(database + ".review-lock");
        }

        Task<JsonObject> SandboxAsync(string phase, JsonObject args, string operation, CancellationToken ct)
        {
            phases.Add(phase);
            if (phase == "verify" && failPublication)
            {
                throw new InvalidOperationException("publication unavailable");
            }
            if (phase == "verify")
            {
                verifySummaryThreads.Add(args["summaryThreads"]!.ToJsonString());
                verifyRequests.Add(args.ToJsonString());
            }
            if (phase == "cleanup")
            {
                cleanupCommitted.Add(args["reviewCommitted"]?.GetValue<bool>());
            }
            if (phase == "commit")
            {
                polls.Should().BeGreaterThanOrEqualTo(3, "input completion alone must not allow commits");
                commitOperations.Add(operation);
                commitRequests.Add(args.ToJsonString());
                if (refuseCommit)
                {
                    throw new SandboxException(SandboxErrorKind.Unavailable, "refused", 503)
                    {
                        ErrorCode = "operation_capacity_exhausted",
                    };
                }

                if (retryableCommit is not null)
                {
                    ReviewRunner.Settle("commit", 1, "", "review_common.ReviewError: " + retryableCommit, operation);
                }

                if (lostCommit is not null)
                {
                    throw lostCommit;
                }
            }
            var json = phase switch
            {
                "prepare" =>
                    """{"mergeSha":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","contextPath":".worktrees/Nova-2/PRs/nova-17/setup-context.json","reviewDirectory":".worktrees/Nova-2/PRs/nova-17","baselineComments":[]}""",
                "commit" => """{"status":"committed","commit":"cccccccccccccccccccccccccccccccccccccccc"}""",
                "verify" => $$"""{"comments":[{"threadId":{{verifyThread}},"commentId":1,"kind":"summary"}]}""",
                "cleanup" => new JsonObject
                {
                    ["claimToken"] = args["claimToken"]!.DeepClone(),
                    ["cleanBaselineVerified"] = true,
                    ["evidencePreserved"] = true,
                }.ToJsonString(),
                _ => "{}",
            };
            return Task.FromResult(JsonNode.Parse(json)!.AsObject());
        }
    }

    // Kay9: a finished review is posted on the revision it reviewed, whatever moved since, and a new push is reviewed
    // afresh afterwards. The fake sandbox refuses like the real one: a step not marked reviewFinished fails once the
    // live head or merge differs from its own. "fresh": master moves while the review runs, and the same run goes on to
    // confirm, verify and archive. "resume": the run stops after its review turn, a new push lands, and the batch's
    // resume (--head of the reviewed revision) finishes it; the new head is then eligible for a fresh review.
    [Theory]
    [InlineData("fresh")]
    [InlineData("resume")]
    [InlineData("resume-merged")]
    [InlineData("resume-merged-checkpoint")]
    [InlineData("resume-merged-running")]
    [InlineData("resume-merged-stale-snapshot")]
    [InlineData("resume-merged-newer-open-snapshot")]
    [InlineData("resume-abandoned-newer-open-snapshot")]
    [InlineData("resume-active-newer-open-snapshot")]
    public Task Runner_finishes_a_finished_review_on_the_revision_it_reviewed(string path) =>
        RunFinishedReviewScenarioAsync(path);

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Runner_publishes_a_merged_review_and_attempts_one_bug_before_releasing_the_slot(bool bugDenied)
    {
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH, so the sandbox's publication check cannot be run");
        await RunFinishedReviewScenarioAsync("merged", python, bugDenied);
    }

    private static async Task RunFinishedReviewScenarioAsync(string path, string? python = null, bool bugDenied = false)
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-finished-{Guid.NewGuid():N}.db");
        var mergesDuringPublication = path == "merged";
        var repo = PrCommands.ParseRepo(mergesDuringPublication ? "org/Nova" : "org/project/Nova");
        var reviewed = new string('a', 40);
        var prepared = new string('b', 40);
        var (liveHead, liveMerge) = (reviewed, prepared);
        var liveStatus = "active";
        var sends = 0;
        var resume = path.StartsWith("resume", StringComparison.Ordinal);
        var newerOpenSnapshot = path.EndsWith("-newer-open-snapshot", StringComparison.Ordinal);
        var failConfirmationInspect = resume;
        var steps = new List<string>();
        const string finding = "Failed jobs keep a slot.";
        const string summaryRoute = "issues/17/comments";
        const string inlineRoute = "pulls/17/reviews";
        const string bugRoute = "issues";
        const string closedAt = "2026-01-15T12:00:00Z";
        const string summaryReadRoute = "issues/comments/5";
        var bugMarker = $"Reviewd source: PR #17, reviewed head {reviewed}";
        var posted = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var publicationReceipts = new JsonArray();
        var provider = new FakeHttpMessageHandler()
            .On(
                request => request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/pulls/17",
                _ => Json($$"""{"state":"closed","merged":true,"closed_at":"{{closedAt}}"}""")
            )
            .OnAsync(
                request => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/" + summaryRoute,
                async request =>
                {
                    liveStatus.Should().Be("completed");
                    posted["issues/comments/5"] = new JsonObject
                    {
                        ["id"] = 5,
                        ["issue_url"] = "https://api.github.test/repos/org/Nova/issues/17",
                        ["body"] = (await request.Content!.ReadFromJsonAsync<JsonObject>())!["body"]!.DeepClone(),
                        ["created_at"] = "2026-01-15T12:00:01Z",
                    };
                    return Json(posted["issues/comments/5"].ToJsonString());
                }
            )
            .OnAsync(
                request =>
                    request.Method == HttpMethod.Patch && request.RequestUri!.AbsolutePath == "/" + summaryReadRoute,
                async request =>
                {
                    var update = (await request.Content!.ReadFromJsonAsync<JsonObject>())!;
                    posted[summaryReadRoute]["body"] = update["body"]!.DeepClone();
                    return Json(posted[summaryReadRoute].ToJsonString());
                }
            )
            .OnAsync(
                request => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/" + inlineRoute,
                async request =>
                {
                    liveStatus.Should().Be("completed");
                    var review = (await request.Content!.ReadFromJsonAsync<JsonObject>())!;
                    review["commit_id"]!.GetValue<string>().Should().Be(reviewed);
                    review["event"]!.GetValue<string>().Should().Be("COMMENT");
                    var note = review["comments"]!.AsArray().Single()!;
                    note["side"]!.GetValue<string>().Should().Be("RIGHT");
                    posted["pulls/17/reviews/7"] = new JsonObject
                    {
                        ["id"] = 7,
                        ["pull_request_url"] = "https://api.github.test/repos/org/Nova/pulls/17",
                        ["commit_id"] = review["commit_id"]!.DeepClone(),
                        ["body"] = review["body"]!.DeepClone(),
                    };
                    posted["pulls/comments/6"] = new JsonObject
                    {
                        ["id"] = 6,
                        ["pull_request_url"] = "https://api.github.test/repos/org/Nova/pulls/17",
                        ["original_commit_id"] = review["commit_id"]!.DeepClone(),
                        ["body"] = note["body"]!.DeepClone(),
                    };
                    return Json("""{"id":7}""");
                }
            )
            .OnJson(HttpMethod.Get, "/pulls/17/reviews/7/comments", """[{"id":6}]""")
            .On(
                request => request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/" + bugRoute,
                _ => Json("""[]""")
            )
            .OnAsync(
                request => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/" + bugRoute,
                async request =>
                {
                    posted
                        .Keys.Should()
                        .BeEquivalentTo(["pulls/17/reviews/7", "pulls/comments/6", "issues/comments/5"]);
                    if (bugDenied)
                    {
                        return new HttpResponseMessage(HttpStatusCode.Forbidden);
                    }

                    var bug = (await request.Content!.ReadFromJsonAsync<JsonObject>())!;
                    bug["number"] = 18;
                    posted["issues/18"] = bug;
                    return Json(bug.ToJsonString());
                }
            )
            .On(
                request =>
                    request.Method == HttpMethod.Get && posted.ContainsKey(request.RequestUri!.AbsolutePath[1..]),
                request => Json(posted[request.RequestUri!.AbsolutePath[1..]].ToJsonString())
            );
        using var github = new HttpClient(provider) { BaseAddress = new Uri("https://api.github.test/") };
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .On(
                request =>
                    request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/conversations",
                _ => Json("""{"threadId":"thread","dedicatedSandboxAccepted":true}""")
            )
            .OnJson(
                HttpMethod.Get,
                "/api/conversations?",
                """[{"threadId":"thread","workspace":"workspace","provider":"test","mode":"workspace-agent","clientToolsDisabled":true}]"""
            )
            .OnAsync(
                request => request.RequestUri!.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal),
                async request =>
                {
                    // In "fresh", the target branch moves while the review runs.
                    if (++sends == 1 && path == "fresh")
                    {
                        liveMerge = new string('e', 40);
                    }
                    if (sends == 1 && mergesDuringPublication)
                    {
                        // The hosted publisher has decided on the finding. The PR merges just before it posts.
                        liveStatus = "completed";
                        (liveHead, liveMerge) = (new string('d', 40), "");
                        var prompt = JsonNode.Parse(await request.Content!.ReadAsStringAsync())![
                            "text"
                        ]!.GetValue<string>();
                        prompt
                            .Should()
                            .Contain("If the PR has merged, use the normal inline and summary routes")
                            .And.Contain($"commit_id {reviewed}")
                            .And.Contain(summaryRoute)
                            .And.Contain($"Reviewed commit {reviewed}")
                            .And.NotContain("If the PR has merged or closed, fold all inline findings");
                        AssertReceiptSchema(prompt, "commentType");
                        var pull = (await github.GetFromJsonAsync<JsonObject>("pulls/17"))!;
                        pull["merged"]!.GetValue<bool>().Should().BeTrue();
                        using var inline = await github.PostAsJsonAsync(
                            inlineRoute,
                            new
                            {
                                commit_id = reviewed,
                                @event = "COMMENT",
                                body = "Inline findings.",
                                comments = new[]
                                {
                                    new
                                    {
                                        path = "src/Queue.cs",
                                        line = 17,
                                        side = "RIGHT",
                                        body = finding,
                                    },
                                },
                            }
                        );
                        inline.EnsureSuccessStatusCode();
                        var review = (await inline.Content.ReadFromJsonAsync<JsonObject>())!;
                        publicationReceipts.Add(
                            new JsonObject
                            {
                                ["commentType"] = "review",
                                ["commentId"] = review["id"]!.DeepClone(),
                                ["kind"] = "inline",
                                ["content"] = "Inline findings.",
                            }
                        );
                        var inlineComments = (
                            await github.GetFromJsonAsync<JsonArray>($"pulls/17/reviews/{review["id"]}/comments")
                        )!;
                        publicationReceipts.Add(
                            new JsonObject
                            {
                                ["commentType"] = "review_comment",
                                ["commentId"] = inlineComments.Single()!["id"]!.DeepClone(),
                                ["kind"] = "inline",
                                ["content"] = finding,
                            }
                        );
                        var body = $"APPROVE_WITH_COMMENTS\n\nReviewed commit {reviewed}\n\nSee the inline finding.";
                        using var post = await github.PostAsJsonAsync(summaryRoute, new { body });
                        post.EnsureSuccessStatusCode();
                        var comment = (await post.Content.ReadFromJsonAsync<JsonObject>())!;
                        publicationReceipts.Add(
                            new JsonObject
                            {
                                ["commentType"] = "issue_comment",
                                ["commentId"] = comment["id"]!.DeepClone(),
                                ["kind"] = "summary",
                                ["content"] = body,
                            }
                        );
                    }
                    else if (sends == 2 && mergesDuringPublication)
                    {
                        var prompt = JsonNode.Parse(await request.Content!.ReadAsStringAsync())![
                            "text"
                        ]!.GetValue<string>();
                        prompt
                            .Should()
                            .Contain("recover its decided findings from this conversation")
                            .And.Contain(
                                "file one linked bug if the PR merged before the summary was posted or confirmation first published an"
                            )
                            .And.Contain("actionable finding after merge, including in a verdict correction")
                            .And.Contain("A clean review or an unmerged closed PR needs no bug.")
                            .And.Contain("POST https://api.github.com/repos/org/Nova/issues")
                            .And.Contain(bugMarker)
                            .And.Contain("Do not retry a create with an uncertain")
                            .And.Contain("verify the PR link and the actionable published findings")
                            .And.Contain("update that same comment. PATCH issues/comments/<commentId>")
                            .And.Contain("Before PATCH, save /workspace/reviews/publication-summary-correction.json")
                            .And.Contain("Continue confirming the published review even when bug creation fails");
                        var corrected = $"REQUEST_CHANGES\n\nReviewed commit {reviewed}\n\n- {finding}";
                        using var patch = await github.PatchAsJsonAsync(summaryReadRoute, new { body = corrected });
                        patch.EnsureSuccessStatusCode();
                        publicationReceipts.Last()!["content"] = corrected;
                        (await github.GetFromJsonAsync<JsonArray>("issues?state=all"))!.Count.Should().Be(0);
                        var body = $"[PR #17](https://github.com/org/Nova/pull/17)\n\n{bugMarker}\n\n- {finding}";
                        using var bug = await github.PostAsJsonAsync(
                            bugRoute,
                            new { title = "Review findings after PR #17 merged", body }
                        );
                        bug.StatusCode.Should().Be(bugDenied ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
                    }

                    return Json($$"""{"inputId":"input{{sends}}","idempotencyKeyHonored":true}""");
                }
            )
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            .OnJson(HttpMethod.Post, "/unfreeze", """{"threadId":"thread","frozen":false}""")
            .On(
                request =>
                    path == "resume-merged-running"
                    && !failConfirmationInspect
                    && request.Method == HttpMethod.Get
                    && request.RequestUri!.AbsolutePath.EndsWith("/status", StringComparison.Ordinal)
                    && request.RequestUri.Query == "?inputId=input1",
                _ => Json("""{"status":"Running","runId":"run"}""")
            )
            .OnJson(HttpMethod.Get, "/status?", """{"status":"Completed","runId":"run","response":{"text":"done"}}""")
            .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        CliOptions Options(params string[] extra) =>
            CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "test",
                "--head",
                reviewed,
                "--execute",
                .. extra,
            ]);
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            await SnapshotAsync(reviewed);
            var run = () =>
                ReviewRunner.RunAsync(
                    Options(),
                    config,
                    client,
                    Sandbox,
                    CancellationToken.None,
                    _ => Task.CompletedTask
                );
            if (!resume)
            {
                await run();
                // The agent posts inside its review turn, so the prompt carries the same rule: a moved target branch
                // or a new push is no reason to stop; post on the reviewed head and name it in the summary.
                var prompt = JsonNode.Parse(
                    handler
                        .Requests.First(r => r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
                        .Body!
                )!["text"]!.GetValue<string>();
                prompt
                    .Should()
                    .Contain("If the PR is still open but has become a draft, stop")
                    .And.Contain(
                        $"still post your findings on the head you reviewed, {reviewed}: on GitHub use it as commit_id"
                    )
                    .And.Contain(
                        $"on Azure DevOps anchor inline threads to the iteration whose source commit is {reviewed}"
                    )
                    .And.Contain("\"Reviewed commit aaaaaaaa; newer pushes get their own review.\"")
                    .And.NotContain("stop if stale");
            }
            else
            {
                await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("gateway hiccup");
                var stopped = (await store.GetAsync<JsonObject>($"reviewd/review-attempt/{repo.NormalizedKey}/17"))!;
                stopped["stage"]!.GetValue<string>().Should().Be("review-completed");
                if (
                    newerOpenSnapshot
                    || path is "resume-merged-checkpoint" or "resume-merged-running" or "resume-merged-stale-snapshot"
                )
                {
                    // The controller last saved the running checkpoint; the host is authoritative for completion.
                    stopped["stage"] = "review-running";
                    stopped.Remove("reviewCompletedAt");
                    stopped.Remove("reviewResponse");
                    await store.SetAsync($"reviewd/review-attempt/{repo.NormalizedKey}/17", stopped);
                }
                // A new push lands: the PR's head and merge both move, and the saved snapshot sees the new head.
                (liveHead, liveMerge) = (new string('d', 40), new string('e', 40));
                if (path == "resume-merged-stale-snapshot")
                {
                    await SnapshotAsync(reviewed);
                }
                else
                {
                    await SnapshotAsync(liveHead, newerOpenSnapshot || path == "resume" ? "Open" : "Merged");
                }
                steps.Clear();
                var requestsBeforeResume = handler.Requests.Count;
                var resumeRun = () =>
                    ReviewRunner.RunAsync(
                        Options("--resume"),
                        config,
                        client,
                        Sandbox,
                        CancellationToken.None,
                        _ => Task.CompletedTask
                    );
                if (path == "resume-merged-running")
                {
                    await resumeRun
                        .Should()
                        .ThrowAsync<ReviewRunner.ReviewDeferredException>()
                        .WithMessage("*has not completed*");
                    steps
                        .Should()
                        .BeEmpty("no sandbox step can finish a closed PR while its original input is running");
                    sends.Should().Be(1, "the controller must not send a replacement review or confirmation");
                    return;
                }
                if (path == "resume-active-newer-open-snapshot")
                {
                    await resumeRun
                        .Should()
                        .ThrowAsync<InvalidOperationException>()
                        .WithMessage("Selected PR head changed; no action allowed.");
                    steps.Should().ContainSingle().Which.Should().StartWith("eligibility ");
                    sends.Should().Be(1, "an active PR on a new head cannot resume the older input");
                    return;
                }
                await resumeRun();
                if (newerOpenSnapshot || path is "resume-merged-checkpoint" or "resume-merged-stale-snapshot")
                {
                    handler
                        .Requests.Skip(requestsBeforeResume)
                        .First(request => request.Uri.AbsolutePath.EndsWith("/status", StringComparison.Ordinal))
                        .Uri.Query.Should()
                        .Be("?inputId=input1", "only the exact retained input can be reconciled");
                }
            }

            var finished = (await store.GetAsync<JsonObject>($"reviewd/review-run/{repo.NormalizedKey}/17"))!;
            finished["stage"]!.GetValue<string>().Should().Be("completed-verified");
            finished["reviewedHeadSha"]!.GetValue<string>().Should().Be(reviewed);
            finished["mergeSha"]!.GetValue<string>().Should().Be(prepared);
            if (mergesDuringPublication)
            {
                var writes = provider.Requests.Where(request => request.Method == HttpMethod.Post).ToArray();
                writes
                    .Select(request => request.Uri.AbsolutePath)
                    .Should()
                    .Equal("/" + inlineRoute, "/" + summaryRoute, "/" + bugRoute);
                posted[summaryReadRoute]["body"]!
                    .GetValue<string>()
                    .Should()
                    .StartWith("REQUEST_CHANGES")
                    .And.Contain(reviewed);
                provider
                    .Requests.Where(request => request.Method == HttpMethod.Patch)
                    .Should()
                    .ContainSingle()
                    .Which.Uri.AbsolutePath.Should()
                    .Be("/" + summaryReadRoute);
                posted["pulls/comments/6"]["body"]!.GetValue<string>().Should().Be(finding);
                posted.ContainsKey("issues/18").Should().Be(!bugDenied);
                if (!bugDenied)
                {
                    var created = (await github.GetFromJsonAsync<JsonObject>("issues/18"))!;
                    created["body"]!
                        .GetValue<string>()
                        .Should()
                        .Contain("https://github.com/org/Nova/pull/17")
                        .And.Contain(bugMarker)
                        .And.Contain(finding);
                }
                steps.TakeLast(3).Select(step => step.Split(' ')[0]).Should().Equal("verify", "commit", "cleanup");
                var attempt = (await store.GetAsync<JsonObject>($"reviewd/review-attempt/{repo.NormalizedKey}/17"))!;
                attempt["stage"]!.GetValue<string>().Should().Be("completed-verified");
                attempt["verifiedPublication"]!["mergedFollowUp"]!["status"]!
                    .GetValue<string>()
                    .Should()
                    .Be(bugDenied ? "denied" : "created");
                attempt["cleanupState"]!.GetValue<string>().Should().Be("released");
                var owner = (
                    await store.GetAsync<JsonObject>(SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 2))
                )!;
                owner["state"]!.GetValue<string>().Should().Be("released");
            }
            var finishing = !resume
                ? new[] { "inspect", "verify", "commit" }
                : ["inspect-prepared", "inspect", "verify", "commit"];
            var expected = finishing.Select(phase => $"{phase} {reviewed} {prepared} finished").ToList();
            if (path == "resume-merged-stale-snapshot")
            {
                expected.Insert(0, $"inspect-prepared {reviewed} {prepared} reviewing");
            }
            if (newerOpenSnapshot)
            {
                expected.Insert(0, $"eligibility {reviewed}  reviewing");
            }
            if (!resume)
            {
                expected.InsertRange(0, ["prepare " + reviewed, $"inspect {reviewed} {prepared} reviewing"]);
            }

            steps.Where(step => !step.StartsWith("cleanup", StringComparison.Ordinal)).Should().Equal(expected);
            sends.Should().Be(2, "the review is sent once and its confirmation once, never again on resume");
            if (path == "resume")
            {
                // The new head waits out the usual cooldown after the review it follows, then is picked fresh.
                var snapshot = System.Text.Json.JsonSerializer.SerializeToElement(
                    new
                    {
                        Lifecycle = "Open",
                        IsDraft = false,
                        HeadSha = liveHead,
                    }
                );
                var receipt = System.Text.Json.JsonSerializer.SerializeToElement(finished);
                var completedAt = finished["reviewCompletedAt"]!.GetValue<DateTimeOffset>();
                PrSelection.IsEligible(snapshot, receipt, false, completedAt.AddMinutes(31)).Should().BeTrue();
            }
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
            File.Delete(database + ".review-lock");
        }

        async Task SnapshotAsync(string head, string lifecycle = "Open")
        {
            using var connection = PrThreadBindings.Connection(database);
            await new SqliteKvStore(connection).SetAsync(
                $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                new JsonObject
                {
                    ["17"] = new JsonObject
                    {
                        ["Lifecycle"] = lifecycle,
                        ["IsDraft"] = false,
                        ["HeadSha"] = head,
                    },
                }
            );
        }

        async Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken ct)
        {
            var finished = args["reviewFinished"]?.GetValue<bool>() == true;
            steps.Add(
                phase == "prepare"
                    ? "prepare " + args["head"]
                    : $"{phase} {args["head"]} {args["merge"]} {(finished ? "finished" : "reviewing")}"
            );
            if (phase == "eligibility" && newerOpenSnapshot)
            {
                return new JsonObject
                {
                    ["prId"] = "17",
                    ["status"] =
                        path.StartsWith("resume-merged", StringComparison.Ordinal) ? "completed"
                        : path.StartsWith("resume-abandoned", StringComparison.Ordinal) ? "abandoned"
                        : "active",
                };
            }
            if (phase is "inspect" or "inspect-prepared" or "verify" or "commit")
            {
                if (phase == "inspect-prepared" && !finished && path == "resume-merged-stale-snapshot")
                {
                    return ReviewRunner.Settle(
                        phase,
                        1,
                        "",
                        "review_common.ReviewError: PR_CLOSED: PR is not active.",
                        operation
                    );
                }
                if (!finished && (liveHead != args["head"]!.GetValue<string>() || liveMerge != prepared))
                {
                    throw new InvalidOperationException("PR source or prepared merge changed; no submission allowed.");
                }

                if (mergesDuringPublication)
                {
                    var mergedCase = new JsonObject
                    {
                        ["args"] = args.DeepClone(),
                        ["current"] = new JsonObject
                        {
                            ["status"] = liveStatus,
                            ["isDraft"] = false,
                            ["headSha"] = liveHead,
                            ["mergeSha"] = liveMerge,
                        },
                    };
                    var accepted = await ReviewdSummaryReplyTests.RunAsync(
                        python!,
                        ["live_merge"],
                        "passes(lambda: live_merge(c['current'], c['args'])) and live_merge(c['current'], c['args']) == c['args']['merge']",
                        new JsonArray(mergedCase).ToJsonString()
                    );
                    accepted.Should().Equal(true);
                }

                if (phase == "inspect" && sends == 1 && failConfirmationInspect)
                {
                    failConfirmationInspect = false;
                    throw new InvalidOperationException("gateway hiccup");
                }
            }

            if (phase == "verify" && mergesDuringPublication)
            {
                var readBack = new JsonObject();
                foreach (var comment in publicationReceipts)
                {
                    var route = comment!["commentType"]!.GetValue<string>() switch
                    {
                        "issue_comment" => $"issues/comments/{comment["commentId"]}",
                        "review" => $"pulls/17/reviews/{comment["commentId"]}",
                        _ => $"pulls/comments/{comment["commentId"]}",
                    };
                    readBack[route] = await github.GetFromJsonAsync<JsonObject>(route, ct);
                }
                var publication = new JsonObject
                {
                    ["comments"] = publicationReceipts.DeepClone(),
                    ["live"] = readBack,
                    ["closedAt"] = closedAt,
                    ["head"] = reviewed,
                };
                var verified = await ReviewdSummaryReplyTests.RunAsync(
                    python!,
                    [
                        "GITHUB_COMMENTS",
                        "github_belongs",
                        "github_reply_wrapper",
                        "same_text",
                        "summary_head_matches",
                        "github_verify",
                    ],
                    "passes(lambda: github_verify(c['comments'], c['live'].get, [], c['closedAt'], c['head'], merged=True))",
                    new JsonArray(publication).ToJsonString()
                );
                verified.Should().Equal(true);
                return new JsonObject
                {
                    ["comments"] = publicationReceipts.DeepClone(),
                    ["mergedFollowUp"] = bugDenied
                        ? new JsonObject { ["status"] = "denied" }
                        : new JsonObject { ["status"] = "created", ["issueId"] = 18 },
                };
            }
            var json = phase switch
            {
                "prepare" =>
                    $$"""{"mergeSha":"{{prepared}}","contextPath":"context","reviewDirectory":"reviews","baselineComments":[]}""",
                "commit" => """{"status":"committed","commit":"cccccccccccccccccccccccccccccccccccccccc"}""",
                "verify" => """{"comments":[{"threadId":7,"commentId":1,"kind":"summary"}]}""",
                "cleanup" => new JsonObject
                {
                    ["claimToken"] = args["claimToken"]!.DeepClone(),
                    ["cleanBaselineVerified"] = true,
                    ["evidencePreserved"] = true,
                }.ToJsonString(),
                _ => "{}",
            };
            return JsonNode.Parse(json)!.AsObject();
        }
    }

    // The sandbox's side of that contract, run from the embedded script: a step marked reviewFinished stays on the
    // prepared merge after a move or closure. Admission still requires an active non-draft PR on the prepared revision.
    // live_merge reads only the provider-neutral state, so GitHub and ADO share it.
    [SkippableFact]
    public async Task Sandbox_keeps_a_finished_review_on_its_prepared_merge_and_refuses_moves_before_then()
    {
        var python = await ReviewdSummaryReplyTests.FindPythonAsync();
        Skip.If(python is null, "no Python interpreter on PATH, so the sandbox's live rule cannot be run");
        string Sha(char c) => new(c, 40);
        JsonObject Case(bool finished, string head, string merge, string status = "active", bool draft = false) =>
            new()
            {
                ["current"] = new JsonObject
                {
                    ["status"] = status,
                    ["isDraft"] = draft,
                    ["headSha"] = head,
                    ["mergeSha"] = merge,
                },
                ["args"] = new JsonObject
                {
                    ["head"] = Sha('a'),
                    ["merge"] = Sha('b'),
                    ["reviewFinished"] = finished,
                },
            };
        var cases = new JsonArray(
            Case(false, Sha('a'), Sha('b')),
            Case(false, Sha('a'), Sha('e')),
            Case(false, Sha('d'), Sha('e')),
            Case(true, Sha('a'), Sha('e')),
            Case(true, Sha('d'), Sha('e')),
            Case(true, Sha('d'), "", "completed"),
            Case(true, Sha('d'), "", "abandoned", draft: true),
            Case(false, Sha('a'), Sha('b'), "completed"),
            Case(false, Sha('a'), Sha('b'), "abandoned"),
            Case(true, Sha('a'), "", "unknown"),
            Case(true, Sha('d'), Sha('e'), draft: true)
        );

        var results = await ReviewdSummaryReplyTests.RunAsync(
            python!,
            ["live_merge"],
            "passes(lambda: live_merge(c['current'], c['args'])) and live_merge(c['current'], c['args']) == "
                + "(c['current']['mergeSha'] if not c['args']['reviewFinished'] else c['args']['merge'])",
            cases.ToJsonString()
        );

        results.Should().Equal(true, false, false, true, true, true, true, false, false, false, false);
        var refused = await ReviewdSummaryReplyTests.RunAsync(
            python!,
            ["live_merge"],
            "refuses(lambda: live_merge(c['current'], c['args']), 'PR_CLOSED:')",
            new JsonArray(cases[7]!.DeepClone(), cases[8]!.DeepClone()).ToJsonString()
        );
        refused.Should().Equal(true, true);
    }

    // A conversation provisioned before DisableClientTools still has AskUserQuestion, and a question there
    // parks the review with nobody to answer it. A fresh review continues only a headless conversation;
    // anything else gets a new headless one, and the binding moves to it.
    [Theory]
    [InlineData(true, true, "99999999")]
    [InlineData(true, false, "99999999")]
    [InlineData(false, true, "99999999")]
    [InlineData(false, false, "99999999")]
    // The already-reviewed check still sees a conversation that is passed over for reuse.
    [InlineData(false, false, "aaaaaaaa")]
    public async Task Runner_continues_only_a_headless_conversation_and_provisions_a_headless_one_otherwise(
        bool bound,
        bool headless,
        string priorHead
    )
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-headless-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var flag = headless ? ""","clientToolsDisabled":true""" : "";
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .On(
                request =>
                    request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/conversations",
                _ => Json("""{"threadId":"fresh","dedicatedSandboxAccepted":true}""")
            )
            .OnJson(
                HttpMethod.Get,
                "/api/conversations?",
                $$"""[{"threadId":"prior","title":"Nova-17-{{priorHead}}","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1{{flag}}}]"""
            )
            .OnJson(
                HttpMethod.Get,
                "/prior/messages",
                Transcript(("User", ReviewPrompt(priorHead[0])), ("Assistant", "Done."))
            )
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            .On(
                request => request.RequestUri!.AbsolutePath.EndsWith("/unfreeze", StringComparison.Ordinal),
                _ => new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("""{"error":"not_freezable","threadId":"prior"}"""),
                }
            )
            .OnJson(HttpMethod.Post, "/messages", """{"inputId":"original","idempotencyKeyHonored":true}""")
            .OnJson(HttpMethod.Get, "/status?", """{"status":"Errored","runId":"run","response":null}""")
            .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        static Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token) =>
            Task.FromResult(
                phase switch
                {
                    "eligibility" => new JsonObject
                    {
                        ["prId"] = "17",
                        ["status"] = "active",
                        ["isDraft"] = false,
                        ["headSha"] = new string('a', 40),
                    },
                    "prepare" => new JsonObject
                    {
                        ["mergeSha"] = new string('b', 40),
                        ["contextPath"] = "context",
                        ["reviewDirectory"] = "reviews",
                        ["baselineComments"] = new JsonArray(),
                    },
                    _ => [],
                }
            );
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await new SqliteKvStore(connection).SetAsync(
                $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                new JsonObject
                {
                    ["17"] = new JsonObject
                    {
                        ["Lifecycle"] = "Open",
                        ["IsDraft"] = false,
                        ["HeadSha"] = new string('a', 40),
                    },
                }
            );
            if (bound)
            {
                await PrThreadBindings.SetAsync(database, repo, "17", "prior", CancellationToken.None);
            }

            var options = CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "test",
                "--execute",
            ]);
            var run = () =>
                ReviewRunner.RunAsync(
                    options,
                    config,
                    client,
                    Sandbox,
                    CancellationToken.None,
                    _ => Task.CompletedTask,
                    () => DateTimeOffset.UtcNow
                );
            var failure = (await run.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
            var provisions = handler
                .Requests.Where(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/conversations")
                .ToList();
            var sends = handler
                .Requests.Where(r =>
                    r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                )
                .Select(r => r.Uri.AbsolutePath)
                .ToList();
            var binding = await PrThreadBindings.GetAsync(database, repo, "17", CancellationToken.None);
            if (priorHead == "aaaaaaaa")
            {
                failure.Should().Be("PR head was already reviewed by another run; skipped.");
                provisions.Should().BeEmpty();
                sends.Should().BeEmpty();
            }
            else if (headless)
            {
                failure.Should().Contain("Errored");
                provisions.Should().BeEmpty();
                sends.Should().Equal("/api/conversations/prior/messages");
                binding.Should().Be("prior");
                // The conversation titled for an earlier head is continued, and takes the PR's one title.
                JsonNode.Parse(
                    handler
                        .Requests.Single(r =>
                            r.Method == HttpMethod.Put && r.Uri.AbsolutePath == "/api/conversations/prior/metadata"
                        )
                        .Body!
                )!["title"]!
                    .GetValue<string>()
                    .Should()
                    .Be("Nova-17");
            }
            else
            {
                failure.Should().Contain("Errored");
                JsonNode.Parse(provisions.Should().ContainSingle().Subject.Body!)!["disableClientTools"]!
                    .GetValue<bool>()
                    .Should()
                    .BeTrue();
                sends.Should().Equal("/api/conversations/fresh/messages");
                binding.Should().Be("fresh", "the next run must find the headless conversation, not the old one");
                handler
                    .Requests.Should()
                    .NotContain(r =>
                        r.Method != HttpMethod.Get
                        && r.Uri.AbsolutePath.StartsWith("/api/conversations/prior", StringComparison.Ordinal)
                    );
            }
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    // A passed-over legacy thread is never waited on, so a sub-agent still running there could publish for the PR
    // beside a fresh review. Its whole tree defers the review (the batch retries it) until it settles, whether or
    // not an earlier head's review completed: the child may have started after that review's cleanup.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Runner_admits_no_fresh_review_while_a_passed_over_thread_still_has_a_live_child(
        bool earlierReceipt
    )
    {
        var child = "running";
        await PassedOverThreadAsync(
            handler =>
                handler.On(
                    request => request.RequestUri!.AbsolutePath == "/api/conversations/prior/subagents",
                    _ =>
                        child == "busy"
                            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                            {
                                Content = new StringContent("""{"code":"hierarchy_busy"}"""),
                            }
                            : Json(
                                $$"""{"schemaVersion":1,"nodes":[{"agentId":"child","threadId":"child-thread","parentThreadId":"prior","depth":1,"template":"publisher","status":"{{child}}"}]}"""
                            )
                ),
            async store =>
            {
                if (earlierReceipt)
                {
                    await store.SetAsync(
                        $"reviewd/review-run/{PrCommands.ParseRepo("org/project/Nova").NormalizedKey}/17",
                        new JsonObject
                        {
                            ["stage"] = "completed-verified",
                            ["reviewedHeadSha"] = new string('9', 40),
                            ["reviewCompletedAt"] = DateTimeOffset.UtcNow.AddHours(-1),
                        }
                    );
                }
            },
            async (run, handler) =>
            {
                foreach (var live in new[] { "running", "busy" })
                {
                    child = live;
                    await FluentActions
                        .Awaiting(() => run(null))
                        .Should()
                        .ThrowAsync<ReviewRunner.ReviewDeferredException>($"a {live} child tree has not settled");
                    handler
                        .Requests.Should()
                        .OnlyContain(r => r.Method == HttpMethod.Get, "nothing is claimed or sent");
                }

                child = "completed";
                (await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<InvalidOperationException>())
                    .Which.Message.Should()
                    .Contain("Errored");
                JsonNode.Parse(
                    handler
                        .Requests.Should()
                        .ContainSingle(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/conversations")
                        .Subject.Body!
                )!["disableClientTools"]!
                    .GetValue<bool>()
                    .Should()
                    .BeTrue();
                handler
                    .Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
                    .Select(r => r.Uri.AbsolutePath)
                    .Should()
                    .Equal("/api/conversations/fresh/messages");
            }
        );
    }

    // #956: after the reaper freed #948's slot, its next review would still be deferred forever if the thread it passes
    // over holds a ghost stuck at running. Admission settles an abandoned child by the same rule as the wait and the
    // reaper: a finished turn quiet for 45 minutes admits the review; a child that wrote minutes ago still defers it,
    // and the batch's retry minutes later reuses that reading instead of reading the transcript again. A root that still
    // holds a (stale) run id is not idle, so its child is never settled by time and not even read.
    [Theory]
    [InlineData(180, null, true)]
    [InlineData(2, null, false)]
    [InlineData(180, "stale-run", false)]
    public async Task Runner_admits_a_fresh_review_past_a_passed_over_thread_whose_only_live_child_was_abandoned(
        int quietMinutes,
        string? currentRunId,
        bool admits
    )
    {
        await PassedOverThreadAsync(
            handler =>
                handler
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations/prior/run-state",
                        new JsonObject { ["isInProgress"] = false, ["currentRunId"] = currentRunId }.ToJsonString()
                    )
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations/prior/subagents",
                        """{"schemaVersion":1,"nodes":[{"agentId":"ghost","threadId":"subagent-x-ghost","parentThreadId":"prior","depth":1,"template":"publisher","status":"running"}]}"""
                    )
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations/prior/agents/ghost/transcript",
                        Transcript(DateTimeOffset.UtcNow.AddMinutes(-quietMinutes), "finished")
                    ),
            _ => Task.CompletedTask,
            async (run, handler) =>
            {
                var reads = new AbandonedChildProbe.ReadLog();
                if (admits)
                {
                    // Admitted: the review is sent in a fresh conversation, whose scripted input then fails.
                    (await FluentActions.Awaiting(() => run(reads)).Should().ThrowAsync<InvalidOperationException>())
                        .Which.Message.Should()
                        .Contain("Errored");
                    handler
                        .Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
                        .Select(r => r.Uri.AbsolutePath)
                        .Should()
                        .Equal("/api/conversations/fresh/messages");
                    return;
                }

                foreach (var attempt in new[] { "first", "retried" })
                {
                    await FluentActions
                        .Awaiting(() => run(reads))
                        .Should()
                        .ThrowAsync<ReviewRunner.ReviewDeferredException>($"the {attempt} attempt sees a recent child");
                }

                handler.Requests.Should().OnlyContain(r => r.Method == HttpMethod.Get, "nothing is claimed or sent");
                handler
                    .Requests.Count(r => r.Uri.AbsolutePath.EndsWith("/transcript", StringComparison.Ordinal))
                    .Should()
                    .Be(
                        currentRunId is null ? 1 : 0,
                        "the retry minutes later reuses the first attempt's reading, and a root with a run is never read"
                    );
            }
        );
    }

    // A host that deleted a PR's conversation (retention) no longer lists it and answers it as unknown. The next review
    // starts a new headless conversation and moves the binding to it, instead of failing every retry with "Reused
    // conversation metadata was not found". A host that enforces access answers another app's conversation alike, so
    // there the review is not admitted instead. One it still serves past the listing window is checked as a listed one
    // is: a run or a busy read on its tree defers the review, and its review of this head refuses it. Any other failure
    // to ask (a bare 404, a failed or malformed read of the host's enforcement, a cancelled probe, a failed listing
    // refresh after the copy's miss, a failed transcript read) stops the review before the claim, and the binding stays.
    [Theory]
    [InlineData("deleted")]
    [InlineData("deleted-enforced")]
    [InlineData("identity-500")]
    [InlineData("identity-malformed")]
    [InlineData("bare-404")]
    [InlineData("served-idle")]
    [InlineData("running-root")]
    [InlineData("running-child")]
    [InlineData("busy")]
    [InlineData("same-head")]
    [InlineData("cancelled")]
    [InlineData("listing-502")]
    [InlineData("transcript-502")]
    public async Task Runner_starts_a_new_conversation_when_the_host_no_longer_lists_the_bound_one(string prior)
    {
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var key = $"reviewd/pr-thread/{repo.NormalizedKey}/17";
        // Relative, and with an apostrophe, so the printed command shows both its quoting and the absolute path.
        var database = prior == "deleted-enforced" ? $"reviewd-o'lost-{Guid.NewGuid():N}.db" : null;
        SqliteKvStore? store = null;
        using var cancellation = new CancellationTokenSource();
        // Only listing-502 gives the client a shared copy, primed empty before the review: the bound thread is a miss
        // that its refresh must confirm, and that refresh fails.
        ConversationListingCache? listing = null;
        if (prior == "listing-502")
        {
            var clock = DateTimeOffset.UnixEpoch;
            listing = new ConversationListingCache(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10), () => clock);
            _ = await listing.RowsAsync(
                _ => Task.FromResult<IReadOnlyList<ConversationListingCache.Row>>([]),
                null,
                CancellationToken.None
            );
            clock += TimeSpan.FromSeconds(1);
        }
        await PassedOverThreadAsync(
            handler =>
            {
                handler.OnJson(
                    HttpMethod.Get,
                    "/api/conversations?",
                    "[]",
                    prior == "listing-502" ? HttpStatusCode.BadGateway : HttpStatusCode.OK
                );
                if (prior is "deleted" or "deleted-enforced" or "identity-500" or "identity-malformed" or "bare-404")
                {
                    if (prior is "deleted-enforced" or "identity-500" or "identity-malformed")
                    {
                        handler.OnJson(
                            HttpMethod.Get,
                            "/api/identity/config",
                            prior switch
                            {
                                "deleted-enforced" =>
                                    """{"enforce":true,"clientId":"spa","authority":"https://login.example/organizations","scopes":[]}""",
                                "identity-malformed" => """{"enforce":"false","clientId":null}""",
                                _ => """{"enforce":false}""",
                            },
                            prior == "identity-500" ? HttpStatusCode.InternalServerError : HttpStatusCode.OK
                        );
                    }
                    handler.On(
                        IsPriorRead,
                        _ =>
                            prior == "bare-404"
                                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                                : UnknownThread("prior")
                    );
                    return;
                }
                if (prior == "cancelled")
                {
                    // The batch is stopped while the host is asked whether the thread is still served.
                    handler.OnAsync(
                        request => request.RequestUri!.AbsolutePath == "/api/conversations/prior/subagents",
                        async _ =>
                        {
                            await cancellation.CancelAsync();
                            await Task.Delay(Timeout.Infinite, cancellation.Token);
                            return new HttpResponseMessage(HttpStatusCode.OK);
                        }
                    );
                    return;
                }
                if (prior == "busy")
                {
                    handler.On(
                        request => request.RequestUri!.AbsolutePath == "/api/conversations/prior/subagents",
                        _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                        {
                            Content = new StringContent("""{"code":"hierarchy_busy"}"""),
                        }
                    );
                }
                if (prior == "running-root")
                {
                    handler.OnJson(
                        HttpMethod.Get,
                        "/api/conversations/prior/run-state",
                        """{"isInProgress":true,"currentRunId":null}"""
                    );
                }
                if (prior == "running-child")
                {
                    handler.OnJson(
                        HttpMethod.Get,
                        "/api/conversations/prior/subagents",
                        """{"schemaVersion":1,"nodes":[{"agentId":"child","threadId":"child-thread","parentThreadId":"prior","depth":1,"template":"publisher","status":"running"}]}"""
                    );
                }
                handler.OnJson(
                    HttpMethod.Get,
                    "/api/conversations/prior/messages",
                    Transcript(("User", ReviewPrompt(prior == "same-head" ? 'a' : '9')), ("Assistant", "Done.")),
                    prior == "transcript-502" ? HttpStatusCode.BadGateway : HttpStatusCode.OK
                );
            },
            async seeded =>
            {
                store = seeded;
                await seeded.SetAsync(key, "prior");
            },
            async (run, handler) =>
            {
                var review = FluentActions.Awaiting(() => run(null));
                if (prior is "deleted" or "served-idle")
                {
                    (await review.Should().ThrowAsync<InvalidOperationException>())
                        .Which.Message.Should()
                        .Contain("Errored");
                    JsonNode.Parse(
                        handler
                            .Requests.Should()
                            .ContainSingle(r =>
                                r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/conversations"
                            )
                            .Subject.Body!
                    )!["disableClientTools"]!
                        .GetValue<bool>()
                        .Should()
                        .BeTrue();
                    handler
                        .Requests.Where(r =>
                            r.Method == HttpMethod.Post
                            && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                        )
                        .Select(r => r.Uri.AbsolutePath)
                        .Should()
                        .Equal("/api/conversations/fresh/messages");
                    handler
                        .Requests.Should()
                        .NotContain(r =>
                            r.Method != HttpMethod.Get
                            && r.Uri.AbsolutePath.StartsWith("/api/conversations/prior", StringComparison.Ordinal)
                        );
                    handler
                        .Requests.Count(r => r.Uri.AbsolutePath == "/api/identity/config")
                        .Should()
                        .Be(prior == "deleted" ? 1 : 0, "only an unknown thread needs the host's enforcement");
                    (await store!.GetAsync<string>(key))
                        .Should()
                        .Be("fresh", "the next run must find the new conversation, not the lost one");
                    return;
                }

                switch (prior)
                {
                    case "bare-404" or "identity-500" or "listing-502" or "transcript-502":
                        (await review.Should().ThrowAsync<HttpRequestException>())
                            .Which.StatusCode.Should()
                            .Be(
                                prior switch
                                {
                                    "bare-404" => HttpStatusCode.NotFound,
                                    "identity-500" => HttpStatusCode.InternalServerError,
                                    _ => HttpStatusCode.BadGateway,
                                }
                            );
                        break;
                    case "deleted-enforced":
                        // Not admitted, so the batch does not count it toward holding the lane (ReviewBatch). It names
                        // the operator's command that clears the binding, as PowerShell: the apostrophe in this
                        // relative database path is doubled inside its quotes, and the path is made absolute.
                        (
                            await review
                                .Should()
                                .ThrowExactlyAsync<ReviewRunner.ReviewNotAdmittedException>()
                                .WithMessage(
                                    "*enforces access*the bound conversation prior is kept*PowerShell*"
                                        + "reviewd pr unbind-thread --repo 'org/project/Nova' --pr '17' --thread 'prior' --db '*'*"
                                )
                        )
                            .Which.Message.Should()
                            .Contain($"--db '{Path.GetFullPath(database!).Replace("'", "''")}'`");
                        // The runner's lease files sit beside the database, here in the working directory.
                        foreach (var lease in Directory.GetFiles(".", Path.GetFileName(database) + ".review-*.lock"))
                        {
                            File.Delete(lease);
                        }
                        break;
                    case "identity-malformed":
                        _ = await review
                            .Should()
                            .ThrowExactlyAsync<ReviewHostContractException>()
                            .WithMessage("*no boolean 'enforce'*");
                        break;
                    case "cancelled":
                        _ = await review.Should().ThrowAsync<OperationCanceledException>();
                        break;
                    case "same-head":
                        _ = await review
                            .Should()
                            .ThrowAsync<ReviewRunner.ReviewNotAdmittedException>()
                            .WithMessage("PR head was already reviewed by another run; skipped.");
                        break;
                    default:
                        _ = await review.Should().ThrowAsync<ReviewRunner.ReviewDeferredException>();
                        break;
                }
                handler.Requests.Should().OnlyContain(r => r.Method == HttpMethod.Get, "nothing is claimed or sent");
                if (prior == "listing-502")
                {
                    handler
                        .Requests.Should()
                        .NotContain(
                            r => r.Uri.AbsolutePath.StartsWith("/api/conversations/prior", StringComparison.Ordinal),
                            "a miss the refresh could not confirm is not probed"
                        );
                }
                (await store!.GetAsync<string>(key)).Should().Be("prior");
                (await store.GetAsync<JsonObject>($"reviewd/review-attempt/{repo.NormalizedKey}/17")).Should().BeNull();
                (await store.GetAsync<JsonObject>(SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 2)))
                    .Should()
                    .BeNull();
            },
            listing,
            database: database,
            cancellation: cancellation.Token
        );
    }

    // The listing copy trusts a miss for its miss age, but another process can bind a conversation within it. A bound
    // conversation the copy lacks is asked of the host, and found there it is continued: no duplicate is provisioned and
    // the binding stays.
    [Fact]
    public async Task Runner_continues_a_bound_conversation_newer_than_the_shared_listing_copy()
    {
        var key = $"reviewd/pr-thread/{PrCommands.ParseRepo("org/project/Nova").NormalizedKey}/17";
        var listing = new ConversationListingCache(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10));
        _ = await listing.RowsAsync(
            _ => Task.FromResult<IReadOnlyList<ConversationListingCache.Row>>([]),
            null,
            CancellationToken.None
        );
        SqliteKvStore? store = null;
        await PassedOverThreadAsync(
            handler =>
                handler
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations?",
                        """[{"threadId":"prior","title":"Nova-17","preview":"head 99999999","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1,"clientToolsDisabled":true}]"""
                    )
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations/prior/messages",
                        Transcript(("User", ReviewPrompt('9')), ("Assistant", "Done."))
                    )
                    .On(
                        request => request.RequestUri!.AbsolutePath.EndsWith("/unfreeze", StringComparison.Ordinal),
                        _ => new HttpResponseMessage(HttpStatusCode.Conflict)
                        {
                            Content = new StringContent("""{"error":"not_freezable","threadId":"prior"}"""),
                        }
                    ),
            async seeded =>
            {
                store = seeded;
                await seeded.SetAsync(key, "prior");
            },
            async (run, handler) =>
            {
                (await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<InvalidOperationException>())
                    .Which.Message.Should()
                    .Contain("Errored");
                handler
                    .Requests.Should()
                    .NotContain(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/conversations");
                handler
                    .Requests.Where(r =>
                        r.Method == HttpMethod.Post
                        && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                    )
                    .Select(r => r.Uri.AbsolutePath)
                    .Should()
                    .Equal("/api/conversations/prior/messages");
                (await store!.GetAsync<string>(key)).Should().Be("prior");
            },
            listing
        );
    }

    // The title names the repository by its short name only, so another repository's conversation for the same PR
    // number matches it. A lost binding is never recovered by title: the review starts a new conversation, and the
    // other repository's conversation and binding are untouched.
    [Fact]
    public async Task Runner_replaces_a_lost_conversation_rather_than_adopt_another_repositorys_titled_one()
    {
        var key = $"reviewd/pr-thread/{PrCommands.ParseRepo("org/project/Nova").NormalizedKey}/17";
        var otherKey = $"reviewd/pr-thread/{PrCommands.ParseRepo("other/Nova").NormalizedKey}/17";
        SqliteKvStore? store = null;
        await PassedOverThreadAsync(
            handler =>
                handler
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations?",
                        """[{"threadId":"other","title":"Nova-17","preview":"head 12345678","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":5,"clientToolsDisabled":true}]"""
                    )
                    .On(IsPriorRead, _ => UnknownThread("prior")),
            async seeded =>
            {
                store = seeded;
                await seeded.SetAsync(key, "prior");
                await seeded.SetAsync(otherKey, "other");
            },
            async (run, handler) =>
            {
                (await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<InvalidOperationException>())
                    .Which.Message.Should()
                    .Contain("Errored");
                handler
                    .Requests.Should()
                    .ContainSingle(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/conversations");
                handler
                    .Requests.Where(r =>
                        r.Method == HttpMethod.Post
                        && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                    )
                    .Select(r => r.Uri.AbsolutePath)
                    .Should()
                    .Equal("/api/conversations/fresh/messages");
                handler
                    .Requests.Should()
                    .NotContain(r =>
                        r.Uri.AbsolutePath.StartsWith("/api/conversations/other", StringComparison.Ordinal)
                    );
                (await store!.GetAsync<string>(key)).Should().Be("fresh");
                (await store.GetAsync<string>(otherKey)).Should().Be("other");
            }
        );
    }

    // A reset retry whose conversation the host deleted runs in a new one, and a refusal at prepare comes before that one
    // exists. The binding then stays on the deleted conversation and the refused attempt names it, so it still reads as
    // a reset retry and pick offers the head again without a new push. The next run, on the same database, replaces it
    // with a new conversation told it is a reset retry. Neither run adopts or reads the listed conversation titled for
    // the PR, which may be another repository's.
    [Fact]
    public async Task A_reset_retry_of_a_deleted_conversation_refused_before_review_is_picked_again()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-reset-gone-{Guid.NewGuid():N}.db");
        var selection = database + ".selection.json";
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var bindingKey = $"reviewd/pr-thread/{repo.NormalizedKey}/17";
        var head = new string('a', 40);
        var refusals = 1;
        SqliteKvStore? store = null;
        try
        {
            await PassedOverThreadAsync(
                handler =>
                    handler
                        .OnJson(
                            HttpMethod.Get,
                            "/api/conversations?",
                            """[{"threadId":"replacement","title":"Nova-17","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":2,"clientToolsDisabled":true}]"""
                        )
                        .On(IsPriorRead, _ => UnknownThread("prior")),
                async seeded =>
                {
                    store = seeded;
                    await seeded.SetAsync(
                        $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                        new JsonObject
                        {
                            ["17"] = new JsonObject
                            {
                                ["PrId"] = 17,
                                ["Lifecycle"] = "Open",
                                ["IsDraft"] = false,
                                ["HeadSha"] = head,
                            },
                        }
                    );
                    await seeded.SetAsync(
                        attemptKey,
                        new JsonObject
                        {
                            ["repository"] = repo.DisplayName,
                            ["prId"] = "17",
                            ["slot"] = 2,
                            ["workspaceId"] = "workspace",
                            ["stage"] = "failed-released",
                            ["stageBeforeReclaim"] = "review-running",
                            ["resetCount"] = 1,
                            ["cleanupState"] = "released",
                            ["claimToken"] = "reset-claim",
                            ["reviewInputId"] = "earlier-input",
                            ["threadId"] = "prior",
                            ["headSha"] = head,
                        }
                    );
                    await seeded.SetAsync(bindingKey, "prior");
                },
                async (run, handler) =>
                {
                    await FluentActions
                        .Awaiting(() => run(null))
                        .Should()
                        .ThrowAsync<ReviewRunner.SlotUnavailableException>()
                        .WithMessage("Native slot is not idle*");
                    (await store!.GetAsync<string>(bindingKey))
                        .Should()
                        .Be("prior", "no conversation replaced the deleted one before prepare refused");
                    var refused = (await store.GetAsync<JsonObject>(attemptKey))!;
                    refused["admissionRefused"].Should().NotBeNull("prepare refused the retry before it reviewed");
                    PrSelection
                        .IsResetForRetry(System.Text.Json.JsonSerializer.SerializeToElement(refused), "prior", head)
                        .Should()
                        .BeTrue();
                    await PrSelection.RunAsync(
                        CliOptions.Parse([
                            "pr",
                            "pick",
                            "--repo",
                            repo.DisplayName,
                            "--db",
                            database,
                            "--selection-out",
                            selection,
                        ]),
                        CancellationToken.None,
                        DateTimeOffset.UtcNow
                    );
                    JsonNode.Parse(await File.ReadAllTextAsync(selection))!["repositories"]!
                        .AsObject()
                        .Should()
                        .ContainKey(repo.DisplayName, "the PR is offered again without a new push");
                    handler.Requests.Should().OnlyContain(r => r.Method == HttpMethod.Get);

                    // Picked again, the retry runs in a new conversation as the reset retry it is.
                    (await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<InvalidOperationException>())
                        .Which.Message.Should()
                        .Contain("Errored");
                    handler
                        .Requests.Should()
                        .ContainSingle(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/conversations");
                    var sent = handler
                        .Requests.Should()
                        .ContainSingle(r =>
                            r.Method == HttpMethod.Post
                            && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                        )
                        .Subject;
                    sent.Uri.AbsolutePath.Should().Be("/api/conversations/fresh/messages");
                    sent.Body.Should().Contain("stopped before its publication was", "it is a reset retry");
                    (await store.GetAsync<string>(bindingKey)).Should().Be("fresh");
                    handler
                        .Requests.Should()
                        .NotContain(r =>
                            r.Uri.AbsolutePath.StartsWith("/api/conversations/replacement", StringComparison.Ordinal)
                        );
                },
                prepareRefusal: () =>
                    refusals-- > 0 ? new ReviewRunner.SlotNotIdleException("Native slot retains an owner.") : null,
                database: database
            );
        }
        finally
        {
            File.Delete(selection);
        }
    }

    // A lost conversation's binding gives way only once its replacement exists. When the create of that replacement
    // fails after prepare, its error ends the run, the binding stays on the lost conversation, and nothing is sent.
    [Fact]
    public async Task A_replacement_that_fails_to_create_after_prepare_keeps_the_lost_binding_and_sends_nothing()
    {
        var key = $"reviewd/pr-thread/{PrCommands.ParseRepo("org/project/Nova").NormalizedKey}/17";
        SqliteKvStore? store = null;
        await PassedOverThreadAsync(
            handler =>
                handler
                    .OnJson(HttpMethod.Get, "/api/conversations?", "[]")
                    .On(IsPriorRead, _ => UnknownThread("prior"))
                    .On(
                        request =>
                            request.Method == HttpMethod.Post
                            && request.RequestUri!.AbsolutePath == "/api/conversations",
                        _ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("{}") }
                    ),
            async seeded =>
            {
                store = seeded;
                await seeded.SetAsync(key, "prior");
            },
            async (run, handler) =>
            {
                (await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<HttpRequestException>())
                    .Which.StatusCode.Should()
                    .Be(HttpStatusCode.BadGateway);
                handler
                    .Requests.Should()
                    .ContainSingle(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/conversations");
                handler
                    .Requests.Should()
                    .NotContain(r =>
                        r.Method == HttpMethod.Post
                        && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                    );
                (await store!.GetAsync<string>(key))
                    .Should()
                    .Be("prior", "no conversation replaced the lost one, so its binding stays");
            }
        );
    }

    // A run that stops after prepare, before the lost conversation's replacement exists (here the batch stops while the
    // replacement is created), leaves the binding on the lost conversation and an attempt the reaper resets once its
    // lease lapses. That attempt names the lost conversation, so the reset reads as a reset retry and pick offers the
    // same head again, rather than leaving the PR unpicked behind a binding no attempt claims until a new push.
    [Fact]
    public async Task A_run_stopped_before_its_lost_conversation_is_replaced_is_picked_again_once_the_reaper_resets_it()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-lost-stopped-{Guid.NewGuid():N}.db");
        var selection = database + ".selection.json";
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var bindingKey = $"reviewd/pr-thread/{repo.NormalizedKey}/17";
        var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 2);
        var head = new string('a', 40);
        using var cancellation = new CancellationTokenSource();
        SqliteKvStore? store = null;
        try
        {
            await PassedOverThreadAsync(
                handler =>
                    handler
                        .OnJson(HttpMethod.Get, "/api/conversations?", "[]")
                        .On(IsPriorRead, _ => UnknownThread("prior"))
                        .OnAsync(
                            request =>
                                request.Method == HttpMethod.Post
                                && request.RequestUri!.AbsolutePath == "/api/conversations",
                            async _ =>
                            {
                                await cancellation.CancelAsync();
                                await Task.Delay(Timeout.Infinite, cancellation.Token);
                                return new HttpResponseMessage(HttpStatusCode.OK);
                            }
                        ),
                async seeded =>
                {
                    store = seeded;
                    await seeded.SetAsync(
                        $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                        new JsonObject
                        {
                            ["17"] = new JsonObject
                            {
                                ["PrId"] = 17,
                                ["Lifecycle"] = "Open",
                                ["IsDraft"] = false,
                                ["HeadSha"] = head,
                            },
                        }
                    );
                    await seeded.SetAsync(bindingKey, "prior");
                },
                async (run, handler) =>
                {
                    _ = await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<OperationCanceledException>();
                    (await store!.GetAsync<string>(bindingKey)).Should().Be("prior");
                    handler
                        .Requests.Should()
                        .NotContain(r =>
                            r.Method == HttpMethod.Post
                            && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                        );

                    // The lease lapses (the process is gone), and the reaper resets the slot.
                    var owner = (await store.GetAsync<JsonObject>(ownerKey))!;
                    owner["leaseExpiresAt"] = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(61);
                    await store.SetAsync(ownerKey, owner);
                    using (var sweep = PrThreadBindings.Connection(database))
                    {
                        await sweep.OpenAsync();
                        using var reaperHttp = new HttpClient(new FakeHttpMessageHandler())
                        {
                            BaseAddress = new Uri("http://localhost/"),
                        };
                        var swept = await SlotReaper.SweepAsync(
                            sweep,
                            new LmStreamingS2SClient(reaperHttp, null, null, null),
                            (_, args, _, _) =>
                                Task.FromResult(
                                    new JsonObject
                                    {
                                        ["claimToken"] = args["claimToken"]!.DeepClone(),
                                        ["cleanBaselineVerified"] = true,
                                    }
                                ),
                            "workspace",
                            DateTimeOffset.UtcNow,
                            undatedExpired: false,
                            execute: true,
                            CancellationToken.None
                        );
                        swept.Should().ContainSingle(result => result.Pr == "17" && result.Status == "reclaimed");
                    }
                    var reset = (await store.GetAsync<JsonObject>(attemptKey))!;
                    reset["stage"]!.GetValue<string>().Should().Be("failed-released");
                    PrSelection
                        .IsResetForRetry(System.Text.Json.JsonSerializer.SerializeToElement(reset), "prior", head)
                        .Should()
                        .BeTrue("the attempt names the lost conversation its binding still holds");

                    await PrSelection.RunAsync(
                        CliOptions.Parse([
                            "pr",
                            "pick",
                            "--repo",
                            repo.DisplayName,
                            "--db",
                            database,
                            "--selection-out",
                            selection,
                        ]),
                        CancellationToken.None,
                        DateTimeOffset.UtcNow
                    );
                    JsonNode.Parse(await File.ReadAllTextAsync(selection))!["repositories"]!
                        .AsObject()
                        .Should()
                        .ContainKey(repo.DisplayName, "the same head is offered again without a new push");
                    (await store.GetAsync<string>(bindingKey)).Should().Be("prior");
                },
                database: database,
                cancellation: cancellation.Token
            );
        }
        finally
        {
            File.Delete(selection);
        }
    }

    // An answer the probe cannot read (a 404 whose body is an array) stops the review before the claim and leaves
    // nothing behind, so the retry on the same database, once the host answers unknown_thread, replaces the lost
    // conversation once: one new conversation and one review sent.
    [Fact]
    public async Task A_probe_answer_that_cannot_be_read_leaves_a_retry_that_replaces_the_lost_conversation_once()
    {
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var key = $"reviewd/pr-thread/{repo.NormalizedKey}/17";
        var probes = 0;
        SqliteKvStore? store = null;
        await PassedOverThreadAsync(
            handler =>
                handler
                    .OnJson(HttpMethod.Get, "/api/conversations?", "[]")
                    .On(
                        IsPriorRead,
                        _ =>
                            Interlocked.Increment(ref probes) == 1
                                ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("[]") }
                                : UnknownThread("prior")
                    ),
            async seeded =>
            {
                store = seeded;
                await seeded.SetAsync(key, "prior");
            },
            async (run, handler) =>
            {
                (await FluentActions.Awaiting(() => run(null)).Should().ThrowExactlyAsync<HttpRequestException>())
                    .Which.StatusCode.Should()
                    .Be(HttpStatusCode.NotFound);
                handler.Requests.Should().OnlyContain(r => r.Method == HttpMethod.Get, "nothing is claimed or sent");
                (await store!.GetAsync<string>(key)).Should().Be("prior");
                // Nothing left behind: the retry is a fresh admission, not a resume or a reset retry.
                (await store.GetAsync<JsonObject>($"reviewd/review-attempt/{repo.NormalizedKey}/17"))
                    .Should()
                    .BeNull();
                (await store.GetAsync<JsonObject>(SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 2)))
                    .Should()
                    .BeNull();

                (await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<InvalidOperationException>())
                    .Which.Message.Should()
                    .Contain("Errored");
                handler
                    .Requests.Should()
                    .ContainSingle(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/conversations");
                handler
                    .Requests.Where(r =>
                        r.Method == HttpMethod.Post
                        && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                    )
                    .Select(r => r.Uri.AbsolutePath)
                    .Should()
                    .Equal("/api/conversations/fresh/messages");
                (await store.GetAsync<string>(key)).Should().Be("fresh");
            }
        );
    }

    // A lost conversation's binding moves to its replacement in one write. When that write fails (a trigger aborts the
    // replacement's insert, standing in for a crash between the clear and the set), the PR keeps the lost binding, not
    // none: unbound, the next run would take the title fallback, and the conversation listed under the PR's title here
    // is another repository's. Once the reaper resets the stopped run, the retry replaces the lost conversation once,
    // and nothing is sent to, bound to or read from the other repository's conversation.
    [Fact]
    public async Task A_failed_binding_swap_keeps_the_lost_binding_so_the_retry_never_adopts_a_same_name_conversation()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-swap-fault-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var bindingKey = $"reviewd/pr-thread/{repo.NormalizedKey}/17";
        var otherKey = $"reviewd/pr-thread/{PrCommands.ParseRepo("other/Nova").NormalizedKey}/17";
        var creates = 0;
        SqliteKvStore? store = null;
        await PassedOverThreadAsync(
            handler =>
                handler
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations?",
                        """[{"threadId":"other","title":"Nova-17","preview":"head 12345678","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":5,"clientToolsDisabled":true}]"""
                    )
                    .On(IsPriorRead, _ => UnknownThread("prior"))
                    .On(
                        request =>
                            request.Method == HttpMethod.Post
                            && request.RequestUri!.AbsolutePath == "/api/conversations",
                        _ =>
                            Json(
                                $$"""{"threadId":"fresh-{{Interlocked.Increment(ref creates)}}","dedicatedSandboxAccepted":true}"""
                            )
                    )
                    // A run that adopted the titled conversation would unfreeze it; this host cannot freeze, so such
                    // a run would go on to send there.
                    .On(
                        request => request.RequestUri!.AbsolutePath.EndsWith("/unfreeze", StringComparison.Ordinal),
                        _ => new HttpResponseMessage(HttpStatusCode.Conflict)
                        {
                            Content = new StringContent("""{"error":"not_freezable","threadId":"other"}"""),
                        }
                    ),
            async seeded =>
            {
                store = seeded;
                await seeded.SetAsync(bindingKey, "prior");
                await seeded.SetAsync(otherKey, "other");
                await ExecuteSqlAsync(
                    database,
                    $"""
                    CREATE TRIGGER fail_swap BEFORE INSERT ON cache
                    WHEN NEW.key = '{bindingKey}' AND NEW.value = '"fresh-1"'
                    BEGIN SELECT RAISE(ABORT, 'binding write failed'); END;
                    """
                );
            },
            async (run, handler) =>
            {
                _ = await FluentActions
                    .Awaiting(() => run(null))
                    .Should()
                    .ThrowAsync<Microsoft.Data.Sqlite.SqliteException>()
                    .WithMessage("*binding write failed*");
                (await store!.GetAsync<string>(bindingKey))
                    .Should()
                    .Be("prior", "the failed swap rolled back whole, so the PR is never unbound");
                handler
                    .Requests.Should()
                    .NotContain(r =>
                        r.Method == HttpMethod.Post
                        && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                    );

                await ExecuteSqlAsync(database, "DROP TRIGGER fail_swap");
                await ResetLapsedRunAsync(store, database);
                (await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<InvalidOperationException>())
                    .Which.Message.Should()
                    .Contain("Errored");

                handler
                    .Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/conversations")
                    .Should()
                    .Be(
                        2,
                        "the retry replaces the lost conversation once; the failed swap's replacement stays unbound"
                    );
                handler
                    .Requests.Where(r =>
                        r.Method == HttpMethod.Post
                        && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                    )
                    .Select(r => r.Uri.AbsolutePath)
                    .Should()
                    .Equal("/api/conversations/fresh-2/messages");
                handler
                    .Requests.Should()
                    .NotContain(r =>
                        r.Uri.AbsolutePath.StartsWith("/api/conversations/other", StringComparison.Ordinal)
                    );
                (await store.GetAsync<string>(bindingKey)).Should().Be("fresh-2");
                (await store.GetAsync<string>(otherKey)).Should().Be("other");
            },
            database: database
        );
    }

    // A run stopped before its lost conversation's replacement exists names that outgoing conversation for its reset
    // retry, though it never sent there. Another database then reviews this head in that conversation, which the host
    // still serves past the listing window. Pick offers the head again as a reset retry, but a retry waives the
    // duplicate-review guard only for a conversation its reset sent into, so this one is refused before the claim and
    // nothing is created or sent.
    [Fact]
    public async Task A_reset_retry_is_refused_where_another_database_reviewed_the_head_in_a_conversation_it_never_sent_to()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-unsent-reset-{Guid.NewGuid():N}.db");
        var selection = database + ".selection.json";
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var bindingKey = $"reviewd/pr-thread/{repo.NormalizedKey}/17";
        var head = new string('a', 40);
        var reviewedElsewhere = false;
        SqliteKvStore? store = null;
        try
        {
            await PassedOverThreadAsync(
                handler =>
                    handler
                        .OnJson(HttpMethod.Get, "/api/conversations?", "[]")
                        .On(
                            request =>
                                request.Method == HttpMethod.Get
                                && request.RequestUri!.AbsolutePath == "/api/conversations/prior/messages",
                            _ =>
                                Json(
                                    Transcript(
                                        ("User", ReviewPrompt(reviewedElsewhere ? 'a' : '9')),
                                        ("Assistant", "Done.")
                                    )
                                )
                        )
                        .On(
                            request =>
                                request.Method == HttpMethod.Post
                                && request.RequestUri!.AbsolutePath == "/api/conversations",
                            _ => new HttpResponseMessage(HttpStatusCode.BadGateway)
                            {
                                Content = new StringContent("{}"),
                            }
                        ),
                async seeded =>
                {
                    store = seeded;
                    await seeded.SetAsync(
                        $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                        new JsonObject
                        {
                            ["17"] = new JsonObject
                            {
                                ["PrId"] = 17,
                                ["Lifecycle"] = "Open",
                                ["IsDraft"] = false,
                                ["HeadSha"] = head,
                            },
                        }
                    );
                    await seeded.SetAsync(bindingKey, "prior");
                },
                async (run, handler) =>
                {
                    // The replacement's create fails after the claim and prepare: nothing was sent anywhere.
                    (await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<HttpRequestException>())
                        .Which.StatusCode.Should()
                        .Be(HttpStatusCode.BadGateway);
                    await ResetLapsedRunAsync(store!, database);
                    var reset = (await store!.GetAsync<JsonObject>(attemptKey))!;
                    reset["resetThreadId"]!.GetValue<string>().Should().Be("prior");
                    ReviewRunner.SentThreads(reset).Should().BeEmpty("the stopped run sent nothing");

                    reviewedElsewhere = true;
                    await PrSelection.RunAsync(
                        CliOptions.Parse([
                            "pr",
                            "pick",
                            "--repo",
                            repo.DisplayName,
                            "--db",
                            database,
                            "--selection-out",
                            selection,
                        ]),
                        CancellationToken.None,
                        DateTimeOffset.UtcNow
                    );
                    JsonNode.Parse(await File.ReadAllTextAsync(selection))!["repositories"]!
                        .AsObject()
                        .Should()
                        .ContainKey(repo.DisplayName, "pick offers the reset head again");

                    var before = handler.Requests.Count;
                    _ = await FluentActions
                        .Awaiting(() => run(null))
                        .Should()
                        .ThrowExactlyAsync<ReviewRunner.ReviewNotAdmittedException>()
                        .WithMessage("PR head was already reviewed by another run; skipped.");
                    handler
                        .Requests.Skip(before)
                        .Should()
                        .OnlyContain(r => r.Method == HttpMethod.Get, "nothing is claimed, created or sent");
                    (await store.GetAsync<JsonObject>(attemptKey))!["stage"]!
                        .GetValue<string>()
                        .Should()
                        .Be("failed-released");
                },
                database: database
            );
        }
        finally
        {
            File.Delete(selection);
        }
    }

    // A headless conversation found by the PR's title takes the binding from the passed-over one at the claim, in the
    // claim's own transaction. When that move fails (a trigger aborts it), nothing is claimed either: no owner row, no
    // attempt, nothing prepared, and the PR stays on the passed-over conversation. A claim naming the match beside a
    // binding still naming the passed-over one would, once reset, be neither a reset of the bound conversation nor a
    // free PR, and pick would pass the head over. A retry fails the same way until the write succeeds, and then the
    // review runs in the match.
    [Fact]
    public async Task A_failed_binding_move_at_the_claim_claims_nothing_and_keeps_the_binding()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-claim-move-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var bindingKey = $"reviewd/pr-thread/{repo.NormalizedKey}/17";
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 2);
        var prepares = 0;
        SqliteKvStore? store = null;
        await PassedOverThreadAsync(
            handler =>
                handler
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations?",
                        """[{"threadId":"prior","title":"Nova-17-99999999","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1,"clientToolsDisabled":false},{"threadId":"match","title":"Nova-17","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":2,"clientToolsDisabled":true}]"""
                    )
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations/match/messages",
                        Transcript(("User", ReviewPrompt('9')), ("Assistant", "Done."))
                    )
                    .On(
                        request => request.RequestUri!.AbsolutePath.EndsWith("/unfreeze", StringComparison.Ordinal),
                        _ => new HttpResponseMessage(HttpStatusCode.Conflict)
                        {
                            Content = new StringContent("""{"error":"not_freezable","threadId":"match"}"""),
                        }
                    ),
            async seeded =>
            {
                store = seeded;
                await seeded.SetAsync(bindingKey, "prior");
                await ExecuteSqlAsync(
                    database,
                    $"""
                    CREATE TRIGGER fail_claim_move BEFORE INSERT ON cache
                    WHEN NEW.key = '{bindingKey}' AND NEW.value = '"match"'
                    BEGIN SELECT RAISE(ABORT, 'binding write failed'); END;
                    """
                );
            },
            async (run, handler) =>
            {
                for (var tries = 0; tries < 2; tries++)
                {
                    _ = await FluentActions
                        .Awaiting(() => run(null))
                        .Should()
                        .ThrowAsync<Microsoft.Data.Sqlite.SqliteException>()
                        .WithMessage("*binding write failed*");
                    (await store!.GetAsync<string>(bindingKey)).Should().Be("prior");
                    (await store.GetAsync<JsonObject>(ownerKey)).Should().BeNull("the claim rolled back with the move");
                    (await store.GetAsync<JsonObject>(attemptKey)).Should().BeNull();
                    prepares.Should().Be(0);
                    // The match is asked to unfreeze before the claim; nothing else is written to the host.
                    handler
                        .Requests.Should()
                        .NotContain(r =>
                            r.Method == HttpMethod.Put
                            || (
                                r.Method == HttpMethod.Post
                                && !r.Uri.AbsolutePath.EndsWith("/unfreeze", StringComparison.Ordinal)
                            )
                        );
                }

                await ExecuteSqlAsync(database, "DROP TRIGGER fail_claim_move");
                (await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<InvalidOperationException>())
                    .Which.Message.Should()
                    .Contain("Errored");
                (await store!.GetAsync<string>(bindingKey)).Should().Be("match");
                prepares.Should().Be(1);
                handler
                    .Requests.Where(r =>
                        r.Method == HttpMethod.Post
                        && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                    )
                    .Select(r => r.Uri.AbsolutePath)
                    .Should()
                    .Equal("/api/conversations/match/messages");
                handler
                    .Requests.Should()
                    .NotContain(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/conversations");
            },
            prepareRefusal: () =>
            {
                prepares++;
                return null;
            },
            database: database
        );
    }

    // An attempt saved before sends were recorded names in resetThreadId the conversation its retry is routed to. A run
    // stopped before its replacement existed names it too, without ever sending there, so it is no record of a send:
    // it waives no other database's review of the head in that conversation. Neither does the attempt a retry that
    // sent nothing saves after it.
    [Fact]
    public async Task A_legacy_reset_route_is_no_send_so_it_never_waives_another_databases_review()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-legacy-route-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var bindingKey = $"reviewd/pr-thread/{repo.NormalizedKey}/17";
        var reviewedElsewhere = true;
        SqliteKvStore? store = null;
        await PassedOverThreadAsync(
            handler =>
                handler
                    .OnJson(HttpMethod.Get, "/api/conversations?", "[]")
                    .On(
                        request =>
                            request.Method == HttpMethod.Get
                            && request.RequestUri!.AbsolutePath == "/api/conversations/prior/messages",
                        _ =>
                            Json(
                                Transcript(
                                    ("User", ReviewPrompt(reviewedElsewhere ? 'a' : '9')),
                                    ("Assistant", "Done.")
                                )
                            )
                    )
                    .On(
                        request =>
                            request.Method == HttpMethod.Post
                            && request.RequestUri!.AbsolutePath == "/api/conversations",
                        _ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("{}") }
                    ),
            async seeded =>
            {
                store = seeded;
                await seeded.SetAsync(bindingKey, "prior");
                await seeded.SetAsync(
                    attemptKey,
                    new JsonObject
                    {
                        ["repository"] = repo.DisplayName,
                        ["prId"] = "17",
                        ["slot"] = 2,
                        ["workspaceId"] = "workspace",
                        ["stage"] = "failed-released",
                        ["stageBeforeReclaim"] = "selected",
                        ["resetCount"] = 1,
                        ["cleanupState"] = "released",
                        ["claimToken"] = "earlier-claim",
                        ["resetThreadId"] = "prior",
                        ["headSha"] = new string('a', 40),
                    }
                );
            },
            async (run, handler) =>
            {
                async Task RefusedAsync()
                {
                    var before = handler.Requests.Count;
                    _ = await FluentActions
                        .Awaiting(() => run(null))
                        .Should()
                        .ThrowExactlyAsync<ReviewRunner.ReviewNotAdmittedException>()
                        .WithMessage("PR head was already reviewed by another run; skipped.");
                    handler
                        .Requests.Skip(before)
                        .Should()
                        .OnlyContain(r => r.Method == HttpMethod.Get, "nothing is claimed, created or sent");
                }
                await RefusedAsync();

                // Before the other review, a retry sends nothing: its replacement's create fails after the claim.
                reviewedElsewhere = false;
                (await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<HttpRequestException>())
                    .Which.StatusCode.Should()
                    .Be(HttpStatusCode.BadGateway);
                await ResetLapsedRunAsync(store!, database);
                var reset = (await store!.GetAsync<JsonObject>(attemptKey))!;
                reset["resetThreadId"]!.GetValue<string>().Should().Be("prior");
                reset[ReviewRunner.SentThreadsKey]!.AsArray().Should().BeEmpty();

                reviewedElsewhere = true;
                await RefusedAsync();
            },
            database: database
        );
    }

    // A retry of a reset in the reset's own conversation, refused at prepare before sends were recorded, sent nothing
    // and holds no review key: its attempt shows no send. The reset's send shows on the reset's attempt, which that
    // retry's claim archived. From it the next retry is admitted past the reset's own review of the head, and carries
    // the send on. Without it, or with only an archived attempt for another head, the reset's review cannot be told
    // from another database's, and the retry is refused before anything is sent.
    [Theory]
    [InlineData("same-head")]
    [InlineData("none")]
    [InlineData("earlier-head")]
    public async Task A_legacy_retry_refused_at_prepare_is_admitted_again_only_where_history_shows_the_reset_sent_there(
        string archived
    )
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-legacy-history-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var bindingKey = $"reviewd/pr-thread/{repo.NormalizedKey}/17";
        SqliteKvStore? store = null;
        await PassedOverThreadAsync(
            handler =>
                handler
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations?",
                        """[{"threadId":"prior","title":"Nova-17-aaaaaaaa","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1,"clientToolsDisabled":true}]"""
                    )
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations/prior/messages",
                        Transcript(("User", ReviewPrompt('a')), ("Assistant", "Done."))
                    )
                    .On(
                        request => request.RequestUri!.AbsolutePath.EndsWith("/unfreeze", StringComparison.Ordinal),
                        _ => new HttpResponseMessage(HttpStatusCode.Conflict)
                        {
                            Content = new StringContent("""{"error":"not_freezable","threadId":"prior"}"""),
                        }
                    ),
            async seeded =>
            {
                store = seeded;
                await seeded.SetAsync(bindingKey, "prior");
                // The retry refused at prepare, as the reaper left it: its own conversation, and no send.
                await seeded.SetAsync(
                    attemptKey,
                    new JsonObject
                    {
                        ["repository"] = repo.DisplayName,
                        ["prId"] = "17",
                        ["slot"] = 2,
                        ["workspaceId"] = "workspace",
                        ["stage"] = "failed-released",
                        ["stageBeforeReclaim"] = "selected",
                        ["resetCount"] = 1,
                        ["cleanupState"] = "released",
                        ["claimToken"] = "retry-claim",
                        ["threadId"] = "prior",
                        ["headSha"] = new string('a', 40),
                    }
                );
                if (archived != "none")
                {
                    await seeded.SetAsync(
                        "reviewd/attempt-history/reset",
                        new JsonObject
                        {
                            ["repository"] = repo.DisplayName,
                            ["prId"] = "17",
                            ["slot"] = 2,
                            ["stage"] = "failed-released",
                            ["stageBeforeReclaim"] = "review-completed",
                            ["resetCount"] = 1,
                            ["reviewInputId"] = "reset-input",
                            ["threadId"] = "prior",
                            ["headSha"] = new string(archived == "same-head" ? 'a' : '9', 40),
                        }
                    );
                }
            },
            async (run, handler) =>
            {
                if (archived != "same-head")
                {
                    _ = await FluentActions
                        .Awaiting(() => run(null))
                        .Should()
                        .ThrowExactlyAsync<ReviewRunner.ReviewNotAdmittedException>()
                        .WithMessage("PR head was already reviewed by another run; skipped.");
                    handler.Requests.Should().NotContain(r => r.Method == HttpMethod.Post);
                    return;
                }
                (await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<InvalidOperationException>())
                    .Which.Message.Should()
                    .Contain("Errored");
                handler
                    .Requests.Where(r =>
                        r.Method == HttpMethod.Post
                        && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                    )
                    .Select(r => r.Uri.AbsolutePath)
                    .Should()
                    .Equal("/api/conversations/prior/messages");
                (await store!.GetAsync<JsonObject>(attemptKey))![ReviewRunner.SentThreadsKey]!
                    .AsArray()
                    .Select(thread => thread!.GetValue<string>())
                    .Should()
                    .Equal("prior");
            },
            database: database
        );
    }

    // An operator clears a PR's binding (pr unbind-thread) once its conversation is gone. The PR is then unbound, but the
    // runner does not take the title fallback for it, and here the only conversation under the PR's title is another
    // repository's of the same short name. The next run starts a new conversation and binds it; the other repository's
    // conversation is never read, sent to or bound.
    [Fact]
    public async Task After_an_unbind_the_next_run_starts_a_new_conversation_rather_than_adopt_one_by_its_title()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-unbound-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var bindingKey = $"reviewd/pr-thread/{repo.NormalizedKey}/17";
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        SqliteKvStore? store = null;
        await PassedOverThreadAsync(
            handler =>
                handler
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations?",
                        """[{"threadId":"foreign","title":"Nova-17","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":5,"clientToolsDisabled":true}]"""
                    )
                    .On(
                        request => request.RequestUri!.AbsolutePath.EndsWith("/unfreeze", StringComparison.Ordinal),
                        _ => new HttpResponseMessage(HttpStatusCode.Conflict)
                        {
                            Content = new StringContent("""{"error":"not_freezable","threadId":"foreign"}"""),
                        }
                    ),
            async seeded =>
            {
                store = seeded;
                await seeded.SetAsync(bindingKey, "prior");
                (
                    await PrCommands.RunAsync(
                        CliOptions.Parse([
                            "pr",
                            "unbind-thread",
                            "--repo",
                            repo.DisplayName,
                            "--pr",
                            "17",
                            "--thread",
                            "prior",
                            "--db",
                            database,
                        ]),
                        config,
                        CancellationToken.None
                    )
                )
                    .Should()
                    .Be(0);
                (await seeded.GetAsync<string>(bindingKey)).Should().BeNull();
            },
            async (run, handler) =>
            {
                (await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<InvalidOperationException>())
                    .Which.Message.Should()
                    .Contain("Errored");
                handler
                    .Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/conversations")
                    .Should()
                    .Be(1);
                handler
                    .Requests.Where(r =>
                        r.Method == HttpMethod.Post
                        && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                    )
                    .Select(r => r.Uri.AbsolutePath)
                    .Should()
                    .Equal("/api/conversations/fresh/messages");
                handler
                    .Requests.Should()
                    .NotContain(r =>
                        r.Uri.AbsolutePath.StartsWith("/api/conversations/foreign", StringComparison.Ordinal)
                    );
                (await store!.GetAsync<string>(bindingKey)).Should().Be("fresh");
            },
            database: database
        );
    }

    // Each send is recorded before it goes out, so a review whose answer is lost still counts as sent. When that record
    // cannot be written (an owned SQLite write fails at the review's send-pending save), the review is not sent: the
    // run fails, nothing is posted, and the stored attempt names no send and holds no review key.
    [Fact]
    public async Task A_failed_write_of_the_send_record_stops_the_review_before_it_is_sent()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-send-record-{Guid.NewGuid():N}.db");
        var attemptKey = $"reviewd/review-attempt/{PrCommands.ParseRepo("org/project/Nova").NormalizedKey}/17";
        SqliteKvStore? store = null;
        await PassedOverThreadAsync(
            _ => { },
            async seeded =>
            {
                store = seeded;
                foreach (var operation in new[] { "INSERT", "UPDATE" })
                {
                    await ExecuteSqlAsync(
                        database,
                        $"""
                        CREATE TRIGGER fail_send_record_{operation} BEFORE {operation} ON cache
                        WHEN NEW.key = '{attemptKey}' AND NEW.value LIKE '%"stage":"review-send-pending"%'
                        BEGIN SELECT RAISE(ABORT, 'attempt write failed'); END;
                        """
                    );
                }
            },
            async (run, handler) =>
            {
                _ = await FluentActions
                    .Awaiting(() => run(null))
                    .Should()
                    .ThrowAsync<Microsoft.Data.Sqlite.SqliteException>()
                    .WithMessage("*attempt write failed*");
                handler
                    .Requests.Should()
                    .NotContain(r =>
                        r.Method == HttpMethod.Post
                        && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                    );
                var stored = (await store!.GetAsync<JsonObject>(attemptKey))!;
                stored["reviewIdempotencyKey"].Should().BeNull();
                stored[ReviewRunner.SentThreadsKey]!.AsArray().Should().BeEmpty();
            },
            database: database
        );
    }

    // A reset retry is admitted past a review of its head only in a conversation it, or an earlier retry, sent into.
    // Here only the attempt's record of sends shows it: the attempt holds no review key or input of its own. The retry
    // is admitted, passes the titled conversation over for a new headless one, keeps the recorded send and records its
    // own.
    [Fact]
    public async Task A_reset_retry_is_admitted_on_its_record_of_sends_alone()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-sent-record-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var bindingKey = $"reviewd/pr-thread/{repo.NormalizedKey}/17";
        SqliteKvStore? store = null;
        await PassedOverThreadAsync(
            handler =>
                handler
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations?",
                        """[{"threadId":"prior","title":"Nova-17-aaaaaaaa","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1,"clientToolsDisabled":false}]"""
                    )
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations/prior/messages",
                        Transcript(("User", ReviewPrompt('a')), ("Assistant", "Done."))
                    ),
            async seeded =>
            {
                store = seeded;
                await seeded.SetAsync(bindingKey, "prior");
                await seeded.SetAsync(
                    attemptKey,
                    new JsonObject
                    {
                        ["repository"] = repo.DisplayName,
                        ["prId"] = "17",
                        ["slot"] = 2,
                        ["workspaceId"] = "workspace",
                        ["stage"] = "failed-released",
                        ["stageBeforeReclaim"] = "review-completed",
                        ["resetCount"] = 1,
                        ["cleanupState"] = "released",
                        ["claimToken"] = "earlier-claim",
                        ["threadId"] = "prior",
                        ["headSha"] = new string('a', 40),
                        [ReviewRunner.SentThreadsKey] = new JsonArray("prior"),
                    }
                );
            },
            async (run, handler) =>
            {
                (await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<InvalidOperationException>())
                    .Which.Message.Should()
                    .Contain("Errored")
                    .And.NotContain("already reviewed by another run");
                handler
                    .Requests.Where(r =>
                        r.Method == HttpMethod.Post
                        && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                    )
                    .Select(r => r.Uri.AbsolutePath)
                    .Should()
                    .Equal("/api/conversations/fresh/messages");
                var retried = (await store!.GetAsync<JsonObject>(attemptKey))!;
                retried["reviewIdempotencyKey"].Should().NotBeNull();
                retried[ReviewRunner.SentThreadsKey]!
                    .AsArray()
                    .Select(thread => thread!.GetValue<string>())
                    .Should()
                    .BeEquivalentTo(["prior", "fresh"]);
            },
            database: database
        );
    }

    // A send's record is its checkpoint: the review's key and conversation, saved before the send. Here only that write
    // fails (a trigger aborts the save that renews the claim), so the run's failure handler saves the attempt it keeps.
    // That attempt holds only the sends made before: no review key, and no send into the new conversation, as none
    // went out. The reaper resets the stopped run, and another database then reviews this head in that conversation.
    // The retry of the reset is refused, as nothing shows it sent there, and nothing is posted.
    [Fact]
    public async Task A_send_record_that_failed_alone_leaves_no_send_to_waive_another_databases_review()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-send-checkpoint-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var bindingKey = $"reviewd/pr-thread/{repo.NormalizedKey}/17";
        var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 2);
        var reviewedElsewhere = false;
        SqliteKvStore? store = null;
        await PassedOverThreadAsync(
            handler =>
                handler
                    .On(
                        request =>
                            request.Method == HttpMethod.Get
                            && request.RequestUri!.ToString().Contains("/api/conversations?", StringComparison.Ordinal),
                        _ =>
                            Json(
                                reviewedElsewhere
                                    ? """[{"threadId":"prior","title":"Nova-17-99999999","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1},{"threadId":"fresh","title":"Nova-17-aaaaaaaa","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":2,"clientToolsDisabled":true}]"""
                                    : """[{"threadId":"prior","title":"Nova-17-99999999","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1}]"""
                            )
                    )
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations/fresh/messages",
                        Transcript(("User", ReviewPrompt('a')), ("Assistant", "Done."))
                    )
                    .On(
                        request => request.RequestUri!.AbsolutePath.EndsWith("/unfreeze", StringComparison.Ordinal),
                        _ => new HttpResponseMessage(HttpStatusCode.Conflict)
                        {
                            Content = new StringContent("""{"error":"not_freezable","threadId":"fresh"}"""),
                        }
                    ),
            async seeded =>
            {
                store = seeded;
                // Only a save that renews the claim (the checkpoint) arms the fault; the failure handler's does not.
                foreach (
                    var sql in new[]
                    {
                        "CREATE TABLE renewed(id INTEGER PRIMARY KEY)",
                        $"CREATE TRIGGER arm_on_renewal AFTER UPDATE ON cache WHEN NEW.key = '{ownerKey}' BEGIN INSERT OR REPLACE INTO renewed(id) VALUES (1); END",
                        $"CREATE TRIGGER disarm_on_insert AFTER INSERT ON cache WHEN NEW.key = '{attemptKey}' BEGIN DELETE FROM renewed; END",
                        $"CREATE TRIGGER disarm_on_update AFTER UPDATE ON cache WHEN NEW.key = '{attemptKey}' BEGIN DELETE FROM renewed; END",
                        $"""CREATE TRIGGER fail_send_record BEFORE INSERT ON cache WHEN NEW.key = '{attemptKey}' AND NEW.value LIKE '%"stage":"review-send-pending"%' AND EXISTS (SELECT 1 FROM renewed) BEGIN SELECT RAISE(ABORT, 'send record write failed'); END""",
                    }
                )
                {
                    await ExecuteSqlAsync(database, sql);
                }
            },
            async (run, handler) =>
            {
                _ = await FluentActions
                    .Awaiting(() => run(null))
                    .Should()
                    .ThrowAsync<Microsoft.Data.Sqlite.SqliteException>()
                    .WithMessage("*send record write failed*");
                foreach (
                    var drop in new[] { "fail_send_record", "disarm_on_update", "disarm_on_insert", "arm_on_renewal" }
                )
                {
                    await ExecuteSqlAsync(database, $"DROP TRIGGER {drop}");
                }
                var kept = (await store!.GetAsync<JsonObject>(attemptKey))!;
                kept["stage"]!.GetValue<string>().Should().NotBe("review-send-pending");
                kept["reviewIdempotencyKey"].Should().BeNull();
                kept[ReviewRunner.SentThreadsKey]!.AsArray().Should().BeEmpty();
                (await store.GetAsync<string>(bindingKey)).Should().Be("fresh");

                await ResetLapsedRunAsync(store, database);
                reviewedElsewhere = true;
                _ = await FluentActions
                    .Awaiting(() => run(null))
                    .Should()
                    .ThrowExactlyAsync<ReviewRunner.ReviewNotAdmittedException>()
                    .WithMessage("PR head was already reviewed by another run; skipped.");
                handler
                    .Requests.Should()
                    .NotContain(r =>
                        r.Method == HttpMethod.Post
                        && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                    );
            },
            database: database
        );
    }

    // An operator clears the PR's binding (pr unbind-thread) after the runner found a conversation by the PR's title,
    // here another repository's of the same short name, and before the run claims its slot. The clear marks the PR, and
    // each write and the claim that rest on the title match check that mark in their own transaction, so the run never
    // undoes the clear: it is refused, nothing is claimed, bound or sent, and the PR stays unbound. The next run starts
    // a new conversation. The clear lands while the match is asked to unfreeze, with a passed-over binding still to give
    // way to it at the claim ("passed-over") or the match bound already at the lookup ("bound-at-lookup"), or during the
    // lookup itself, before the match is bound ("during-lookup"). A match that runs another model is neither switched
    // nor thawed once the clear lands before the switch ("before-switch"), nor thawed once it lands during the switch
    // ("at-switch").
    [Theory]
    [InlineData("passed-over")]
    [InlineData("bound-at-lookup")]
    [InlineData("during-lookup")]
    [InlineData("before-switch")]
    [InlineData("at-switch")]
    public async Task An_unbind_after_the_title_lookup_stops_the_run_adopting_the_match(string clearedAt)
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-unbind-race-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var bindingKey = $"reviewd/pr-thread/{repo.NormalizedKey}/17";
        var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 2);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        var cleared = false;
        async Task UnbindAsync(string thread)
        {
            cleared = true;
            (
                await PrCommands.RunAsync(
                    CliOptions.Parse([
                        "pr",
                        "unbind-thread",
                        "--repo",
                        repo.DisplayName,
                        "--pr",
                        "17",
                        "--thread",
                        thread,
                        "--db",
                        database,
                    ]),
                    config,
                    CancellationToken.None
                )
            )
                .Should()
                .Be(0);
        }
        SqliteKvStore? store = null;
        await PassedOverThreadAsync(
            handler =>
                handler
                    .OnAsync(
                        request =>
                            request.Method == HttpMethod.Get
                            && request.RequestUri!.ToString().Contains("/api/conversations?", StringComparison.Ordinal),
                        async _ =>
                        {
                            if (clearedAt == "during-lookup" && !cleared)
                            {
                                // Another run bound a conversation of its own meanwhile, and the operator cleared it.
                                await PrThreadBindings.SetAsync(database, repo, "17", "other", CancellationToken.None);
                                await UnbindAsync("other");
                            }
                            return Json(
                                $$"""[{"threadId":"prior","title":"Nova-17-99999999","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1,"clientToolsDisabled":false},{"threadId":"foreign","title":"Nova-17","workspace":"workspace","mode":"workspace-agent","provider":"{{(
                                    clearedAt.EndsWith("-switch", StringComparison.Ordinal) ? "other" : "test"
                                )}}","lastUpdated":5,"clientToolsDisabled":true}]"""
                            );
                        }
                    )
                    // The host's contract is read right before the writes to the match.
                    .OnAsync(
                        request =>
                            clearedAt == "before-switch"
                            && request.RequestUri!.AbsolutePath.EndsWith("/capabilities", StringComparison.Ordinal),
                        async _ =>
                        {
                            if (!cleared)
                            {
                                await UnbindAsync("foreign");
                            }
                            return Json(
                                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
                            );
                        }
                    )
                    .OnAsync(
                        request => request.RequestUri!.AbsolutePath == "/api/conversations/foreign/provider",
                        async _ =>
                        {
                            if (clearedAt == "at-switch" && !cleared)
                            {
                                await UnbindAsync("foreign");
                            }
                            return Json("{}");
                        }
                    )
                    .OnAsync(
                        request => request.RequestUri!.AbsolutePath == "/api/conversations/foreign/unfreeze",
                        async _ =>
                        {
                            if (clearedAt != "during-lookup" && !cleared)
                            {
                                await UnbindAsync(clearedAt == "passed-over" ? "prior" : "foreign");
                            }
                            return new HttpResponseMessage(HttpStatusCode.Conflict)
                            {
                                Content = new StringContent("""{"error":"not_freezable","threadId":"foreign"}"""),
                            };
                        }
                    ),
            async seeded =>
            {
                store = seeded;
                if (clearedAt == "passed-over")
                {
                    await seeded.SetAsync(bindingKey, "prior");
                }
            },
            async (run, handler) =>
            {
                (
                    await FluentActions
                        .Awaiting(() => run(null))
                        .Should()
                        .ThrowExactlyAsync<ReviewRunner.ReviewNotAdmittedException>()
                )
                    .Which.Message.Should()
                    .Contain("binding was cleared");
                cleared.Should().BeTrue();
                (await store!.GetAsync<string>(bindingKey)).Should().BeNull("the clear stands");
                (await store.GetAsync<string>(PrThreadBindings.ClearedKey(repo, "17"))).Should().NotBeNull();
                (await store.GetAsync<JsonObject>(ownerKey)).Should().BeNull("nothing was claimed");
                (await store.GetAsync<JsonObject>(attemptKey)).Should().BeNull();
                handler
                    .Requests.Should()
                    .NotContain(r =>
                        r.Method == HttpMethod.Post
                        && (
                            r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                            || r.Uri.AbsolutePath == "/api/conversations"
                        )
                    );
                string[] writesToMatch = clearedAt switch
                {
                    "before-switch" or "during-lookup" => [],
                    "at-switch" => ["/api/conversations/foreign/provider"],
                    _ => ["/api/conversations/foreign/unfreeze"],
                };
                handler
                    .Requests.Where(r =>
                        r.Method == HttpMethod.Post
                        && r.Uri.AbsolutePath.StartsWith("/api/conversations/foreign/", StringComparison.Ordinal)
                    )
                    .Select(r => r.Uri.AbsolutePath)
                    .Should()
                    .Equal(writesToMatch);

                (await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<InvalidOperationException>())
                    .Which.Message.Should()
                    .Contain("Errored");
                handler
                    .Requests.Where(r =>
                        r.Method == HttpMethod.Post
                        && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                    )
                    .Select(r => r.Uri.AbsolutePath)
                    .Should()
                    .Equal("/api/conversations/fresh/messages");
                (await store.GetAsync<string>(bindingKey)).Should().Be("fresh");
            },
            database: database
        );
    }

    // A run that does not adopt a conversation by the PR's title (here its binding was cleared) still refuses a head
    // another database reviewed, found by the head stamped on a conversation under the PR's title. That title names the
    // repository by its short name only, and a mirror shares the head, so the review in it must name this PR. Two
    // conversations carry the stamp: a newer one holds a mirror's review of its own PR 17, and the older one a review of
    // `reviewed`. Every stamped conversation is read, so this PR's own review (whatever the case of its organization)
    // refuses the run before anything is created or sent; another repository's PR, or another PR of this repository,
    // does not, and the run goes on in a new conversation.
    [Theory]
    [InlineData("mirror/project/Nova PR #17", false)]
    [InlineData("org/project/Nova PR #18", false)]
    [InlineData("org/project/Nova PR #17", true)]
    [InlineData("ORG/project/Nova PR #17", true)]
    public async Task A_stamped_head_refuses_the_run_only_where_the_review_names_this_pr(string reviewed, bool refused)
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-stamped-identity-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var bindingKey = $"reviewd/pr-thread/{repo.NormalizedKey}/17";
        SqliteKvStore? store = null;
        await PassedOverThreadAsync(
            handler =>
                handler
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations?",
                        """[{"threadId":"mirror","title":"Nova-17-aaaaaaaa","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":2,"clientToolsDisabled":true},{"threadId":"stamped","title":"Nova-17-aaaaaaaa","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1,"clientToolsDisabled":true}]"""
                    )
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations/mirror/messages",
                        Transcript(
                            (
                                "User",
                                $"Review mirror/project/Nova PR #17 in slot Nova-2.\nExpected source head {new string('a', 40)}; prepared merge {new string('b', 40)}."
                            ),
                            ("Assistant", "Done.")
                        )
                    )
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations/stamped/messages",
                        Transcript(
                            (
                                "User",
                                $"Review {reviewed} in slot Nova-2.\nExpected source head {new string('a', 40)}; prepared merge {new string('b', 40)}."
                            ),
                            ("Assistant", "Done.")
                        )
                    ),
            async seeded =>
            {
                store = seeded;
                await seeded.SetAsync(PrThreadBindings.ClearedKey(repo, "17"), "gone");
            },
            async (run, handler) =>
            {
                if (refused)
                {
                    _ = await FluentActions
                        .Awaiting(() => run(null))
                        .Should()
                        .ThrowExactlyAsync<ReviewRunner.ReviewNotAdmittedException>()
                        .WithMessage("PR head was already reviewed by another run; skipped.");
                    handler.Requests.Should().NotContain(r => r.Method == HttpMethod.Post);
                    return;
                }
                (await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<InvalidOperationException>())
                    .Which.Message.Should()
                    .Contain("Errored")
                    .And.NotContain("already reviewed by another run");
                handler
                    .Requests.Where(r =>
                        r.Method == HttpMethod.Post
                        && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                    )
                    .Select(r => r.Uri.AbsolutePath)
                    .Should()
                    .Equal("/api/conversations/fresh/messages");
                (await store!.GetAsync<string>(bindingKey)).Should().Be("fresh");
            },
            database: database
        );
    }

    // A retry of a reset waives the duplicate-review guard only in a conversation its reset, or an earlier retry, sent a
    // review into. An attempt from before sends were recorded shows that by the attempts its claims overwrote (archived
    // first), but only by one of this PR of this repository that holds a review key or input of its own. An archived
    // attempt of another repository's PR of the same number, of another PR, or one that only routes a retry to the
    // conversation shows no send there. An attempt that records its sends shows them by that record alone, even an
    // empty one, whatever is archived. The conversation and the head are the same in each case (with a matching row, the
    // same-head case of A_legacy_retry_refused_at_prepare_is_admitted_again_only_where_history_shows_the_reset_sent_there
    // is admitted), and the retry is refused before anything is sent.
    [Theory]
    [InlineData("other-repository")]
    [InlineData("other-pr")]
    [InlineData("route-only")]
    [InlineData("recorded-none")]
    public async Task An_archived_send_counts_for_a_reset_retry_only_as_this_prs_own_before_sends_were_recorded(
        string archived
    )
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-archive-filters-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var bindingKey = $"reviewd/pr-thread/{repo.NormalizedKey}/17";
        await PassedOverThreadAsync(
            handler =>
                handler
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations?",
                        """[{"threadId":"prior","title":"Nova-17-aaaaaaaa","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1,"clientToolsDisabled":true}]"""
                    )
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations/prior/messages",
                        Transcript(("User", ReviewPrompt('a')), ("Assistant", "Done."))
                    )
                    .On(
                        request => request.RequestUri!.AbsolutePath.EndsWith("/unfreeze", StringComparison.Ordinal),
                        _ => new HttpResponseMessage(HttpStatusCode.Conflict)
                        {
                            Content = new StringContent("""{"error":"not_freezable","threadId":"prior"}"""),
                        }
                    ),
            async seeded =>
            {
                await seeded.SetAsync(bindingKey, "prior");
                var retry = new JsonObject
                {
                    ["repository"] = repo.DisplayName,
                    ["prId"] = "17",
                    ["slot"] = 2,
                    ["workspaceId"] = "workspace",
                    ["stage"] = "failed-released",
                    ["stageBeforeReclaim"] = "selected",
                    ["resetCount"] = 1,
                    ["cleanupState"] = "released",
                    ["claimToken"] = "retry-claim",
                    ["threadId"] = "prior",
                    ["headSha"] = new string('a', 40),
                };
                if (archived == "recorded-none")
                {
                    retry[ReviewRunner.SentThreadsKey] = new JsonArray();
                }
                await seeded.SetAsync(attemptKey, retry);
                var reset = new JsonObject
                {
                    ["repository"] = archived == "other-repository" ? "mirror/project/Nova" : repo.DisplayName,
                    ["prId"] = archived == "other-pr" ? "18" : "17",
                    ["slot"] = 2,
                    ["stage"] = "failed-released",
                    ["stageBeforeReclaim"] = "review-completed",
                    ["resetCount"] = 1,
                    ["threadId"] = "prior",
                    ["headSha"] = new string('a', 40),
                };
                if (archived == "route-only")
                {
                    reset["resetThreadId"] = "prior";
                }
                else
                {
                    reset["reviewInputId"] = "reset-input";
                }
                await seeded.SetAsync("reviewd/attempt-history/reset", reset);
            },
            async (run, handler) =>
            {
                _ = await FluentActions
                    .Awaiting(() => run(null))
                    .Should()
                    .ThrowExactlyAsync<ReviewRunner.ReviewNotAdmittedException>()
                    .WithMessage("PR head was already reviewed by another run; skipped.");
                handler.Requests.Should().NotContain(r => r.Method == HttpMethod.Post);
            },
            database: database
        );
    }

    // A retained attempt from before sends were recorded resumes at its confirmation. That send is recorded together with
    // the earlier sends the attempt's history shows: its own review in this conversation, and the reset's review of this
    // head in another one, from the attempt an earlier claim overwrote. One confirmation is sent, and the saved record
    // names both conversations, so a later retry of a reset waives its own review in either one.
    [Fact]
    public async Task A_resumed_confirmation_records_the_earlier_sends_of_an_attempt_from_before_sends_were_recorded()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-resume-history-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var bindingKey = $"reviewd/pr-thread/{repo.NormalizedKey}/17";
        SqliteKvStore? store = null;
        await PassedOverThreadAsync(
            handler =>
                handler
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations?",
                        """[{"threadId":"current","title":"Nova-17","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1,"clientToolsDisabled":true}]"""
                    )
                    .OnJson(
                        HttpMethod.Get,
                        "inputId=review-input",
                        """{"status":"Completed","runId":"run","response":{"text":"Reviewed."}}"""
                    ),
            async seeded =>
            {
                store = seeded;
                await seeded.SetAsync(bindingKey, "current");
                await seeded.SetAsync(
                    attemptKey,
                    new JsonObject
                    {
                        ["repository"] = repo.DisplayName,
                        ["prId"] = "17",
                        ["slot"] = 2,
                        ["workspaceId"] = "workspace",
                        ["sessionId"] = "session",
                        ["providerId"] = "test",
                        ["mode"] = "workspace-agent",
                        ["headSha"] = new string('a', 40),
                        ["stage"] = "review-completed",
                        ["threadId"] = "current",
                        ["reviewIdempotencyKey"] = "review-key",
                        ["reviewInputId"] = "review-input",
                        ["prepared"] = new JsonObject
                        {
                            ["mergeSha"] = new string('b', 40),
                            ["contextPath"] = "context",
                            ["reviewDirectory"] = "reviews",
                            ["baselineComments"] = new JsonArray(),
                        },
                    }
                );
                await seeded.SetAsync(
                    "reviewd/attempt-history/reset",
                    new JsonObject
                    {
                        ["repository"] = repo.DisplayName,
                        ["prId"] = "17",
                        ["slot"] = 2,
                        ["stage"] = "failed-released",
                        ["stageBeforeReclaim"] = "review-completed",
                        ["resetCount"] = 1,
                        ["reviewInputId"] = "reset-input",
                        ["threadId"] = "earlier",
                        ["headSha"] = new string('a', 40),
                    }
                );
            },
            async (run, handler) =>
            {
                (await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<InvalidOperationException>())
                    .Which.Message.Should()
                    .Contain("Errored");
                var sent = handler
                    .Requests.Where(r =>
                        r.Method == HttpMethod.Post
                        && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                    )
                    .ToList();
                sent.Should().ContainSingle().Which.Uri.AbsolutePath.Should().Be("/api/conversations/current/messages");
                sent[0].Body.Should().Contain("Confirm whether the PR feedback and replies have been posted.");
                (await store!.GetAsync<JsonObject>(attemptKey))![ReviewRunner.SentThreadsKey]!
                    .AsArray()
                    .Select(thread => thread!.GetValue<string>())
                    .Should()
                    .BeEquivalentTo(["current", "earlier"]);
            },
            database: database,
            resume: true
        );
    }

    // A run's review prompt names the PR it reviews, so another database refuses the head when that prompt is answered in
    // a conversation it finds by the head stamped on it. The prompt replayed there is the one the runner sent: on a fresh
    // run, and on a reset's retry, whose prompt opens differently. The other database's run is refused before anything
    // is created or sent.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sent_review_prompt_refuses_its_head_where_another_database_finds_it_answered(bool retryOfReset)
    {
        var repo = PrCommands.ParseRepo("org/project/Nova");
        string? prompt = null;
        await PassedOverThreadAsync(
            handler =>
            {
                if (retryOfReset)
                {
                    _ = handler
                        .OnJson(
                            HttpMethod.Get,
                            "/api/conversations?",
                            """[{"threadId":"prior","title":"Nova-17-aaaaaaaa","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1,"clientToolsDisabled":false}]"""
                        )
                        .OnJson(
                            HttpMethod.Get,
                            "/api/conversations/prior/messages",
                            Transcript(("User", ReviewPrompt('a')), ("Assistant", "Done."))
                        );
                }
            },
            async seeded =>
            {
                if (retryOfReset)
                {
                    await seeded.SetAsync($"reviewd/pr-thread/{repo.NormalizedKey}/17", "prior");
                    await seeded.SetAsync(
                        $"reviewd/review-attempt/{repo.NormalizedKey}/17",
                        new JsonObject
                        {
                            ["repository"] = repo.DisplayName,
                            ["prId"] = "17",
                            ["slot"] = 2,
                            ["workspaceId"] = "workspace",
                            ["stage"] = "failed-released",
                            ["stageBeforeReclaim"] = "review-completed",
                            ["resetCount"] = 1,
                            ["cleanupState"] = "released",
                            ["claimToken"] = "earlier-claim",
                            ["threadId"] = "prior",
                            ["headSha"] = new string('a', 40),
                            [ReviewRunner.SentThreadsKey] = new JsonArray("prior"),
                        }
                    );
                }
            },
            async (run, handler) =>
            {
                (await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<InvalidOperationException>())
                    .Which.Message.Should()
                    .Contain("Errored");
                prompt = JsonNode.Parse(
                    handler
                        .Requests.Single(r =>
                            r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/api/conversations/fresh/messages"
                        )
                        .Body!
                )!["text"]!.GetValue<string>();
            }
        );
        prompt.Should().Contain(new string('a', 40));
        prompt!.Contains("may already hold your review of this PR", StringComparison.Ordinal).Should().Be(retryOfReset);

        await PassedOverThreadAsync(
            handler =>
                handler
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations?",
                        """[{"threadId":"stamped","title":"Nova-17-aaaaaaaa","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1,"clientToolsDisabled":true}]"""
                    )
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations/stamped/messages",
                        Transcript(("User", prompt), ("Assistant", "Done."))
                    ),
            seeded => seeded.SetAsync(PrThreadBindings.ClearedKey(repo, "17"), "gone"),
            async (run, handler) =>
            {
                _ = await FluentActions
                    .Awaiting(() => run(null))
                    .Should()
                    .ThrowExactlyAsync<ReviewRunner.ReviewNotAdmittedException>()
                    .WithMessage("PR head was already reviewed by another run; skipped.");
                handler.Requests.Should().NotContain(r => r.Method == HttpMethod.Post);
            }
        );
    }

    // A retained attempt resumes at its confirmation, and the confirmation's record (its key and conversation, saved
    // before the send) fails: the save itself, of an attempt that records its sends ("recorded") or of one from before
    // sends were recorded ("unrecorded"), or the read of the attempt history such an attempt starts its record from
    // ("history-unreadable"). Nothing is sent, and the attempt is kept as it was: no confirmation key, the same stage,
    // review input and key, and the same record of sends, or none (a record of no sends would hide the earlier review the
    // history shows). The next resume sends the confirmation once and records every send.
    [Theory]
    [InlineData("recorded")]
    [InlineData("unrecorded")]
    [InlineData("history-unreadable")]
    public async Task A_confirmation_whose_record_fails_on_resume_is_sent_once_by_the_next_resume(string failure)
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-confirmation-record-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 2);
        SqliteKvStore? store = null;
        await PassedOverThreadAsync(
            handler =>
                handler
                    .OnJson(
                        HttpMethod.Get,
                        "/api/conversations?",
                        """[{"threadId":"current","title":"Nova-17","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1,"clientToolsDisabled":true}]"""
                    )
                    .OnJson(
                        HttpMethod.Get,
                        "inputId=review-input",
                        """{"status":"Completed","runId":"run","response":{"text":"Reviewed."}}"""
                    ),
            async seeded =>
            {
                store = seeded;
                await seeded.SetAsync($"reviewd/pr-thread/{repo.NormalizedKey}/17", "current");
                var attempt = new JsonObject
                {
                    ["repository"] = repo.DisplayName,
                    ["prId"] = "17",
                    ["slot"] = 2,
                    ["workspaceId"] = "workspace",
                    ["sessionId"] = "session",
                    ["providerId"] = "test",
                    ["mode"] = "workspace-agent",
                    ["headSha"] = new string('a', 40),
                    ["stage"] = "review-completed",
                    ["threadId"] = "current",
                    ["reviewIdempotencyKey"] = "review-key",
                    ["reviewInputId"] = "review-input",
                    ["prepared"] = new JsonObject
                    {
                        ["mergeSha"] = new string('b', 40),
                        ["contextPath"] = "context",
                        ["reviewDirectory"] = "reviews",
                        ["baselineComments"] = new JsonArray(),
                    },
                };
                if (failure == "recorded")
                {
                    attempt[ReviewRunner.SentThreadsKey] = new JsonArray("current");
                }
                await seeded.SetAsync(attemptKey, attempt);
                await seeded.SetAsync(
                    "reviewd/attempt-history/reset",
                    new JsonObject
                    {
                        ["repository"] = repo.DisplayName,
                        ["prId"] = "17",
                        ["slot"] = 2,
                        ["stage"] = "failed-released",
                        ["stageBeforeReclaim"] = "review-completed",
                        ["resetCount"] = 1,
                        ["reviewInputId"] = "reset-input",
                        ["threadId"] = "earlier",
                        ["headSha"] = new string('a', 40),
                    }
                );
                if (failure == "history-unreadable")
                {
                    // A torn archive row: the history read fails on it.
                    await ExecuteSqlAsync(
                        database,
                        "INSERT INTO cache(key, value) VALUES ('reviewd/attempt-history/torn', '{')"
                    );
                    return;
                }
                // Only a save that renews the claim (the checkpoint) arms the fault; the failure handler's does not.
                foreach (
                    var sql in new[]
                    {
                        "CREATE TABLE renewed(id INTEGER PRIMARY KEY)",
                        $"CREATE TRIGGER arm_on_renewal AFTER UPDATE ON cache WHEN NEW.key = '{ownerKey}' BEGIN INSERT OR REPLACE INTO renewed(id) VALUES (1); END",
                        $"CREATE TRIGGER disarm_on_insert AFTER INSERT ON cache WHEN NEW.key = '{attemptKey}' BEGIN DELETE FROM renewed; END",
                        $"CREATE TRIGGER disarm_on_update AFTER UPDATE ON cache WHEN NEW.key = '{attemptKey}' BEGIN DELETE FROM renewed; END",
                        $"""CREATE TRIGGER fail_send_record BEFORE INSERT ON cache WHEN NEW.key = '{attemptKey}' AND NEW.value LIKE '%"stage":"confirmation-send-pending"%' AND EXISTS (SELECT 1 FROM renewed) BEGIN SELECT RAISE(ABORT, 'confirmation record write failed'); END""",
                    }
                )
                {
                    await ExecuteSqlAsync(database, sql);
                }
            },
            async (run, handler) =>
            {
                var seededAttempt = (await store!.GetAsync<JsonObject>(attemptKey))!;
                var thrown = (await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<Exception>()).Which;
                if (failure == "history-unreadable")
                {
                    thrown.Should().BeAssignableTo<System.Text.Json.JsonException>();
                    await ExecuteSqlAsync(database, "DELETE FROM cache WHERE key = 'reviewd/attempt-history/torn'");
                }
                else
                {
                    thrown.Message.Should().Contain("confirmation record write failed");
                    foreach (
                        var drop in new[]
                        {
                            "fail_send_record",
                            "disarm_on_update",
                            "disarm_on_insert",
                            "arm_on_renewal",
                        }
                    )
                    {
                        await ExecuteSqlAsync(database, $"DROP TRIGGER {drop}");
                    }
                }
                handler
                    .Requests.Should()
                    .NotContain(r =>
                        r.Method == HttpMethod.Post
                        && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                    );
                var kept = (await store.GetAsync<JsonObject>(attemptKey))!;
                kept["confirmationIdempotencyKey"].Should().BeNull();
                foreach (
                    var name in new[] { "stage", "reviewInputId", "reviewIdempotencyKey", ReviewRunner.SentThreadsKey }
                )
                {
                    (kept[name]?.ToJsonString()).Should().Be(seededAttempt[name]?.ToJsonString(), name);
                }

                (await FluentActions.Awaiting(() => run(null)).Should().ThrowAsync<InvalidOperationException>())
                    .Which.Message.Should()
                    .Contain("Errored");
                var sent = handler
                    .Requests.Where(r =>
                        r.Method == HttpMethod.Post
                        && r.Uri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                    )
                    .ToList();
                sent.Should().ContainSingle().Which.Uri.AbsolutePath.Should().Be("/api/conversations/current/messages");
                sent[0].Body.Should().Contain("Confirm whether the PR feedback and replies have been posted.");
                string[] recorded = failure == "recorded" ? ["current"] : ["current", "earlier"];
                (await store.GetAsync<JsonObject>(attemptKey))![ReviewRunner.SentThreadsKey]!
                    .AsArray()
                    .Select(thread => thread!.GetValue<string>())
                    .Should()
                    .BeEquivalentTo(recorded);
            },
            database: database,
            resume: true
        );
    }

    // The stopped run's process is gone: its lease lapses and the real reaper sweep resets its slot 2, on a host that
    // answers the run's conversation, if it has one, idle and absent.
    private static async Task ResetLapsedRunAsync(SqliteKvStore store, string database)
    {
        var ownerKey = SlotRelease.OwnerKey("workspace", PrCommands.ParseRepo("org/project/Nova").NormalizedKey, 2);
        var owner = (await store.GetAsync<JsonObject>(ownerKey))!;
        owner["leaseExpiresAt"] = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(61);
        await store.SetAsync(ownerKey, owner);
        using var sweep = PrThreadBindings.Connection(database);
        using var reaperHttp = new HttpClient(
            new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnJson(HttpMethod.Get, "/subagents", """{"schemaVersion":1,"nodes":[]}""")
                .On(
                    request => request.RequestUri!.AbsolutePath.EndsWith("/freeze", StringComparison.Ordinal),
                    _ => new HttpResponseMessage(HttpStatusCode.NotFound)
                )
        )
        {
            BaseAddress = new Uri("http://localhost/"),
        };
        var swept = await SlotReaper.SweepAsync(
            sweep,
            new LmStreamingS2SClient(reaperHttp, null, null, null),
            (_, args, _, _) =>
                Task.FromResult(
                    new JsonObject
                    {
                        ["claimToken"] = args["claimToken"]!.DeepClone(),
                        ["cleanBaselineVerified"] = true,
                    }
                ),
            "workspace",
            DateTimeOffset.UtcNow,
            undatedExpired: false,
            execute: true,
            CancellationToken.None
        );
        swept.Should().ContainSingle(result => result.Pr == "17" && result.Status == "reclaimed");
    }

    private static async Task ExecuteSqlAsync(string database, string sql)
    {
        using var connection = PrThreadBindings.Connection(database);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        _ = await command.ExecuteNonQueryAsync();
    }

    // Every read of the thread "prior".
    private static bool IsPriorRead(HttpRequestMessage request) =>
        request.Method == HttpMethod.Get
        && request.RequestUri!.AbsolutePath.StartsWith("/api/conversations/prior", StringComparison.Ordinal);

    // The host's answer for a thread it deleted, or hides from this caller.
    private static HttpResponseMessage UnknownThread(string threadId) =>
        new(HttpStatusCode.NotFound)
        {
            Content = new StringContent(
                $$"""{"error":"Conversation '{{threadId}}' not found.","code":"unknown_thread"}"""
            ),
        };

    // PR 17 on slot 2 whose only conversation is the legacy thread "prior", which a review passes over. A test registers
    // the prior thread's own routes first (the first matching route wins) and seeds the store; the shared routes then
    // let an admitted review start in "fresh", whose scripted input fails as Errored, on a host that does not enforce
    // access. `act` runs the review with the read log it is given. A test may give the client a listing copy, have
    // prepare refuse (each prepare asks; null proceeds), name the database it reads itself, pass the run a token, or
    // resume the retained attempt.
    private static async Task PassedOverThreadAsync(
        Action<FakeHttpMessageHandler> priorRoutes,
        Func<SqliteKvStore, Task> seed,
        Func<Func<AbandonedChildProbe.ReadLog?, Task>, FakeHttpMessageHandler, Task> act,
        ConversationListingCache? listing = null,
        Func<Exception?>? prepareRefusal = null,
        string? database = null,
        CancellationToken cancellation = default,
        bool resume = false
    )
    {
        database ??= Path.Combine(Path.GetTempPath(), $"reviewd-legacy-child-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var handler = new FakeHttpMessageHandler();
        priorRoutes(handler);
        handler
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(IsSandboxRelease, EchoSandboxReleaseAsync)
            .On(
                request =>
                    request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/conversations",
                _ => Json("""{"threadId":"fresh","dedicatedSandboxAccepted":true}""")
            )
            .OnJson(
                HttpMethod.Get,
                "/api/conversations?",
                """[{"threadId":"prior","title":"Nova-17-99999999","workspace":"workspace","mode":"workspace-agent","provider":"test","lastUpdated":1}]"""
            )
            .OnJson(HttpMethod.Put, "/metadata", "{}")
            .OnJson(HttpMethod.Post, "/messages", """{"inputId":"original","idempotencyKeyHonored":true}""")
            .OnJson(HttpMethod.Get, "/status?", """{"status":"Errored","runId":"run","response":null}""")
            .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
            .OnJson(HttpMethod.Get, "/subagents?", """{"schemaVersion":1,"nodes":[]}""")
            .OnJson(
                HttpMethod.Get,
                "/api/identity/config",
                """{"enforce":false,"clientId":null,"authority":null,"scopes":[]}"""
            );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null, listing);
        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token) =>
            Task.FromResult(
                phase switch
                {
                    "eligibility" => new JsonObject
                    {
                        ["prId"] = "17",
                        ["status"] = "active",
                        ["isDraft"] = false,
                        ["headSha"] = new string('a', 40),
                    },
                    "prepare" when prepareRefusal?.Invoke() is { } refusal => throw refusal,
                    "prepare" => new JsonObject
                    {
                        ["mergeSha"] = new string('b', 40),
                        ["contextPath"] = "context",
                        ["reviewDirectory"] = "reviews",
                        ["baselineComments"] = new JsonArray(),
                    },
                    _ => [],
                }
            );
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            await store.SetAsync(
                $"reviewd/pr-snapshot/{repo.NormalizedKey}",
                new JsonObject
                {
                    ["17"] = new JsonObject
                    {
                        ["Lifecycle"] = "Open",
                        ["IsDraft"] = false,
                        ["HeadSha"] = new string('a', 40),
                    },
                }
            );
            await seed(store);
            var options = CliOptions.Parse([
                "review",
                "run",
                "--repo",
                repo.DisplayName,
                "--pr",
                "17",
                "--slot",
                "2",
                "--db",
                database,
                "--session",
                "session",
                "--workspace",
                "workspace",
                "--provider",
                "test",
                .. resume ? new string[] { "--resume" } : [],
                "--execute",
            ]);
            await act(
                reads =>
                    ReviewRunner.RunAsync(
                        options,
                        config,
                        client,
                        Sandbox,
                        cancellation,
                        _ => Task.CompletedTask,
                        () => DateTimeOffset.UtcNow,
                        reads
                    ),
                handler
            );
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task Find_conversation_by_title_prefix_prefers_a_headless_match_over_a_newer_one()
    {
        var handler = new FakeHttpMessageHandler().OnJson(
            HttpMethod.Get,
            "/api/conversations?",
            """
            [
              {"threadId":"headless","title":"Nova-17-aaaaaaaa","workspace":"ws","mode":"m","provider":"p","lastUpdated":100,"clientToolsDisabled":true},
              {"threadId":"asks","title":"Nova-17","workspace":"ws","mode":"m","provider":"p","lastUpdated":200,"clientToolsDisabled":false},
              {"threadId":"legacy","title":"Nova-17-cccccccc","workspace":"ws","mode":"m","provider":"p","lastUpdated":300}
            ]
            """
        );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);

        var match = await client.FindConversationAsync(
            (title, _) => ReviewRunner.IsLiveConversationTitle(title, "Nova", "17"),
            "ws",
            "m",
            CancellationToken.None
        );

        match.Should().Be(new S2SConversationMatch("headless", "p", true));
        (await client.GetClientToolsDisabledAsync("headless", CancellationToken.None)).Should().BeTrue();
        (await client.GetClientToolsDisabledAsync("asks", CancellationToken.None)).Should().BeFalse();
        (await client.GetClientToolsDisabledAsync("legacy", CancellationToken.None)).Should().BeFalse();
        (await client.GetClientToolsDisabledAsync("missing", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Find_conversation_by_title_prefix_matches_repo_pr_boundary_and_picks_newest()
    {
        var handler = new FakeHttpMessageHandler().OnJson(
            HttpMethod.Get,
            "/api/conversations?",
            """
            [
              {"threadId":"old","title":"Nova-17-aaaaaaaa","workspace":"ws","mode":"m","provider":"p1","lastUpdated":100},
              {"threadId":"new","title":"Nova-17","preview":"head bbbbbbbb","workspace":"ws","mode":"m","provider":"p2","lastUpdated":200},
              {"threadId":"other-pr","title":"Nova-170","preview":"head bbbbbbbb","workspace":"ws","mode":"m","provider":"p1","lastUpdated":300},
              {"threadId":"other-pr-old","title":"Nova-170-bbbbbbbb","workspace":"ws","mode":"m","provider":"p1","lastUpdated":300},
              {"threadId":"other-repo","title":"Nova-17-5","workspace":"ws","mode":"m","provider":"p1","lastUpdated":300},
              {"threadId":"nine-hex","title":"Nova-17-bbbbbbbbb","workspace":"ws","mode":"m","provider":"p1","lastUpdated":300},
              {"threadId":"shadow","title":"shadow-Nova-17","preview":"head bbbbbbbb","workspace":"ws","mode":"m","provider":"p1","lastUpdated":300},
              {"threadId":"other-ws","title":"Nova-17","preview":"head bbbbbbbb","workspace":"ws2","mode":"m","provider":"p1","lastUpdated":400}
            ]
            """
        );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        Task<S2SConversationMatch?> FindAsync(Func<string, string?, bool> matches) =>
            client.FindConversationAsync(matches, "ws", "m", CancellationToken.None);

        // Newest lastUpdated among PR 17's conversations in the matching workspace/mode: "Nova-17", or
        // "Nova-17-{head8}" as an older runner titled it. PR 170, repository Nova-17's PR 5, a longer suffix, a shadow
        // review and a different workspace are not PR 17's.
        var match = await FindAsync((title, _) => ReviewRunner.IsLiveConversationTitle(title, "Nova", "17"));
        match.Should().NotBeNull();
        match!.ThreadId.Should().Be("new");
        match.Provider.Should().Be("p2");
        (await FindAsync((title, _) => ReviewRunner.IsLiveConversationTitle(title, "Nova", "99"))).Should().BeNull();

        // The head a conversation was stamped for is in its preview, or in an older runner's title.
        foreach (var (head, stamped) in new[] { ('b', "new"), ('a', "old"), ('c', null) })
        {
            var found = await FindAsync(
                (title, preview) => ReviewRunner.IsStampedFor(title, preview, "Nova", "17", new string(head, 40))
            );
            (found?.ThreadId).Should().Be(stamped);
        }
    }

    [Fact]
    public async Task Ensure_reusable_switches_provider_when_it_differs_and_never_refuses()
    {
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/api/conversations?",
                """[{"threadId":"t","title":"Nova-17-aaaaaaaa","workspace":"ws","mode":"m","provider":"old-model","lastUpdated":1}]"""
            )
            .OnJson(HttpMethod.Post, "/provider", "{}");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);

        await client.EnsureConversationReusableAsync("t", "ws", "new-model", "m", CancellationToken.None);

        var switchReq = handler
            .Requests.Should()
            .ContainSingle(r =>
                r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/provider", StringComparison.Ordinal)
            )
            .Subject;
        JsonNode.Parse(switchReq.Body!)!["providerId"]!.GetValue<string>().Should().Be("new-model");
    }

    [Fact]
    public async Task Ensure_reusable_does_not_switch_when_provider_already_matches()
    {
        var handler = new FakeHttpMessageHandler().OnJson(
            HttpMethod.Get,
            "/api/conversations?",
            """[{"threadId":"t","title":"Nova-17-aaaaaaaa","workspace":"ws","mode":"m","provider":"same","lastUpdated":1}]"""
        );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);

        await client.EnsureConversationReusableAsync("t", "ws", "same", "m", CancellationToken.None);

        handler.Requests.Should().NotContain(r => r.Uri.AbsolutePath.EndsWith("/provider", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Ensure_reusable_throws_on_workspace_or_mode_mismatch()
    {
        var handler = new FakeHttpMessageHandler().OnJson(
            HttpMethod.Get,
            "/api/conversations?",
            """[{"threadId":"t","title":"Nova-17-aaaaaaaa","workspace":"ws","mode":"m","provider":"p","lastUpdated":1}]"""
        );
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);

        var act = () => client.EnsureConversationReusableAsync("t", "other-ws", "p", "m", CancellationToken.None);
        await act.Should().ThrowAsync<ReviewHostContractException>().WithMessage("*workspace/mode differs*");
    }

    private static HttpResponseMessage Json(string value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(value) };

    internal static bool IsSandboxRelease(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post
        && request.RequestUri!.AbsolutePath.EndsWith("/sandbox/release", StringComparison.Ordinal);

    /// <summary>The host's release reply: it moved the thread to the directory asked for, else kept it in place.</summary>
    internal static async Task<HttpResponseMessage> EchoSandboxReleaseAsync(HttpRequestMessage request)
    {
        var asked = JsonNode.Parse(await request.Content!.ReadAsStringAsync())?["workingDirectoryRelPath"];
        return Json(new JsonObject { ["workingDirectoryRelPath"] = asked?.DeepClone() ?? "reviews" }.ToJsonString());
    }
}

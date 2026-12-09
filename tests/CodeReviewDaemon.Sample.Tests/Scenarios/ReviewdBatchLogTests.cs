extern alias Reviewd;

using System.Net;
using System.Text.Json.Nodes;
using AchieveAi.LmDotnetTools.Misc.Storage;
using AchieveAi.LmDotnetTools.Sandbox;
using CodeReviewDaemon.Sample.Agents;
using CodeReviewDaemon.Sample.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Reviewd::Reviewd.Sample;
using BatchFixture = CodeReviewDaemon.Sample.Tests.Scenarios.ReviewdRunnerTests.BatchFixture;

namespace CodeReviewDaemon.Sample.Tests.Scenarios;

/// <summary>
///     What the review batch tells operators and keep-alive through its output, read from the console it writes to.
///     The scheduling itself runs on <see cref="BatchFixture" />, as in <see cref="ReviewdRunnerTests" />.
/// </summary>
[Collection(ConsoleCapturingCollection.Name)]
public sealed class ReviewdBatchLogTests : IDisposable
{
    private readonly TextWriter _stdout = Console.Out;
    private readonly TextWriter _stderr = Console.Error;
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    public ReviewdBatchLogTests()
    {
        Console.SetOut(TextWriter.Synchronized(_out));
        Console.SetError(TextWriter.Synchronized(_err));
    }

    public void Dispose()
    {
        Console.SetOut(_stdout);
        Console.SetError(_stderr);
        _out.Dispose();
        _err.Dispose();
    }

    private static int Count(string text, string line) =>
        text.Split('\n').Count(value => value.StartsWith(line, StringComparison.Ordinal));

    // The batch keeps running between selections, so it says when a selection is done: once nothing runs and nothing
    // more can start, it stamps the queue idle on that selection and logs the finished line keep-alive waits for.
    // Starting any review clears the stamp.
    [Fact]
    public async Task An_idle_queue_is_stamped_and_logged_once_per_selection_and_cleared_by_a_launch()
    {
        using var batch = new BatchFixture(0);
        batch.WatchDelay = batch.LiveTick;
        batch.PutSelection(1);
        var first = batch.SelectionDigest;
        string? idleAtSecondLaunch = "unread";
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        batch.OnRunPrAsync = pr =>
        {
            if (pr == "2")
            {
                idleAtSecondLaunch = batch.Read(batch.StateKey)!["idle"]?.GetValue<string>();
                secondStarted.TrySetResult();
            }
            return Task.CompletedTask;
        };

        var schedule = batch.RunLiveAsync();
        await batch.UntilAsync(() => batch.Read(batch.StateKey)?["idle"] is not null);
        await batch.AfterTicks(8);
        batch.Read(batch.StateKey)!["idle"]!.GetValue<string>().Should().Be(first);
        Count(_out.ToString(), "Batch scheduling finished:").Should().Be(1, "idle ticks after the first stay quiet");
        batch.PutSelection(2);
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await batch.UntilAsync(() => Count(_out.ToString(), "Batch scheduling finished:") == 2);
        await batch.AfterTicks(8);
        batch.Cancellation.Cancel();
        await schedule;

        idleAtSecondLaunch.Should().BeNull("a launch clears the stamp in its own transaction");
        batch.Read(batch.StateKey)!["idle"]!.GetValue<string>().Should().Be(batch.SelectionDigest);
        Count(_out.ToString(), "Batch scheduling finished:").Should().Be(2);
        batch.Runs.Should().Equal("1:fresh", "2:fresh");
    }

    // A queue save that fails leaves the queue unlike what runs, so admission stops for the whole workspace and says
    // so once. The review already running finishes; nothing new starts.
    [Fact]
    public async Task A_failed_queue_save_suspends_all_admission_and_says_so()
    {
        using var batch = new BatchFixture(0);
        batch.WatchDelay = batch.LiveTick;
        batch.PutSelection(2);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        batch.OnRunPrAsync = async pr =>
        {
            if (pr != "1")
            {
                return;
            }

            firstStarted.TrySetResult();
            await release.Task;
        };

        var schedule = batch.RunLiveAsync();
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        batch.FailQueueWrites(true);
        release.SetResult();
        await batch.UntilAsync(() => _err.ToString().Contains("Scheduling suspended", StringComparison.Ordinal));
        await batch.AfterTicks(8);
        batch.FailQueueWrites(false);
        await batch.AfterTicks(4);
        batch.Cancellation.Cancel();
        await schedule;

        var errors = _err.ToString();
        Count(errors, $"Scheduling suspended: queue {batch.StateKey} not saved: ").Should().Be(1);
        errors.Should().Contain("Admission is suspended; nothing new starts.");
        errors.Should().NotContain("Other safe slots continue");
        batch.Runs.Should().Equal("1:fresh");
    }

    // An admission pass that fails (here, an unreadable attempt row) is logged once, retried every tick, and once
    // the row reads again the queued PR starts exactly once.
    [Fact]
    public async Task A_failed_admission_pass_is_logged_once_and_recovers_on_the_same_selection()
    {
        using var batch = new BatchFixture(0);
        batch.WatchDelay = batch.LiveTick;
        batch.PutSelection(2);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        batch.OnRunPrAsync = async pr =>
        {
            if (pr == "2")
            {
                secondStarted.TrySetResult();
                return;
            }
            firstStarted.TrySetResult();
            await release.Task;
        };
        var attemptKey = "reviewd/review-attempt/" + PrCommands.ParseRepo(BatchFixture.Repo).NormalizedKey + "/2";

        var schedule = batch.RunLiveAsync();
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        batch.PutRaw(attemptKey, "{not json");
        await batch.AfterTicks(8);
        batch.Delete(attemptKey);
        release.SetResult();
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await batch.AfterTicks(4);
        batch.Cancellation.Cancel();
        await schedule;

        Count(_err.ToString(), "Admission skipped; retrying every 5 seconds: ").Should().Be(1);
        batch.Runs.Should().Equal("1:fresh", "2:fresh");
    }

    // Fleet slow mode: while ADMISSION-SLOW names a time ahead (ADO or Bluebird answering 429/503), a new PR starts
    // only when none of this batch's reviews runs, though a retained owner still resumes. Start and end log once.
    [Fact]
    public async Task Slow_mode_holds_new_prs_beside_a_running_review_resumes_owners_and_lifts_on_time()
    {
        using var batch = new BatchFixture(0, 1);
        batch.WatchDelay = batch.LiveTick;
        batch.PutAttempt(
            "1",
            new JsonObject
            {
                ["slot"] = 1,
                ["stage"] = "review-running",
                ["reviewInputId"] = "original",
                ["mergeSha"] = new string('b', 40),
            }
        );
        batch.SlowUntil(batch.Now.AddMinutes(30));
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        batch.OnRunPrAsync = async pr =>
        {
            switch (pr)
            {
                case "1":
                    resumed.TrySetResult();
                    await release.Task;
                    break;
                case "2":
                    // New PR 2 took slot 0 first; owner PR 1 resumes on slot 1 while it runs.
                    await resumed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    secondDone.TrySetResult();
                    break;
                default:
                    thirdStarted.TrySetResult();
                    break;
            }
        };

        var schedule = batch.RunLiveAsync();
        await secondDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await batch.AfterTicks(8);
        batch.Runs.Should().BeEquivalentTo(["2:fresh", "1:resume"], "PR 3 waits while PR 1 runs");
        batch.AdvanceSeconds(31 * 60);
        await thirdStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        release.Task.IsCompleted.Should().BeFalse("PR 3 started beside PR 1 once slow mode ended");
        release.SetResult();
        batch.Cancellation.Cancel();
        await schedule;

        batch.RunSlots.Should().Contain([("2", 0), ("1", 1), ("3", 0)]);
        Count(_out.ToString(), "Upstream slow mode until ").Should().Be(1);
        Count(_out.ToString(), "Upstream slow mode ended").Should().Be(1);
    }

    // Slow mode with nothing running: of three free slots across two repos, one pass starts one new PR, and each next
    // PR starts only once the one before it finishes.
    [Fact]
    public async Task Slow_mode_starts_one_new_pr_at_a_time_across_the_free_slots_of_every_repo()
    {
        const string other = "org/project/Other";
        using var batch = new BatchFixture(0, 1);
        batch.WatchDelay = batch.LiveTick;
        var lanes = BatchFixture.Lanes(0, 1);
        lanes[other] = new JsonArray(JsonValue.Create(0));
        batch.Select(lanes, (BatchFixture.Repo, "1", 'a'), (BatchFixture.Repo, "2", 'a'), (other, "5", 'a'));
        batch.SlowUntil(batch.Now.AddMinutes(30));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        batch.OnRunPrAsync = _ => release.Task;
        int Started()
        {
            lock (batch.Runs)
            {
                return batch.Runs.Count;
            }
        }

        var schedule = batch.RunLiveAsync();
        await batch.UntilAsync(() => Started() >= 1);
        await batch.AfterTicks(8);
        Started().Should().Be(1, "a slowed batch starts a new PR only while none of its reviews runs");
        release.SetResult();
        await batch.UntilAsync(() => Started() == 3);
        batch.Cancellation.Cancel();
        await schedule;

        batch.Runs.Should().BeEquivalentTo(["1:fresh", "2:fresh", "5:fresh"]);
    }

    // doctor.py throttle writes slow mode to $REVIEWD_ROOT/ADMISSION-SLOW when REVIEWD_ROOT is set, so the batch reads
    // it there too; REVIEWD_SLOW_FILE still comes first. Read anywhere else, slow mode is on and no batch sees it.
    // doctor_test.py and ops-scripts.test.sh hold doctor.py and keep-alive to the same rule.
    [Fact]
    public void The_batch_reads_slow_mode_under_REVIEWD_ROOT_where_doctor_writes_it()
    {
        var root = Path.Combine(Path.GetTempPath(), $"reviewd-root-{Guid.NewGuid():N}");
        var profile = Path.Combine(root, "profile");
        Directory.CreateDirectory(root);
        try
        {
            var path = ReviewBatch.ResolveSlowFilePath(Variables(("REVIEWD_ROOT", root)), profile);

            path.Should().Be(Path.Combine(root, "ADMISSION-SLOW"));
            File.WriteAllText(path, "2026-10-21T12:30:00Z\t3 upstream 429/503 (ADO 2, Bluebird 1)\n");
            ReviewBatch.SlowUntil(path).Should().Be(new DateTimeOffset(2026, 10, 21, 12, 30, 0, TimeSpan.Zero));
            var own = Path.Combine(root, "own");
            ReviewBatch
                .ResolveSlowFilePath(Variables(("REVIEWD_SLOW_FILE", own), ("REVIEWD_ROOT", root)), profile)
                .Should()
                .Be(own);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // Without REVIEWD_ROOT, or with an empty one as in the scripts, the batch reads the default root's file, as it did
    // before REVIEWD_ROOT counted: Nova's installs live there.
    [Fact]
    public void The_batch_reads_slow_mode_from_the_default_root_without_REVIEWD_ROOT()
    {
        var profile = Path.Combine(Path.GetTempPath(), "profile");
        var expected = Path.Combine(profile, ".local", "share", "lmdotnettools-review-daemon", "ADMISSION-SLOW");

        ReviewBatch.ResolveSlowFilePath(Variables(), profile).Should().Be(expected);
        ReviewBatch
            .ResolveSlowFilePath(Variables(("REVIEWD_ROOT", ""), ("REVIEWD_SLOW_FILE", "")), profile)
            .Should()
            .Be(expected);
    }

    private static Func<string, string?> Variables(params (string Name, string Value)[] variables) =>
        name => variables.FirstOrDefault(variable => variable.Name == name).Value;

    // The batch as RunBatchAsync wires it, given an environment instead of the process's: REVIEWD_ROOT names a root that
    // is not the default one, and doctor.py's flag there is on. Of two free slots one pass starts one new PR, and the
    // other waits while it runs. Read anywhere else, the flag is missed and both start at once.
    [Fact]
    public async Task A_batch_under_REVIEWD_ROOT_starts_one_new_pr_while_doctors_flag_there_is_on()
    {
        var root = Path.Combine(Path.GetTempPath(), $"reviewd-root-{Guid.NewGuid():N}");
        var database = Path.Combine(root, "reviewd.db");
        Directory.CreateDirectory(root);
        using (var connection = PrThreadBindings.Connection(database))
        {
            _ = new SqliteKvStore(connection);
        }

        File.WriteAllText(
            Path.Combine(root, "ADMISSION-SLOW"),
            "2026-10-21T12:30:00Z\t3 upstream 429/503 (ADO 2, Bluebird 1)\n"
        );
        JsonNode Row(string pr) =>
            new JsonObject
            {
                ["repository"] = BatchFixture.Repo,
                ["prId"] = pr,
                ["headSha"] = new string('a', 40),
            };
        var selection = new JsonObject
        {
            ["repositories"] = new JsonObject { [BatchFixture.Repo] = new JsonArray(Row("1"), Row("2")) },
            ["lanes"] = BatchFixture.Lanes(0, 1),
        }.ToJsonString();
        var passes = 0;
        List<string> runs = [];
        int Started()
        {
            lock (runs)
            {
                return runs.Count;
            }
        }

        using var config = new ReviewdConfig(new ConfigurationBuilder().Build());
        using var cancellation = new CancellationTokenSource();
        try
        {
            var schedule = ReviewBatch.ScheduleAsync(
                CliOptions.Parse([
                    "review",
                    "batch",
                    "--db",
                    database,
                    "--workspace",
                    "workspace",
                    "--session",
                    "session",
                    "--provider",
                    "test",
                    "--execute",
                ]),
                config,
                token =>
                {
                    _ = Interlocked.Increment(ref passes);
                    return Task.FromResult<string?>(selection);
                },
                (_, _) => Task.CompletedTask,
                (_, pr, _, _, _) => Task.FromResult(BatchFixture.Live(pr)),
                async options =>
                {
                    lock (runs)
                    {
                        runs.Add(options.Required("pr") + (options.Has("resume") ? ":resume" : ":fresh"));
                    }

                    // Each review runs until the batch stops.
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellation.Token);
                    return 0;
                },
                () => { },
                (_, token) => Task.Delay(TimeSpan.FromMilliseconds(5), token),
                () => new DateTimeOffset(2026, 10, 21, 12, 0, 0, TimeSpan.Zero),
                Variables(("REVIEWD_ROOT", root)),
                untilIdle: false,
                cancellation.Token
            );
            await Until(() => Started() >= 1);
            // A pass that starts after this one began ran whole once the next one starts: 7 whole passes.
            var seen = Volatile.Read(ref passes);
            await Until(() => Volatile.Read(ref passes) >= seen + 8);
            Started().Should().Be(1, "a slowed batch starts a new PR only while none of its reviews runs");
            cancellation.Cancel();
            await schedule;

            runs.Should().Equal("1:fresh");
            Count(_out.ToString(), "Upstream slow mode until 2026-10-21 12:30:00Z").Should().Be(1);
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            Directory.Delete(root, true);
        }
    }

    // The batch reads the slow-mode file as doctor.py and keep-alive do: UTF-8 only, with or without a byte order mark.
    // A file they read as no slow mode, with malformed bytes or in UTF-16, is none for the batch too, never a time.
    [Fact]
    public void The_batch_reads_a_slow_mode_file_only_as_utf8_as_doctor_and_keep_alive_do()
    {
        var path = Path.Combine(Path.GetTempPath(), $"reviewd-slow-{Guid.NewGuid():N}");
        const string line = "2026-10-21T12:30:00Z\t3 upstream 429/503 (ADO 2, Bluebird 1)\n";
        var until = new DateTimeOffset(2026, 10, 21, 12, 30, 0, TimeSpan.Zero);
        var utf8 = System.Text.Encoding.UTF8;
        var utf16 = System.Text.Encoding.Unicode;
        var utf16BigEndian = System.Text.Encoding.BigEndianUnicode;
        try
        {
            foreach (
                var (name, bytes, expected) in new (string, byte[], DateTimeOffset?)[]
                {
                    ("UTF-8", utf8.GetBytes(line), until),
                    ("UTF-8 with a byte order mark", [.. utf8.Preamble, .. utf8.GetBytes(line)], until),
                    (
                        "malformed bytes after the tab",
                        [.. utf8.GetBytes("2026-10-21T12:30:00Z\t3 upstream "), 0xFF, 0xC3, 0x28, (byte)'\n'],
                        null
                    ),
                    ("UTF-16", [.. utf16.Preamble, .. utf16.GetBytes(line)], null),
                    ("UTF-16 big-endian", [.. utf16BigEndian.Preamble, .. utf16BigEndian.GetBytes(line)], null),
                }
            )
            {
                File.WriteAllBytes(path, bytes);
                ReviewBatch.SlowUntil(path).Should().Be(expected, name);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The awaited batch state never arrived.");
            }

            await Task.Delay(5);
        }
    }

    // A lock file this user cannot open yet is retried like a lease another batch holds: once per distinct error,
    // and scheduling starts only once the lease is held. Cancellation still ends the wait.
    [Fact]
    public async Task The_batch_lease_is_retried_through_permission_and_sharing_errors()
    {
        var path = Path.Combine(Path.GetTempPath(), $"reviewd-lease-{Guid.NewGuid():N}.lock");
        var attempts = 0;
        var delays = 0;

        using (
            var lease = await ReviewBatch.AcquireBatchLeaseAsync(
                () =>
                    attempts++ switch
                    {
                        < 2 => throw new UnauthorizedAccessException("Access to the lease is denied."),
                        2 => throw new IOException("The lease is held by another batch."),
                        _ => new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None),
                    },
                (_, _) =>
                {
                    delays++;
                    return Task.CompletedTask;
                },
                CancellationToken.None
            )
        )
        {
            lease.CanWrite.Should().BeTrue();
        }

        attempts.Should().Be(4);
        delays.Should().Be(3);
        Count(_err.ToString(), "Batch lease unavailable; retrying every 5 seconds: Access").Should().Be(1);
        Count(_err.ToString(), "Batch lease unavailable; retrying every 5 seconds: The lease").Should().Be(1);
        File.Delete(path);

        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        var wait = () =>
            ReviewBatch.AcquireBatchLeaseAsync(
                () => throw new UnauthorizedAccessException("denied"),
                (delay, token) => Task.Delay(delay, token),
                canceled.Token
            );
        await wait.Should().ThrowAsync<OperationCanceledException>();
    }

    // The sweep resets the slot while the commit runs, and the commit's response is then lost. The save that would
    // record the replay id throws on the lost claim, and the run ends with that, not the commit's own error, so the
    // commit's error is logged before the save; logged after it, the only record of why the commit failed is gone.
    [Fact]
    public async Task A_commit_error_is_logged_even_when_the_lost_claim_stops_its_save()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-lost-claim-log-{Guid.NewGuid():N}.db");
        var repo = PrCommands.ParseRepo("org/project/Nova");
        var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/17";
        var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, 2);
        var handler = new FakeHttpMessageHandler()
            .OnJson(
                HttpMethod.Get,
                "/capabilities",
                """{"messageIdempotency":true,"spawnSuppression":true,"rootReasoningEffort":true,"conversationWorkingDirectory":true,"dedicatedSandbox":true}"""
            )
            .OnAsync(ReviewdRunnerTests.IsSandboxRelease, ReviewdRunnerTests.EchoSandboxReleaseAsync)
            .On(
                request =>
                    request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/conversations",
                _ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"threadId":"thread","dedicatedSandboxAccepted":true}"""),
                }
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
        string? commitOperation = null;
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
                if (phase == "commit")
                {
                    commitOperation = operation;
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
                    throw new SandboxException(
                        SandboxErrorKind.TransportTimeout,
                        "commit transport timeout (00:00:30)."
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
            commitOperation.Should().NotBeNull();
            _err.ToString()
                .Should()
                .Contain(
                    $"{repo.DisplayName} #17: commit, operation {commitOperation}, failed: commit transport timeout (00:00:30)."
                );
            var left = (await store.GetAsync<JsonObject>(attemptKey))!;
            left["stage"]!.GetValue<string>().Should().Be("failed-released", "the run saved nothing over the reset");
            left.ContainsKey(ReviewRunner.CommitReplay).Should().BeFalse("the lost claim stopped the save");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }
}

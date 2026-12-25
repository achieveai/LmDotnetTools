extern alias Reviewd;

using System.Text.Json;
using System.Text.Json.Nodes;
using AchieveAi.LmDotnetTools.Misc.Storage;
using AchieveAi.LmDotnetTools.Sandbox;
using CodeReviewDaemon.Sample.Agents;
using CodeReviewDaemon.Sample.Tests.Infrastructure;
using Reviewd::Reviewd.Sample;

namespace CodeReviewDaemon.Sample.Tests.Scenarios;

/// <summary>
/// The slot-never-blocks invariant: a dead/failed/SIGKILL'd review must never keep a slot owned.
/// Claims are leased; a live review heartbeats the lease; the reaper reclaims any owned slot whose
/// lease has lapsed via the same safe freeze→discard→release path the operator command uses.
/// </summary>
public sealed class SlotReaperTests
{
    [Fact]
    public void Lease_expiry_honours_state_and_undated_owners()
    {
        var now = DateTimeOffset.UtcNow;
        var past = now - TimeSpan.FromMinutes(1);
        var future = now + TimeSpan.FromMinutes(1);

        SlotRelease
            .IsLeaseExpired(new JsonObject { ["state"] = "owned", ["leaseExpiresAt"] = past }, now)
            .Should()
            .BeTrue();
        SlotRelease
            .IsLeaseExpired(new JsonObject { ["state"] = "owned", ["leaseExpiresAt"] = future }, now)
            .Should()
            .BeFalse("a live lease is not reclaimable");
        SlotRelease
            .IsLeaseExpired(new JsonObject { ["state"] = "released", ["leaseExpiresAt"] = past }, now)
            .Should()
            .BeFalse("a released slot is not owned");
        SlotRelease
            .IsLeaseExpired(new JsonObject { ["state"] = "owned" }, now)
            .Should()
            .BeFalse("an undated owner is ignored by a routine sweep");
        SlotRelease
            .IsLeaseExpired(new JsonObject { ["state"] = "owned" }, now, undatedExpired: true)
            .Should()
            .BeTrue("an opt-in sweep reclaims legacy owners with no lease");
    }

    [Fact]
    public async Task Claim_stamps_a_lease_and_heartbeat_extends_it()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-lease-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            await connection.OpenAsync();

            var key = SlotRelease.OwnerKey("workspace", "repo", 0);
            var claimedAt = DateTimeOffset.UtcNow - TimeSpan.FromHours(2);
            var token = await SlotRelease.ClaimAsync(
                connection,
                key,
                new JsonObject { ["prId"] = "17", ["sessionId"] = "session" },
                null,
                "reviewd/review-attempt/repo/17",
                CancellationToken.None,
                claimedAt
            );

            var owner = (await store.GetAsync<JsonObject>(key))!;
            owner["leaseExpiresAt"]!
                .GetValue<DateTimeOffset>()
                .Should()
                .BeCloseTo(claimedAt + SlotRelease.DefaultLeaseWindow, TimeSpan.FromSeconds(1));
            SlotRelease.IsLeaseExpired(owner, DateTimeOffset.UtcNow).Should().BeTrue("the claim is two hours old");

            var beat = DateTimeOffset.UtcNow;
            (await SlotRelease.HeartbeatAsync(connection, key, token, CancellationToken.None, beat)).Should().BeTrue();
            var refreshed = (await store.GetAsync<JsonObject>(key))!;
            SlotRelease
                .IsLeaseExpired(refreshed, DateTimeOffset.UtcNow)
                .Should()
                .BeFalse("the heartbeat pushed the lease back into the future");

            (await SlotRelease.HeartbeatAsync(connection, key, "wrong-token", CancellationToken.None))
                .Should()
                .BeFalse("a lost claim never turns a heartbeat into a failure");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task Reaper_reclaims_an_expired_slot_and_frees_it_for_a_fresh_claim()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-reap-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            await connection.OpenAsync();

            var repo = PrCommands.ParseRepo("O365Exchange/Weve_DA/Nova");
            const int slot = 3;
            var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, slot);

            // A review was admitted, then died — its claim is leased but the lease lapsed two hours ago.
            var receipt = new JsonObject
            {
                ["repository"] = repo.DisplayName,
                ["prId"] = "100",
                ["slot"] = slot,
                ["workspaceId"] = "workspace",
                ["sessionId"] = "dead-session",
                ["headSha"] = "abc123",
                ["threadId"] = "thread-x",
            };
            var token = await SlotRelease.ClaimAsync(
                connection,
                ownerKey,
                receipt,
                null,
                $"reviewd/review-attempt/{repo.NormalizedKey}/100",
                CancellationToken.None,
                DateTimeOffset.UtcNow - TimeSpan.FromHours(2)
            );
            var attempt = receipt.DeepClone().AsObject();
            attempt["claimToken"] = token;
            attempt["cleanupState"] = "owned";
            await store.SetAsync($"reviewd/review-attempt/{repo.NormalizedKey}/100", attempt, CancellationToken.None);

            // RED: today the lapsed-lease slot is still owned, so a fresh PR cannot claim it — the jam.
            var blocked = () =>
                SlotRelease.ClaimAsync(
                    connection,
                    ownerKey,
                    new JsonObject { ["prId"] = "200", ["sessionId"] = "live" },
                    null,
                    $"reviewd/review-attempt/{repo.NormalizedKey}/200",
                    CancellationToken.None
                );
            await blocked.Should().ThrowAsync<InvalidOperationException>();

            // The host freezes the dead conversation and reports it and its (empty) tree idle; the sandbox
            // confirms the discard.
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnJson(HttpMethod.Get, "/subagents?recursive=true", EmptyTree);
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            var client = new LmStreamingS2SClient(http, null, null, null);
            SlotReaper.SandboxExecutor sandbox = (_, args, _, _) =>
                Task.FromResult(
                    new JsonObject
                    {
                        ["claimToken"] = args["claimToken"]!.DeepClone(),
                        ["cleanBaselineVerified"] = true,
                    }
                );

            var results = await SlotReaper.SweepAsync(
                connection,
                client,
                sandbox,
                "workspace",
                DateTimeOffset.UtcNow,
                undatedExpired: false,
                execute: true,
                CancellationToken.None
            );

            // GREEN: the reaper freed the slot.
            results.Should().ContainSingle(r => r.Status == "reclaimed" && r.Pr == "100" && r.Slot == slot);
            (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("released");

            // The freed slot now accepts a fresh different-PR claim — nothing blocks the slot.
            var next = await SlotRelease.ClaimAsync(
                connection,
                ownerKey,
                new JsonObject { ["prId"] = "200", ["sessionId"] = "live" },
                null,
                $"reviewd/review-attempt/{repo.NormalizedKey}/200",
                CancellationToken.None
            );
            next.Should().NotBeNullOrEmpty();
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task Reaper_never_freezes_a_conversation_the_host_reports_in_progress()
    {
        // A legacy undated owner (reclaimable only under --include-undated) whose conversation is in
        // fact still running: the host reports it in-progress. The reaper must leave it completely
        // untouched — never freeze it — so an in-flight review (e.g. the active session) is not
        // disturbed. A later sweep retries once it truly goes idle.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-inprog-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            await connection.OpenAsync();

            var repo = PrCommands.ParseRepo("O365Exchange/Weve_DA/Nova");
            const int slot = 7;
            var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, slot);
            var receipt = new JsonObject
            {
                ["repository"] = repo.DisplayName,
                ["prId"] = "100",
                ["slot"] = slot,
                ["workspaceId"] = "workspace",
                ["sessionId"] = "live-session",
                ["headSha"] = "abc123",
                ["threadId"] = "thread-busy",
            };
            // Claimed by the old binary: owned, no lease stamp. Strip the lease so it is an undated owner.
            _ = await SlotRelease.ClaimAsync(
                connection,
                ownerKey,
                receipt,
                null,
                $"reviewd/review-attempt/{repo.NormalizedKey}/100",
                CancellationToken.None
            );
            var undated = (await store.GetAsync<JsonObject>(ownerKey))!;
            undated.Remove("leaseExpiresAt");
            await store.SetAsync(ownerKey, undated, CancellationToken.None);
            var attempt = receipt.DeepClone().AsObject();
            attempt["claimToken"] = undated["claimToken"]!.DeepClone();
            attempt["cleanupState"] = "owned";
            await store.SetAsync($"reviewd/review-attempt/{repo.NormalizedKey}/100", attempt, CancellationToken.None);

            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":true,"currentRunId":"run-1"}""");
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            var client = new LmStreamingS2SClient(http, null, null, null);
            SlotReaper.SandboxExecutor sandbox = (_, _, _, _) =>
                throw new InvalidOperationException("The reaper must not discard an in-progress conversation.");

            var results = await SlotReaper.SweepAsync(
                connection,
                client,
                sandbox,
                "workspace",
                DateTimeOffset.UtcNow,
                undatedExpired: true,
                execute: true,
                CancellationToken.None
            );

            results.Should().ContainSingle(r => r.Status == "skipped" && r.Pr == "100");
            handler.CountRequests("/freeze").Should().Be(0, "an in-progress conversation is never frozen");
            (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("owned");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task Reaper_leaves_a_slot_whose_lease_is_still_live()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-live-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            var store = new SqliteKvStore(connection);
            await connection.OpenAsync();

            var repo = PrCommands.ParseRepo("O365Exchange/Weve_DA/Nova");
            const int slot = 1;
            var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, slot);
            var receipt = new JsonObject
            {
                ["repository"] = repo.DisplayName,
                ["prId"] = "100",
                ["slot"] = slot,
                ["workspaceId"] = "workspace",
                ["sessionId"] = "session",
                ["headSha"] = "abc123",
                ["threadId"] = "thread-live",
            };
            // Freshly claimed: the lease is well in the future.
            _ = await SlotRelease.ClaimAsync(
                connection,
                ownerKey,
                receipt,
                null,
                $"reviewd/review-attempt/{repo.NormalizedKey}/100",
                CancellationToken.None
            );

            // A host that would answer every call still must not be touched for a live-lease slot.
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""");
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            var client = new LmStreamingS2SClient(http, null, null, null);
            SlotReaper.SandboxExecutor sandbox = (_, _, _, _) =>
                throw new InvalidOperationException("The reaper must not discard a live-lease slot.");

            var results = await SlotReaper.SweepAsync(
                connection,
                client,
                sandbox,
                "workspace",
                DateTimeOffset.UtcNow,
                undatedExpired: false,
                execute: true,
                CancellationToken.None
            );

            results.Should().BeEmpty("no lease had lapsed");
            handler.Requests.Should().BeEmpty("a live-lease slot is never even frozen");
            (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("owned");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    private const string EmptyTree = """{"schemaVersion":1,"nodes":[]}""";

    private static string Tree(params string[] statuses) =>
        """{"schemaVersion":1,"nodes":["""
        + string.Join(
            ",",
            statuses.Select(
                (status, i) =>
                    $$"""{"agentId":"agent-{{i + 1}}","threadId":"child-{{i + 1}}","parentThreadId":"thread-x","depth":1,"template":"reviewer","status":"{{status}}"}"""
            )
        )
        + "]}";

    // A review whose claim lapsed two hours ago and whose root conversation is idle: the only question
    // left for the reaper is whether anything below the root is still working.
    internal static async Task<(string OwnerKey, SqliteKvStore Store)> SeedLapsedClaimAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        int slot,
        TimeSpan? claimedAgo = null,
        string pr = "100"
    )
    {
        var repo = PrCommands.ParseRepo("O365Exchange/Weve_DA/Nova");
        var store = new SqliteKvStore(connection);
        var ownerKey = SlotRelease.OwnerKey("workspace", repo.NormalizedKey, slot);
        var receipt = new JsonObject
        {
            ["repository"] = repo.DisplayName,
            ["prId"] = pr,
            ["slot"] = slot,
            ["workspaceId"] = "workspace",
            ["sessionId"] = "dead-session",
            ["headSha"] = "abc123",
            ["threadId"] = "thread-x",
        };
        var token = await SlotRelease.ClaimAsync(
            connection,
            ownerKey,
            receipt,
            null,
            $"reviewd/review-attempt/{repo.NormalizedKey}/{pr}",
            CancellationToken.None,
            DateTimeOffset.UtcNow - (claimedAgo ?? TimeSpan.FromHours(2))
        );
        var attempt = receipt.DeepClone().AsObject();
        attempt["claimToken"] = token;
        attempt["cleanupState"] = "owned";
        await store.SetAsync($"reviewd/review-attempt/{repo.NormalizedKey}/{pr}", attempt, CancellationToken.None);
        return (ownerKey, store);
    }

    private static async Task<(IReadOnlyList<SlotReaper.ReclaimResult> Results, int Discards)> SweepAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        FakeHttpMessageHandler handler,
        List<JsonObject>? calls = null,
        JsonArray? forced = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        AbandonedChildProbe.ReadLog? reads = null
    )
    {
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new LmStreamingS2SClient(http, null, null, null);
        var discards = 0;
        SlotReaper.SandboxExecutor sandbox = (_, args, _, _) =>
        {
            discards++;
            calls?.Add(args.DeepClone().AsObject());
            return Task.FromResult(
                new JsonObject
                {
                    ["claimToken"] = args["claimToken"]!.DeepClone(),
                    ["cleanBaselineVerified"] = true,
                    ["forced"] = forced?.DeepClone() ?? new JsonArray(),
                }
            );
        };
        var results = await SlotReaper.SweepAsync(
            connection,
            client,
            sandbox,
            "workspace",
            DateTimeOffset.UtcNow,
            undatedExpired: false,
            execute: true,
            CancellationToken.None,
            delay: delay ?? ((_, _) => Task.CompletedTask),
            // A test's own log, never the process's, so no reading or warning leaks between tests.
            reads: reads ?? new AbandonedChildProbe.ReadLog()
        );
        return (results, discards);
    }

    [Theory]
    [InlineData("running")]
    [InlineData("notstarted")]
    public async Task Reaper_never_discards_while_a_descendant_of_an_idle_root_is_still_working(string childStatus)
    {
        // The root went idle and the client lease lapsed, but a background child is still writing into the
        // prepared slot. Discarding now would destroy its work, so the slot is left wholly untouched.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-child-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 4);
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnJson(HttpMethod.Get, "/subagents?recursive=true", Tree("completed", childStatus));

            var (results, discards) = await SweepAsync(connection, handler);

            results.Should().ContainSingle(r => r.Status == "skipped" && r.Detail!.Contains("agent-2"));
            discards.Should().Be(0, "a working descendant means the slot is still in use");
            handler.CountRequests("/freeze").Should().Be(0, "a live tree is never frozen");
            (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("owned");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    // #956, seen live: "Reaper waiting on lapsed-lease slot ...#948/slot0: 1 descendant(s) still active
    // (agent-10=Running)" on every sweep, for a child whose run was abandoned hours before. A running child whose last
    // turn finished and went quiet for 45 minutes no longer holds a lapsed slot; one that wrote minutes ago still does.
    // Every sweep keeps its readings and warnings in the batch's one log: the abandoned child is reported there, and
    // the recent one is not read again by the next sweep minutes later.
    [Theory]
    [InlineData(180, "reclaimed")]
    [InlineData(2, "skipped")]
    public async Task Reaper_reclaims_a_slot_held_only_by_an_abandoned_child(int quietMinutes, string status)
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-abandoned-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 4);
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnJson(HttpMethod.Get, "/subagents?recursive=true", Tree("completed", "running"))
                .OnJson(
                    HttpMethod.Get,
                    "/agents/agent-2/transcript",
                    ReviewdRunnerTests.Transcript(DateTimeOffset.UtcNow.AddMinutes(-quietMinutes), "finished")
                );

            var reads = new AbandonedChildProbe.ReadLog();

            var (results, discards) = await SweepAsync(connection, handler, reads: reads);

            results.Should().ContainSingle(r => r.Status == status);
            if (status == "reclaimed")
            {
                discards.Should().Be(1);
                (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("released");
                reads.Warned.Keys.Should().Equal(["child-2"], "the batch's log records the child as reported");
            }
            else
            {
                results.Single().Detail.Should().Contain("agent-2=Running");
                discards.Should().Be(0, "a child that wrote minutes ago may still be working in the slot");
                handler.CountRequests("/freeze").Should().Be(0);
                (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("owned");

                (results, _) = await SweepAsync(connection, handler, reads: reads);

                results.Should().ContainSingle(r => r.Status == "skipped", "the child still holds the slot");
                handler
                    .CountRequests("/agents/agent-2/transcript")
                    .Should()
                    .Be(1, "the next sweep reuses the batch's reading until it is due");
            }
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task Reaper_skips_when_the_host_cannot_say_whether_descendants_are_quiet()
    {
        // hierarchy_busy means the tree is unknown, and unknown is never quiet: skip and retry next sweep.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-busy-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 5);
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnJson(
                    HttpMethod.Get,
                    "/subagents?recursive=true",
                    """{"code":"hierarchy_busy"}""",
                    System.Net.HttpStatusCode.ServiceUnavailable
                );

            var (results, discards) = await SweepAsync(connection, handler);

            results.Should().ContainSingle(r => r.Status == "skipped");
            discards.Should().Be(0);
            handler.CountRequests("/freeze").Should().Be(0);
            (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("owned");
            handler
                .CountRequests("/subagents?recursive=true")
                .Should()
                .Be(
                    SlotReaper.BusyRereads + 1,
                    "busy is re-read a bounded number of times, then left for the next sweep"
                );
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task Reaper_rereads_a_busy_host_and_reclaims_once_it_answers()
    {
        // A shared host answers hierarchy_busy whenever any conversation is publishing metadata. That is unknown,
        // not active: re-read it instead of giving up the whole sweep.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-busy-then-ok-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 7);
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnSequence(
                    HttpMethod.Get,
                    "/subagents?recursive=true",
                    (System.Net.HttpStatusCode.ServiceUnavailable, """{"code":"hierarchy_busy"}"""),
                    (System.Net.HttpStatusCode.ServiceUnavailable, """{"code":"hierarchy_busy"}"""),
                    (System.Net.HttpStatusCode.OK, Tree("completed"))
                );

            var (results, discards) = await SweepAsync(connection, handler);

            results.Should().ContainSingle(r => r.Status == "reclaimed");
            discards.Should().Be(1);
            (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("released");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Theory]
    [InlineData("renewed")]
    [InlineData("released")]
    public async Task Reaper_leaves_a_slot_whose_owner_changed_while_it_waited(string change)
    {
        // A sweep can wait minutes on a busy host after choosing an owner. A lane that renewed its lease meanwhile is
        // live, and a released owner may already belong to another PR's claim: neither is frozen or reset.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-owner-moved-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 7);
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnSequence(
                    HttpMethod.Get,
                    "/subagents?recursive=true",
                    (System.Net.HttpStatusCode.ServiceUnavailable, """{"code":"hierarchy_busy"}"""),
                    (System.Net.HttpStatusCode.OK, Tree("completed"))
                );

            var (results, discards) = await SweepAsync(
                connection,
                handler,
                delay: async (_, _) =>
                {
                    var owner = (await store.GetAsync<JsonObject>(ownerKey))!;
                    if (change == "renewed")
                    {
                        owner["leaseExpiresAt"] = DateTimeOffset.UtcNow + SlotRelease.DefaultLeaseWindow;
                    }
                    else
                    {
                        owner["state"] = "released";
                    }

                    await store.SetAsync(ownerKey, owner, CancellationToken.None);
                }
            );

            results.Should().ContainSingle(r => r.Status == "skipped" && r.Detail!.Contains("owner changed"));
            discards.Should().Be(0);
            handler.CountRequests("/freeze").Should().Be(0);
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task Reaper_rereads_the_root_after_waiting_out_a_busy_tree()
    {
        // A run can start while the tree read waits on a busy host; the root read from before the wait is stale.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-root-reread-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 7);
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnSequence(
                    HttpMethod.Get,
                    "/run-state",
                    (System.Net.HttpStatusCode.OK, """{"isInProgress":false,"currentRunId":null}"""),
                    (System.Net.HttpStatusCode.OK, """{"isInProgress":true,"currentRunId":"run-2"}""")
                )
                .OnSequence(
                    HttpMethod.Get,
                    "/subagents?recursive=true",
                    (System.Net.HttpStatusCode.ServiceUnavailable, """{"code":"hierarchy_busy"}"""),
                    (System.Net.HttpStatusCode.OK, Tree("completed"))
                );

            var (results, discards) = await SweepAsync(connection, handler);

            results.Should().ContainSingle(r => r.Status == "skipped" && r.Detail!.Contains("in progress"));
            discards.Should().Be(0);
            handler.CountRequests("/freeze").Should().Be(0);
            (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("owned");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Theory]
    // A claim saved before its first stage: no stage at all is still a review never verified.
    [InlineData("", false)]
    [InlineData("prepare-pending", false)]
    [InlineData("review-completed", true)]
    // Verify had not passed, so nothing counts as posted: the PR is reviewed again.
    [InlineData("verify-pending", true)]
    public async Task Reaper_turns_a_reset_review_without_verified_publication_into_a_failed_admission(
        string stage,
        bool sent
    )
    {
        // Seen live: 12 open PRs whose reviews stopped before publication was verified were reset by the reaper and
        // then parked until a new push, and prepares that failed holding their slot were never retried. Kay9: review
        // them again.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-reset-retry-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var (_, store) = await SeedLapsedClaimAsync(connection, 4);
            var attemptKey =
                $"reviewd/review-attempt/{PrCommands.ParseRepo("O365Exchange/Weve_DA/Nova").NormalizedKey}/100";
            var seeded = (await store.GetAsync<JsonObject>(attemptKey))!;
            seeded["stage"] = stage;
            seeded["resetCount"] = 1;
            if (sent)
            {
                seeded["reviewIdempotencyKey"] = "reviewd-key";
                seeded["reviewInputId"] = "input-1";
            }
            await store.SetAsync(attemptKey, seeded, CancellationToken.None);
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnJson(HttpMethod.Get, "/subagents?recursive=true", EmptyTree);

            var (results, _) = await SweepAsync(connection, handler);

            results.Should().ContainSingle(r => r.Status == "reclaimed");
            var attempt = (await store.GetAsync<JsonObject>(attemptKey))!;
            attempt["stage"]!.GetValue<string>().Should().Be("failed-released");
            attempt["stageBeforeReclaim"]!.GetValue<string>().Should().Be(stage);
            attempt["cleanupState"]!.GetValue<string>().Should().Be("released");
            PrSelection.IsSettled(JsonSerializer.SerializeToElement(attempt)).Should().BeTrue();
            attempt["resetCount"]!.GetValue<int>().Should().Be(2);
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    // Each hold names that stage's own recovery: a landed commit is finished with finish-commit and then resumed, a
    // verify-pending review is resumed, and any other verified stage is set back to verify-pending by hand first. A
    // landed commit under a stopped discard of its own claim (the fence is still on the owner row) is held too, and
    // names that discard's continuation: finish-commit refuses a fenced slot.
    [Theory]
    // The runner saves verify-completed before the verify result: a crash in between still posted the review.
    [InlineData("verify-completed", false, "set its stage back to verify-pending and resume it,")]
    [InlineData("commit-pending", true, "set its stage back to verify-pending and resume it,")]
    [InlineData("commit-completed", true, "set its stage back to verify-pending and resume it,")]
    // The stage alone holds too: a verified stage with no publication recorded.
    [InlineData("commit-pending", false, "set its stage back to verify-pending and resume it,")]
    [InlineData("commit-completed", false, "set its stage back to verify-pending and resume it,")]
    // A commit whose response was lost goes back to verify-pending to replay under its id; it is still verified.
    [InlineData("verify-pending", true, "resume it,")]
    // A commit that landed before the run wrote its receipt.
    [InlineData("commit-completed", true, "run review finish-commit, then resume it,", true)]
    [InlineData(
        "commit-completed",
        true,
        "continue its stopped discard once that reset has stopped: `reviewd review reclaim-slot "
            + "--repo 'O365Exchange/Weve_DA/Nova' --pr '100' --slot 5 ",
        true,
        true
    )]
    public async Task Reaper_holds_a_verified_review_whose_archive_commit_has_not_completed(
        string stage,
        bool verified,
        string recovery,
        bool landed = false,
        bool fenced = false
    )
    {
        // Seen on the ADO runner (MCQdbDEV #11441): the reaper reset a verified review before its archive commit, and
        // nothing could write the archive after the reset. Such a slot stays held, untouched, with a reason the batch
        // logs on every sweep, until an operator finishes the review or discards it.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-held-verified-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 5);
            var attemptKey =
                $"reviewd/review-attempt/{PrCommands.ParseRepo("O365Exchange/Weve_DA/Nova").NormalizedKey}/100";
            var seeded = (await store.GetAsync<JsonObject>(attemptKey))!;
            seeded["stage"] = stage;
            seeded["reviewInputId"] = "input-1";
            seeded["confirmationInputId"] = "input-2";
            if (verified)
            {
                seeded["verifiedPublication"] = new JsonObject { ["comments"] = 3 };
            }
            if (landed)
            {
                seeded["artifactCommit"] = new JsonObject
                {
                    ["status"] = "committed",
                    ["commit"] = new string('c', 40),
                };
            }
            await store.SetAsync(attemptKey, seeded, CancellationToken.None);
            if (fenced)
            {
                var fencedOwner = (await store.GetAsync<JsonObject>(ownerKey))!;
                fencedOwner[SlotRelease.ResetFence] = "stopped-reset";
                await store.SetAsync(ownerKey, fencedOwner, CancellationToken.None);
            }
            var ownerBefore = (await store.GetAsync<JsonObject>(ownerKey))!.ToJsonString();
            var attemptBefore = (await store.GetAsync<JsonObject>(attemptKey))!.ToJsonString();
            // A host that would answer every call: the hold must come before any of them.
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnJson(HttpMethod.Get, "/subagents?recursive=true", EmptyTree);

            var (results, discards) = await SweepAsync(connection, handler);

            var held = results.Should().ContainSingle().Which;
            held.Status.Should().Be("held");
            held.Detail.Should().Contain(stage).And.Contain($"held for an operator to {recovery}");
            if (fenced)
            {
                held.Detail.Should()
                    .EndWith(
                        "--discard-verified --execute` (finish-commit refuses a fenced slot; README: A failed discard)."
                    );
            }
            else
            {
                held.Detail.Should().Contain($"{recovery} or discard the slot");
            }
            discards.Should().Be(0, "the reset would discard the slot the archive is written from");
            handler.Requests.Should().BeEmpty("a held slot is not even frozen");
            (await store.GetAsync<JsonObject>(ownerKey))!.ToJsonString().Should().Be(ownerBefore);
            (await store.GetAsync<JsonObject>(attemptKey))!.ToJsonString().Should().Be(attemptBefore);
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task Reaper_reclaims_once_every_descendant_has_settled()
    {
        // Finished, failed and stopped children are done writing, so they do not hold the slot.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-settled-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 6);
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnJson(HttpMethod.Get, "/subagents?recursive=true", Tree("completed", "error", "stopped"));

            var (results, discards) = await SweepAsync(connection, handler);

            results.Should().ContainSingle(r => r.Status == "reclaimed");
            discards.Should().Be(1);
            (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("released");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task A_long_reaper_reset_keeps_the_slot_leased_so_a_second_reaper_leaves_it_alone()
    {
        // The reaper's own reset renews the lease while it runs, like every other step. Otherwise a second reaper (the
        // next sweep, or reclaim-slot) reads the same long-lapsed lease and resets the slot again under the first.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-reset-lease-{Guid.NewGuid():N}.db");
        var previousInterval = ReviewRunner.LeaseRenewInterval;
        ReviewRunner.LeaseRenewInterval = TimeSpan.FromMilliseconds(20);
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 2);
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnJson(HttpMethod.Get, "/subagents?recursive=true", Tree("completed"));
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            var client = new LmStreamingS2SClient(http, null, null, null);
            IReadOnlyList<SlotReaper.ReclaimResult>? second = null;
            var resets = 0;
            SlotReaper.SandboxExecutor? sandbox = null;
            sandbox = async (phase, args, _, token) =>
            {
                if (phase is "step-activity" or "step-stop")
                {
                    return [];
                }

                if (++resets == 1)
                {
                    using var other = PrThreadBindings.Connection(database);
                    await other.OpenAsync(token);
                    var otherStore = new SqliteKvStore(other);
                    for (var deadline = DateTime.UtcNow.AddSeconds(5); DateTime.UtcNow < deadline; await Task.Delay(20))
                    {
                        var lease = (await otherStore.GetAsync<JsonObject>(ownerKey))!["leaseExpiresAt"]!;
                        if (lease.GetValue<DateTimeOffset>() > DateTimeOffset.UtcNow)
                        {
                            break;
                        }
                    }
                    second = await SlotReaper.SweepAsync(
                        other,
                        client,
                        sandbox!,
                        "workspace",
                        DateTimeOffset.UtcNow,
                        undatedExpired: false,
                        execute: true,
                        token,
                        (_, _) => Task.CompletedTask
                    );
                }
                return new JsonObject
                {
                    ["claimToken"] = args["claimToken"]!.DeepClone(),
                    ["cleanBaselineVerified"] = true,
                    ["forced"] = new JsonArray(),
                };
            };

            var first = await SlotReaper.SweepAsync(
                connection,
                client,
                sandbox,
                "workspace",
                DateTimeOffset.UtcNow,
                undatedExpired: false,
                execute: true,
                CancellationToken.None,
                (_, _) => Task.CompletedTask
            );

            first.Should().ContainSingle(r => r.Status == "reclaimed");
            second.Should().BeEmpty("the running reset kept the lease fresh");
            resets.Should().Be(1);
            (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("released");
        }
        finally
        {
            ReviewRunner.LeaseRenewInterval = previousInterval;
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task A_reset_that_renews_and_then_fails_leaves_the_lease_lapsed_for_the_next_sweep()
    {
        // Kay9: a slot is never held needlessly. A reset that renewed the lease while it ran and then failed puts the
        // lease back as it found it, so the next sweep retries at once instead of waiting out a lease nobody renews.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-reset-fail-{Guid.NewGuid():N}.db");
        var previousInterval = ReviewRunner.LeaseRenewInterval;
        ReviewRunner.LeaseRenewInterval = TimeSpan.FromMilliseconds(20);
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 2);
            var lapsed = (await store.GetAsync<JsonObject>(ownerKey))!["leaseExpiresAt"]!.GetValue<DateTimeOffset>();
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnJson(HttpMethod.Get, "/subagents?recursive=true", Tree("completed"));
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            var client = new LmStreamingS2SClient(http, null, null, null);
            var resets = 0;
            SlotReaper.SandboxExecutor sandbox = async (phase, args, _, token) =>
            {
                if (phase is "step-activity" or "step-stop")
                {
                    return [];
                }

                if (++resets == 1)
                {
                    using var other = PrThreadBindings.Connection(database);
                    await other.OpenAsync(token);
                    var otherStore = new SqliteKvStore(other);
                    for (var deadline = DateTime.UtcNow.AddSeconds(5); DateTime.UtcNow < deadline; await Task.Delay(20))
                    {
                        var lease = (await otherStore.GetAsync<JsonObject>(ownerKey))!["leaseExpiresAt"]!;
                        if (lease.GetValue<DateTimeOffset>() > DateTimeOffset.UtcNow)
                        {
                            break;
                        }
                    }
                    throw new ReviewRunner.SettledSandboxException("cleanup", "Sandbox cleanup failed (exit 1).");
                }
                return new JsonObject
                {
                    ["claimToken"] = args["claimToken"]!.DeepClone(),
                    ["cleanBaselineVerified"] = true,
                    ["forced"] = new JsonArray(),
                };
            };
            Task<IReadOnlyList<SlotReaper.ReclaimResult>> SweepOnceAsync() =>
                SlotReaper.SweepAsync(
                    connection,
                    client,
                    sandbox,
                    "workspace",
                    DateTimeOffset.UtcNow,
                    undatedExpired: false,
                    execute: true,
                    CancellationToken.None,
                    (_, _) => Task.CompletedTask
                );

            var failed = await SweepOnceAsync();
            var lease = (await store.GetAsync<JsonObject>(ownerKey))!["leaseExpiresAt"]!.GetValue<DateTimeOffset>();
            var retried = await SweepOnceAsync();

            failed.Should().ContainSingle(r => r.Status == "skipped").Which.Detail.Should().Contain("exit 1");
            lease.Should().Be(lapsed, "the failed reset put back the lease it renewed");
            retried.Should().ContainSingle(r => r.Status == "reclaimed");
            resets.Should().Be(2);
        }
        finally
        {
            ReviewRunner.LeaseRenewInterval = previousInterval;
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task A_failed_reset_keeps_its_fence_against_a_late_lane_until_a_retry_releases_the_slot()
    {
        // A reset that fails may have discarded part of the slot, so it keeps its fence. A lane still running on the
        // claim (its renewals failed for longer than the lease) must not record progress on that slot, renew its lease
        // or release it as if its own review finished there. The next sweep's reset finishes the job.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-failed-reset-fence-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 3);
            var attemptKey =
                $"reviewd/review-attempt/{PrCommands.ParseRepo("O365Exchange/Weve_DA/Nova").NormalizedKey}/100";
            var lane = (await store.GetAsync<JsonObject>(attemptKey))!;
            var token = lane["claimToken"]!.GetValue<string>();
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnJson(HttpMethod.Get, "/subagents?recursive=true", EmptyTree);
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            var client = new LmStreamingS2SClient(http, null, null, null);
            var resets = 0;
            SlotReaper.SandboxExecutor sandbox = async (phase, args, _, _) =>
            {
                await Task.Yield();
                if (phase != "cleanup")
                {
                    return [];
                }
                if (++resets == 1)
                {
                    throw new ReviewRunner.SettledSandboxException("cleanup", "Sandbox cleanup failed (exit 1).");
                }
                return new JsonObject
                {
                    ["claimToken"] = args["claimToken"]!.DeepClone(),
                    ["cleanBaselineVerified"] = true,
                    ["forced"] = new JsonArray(),
                };
            };
            Task<IReadOnlyList<SlotReaper.ReclaimResult>> SweepOnceAsync() =>
                SlotReaper.SweepAsync(
                    connection,
                    client,
                    sandbox,
                    "workspace",
                    DateTimeOffset.UtcNow,
                    undatedExpired: false,
                    execute: true,
                    CancellationToken.None,
                    (_, _) => Task.CompletedTask
                );

            var failed = await SweepOnceAsync();

            failed.Should().ContainSingle(r => r.Status == "skipped").Which.Detail.Should().Contain("exit 1");
            var fenced = (await store.GetAsync<JsonObject>(ownerKey))!;
            fenced[SlotRelease.ResetFence].Should().NotBeNull("the failed reset keeps its fence");
            var ownerBefore = fenced.ToJsonString();
            var attemptBefore = (await store.GetAsync<JsonObject>(attemptKey))!.ToJsonString();
            var progress = lane.DeepClone().AsObject();
            progress["stage"] = "verify-completed";
            (
                await SlotRelease.SaveOwnedAsync(
                    connection,
                    ownerKey,
                    token,
                    attemptKey,
                    progress,
                    CancellationToken.None
                )
            )
                .Should()
                .BeFalse("a late save would record progress on a slot the reset half discarded");
            (await SlotRelease.HeartbeatAsync(connection, ownerKey, token, CancellationToken.None))
                .Should()
                .BeFalse("a late heartbeat would keep the slot from the next sweep");
            await FluentActions
                .Invoking(() =>
                    SlotRelease.ReleaseAsync(connection, ownerKey, token, attemptKey, progress, CancellationToken.None)
                )
                .Should()
                .ThrowAsync<ReviewRunner.SlotClaimLostException>();
            (await store.GetAsync<JsonObject>(ownerKey))!.ToJsonString().Should().Be(ownerBefore);
            (await store.GetAsync<JsonObject>(attemptKey))!.ToJsonString().Should().Be(attemptBefore);

            var retried = await SweepOnceAsync();

            retried.Should().ContainSingle(r => r.Status == "reclaimed");
            resets.Should().Be(2);
            var released = (await store.GetAsync<JsonObject>(ownerKey))!;
            released["state"]!.GetValue<string>().Should().Be("released");
            released.ContainsKey(SlotRelease.ResetFence).Should().BeFalse();
            var reset = (await store.GetAsync<JsonObject>(attemptKey))!;
            reset["cleanupState"]!.GetValue<string>().Should().Be("released");
            reset["stage"]!.GetValue<string>().Should().Be("failed-released", "the lane's late progress never landed");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task A_failed_step_leaves_a_lease_a_live_lane_renewed_since()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-restore-cas-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 2);
            var token = (await store.GetAsync<JsonObject>(ownerKey))!["claimToken"]!.GetValue<string>();
            var step = (await SlotRelease.RenewAsync(connection, ownerKey, token, CancellationToken.None))!.Value;
            var lane = DateTimeOffset.UtcNow.AddMinutes(10);
            (await SlotRelease.HeartbeatAsync(connection, ownerKey, token, CancellationToken.None, lane))
                .Should()
                .BeTrue();

            (await SlotRelease.RestoreLeaseAsync(connection, ownerKey, step.Before, step.After, CancellationToken.None))
                .Should()
                .BeFalse();
            (await store.GetAsync<JsonObject>(ownerKey))!["leaseExpiresAt"]!
                .GetValue<DateTimeOffset>()
                .Should()
                .Be(lane + SlotRelease.DefaultLeaseWindow);
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Theory]
    // Kay9 (gap 1): a step whose watchdog is stuck would run, leased, until the 24-hour backstop. While no agent is
    // active, each renewal asks the sandbox's step-stop, which kills the step only if the watchdog heartbeat is 15
    // minutes stale. From then on the lease is not renewed, and the killed step puts back the lease it found.
    [InlineData("quiet", true)] // the heartbeat is stale at the third check: killed, lease put back
    [InlineData("quiet", false)] // the watchdog keeps beating: renewed, the step runs to its end
    [InlineData("active", true)] // an agent is active: never asked, renewed
    [InlineData("unknown", true)] // the agent read fails: counts as active
    // An HttpClient timeout (a TaskCanceledException) in the agent read and the mark counts as active too: it never
    // ends the renewals, and never replaces the step's result.
    [InlineData("timeout", true)]
    [InlineData("unrenewable", true)] // every renewal fails: logged and retried; the step still ends with its result
    [InlineData("flaky", true)] // the first renewal fails, the next one extends the lease: a failure never ends them
    // The SDK's own shape for a timed-out mark (a transport timeout), beside the host read's HttpClient timeout.
    [InlineData("sdk-timeout", true)]
    [InlineData("hung", true)] // step-stop never answers: each check gives up in time, renewed, the step ends promptly
    public async Task A_step_whose_watchdog_is_stuck_is_stopped_only_while_no_agent_is_active(string agents, bool stale)
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-step-stop-{Guid.NewGuid():N}.db");
        var previousInterval = ReviewRunner.LeaseRenewInterval;
        var previousTimeout = ReviewRunner.StepStopTimeout;
        ReviewRunner.LeaseRenewInterval = TimeSpan.FromMilliseconds(20);
        ReviewRunner.StepStopTimeout = TimeSpan.FromMilliseconds(50);
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 2);
            var owner = (await store.GetAsync<JsonObject>(ownerKey))!;
            var lapsed = owner["leaseExpiresAt"]!.GetValue<DateTimeOffset>();
            var reads = 0;
            var checks = 0;
            var killed = false;
            // Released after each agent read and each stop check, so the step waits on what the renewals did. A
            // wall-clock poll starved on a loaded run together with the renewals it waited for.
            using var progressed = new SemaphoreSlim(0);
            Task<JsonObject> Sandbox(string phase, JsonObject args, string operation, CancellationToken token) =>
                phase switch
                {
                    "step-activity" when agents == "timeout" => throw HostTimeout(),
                    "step-activity" when agents == "sdk-timeout" => throw new SandboxException(
                        SandboxErrorKind.TransportTimeout,
                        "Sandbox gateway request did not complete within the configured transport timeout (00:00:30)."
                    ),
                    "step-activity" => Task.FromResult(new JsonObject()),
                    "step-stop" when agents == "hung" => HangAsync(token),
                    "step-stop" => Task.FromResult(new JsonObject { ["stopped"] = Check() }),
                    _ => StepAsync(),
                };
            bool Check()
            {
                killed = ++checks >= 3 && stale;
                _ = progressed.Release();
                return killed;
            }
            async Task<JsonObject> HangAsync(CancellationToken token)
            {
                checks++;
                await Task.Delay(Timeout.Infinite, token);
                return new JsonObject { ["stopped"] = true };
            }
            async Task<JsonObject> StepAsync()
            {
                while (true)
                {
                    if (killed)
                    {
                        throw new ReviewRunner.SettledSandboxException("verify", "Sandbox verify failed (exit -9).");
                    }

                    if (reads >= 6)
                    {
                        return new JsonObject { ["ok"] = true };
                    }
                    // Only a hang backstop: renewals stuck on a step-stop that never gives up make no further read.
                    if (!await progressed.WaitAsync(TimeSpan.FromSeconds(30)))
                    {
                        throw new TimeoutException("The step never ended.");
                    }
                }
            }
            static TaskCanceledException HostTimeout() =>
                new(
                    "The request was canceled due to the configured HttpClient.Timeout of 120 seconds elapsing.",
                    new TimeoutException()
                );
            // Never opened, so every renewal throws.
            using var unopened = new Microsoft.Data.Sqlite.SqliteConnection(connection.ConnectionString);
            // Fails every owner-row write, like a busy database, until the second agent read lifts it.
            if (agents == "flaky")
            {
                using var fault = connection.CreateCommand();
                fault.CommandText =
                    "CREATE TRIGGER flaky_renewal BEFORE UPDATE ON cache BEGIN SELECT RAISE(ABORT, 'database is busy'); END";
                _ = await fault.ExecuteNonQueryAsync();
            }
            DateTimeOffset? leaseAfterFault = null;
            var step = () =>
                ReviewRunner.RunLeasedStepAsync(
                    agents == "unrenewable" ? unopened : connection,
                    ownerKey,
                    owner["claimToken"]!.GetValue<string>(),
                    async cancellationToken =>
                    {
                        reads++;
                        if (agents == "flaky" && reads == 2)
                        {
                            // The first renewal has run and failed: the lease is still the lapsed one.
                            leaseAfterFault = (await store.GetAsync<JsonObject>(ownerKey))![
                                "leaseExpiresAt"
                            ]!.GetValue<DateTimeOffset>();
                            using var lift = connection.CreateCommand();
                            lift.CommandText = "DROP TRIGGER flaky_renewal";
                            _ = await lift.ExecuteNonQueryAsync();
                        }
                        _ = progressed.Release();
                        return agents switch
                        {
                            "unknown" => throw new HttpRequestException("host unreachable"),
                            "timeout" or "sdk-timeout" => throw HostTimeout(),
                            _ => agents is "active" or "unrenewable" or "flaky",
                        };
                    },
                    Sandbox,
                    "verify",
                    [],
                    Guid.NewGuid().ToString("N"),
                    CancellationToken.None
                );

            if (agents == "quiet" && stale)
            {
                await step.Should().ThrowAsync<ReviewRunner.SettledSandboxException>();
            }
            else
            {
                (await step.Should().CompleteWithinAsync(TimeSpan.FromSeconds(60))).Subject["ok"]!
                    .GetValue<bool>()
                    .Should()
                    .BeTrue();
            }

            var lease = (await store.GetAsync<JsonObject>(ownerKey))!["leaseExpiresAt"]!.GetValue<DateTimeOffset>();

            if (agents == "quiet" && stale)
            {
                checks.Should().Be(3, "the client stops asking, and renewing, once the step is killed");
                lease.Should().Be(lapsed, "the killed step put back the lease its renewals extended");
            }
            else
            {
                checks
                    .Should()
                    .Be(agents is "quiet" or "hung" ? reads : 0, "only a quiet tick asks the sandbox to stop the step");
                if (agents == "unrenewable")
                {
                    lease.Should().Be(lapsed, "no renewal could write");
                }
                else
                {
                    lease.Should().BeAfter(DateTimeOffset.UtcNow);
                }

                if (agents == "flaky")
                {
                    leaseAfterFault.Should().Be(lapsed, "the first renewal failed, and a later one renewed the lease");
                }
            }
        }
        finally
        {
            ReviewRunner.LeaseRenewInterval = previousInterval;
            ReviewRunner.StepStopTimeout = previousTimeout;
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task Reaper_forces_a_long_lapsed_slot_through_a_bookkeeping_mismatch()
    {
        // Lapsed 90 minutes, nothing active in the host: whatever the sandbox's records say, the slot comes back,
        // and the log names what was overridden (seen live: our own half-released marker jammed a slot 8 hours).
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-force-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 2);
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnJson(HttpMethod.Get, "/subagents?recursive=true", Tree("completed"));
            var calls = new List<JsonObject>();

            var (results, _) = await SweepAsync(connection, handler, calls, ["owner marker already released"]);

            calls.Should().ContainSingle().Which["force"]!.GetValue<bool>().Should().BeTrue();
            results
                .Should()
                .ContainSingle(r => r.Status == "reclaimed")
                .Which.Detail.Should()
                .Be("forced: owner marker already released");
            (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("released");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task A_lane_cannot_save_or_renew_while_a_reset_runs_and_the_reset_still_renews_under_its_fence()
    {
        // The lane's renewals failed for longer than the lease, but it still runs on its token. Once the reaper starts
        // the reset, the lane's save and heartbeat are refused, so a verify that finishes now cannot record progress
        // the reset then discards; the reset's own renewals keep the lease alive so another sweep leaves it alone.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-reset-fence-{Guid.NewGuid():N}.db");
        var previousInterval = ReviewRunner.LeaseRenewInterval;
        ReviewRunner.LeaseRenewInterval = TimeSpan.FromMilliseconds(20);
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            using var lane = PrThreadBindings.Connection(database);
            await lane.OpenAsync();
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 3);
            var attemptKey =
                $"reviewd/review-attempt/{PrCommands.ParseRepo("O365Exchange/Weve_DA/Nova").NormalizedKey}/100";
            var seeded = (await store.GetAsync<JsonObject>(attemptKey))!;
            seeded["stage"] = "verify-pending";
            await store.SetAsync(attemptKey, seeded, CancellationToken.None);
            var token = seeded["claimToken"]!.GetValue<string>();
            var lapsed = (await store.GetAsync<JsonObject>(ownerKey))!["leaseExpiresAt"]!.GetValue<DateTimeOffset>();
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnJson(HttpMethod.Get, "/subagents?recursive=true", EmptyTree);
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            bool? laneSaved = null;
            bool? laneRenewed = null;
            JsonObject? fencedOwner = null;

            var result = await SlotReaper.ReclaimOneAsync(
                connection,
                new LmStreamingS2SClient(http, null, null, null),
                async (phase, args, _, ct) =>
                {
                    // The renewals' own step-activity and step-stop calls run beside the reset; only the reset acts.
                    if (phase != "cleanup")
                    {
                        return [];
                    }
                    var verified = seeded.DeepClone().AsObject();
                    verified["stage"] = "verify-completed";
                    laneSaved = await SlotRelease.SaveOwnedAsync(lane, ownerKey, token, attemptKey, verified, ct);
                    laneRenewed = await SlotRelease.HeartbeatAsync(lane, ownerKey, token, ct);
                    // The reset's own renewal runs under its fence and moves the lapsed lease forward.
                    var lanes = new SqliteKvStore(lane);
                    var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
                    while (
                        (fencedOwner = (await lanes.GetAsync<JsonObject>(ownerKey, ct))!)[
                            "leaseExpiresAt"
                        ]!.GetValue<DateTimeOffset>() <= DateTimeOffset.UtcNow
                        && DateTimeOffset.UtcNow < deadline
                    )
                    {
                        await Task.Delay(10, ct);
                    }
                    return new JsonObject
                    {
                        ["claimToken"] = args["claimToken"]!.DeepClone(),
                        ["cleanBaselineVerified"] = true,
                        ["forced"] = new JsonArray(),
                    };
                },
                PrCommands.ParseRepo("O365Exchange/Weve_DA/Nova"),
                "100",
                3,
                "workspace",
                seeded,
                token,
                execute: true,
                CancellationToken.None,
                delay: (_, _) => Task.CompletedTask
            );

            laneSaved.Should().BeFalse("the reset fenced the claim");
            laneRenewed.Should().BeFalse("the reset fenced the claim");
            fencedOwner!["state"]!.GetValue<string>().Should().Be("owned");
            fencedOwner[SlotRelease.ResetFence].Should().NotBeNull();
            fencedOwner["leaseExpiresAt"]!
                .GetValue<DateTimeOffset>()
                .Should()
                .BeAfter(lapsed, "the reset renewed under its fence");
            result.Status.Should().Be("reclaimed");
            var attempt = (await store.GetAsync<JsonObject>(attemptKey))!;
            attempt["stage"]!.GetValue<string>().Should().Be("failed-released");
            attempt["stageBeforeReclaim"]!
                .GetValue<string>()
                .Should()
                .Be("verify-pending", "the lane's save was refused");
            attempt["cleanupState"]!.GetValue<string>().Should().Be("released");
            var owner = (await store.GetAsync<JsonObject>(ownerKey))!;
            owner["state"]!.GetValue<string>().Should().Be("released");
            owner[SlotRelease.ResetFence].Should().BeNull("the release lifts the fence");
        }
        finally
        {
            ReviewRunner.LeaseRenewInterval = previousInterval;
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task A_lane_save_after_the_reapers_last_recheck_leaves_the_slot_to_the_lane()
    {
        // The lane saves between the reaper's last recheck and its fence: the fence is set only on the owner row the
        // recheck approved and only over the attempt the reaper read, so the reaper backs off and the lane's save stands.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-fence-race-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            using var lane = PrThreadBindings.Connection(database);
            await lane.OpenAsync();
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 4);
            var attemptKey =
                $"reviewd/review-attempt/{PrCommands.ParseRepo("O365Exchange/Weve_DA/Nova").NormalizedKey}/100";
            var seeded = (await store.GetAsync<JsonObject>(attemptKey))!;
            seeded["stage"] = "verify-pending";
            await store.SetAsync(attemptKey, seeded, CancellationToken.None);
            var token = seeded["claimToken"]!.GetValue<string>();
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnJson(HttpMethod.Get, "/subagents?recursive=true", EmptyTree);
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            var resets = 0;
            var rechecks = 0;
            var verified = seeded.DeepClone().AsObject();
            verified["stage"] = "verify-completed";

            var result = await SlotReaper.ReclaimOneAsync(
                connection,
                new LmStreamingS2SClient(http, null, null, null),
                (_, _, _, _) =>
                {
                    resets++;
                    return Task.FromResult(new JsonObject());
                },
                PrCommands.ParseRepo("O365Exchange/Weve_DA/Nova"),
                "100",
                4,
                "workspace",
                seeded,
                token,
                execute: true,
                CancellationToken.None,
                delay: (_, _) => Task.CompletedTask,
                recheck: async ct =>
                {
                    // The second recheck is the last one before the fence: the lane saves right after it passes.
                    if (++rechecks == 2)
                    {
                        (await SlotRelease.SaveOwnedAsync(lane, ownerKey, token, attemptKey, verified, ct))
                            .Should()
                            .BeTrue();
                    }
                    return false;
                }
            );

            rechecks.Should().Be(2);
            result.Status.Should().Be("skipped");
            result.Detail.Should().Contain("owner changed");
            resets.Should().Be(0);
            (await store.GetAsync<JsonObject>(attemptKey))!["stage"]!
                .GetValue<string>()
                .Should()
                .Be("verify-completed");
            var owner = (await store.GetAsync<JsonObject>(ownerKey))!;
            owner["state"]!.GetValue<string>().Should().Be("owned");
            owner[SlotRelease.ResetFence].Should().BeNull("a reaper that backs off leaves no fence");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task An_operator_discard_frees_a_held_verified_review_without_it_being_redone()
    {
        // Seen on the ADO runner (MCQdbDEV #11441): the review posted and verified, the artifact commit was deferred
        // (verify-pending), and the PR head moved before it resumed, so its native marker no longer matched. The reaper
        // holds such a slot. An operator who gives up on the archive discards it with reclaim-slot --discard-verified:
        // the slot is forced back as the sweep would force it, the verified stage is kept, and the new head is admitted
        // as a fresh review.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-stranded-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var repo = PrCommands.ParseRepo("O365Exchange/Weve_DA/Nova");
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 0);
            var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/100";
            var seeded = (await store.GetAsync<JsonObject>(attemptKey))!;
            seeded["stage"] = "verify-pending";
            seeded["reviewInputId"] = "input-1";
            seeded["confirmationInputId"] = "input-2";
            seeded["verifiedPublication"] = new JsonObject { ["comments"] = 3 };
            await store.SetAsync(attemptKey, seeded, CancellationToken.None);
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnJson(HttpMethod.Get, "/subagents?recursive=true", Tree("completed"));
            var calls = new List<JsonObject>();
            var (swept, _) = await SweepAsync(connection, handler, calls);
            swept.Should().ContainSingle(r => r.Status == "held");
            calls.Should().BeEmpty();
            var options = ReviewdCommandLines.ReclaimSlot(
                repo.DisplayName,
                "100",
                0,
                database,
                "--discard-verified",
                "--execute"
            );
            var (held, token, _) = await SlotReaper.PrepareAsync(
                connection,
                repo,
                "100",
                0,
                "workspace",
                CancellationToken.None
            );
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };

            var result = await SlotReaper.ReclaimOneAsync(
                connection,
                new LmStreamingS2SClient(http, null, null, null),
                (_, args, _, _) =>
                {
                    calls.Add(args.DeepClone().AsObject());
                    return Task.FromResult(
                        new JsonObject
                        {
                            ["claimToken"] = args["claimToken"]!.DeepClone(),
                            ["cleanBaselineVerified"] = true,
                            ["forced"] = new JsonArray(
                                "owner marker held by claim other for PR 100",
                                "source checkout saved at refs/reviewd/preserved/nova/0/T (0123456789ab, 2 file(s))"
                            ),
                        }
                    );
                },
                repo,
                "100",
                0,
                "workspace",
                held!,
                token!,
                execute: options.Has("execute"),
                CancellationToken.None,
                await SlotReaper.IsForceDueAsync(
                    connection,
                    "workspace",
                    repo,
                    0,
                    token!,
                    DateTimeOffset.UtcNow,
                    CancellationToken.None
                ),
                delay: (_, _) => Task.CompletedTask,
                discardVerified: options.Has("discard-verified")
            );

            calls.Should().ContainSingle().Which["force"]!.GetValue<bool>().Should().BeTrue();
            result.Status.Should().Be("reclaimed");
            result
                .Detail.Should()
                .Be(
                    "forced: owner marker held by claim other for PR 100; "
                        + "source checkout saved at refs/reviewd/preserved/nova/0/T (0123456789ab, 2 file(s))"
                );
            (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("released");
            var attempt = (await store.GetAsync<JsonObject>(attemptKey))!;
            attempt["stage"]!.GetValue<string>().Should().Be("verify-pending");
            attempt["verifiedPublication"].Should().NotBeNull();
            attempt["resetCount"].Should().BeNull();
            attempt["reclaim"]!["forced"]!
                .AsArray()
                .Select(o => o!.GetValue<string>())
                .Should()
                .Equal(
                    "owner marker held by claim other for PR 100",
                    "source checkout saved at refs/reviewd/preserved/nova/0/T (0123456789ab, 2 file(s))"
                );
            var released = JsonSerializer.SerializeToElement(attempt);
            PrSelection.IsReleasedForEarlierHead(released, "def456").Should().BeTrue("the new head is a fresh review");
            PrSelection.IsReleasedForEarlierHead(released, "abc123").Should().BeFalse("the posted head is not redone");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    // An operator discards a slot held at commit-pending, and the lane's commit lands while that reset runs. The reset's
    // release was staged from the attempt it read when it fenced, before the commit landed, so it must not put that
    // older read back over what the same claim saved since:
    // - kept-landed: the lane's save is refused by the fence, so it keeps its landed result (KeepLandedAsync), owned;
    // - completed: the run's completion saves its whole result (stage, reviewedHeadSha, finishedAt), and the batch must
    //   still read the released attempt as verified;
    // - completed-over-old-archive: as completed, but the reset read the attempt after finish-commit sent a landed
    //   commit back to verify-pending, so its read already holds that older archive; the resume's newer completion
    //   still wins;
    // - completed-same-archive: as completed-over-old-archive, but the resume's commit returns the very archive the
    //   reset read, so only the newly completed stage tells the completion apart, and it still wins;
    // - foreign: a row saved under another claim is not this claim's result, so nothing of it is copied.
    [Theory]
    [InlineData("kept-landed")]
    [InlineData("completed")]
    [InlineData("completed-over-old-archive")]
    [InlineData("completed-same-archive")]
    [InlineData("foreign")]
    public async Task A_discard_keeps_a_commit_that_landed_under_its_fence(string landing)
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-landed-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var repo = PrCommands.ParseRepo("O365Exchange/Weve_DA/Nova");
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 0);
            var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/100";
            var seeded = (await store.GetAsync<JsonObject>(attemptKey))!;
            var oldArchive = landing is "completed-over-old-archive" or "completed-same-archive";
            seeded["stage"] = oldArchive ? "verify-pending" : "commit-pending";
            seeded["verifiedPublication"] = new JsonObject { ["comments"] = 3 };
            if (oldArchive)
            {
                seeded["artifactCommit"] = new JsonObject
                {
                    ["status"] = "committed",
                    ["commit"] = new string(landing == "completed-same-archive" ? 'c' : 'a', 40),
                };
            }
            await store.SetAsync(attemptKey, seeded, CancellationToken.None);
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnJson(HttpMethod.Get, "/subagents?recursive=true", Tree("completed"));
            var (held, token, _) = await SlotReaper.PrepareAsync(
                connection,
                repo,
                "100",
                0,
                "workspace",
                CancellationToken.None
            );
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            var artifact = new JsonObject { ["status"] = "committed", ["commit"] = new string('c', 40) };
            bool? keptReleased = null;

            var result = await SlotReaper.ReclaimOneAsync(
                connection,
                new LmStreamingS2SClient(http, null, null, null),
                async (phase, args, _, _) =>
                {
                    if (phase == "cleanup")
                    {
                        // The lane's commit lands now, under the reset's fence.
                        var landed = (await store.GetAsync<JsonObject>(attemptKey))!;
                        landed["artifactCommit"] = artifact.DeepClone();
                        if (landing == "kept-landed")
                        {
                            landed["stage"] = "commit-completed";
                            keptReleased = await SlotRelease.KeepLandedAsync(
                                connection,
                                ownerKey,
                                token!,
                                attemptKey,
                                landed,
                                CancellationToken.None
                            );
                        }
                        else
                        {
                            // The completion transaction saves the attempt whole; a foreign row names another claim.
                            landed["stage"] = landing == "foreign" ? "commit-completed" : "completed-verified";
                            landed["reviewedHeadSha"] = "abc123";
                            landed["finishedAt"] = DateTimeOffset.UtcNow;
                            if (landing == "foreign")
                            {
                                landed["claimToken"] = "foreign-token";
                            }
                            await store.SetAsync(attemptKey, landed, CancellationToken.None);
                        }
                    }
                    return new JsonObject
                    {
                        ["claimToken"] = args["claimToken"]!.DeepClone(),
                        ["cleanBaselineVerified"] = true,
                        ["forced"] = new JsonArray(),
                    };
                },
                repo,
                "100",
                0,
                "workspace",
                held!,
                token!,
                execute: true,
                CancellationToken.None,
                false,
                delay: (_, _) => Task.CompletedTask,
                discardVerified: true
            );

            result.Status.Should().Be("reclaimed");
            (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("released");
            var attempt = (await store.GetAsync<JsonObject>(attemptKey))!;
            attempt["cleanupState"]!.GetValue<string>().Should().Be("released");
            attempt["reclaim"].Should().NotBeNull("the reset's own record is kept beside it");
            attempt["claimToken"]!.GetValue<string>().Should().Be(token, "the release stamps its own claim");
            if (landing == "foreign")
            {
                attempt["artifactCommit"].Should().BeNull("another claim's archive is not this claim's result");
                attempt["stage"]!.GetValue<string>().Should().Be("commit-pending", "the fenced read is released");
                attempt["reviewedHeadSha"].Should().BeNull("nothing of the foreign row is copied");
                return;
            }

            attempt["artifactCommit"].Should().NotBeNull("the commit landed under the fence");
            attempt["artifactCommit"]!["commit"]!.GetValue<string>().Should().Be(new string('c', 40), "it landed");
            if (landing == "kept-landed")
            {
                keptReleased.Should().BeFalse("the fenced owner still held the lane's token");
                attempt["stage"]!.GetValue<string>().Should().Be("commit-completed");
                return;
            }

            attempt["stage"]!.GetValue<string>().Should().Be("completed-verified");
            attempt["reviewedHeadSha"].Should().NotBeNull("the completion saved it");
            attempt["reviewedHeadSha"]!.GetValue<string>().Should().Be("abc123", "the completion saved it");
            attempt["finishedAt"].Should().NotBeNull("the completion saved it");
            ReviewBatch
                .Verified(attempt, new JsonObject { ["head"] = "abc123" })
                .Should()
                .BeTrue("the batch reconciles the released attempt as verified");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    // A discard of a held commit-pending review fences the claim, the lane's commit lands under that fence, and the
    // reset then fails: the slot stays fenced and may be half discarded. Nothing can finish that review there, so
    // finish-commit refuses it and names the discard. The same discard continues under the same claim, and when that
    // reset fails too, the slot stays exactly as stranded. The next one releases the slot once the reset verifies the
    // clean baseline, and fabricates no receipt; run again, it finds the slot already released.
    [Fact]
    public async Task A_failed_discard_of_a_landed_commit_continues_and_writes_no_receipt()
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-failed-discard-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var repo = PrCommands.ParseRepo("O365Exchange/Weve_DA/Nova");
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 0);
            var attemptKey = $"reviewd/review-attempt/{repo.NormalizedKey}/100";
            var seeded = (await store.GetAsync<JsonObject>(attemptKey))!;
            seeded["stage"] = "commit-pending";
            seeded["verifiedPublication"] = new JsonObject { ["comments"] = 3 };
            await store.SetAsync(attemptKey, seeded, CancellationToken.None);
            var token = seeded["claimToken"]!.GetValue<string>();
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnJson(HttpMethod.Get, "/subagents?recursive=true", Tree("completed"));
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            var resets = 0;
            SlotReaper.SandboxExecutor sandbox = async (_, args, _, _) =>
            {
                if (++resets == 1)
                {
                    // The lane's commit lands under the reset's fence, and then the reset fails.
                    var landed = (await store.GetAsync<JsonObject>(attemptKey))!;
                    landed["stage"] = "commit-completed";
                    landed["artifactCommit"] = new JsonObject
                    {
                        ["status"] = "committed",
                        ["commit"] = new string('c', 40),
                    };
                    _ = await SlotRelease.KeepLandedAsync(
                        connection,
                        ownerKey,
                        token,
                        attemptKey,
                        landed,
                        CancellationToken.None
                    );
                    throw new InvalidOperationException("Sandbox cleanup failed (exit 1).");
                }
                if (resets == 2)
                {
                    throw new InvalidOperationException("Sandbox cleanup failed again (exit 1).");
                }
                return new JsonObject
                {
                    ["claimToken"] = args["claimToken"]!.DeepClone(),
                    ["cleanBaselineVerified"] = true,
                };
            };
            Task<int> DiscardAsync() =>
                ReclaimSlotCommand.RunAsync(
                    ReviewdCommandLines.ReclaimSlot(
                        repo.DisplayName,
                        "100",
                        0,
                        database,
                        "--discard-verified",
                        "--execute"
                    ),
                    () => new LmStreamingS2SClient(http, null, null, null),
                    () => sandbox,
                    CancellationToken.None
                );

            // The failed reset strands the slot: still this claim's, fenced, the landed stage kept, no receipt, and
            // finish-commit refuses it, naming the discard.
            async Task ShouldBeStrandedAsync()
            {
                var owner = (await store.GetAsync<JsonObject>(ownerKey))!;
                owner["claimToken"]!.GetValue<string>().Should().Be(token);
                owner["state"]!.GetValue<string>().Should().Be("owned");
                owner[SlotRelease.ResetFence].Should().NotBeNull("the failed reset keeps its fence");
                var stranded = (await store.GetAsync<JsonObject>(attemptKey))!;
                stranded["stage"]!.GetValue<string>().Should().Be("commit-completed");
                stranded["cleanupState"]!.GetValue<string>().Should().Be("owned");
                (await store.GetAsync<JsonObject>($"reviewd/review-run/{repo.NormalizedKey}/100"))
                    .Should()
                    .BeNull("no receipt is fabricated");
                var before = stranded.ToJsonString();
                await FluentActions
                    .Invoking(() =>
                        FinishCommitCommand.FinishAsync(
                            connection,
                            repo,
                            "100",
                            0,
                            "workspace",
                            true,
                            CancellationToken.None
                        )
                    )
                    .Should()
                    .ThrowAsync<InvalidOperationException>()
                    .WithMessage("A reset fenced slot 0*`reviewd review reclaim-slot *--discard-verified --execute`.");
                (await store.GetAsync<JsonObject>(attemptKey))!.ToJsonString().Should().Be(before);
            }

            await FluentActions.Invoking(DiscardAsync).Should().ThrowAsync<Exception>().WithMessage("*cleanup failed*");
            await ShouldBeStrandedAsync();

            await FluentActions
                .Invoking(DiscardAsync)
                .Should()
                .ThrowAsync<Exception>()
                .WithMessage("*cleanup failed again*");
            resets.Should().Be(2, "the same discard continued on the fenced slot");
            await ShouldBeStrandedAsync();

            (await DiscardAsync()).Should().Be(0);

            resets.Should().Be(3, "the same discard continued again");
            (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("released");
            var released = (await store.GetAsync<JsonObject>(attemptKey))!;
            released["cleanupState"]!.GetValue<string>().Should().Be("released");
            released["stage"]!.GetValue<string>().Should().Be("commit-completed", "the discard keeps the stage");
            released["artifactCommit"]!["commit"]!.GetValue<string>().Should().Be(new string('c', 40));
            released["reviewedHeadSha"].Should().BeNull("no completion is written");
            released["finishedAt"].Should().BeNull("no completion is written");
            (await store.GetAsync<JsonObject>($"reviewd/review-run/{repo.NormalizedKey}/100"))
                .Should()
                .BeNull("no receipt is fabricated");
            ReviewBatch.Verified(released, new JsonObject { ["head"] = "abc123" }).Should().BeFalse();

            (await DiscardAsync()).Should().Be(0, "an already released slot is an idempotent success");
            resets.Should().Be(3, "nothing is reset again");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Theory]
    [InlineData(120, true, true)]
    [InlineData(40, true, false)] // the lease lapsed only 10 minutes ago
    [InlineData(120, false, false)] // another claim holds the slot now
    public async Task Reclaim_slot_forces_exactly_when_the_reaper_would(int claimedMinutesAgo, bool sameClaim, bool due)
    {
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-reclaim-force-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 1, TimeSpan.FromMinutes(claimedMinutesAgo));
            var token = (await store.GetAsync<JsonObject>(ownerKey))!["claimToken"]!.GetValue<string>();

            (
                await SlotReaper.IsForceDueAsync(
                    connection,
                    "workspace",
                    PrCommands.ParseRepo("O365Exchange/Weve_DA/Nova"),
                    1,
                    sameClaim ? token : "other",
                    DateTimeOffset.UtcNow,
                    CancellationToken.None
                )
            )
                .Should()
                .Be(due);
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Theory]
    [InlineData("renewed", "skipped")]
    [InlineData("unchanged", "reclaimed")]
    public async Task Reclaim_slot_leaves_a_slot_whose_owner_changed_while_it_waited(string change, string status)
    {
        // Like the sweep, reclaim-slot rechecks the owner before the freeze and the reset. A lane that renewed its lease
        // while the command waited on a busy host is live, so its slot is neither frozen nor reset.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-reclaim-recheck-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var repo = PrCommands.ParseRepo("O365Exchange/Weve_DA/Nova");
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 9);
            var token = (await store.GetAsync<JsonObject>(ownerKey))!["claimToken"]!.GetValue<string>();
            var attempt = (await store.GetAsync<JsonObject>($"reviewd/review-attempt/{repo.NormalizedKey}/100"))!;
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnSequence(
                    HttpMethod.Get,
                    "/subagents?recursive=true",
                    (System.Net.HttpStatusCode.ServiceUnavailable, """{"code":"hierarchy_busy"}"""),
                    (System.Net.HttpStatusCode.OK, Tree("completed"))
                );
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            var discards = 0;
            SlotReaper.SandboxExecutor sandbox = (_, args, _, _) =>
            {
                discards++;
                return Task.FromResult(
                    new JsonObject
                    {
                        ["claimToken"] = args["claimToken"]!.DeepClone(),
                        ["cleanBaselineVerified"] = true,
                    }
                );
            };
            var recheck = await SlotReaper.ReclaimSlotRecheckAsync(
                connection,
                "workspace",
                repo,
                9,
                token,
                CancellationToken.None
            );

            var result = await SlotReaper.ReclaimOneAsync(
                connection,
                new LmStreamingS2SClient(http, null, null, null),
                sandbox,
                repo,
                "100",
                9,
                "workspace",
                attempt,
                token,
                execute: true,
                CancellationToken.None,
                force: true,
                delay: async (_, _) =>
                {
                    if (change != "renewed")
                    {
                        return;
                    }

                    var owner = (await store.GetAsync<JsonObject>(ownerKey))!;
                    owner["leaseExpiresAt"] = DateTimeOffset.UtcNow + SlotRelease.DefaultLeaseWindow;
                    await store.SetAsync(ownerKey, owner, CancellationToken.None);
                },
                recheck: recheck
            );

            result.Status.Should().Be(status);
            discards.Should().Be(status == "reclaimed" ? 1 : 0);
            handler.CountRequests("/freeze").Should().Be(status == "reclaimed" ? 1 : 0);
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task Reaper_does_not_force_a_slot_whose_lease_lapsed_only_minutes_ago()
    {
        // Claimed 40 minutes ago, so the 30-minute lease lapsed 10 minutes ago: reclaim normally, no force.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-noforce-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            await SeedLapsedClaimAsync(connection, 3, TimeSpan.FromMinutes(40));
            var handler = new FakeHttpMessageHandler()
                .OnJson(HttpMethod.Post, "/freeze", """{"frozen":true}""")
                .OnJson(HttpMethod.Get, "/run-state", """{"isInProgress":false,"currentRunId":null}""")
                .OnJson(HttpMethod.Get, "/subagents?recursive=true", Tree("completed"));
            var calls = new List<JsonObject>();

            var (results, _) = await SweepAsync(connection, handler, calls);

            calls.Should().ContainSingle().Which["force"]!.GetValue<bool>().Should().BeFalse();
            results.Should().ContainSingle(r => r.Status == "reclaimed" && r.Detail == null);
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }

    [Fact]
    public async Task Release_that_rolls_back_leaves_the_callers_attempt_unreleased()
    {
        // The runner's failure path persists the attempt object it passed in. If the release transaction
        // rolls back after the owner row was rewritten, that object must not read as released while the
        // owner row is still held by its token.
        var database = Path.Combine(Path.GetTempPath(), $"reviewd-rollback-{Guid.NewGuid():N}.db");
        try
        {
            using var connection = PrThreadBindings.Connection(database);
            await connection.OpenAsync();
            var (ownerKey, store) = await SeedLapsedClaimAsync(connection, 8);
            var attemptKey =
                $"reviewd/review-attempt/{PrCommands.ParseRepo("O365Exchange/Weve_DA/Nova").NormalizedKey}/100";
            var attempt = (await store.GetAsync<JsonObject>(attemptKey))!;
            var token = attempt["claimToken"]!.GetValue<string>();
            using (var trigger = connection.CreateCommand())
            {
                // Fails the attempt write, which runs after the owner row update inside the same transaction.
                trigger.CommandText = $"""
                    CREATE TRIGGER fail_attempt_insert BEFORE INSERT ON cache WHEN NEW.key = '{attemptKey}'
                    BEGIN SELECT RAISE(ABORT, 'attempt write failed'); END;
                    CREATE TRIGGER fail_attempt_update BEFORE UPDATE ON cache WHEN NEW.key = '{attemptKey}'
                    BEGIN SELECT RAISE(ABORT, 'attempt write failed'); END;
                    """;
                await trigger.ExecuteNonQueryAsync();
            }

            var release = () =>
                SlotRelease.ReleaseAsync(connection, ownerKey, token, attemptKey, attempt, CancellationToken.None);

            await release.Should().ThrowAsync<Microsoft.Data.Sqlite.SqliteException>();
            attempt["cleanupState"]!.GetValue<string>().Should().Be("owned", "the release did not commit");
            (await store.GetAsync<JsonObject>(ownerKey))!["state"]!.GetValue<string>().Should().Be("owned");
        }
        finally
        {
            ReviewdSqlitePools.Clear(database);
            File.Delete(database);
        }
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text;
using AchieveAi.LmDotnetTools.Sandbox;
using LmStreaming.Sample.Tests.TestDoubles;
using Microsoft.Extensions.Logging;

namespace LmStreaming.Sample.Tests.Services;

/// <summary>
/// Pins <see cref="SandboxSessionRegistry.EnsureSessionEnvAsync"/>: a session's env is confirmed once
/// against the gateway, then diffed against a caller's desired map on every call, and only the
/// difference is PATCHed — no redundant GET once the registry knows what is actually applied.
/// </summary>
public class SandboxSessionRegistryEnvTests
{
    /// <summary>
    /// The create-time seed records what this process ASKED for, so the first reconcile still confirms
    /// it against the gateway exactly once. It then costs nothing further: the confirmed map matches the
    /// desired one, so no PATCH is sent, and a second call does not GET again.
    /// </summary>
    [Fact]
    public async Task Create_WithEnv_SendsItOnCreate_ThenFirstEnsureConfirmsItWithOneGetAndNoPatch()
    {
        using var baseDir = new SandboxEnvTestSupport.TempWorkspaceBase();
        await using var registry = SandboxEnvTestSupport.CreateRegistry(baseDir.Path, out var captured);
        // What a v0.1.11+ gateway reports back for a session created with FOO=1.
        captured.GetEnvBody = """{"env":{"FOO":"1"}}""";

        var session = await registry.GetOrCreateSessionAsync(
            new WorkspaceRef("ws", Env: new Dictionary<string, string> { ["FOO"] = "1" })
        );

        captured.LastCreateBody!.Value.GetProperty("env").GetProperty("FOO").GetString().Should().Be("1");

        var result = await registry.EnsureSessionEnvAsync(
            session.SessionId,
            new Dictionary<string, string> { ["FOO"] = "1" },
            "t1"
        );

        result.Should().Be(SandboxEnvApplyResult.Unchanged);
        captured.PatchedSessionIds.Should().BeEmpty();
        captured.GetEnvCalls.Should().Be(1);

        var second = await registry.EnsureSessionEnvAsync(
            session.SessionId,
            new Dictionary<string, string> { ["FOO"] = "1" },
            "t2"
        );

        second.Should().Be(SandboxEnvApplyResult.Unchanged);
        captured.GetEnvCalls.Should().Be(1, "the confirmed map is cached; only the first call probes");
        captured.PatchedSessionIds.Should().BeEmpty();
    }

    /// <summary>
    /// THE F-001 REGRESSION. A pre-v0.1.11 gateway accepts the create and silently ignores <c>env</c>.
    /// While the create-time seed was trusted as applied, the first reconcile diffed the requested map
    /// against itself, returned <see cref="SandboxEnvApplyResult.Unchanged"/> without a single HTTP call,
    /// and so never reached either site that trips the sticky flag — leaving
    /// <see cref="SandboxSessionRegistry.SessionEnvSupported"/> reporting <see langword="true"/> forever,
    /// which the client reads to decide whether to OFFER env editing at all. Note the desired map here is
    /// IDENTICAL to what create sent: that is precisely the case that produced no network call.
    /// </summary>
    [Fact]
    public async Task Ensure_AfterCreateWithEnv_OnAGatewayWithNoEnvRoute_ReportsUnsupported()
    {
        using var baseDir = new SandboxEnvTestSupport.TempWorkspaceBase();
        await using var registry = SandboxEnvTestSupport.CreateRegistry(baseDir.Path, out var captured);

        var session = await registry.GetOrCreateSessionAsync(
            new WorkspaceRef("ws", Env: new Dictionary<string, string> { ["FOO"] = "1" })
        );

        // A bare 404 with no error_code body: the route itself does not exist.
        captured.GetEnvStatus = System.Net.HttpStatusCode.NotFound;
        captured.GetEnvBody = null;

        var result = await registry.EnsureSessionEnvAsync(
            session.SessionId,
            new Dictionary<string, string> { ["FOO"] = "1" },
            "t1"
        );

        result.Should().Be(SandboxEnvApplyResult.Unsupported);
        registry.SessionEnvSupported.Should().BeFalse("the capability the client gates its editor on");
        captured.GetEnvCalls.Should().Be(1);
    }

    /// <summary>
    /// The confirming read is a CORRECTION, not the operation the caller asked for, and it runs inside
    /// agent construction. A gateway that is merely unwell — a 500, a timeout, a malformed body — must
    /// therefore not stop a conversation from starting: the create-time seed is used for this reconcile
    /// and the entry stays unconfirmed so the next activation retries. It is specifically NOT treated as
    /// "this gateway cannot do env", which only a 404-without-error_code or a 405 means.
    /// </summary>
    [Fact]
    public async Task Ensure_ConfirmingGetFailsUnexpectedly_FallsBackToTheCreateSeed_WithoutThrowingOrDisablingTheFeature()
    {
        using var baseDir = new SandboxEnvTestSupport.TempWorkspaceBase();
        await using var registry = SandboxEnvTestSupport.CreateRegistry(baseDir.Path, out var captured);

        var session = await registry.GetOrCreateSessionAsync(
            new WorkspaceRef("ws", Env: new Dictionary<string, string> { ["FOO"] = "1" })
        );

        captured.GetEnvStatus = System.Net.HttpStatusCode.InternalServerError;
        captured.GetEnvBody = null;

        var result = await registry.EnsureSessionEnvAsync(
            session.SessionId,
            new Dictionary<string, string> { ["FOO"] = "1" },
            "t1"
        );

        result.Should().Be(SandboxEnvApplyResult.Unchanged, "the seed says FOO=1 and that is what was asked for");
        registry.SessionEnvSupported.Should().BeTrue("an unwell gateway is not an OLD gateway");
        captured.PatchedSessionIds.Should().BeEmpty();

        // Still unconfirmed, so the next activation probes again — and this time the gateway answers.
        captured.GetEnvStatus = System.Net.HttpStatusCode.OK;
        captured.GetEnvBody = """{"env":{"FOO":"1"}}""";

        var second = await registry.EnsureSessionEnvAsync(
            session.SessionId,
            new Dictionary<string, string> { ["FOO"] = "1" },
            "t2"
        );

        second.Should().Be(SandboxEnvApplyResult.Unchanged);
        captured.GetEnvCalls.Should().Be(2);
    }

    /// <summary>
    /// The fallback above retries the confirming GET on every activation. Logged only at Debug, a gateway
    /// that keeps refusing GET /env was invisible at the default level; logged at Warning every time, it
    /// becomes per-turn noise. So: Warning on the transition into the failed state, Debug for repeats.
    /// </summary>
    [Fact]
    public async Task Ensure_ConfirmingGetKeepsFailing_WarnsOnTheFirstFailure_AndLogsRepeatsAtDebug()
    {
        using var baseDir = new SandboxEnvTestSupport.TempWorkspaceBase();
        var logger = new CapturingLogger<SandboxSessionRegistry>();
        await using var registry = SandboxEnvTestSupport.CreateRegistry(baseDir.Path, out var captured, logger);

        var session = await registry.GetOrCreateSessionAsync(
            new WorkspaceRef("ws", Env: new Dictionary<string, string> { ["FOO"] = "1" })
        );
        captured.GetEnvStatus = System.Net.HttpStatusCode.InternalServerError;
        captured.GetEnvBody = null;

        foreach (var thread in new[] { "t1", "t2", "t3" })
        {
            _ = await registry.EnsureSessionEnvAsync(
                session.SessionId,
                new Dictionary<string, string> { ["FOO"] = "1" },
                thread
            );
        }

        captured.GetEnvCalls.Should().Be(3, "the entry stays unconfirmed, so every activation retries");
        logger
            .Entries.Where(e => e.Message.StartsWith("Could not confirm sandbox session", StringComparison.Ordinal))
            .Select(e => e.Level)
            .Should()
            .Equal(LogLevel.Warning, LogLevel.Debug, LogLevel.Debug);
    }

    [Fact]
    public async Task Ensure_DesiredDiffersFromCreated_Patches_TracksThread_AndSubsequentIdenticalCallIsUnchanged()
    {
        using var baseDir = new SandboxEnvTestSupport.TempWorkspaceBase();
        await using var registry = SandboxEnvTestSupport.CreateRegistry(baseDir.Path, out var captured);
        captured.GetEnvBody = """{"env":{"FOO":"1","OLD":"o"}}""";
        captured.PatchEnvJson = """{"env":{"FOO":"2","NEW":"n"}}""";

        var session = await registry.GetOrCreateSessionAsync(
            new WorkspaceRef("ws", Env: new Dictionary<string, string> { ["FOO"] = "1", ["OLD"] = "o" })
        );

        var result = await registry.EnsureSessionEnvAsync(
            session.SessionId,
            new Dictionary<string, string> { ["FOO"] = "2", ["NEW"] = "n" },
            "t2"
        );

        result.Should().Be(SandboxEnvApplyResult.Patched);
        captured.PatchedSessionIds.Should().Equal(session.SessionId);
        captured.LastPatchBody!.Value.GetProperty("FOO").GetString().Should().Be("2");
        captured.LastPatchBody!.Value.GetProperty("NEW").GetString().Should().Be("n");
        captured.LastPatchBody!.Value.GetProperty("OLD").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);

        registry.TryGetLastActivatedThread(session.SessionId, out var threadId).Should().BeTrue();
        threadId.Should().Be("t2");

        // The cache now reflects the PATCH RESPONSE ({"FOO":"2","NEW":"n"} — OLD is gone), so an identical
        // second ensure call diffs to empty without issuing another PATCH.
        var second = await registry.EnsureSessionEnvAsync(
            session.SessionId,
            new Dictionary<string, string> { ["FOO"] = "2", ["NEW"] = "n" },
            "t3"
        );

        second.Should().Be(SandboxEnvApplyResult.Unchanged);
        captured.PatchedSessionIds.Should().Equal(session.SessionId); // still just the one PATCH
    }

    [Fact]
    public async Task Ensure_NoCacheEntry_FallsBackToOneGet_ThenPatchesOnlyTheDifference()
    {
        using var baseDir = new SandboxEnvTestSupport.TempWorkspaceBase();
        await using var registry = SandboxEnvTestSupport.CreateRegistry(baseDir.Path, out var captured);

        var session = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws"));
        registry.ForgetSessionEnvStateForTests(session.SessionId);
        captured.GetEnvBody = """{"env":{"A":"1"}}""";

        var result = await registry.EnsureSessionEnvAsync(
            session.SessionId,
            new Dictionary<string, string> { ["A"] = "1", ["B"] = "2" },
            "t1"
        );

        result.Should().Be(SandboxEnvApplyResult.Patched);
        captured.GetEnvCalls.Should().Be(1);
        captured
            .LastPatchBody!.Value.TryGetProperty("A", out _)
            .Should()
            .BeFalse("A is unchanged from the GET, not part of the diff");
        captured.LastPatchBody!.Value.GetProperty("B").GetString().Should().Be("2");
    }

    [Fact]
    public async Task Ensure_NoCacheEntry_GetReturnsBare404_ReturnsUnsupported_AndSticksWithoutFurtherGet()
    {
        using var baseDir = new SandboxEnvTestSupport.TempWorkspaceBase();
        await using var registry = SandboxEnvTestSupport.CreateRegistry(baseDir.Path, out var captured);

        var session = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws"));
        registry.ForgetSessionEnvStateForTests(session.SessionId);
        captured.GetEnvStatus = System.Net.HttpStatusCode.NotFound;
        captured.GetEnvBody = null;

        var result = await registry.EnsureSessionEnvAsync(
            session.SessionId,
            new Dictionary<string, string> { ["A"] = "1" },
            "t1"
        );

        result.Should().Be(SandboxEnvApplyResult.Unsupported);
        registry.SessionEnvSupported.Should().BeFalse();
        captured.PatchedSessionIds.Should().BeEmpty();
        captured.GetEnvCalls.Should().Be(1);

        var second = await registry.EnsureSessionEnvAsync(
            session.SessionId,
            new Dictionary<string, string> { ["A"] = "1" },
            "t2"
        );

        second.Should().Be(SandboxEnvApplyResult.Unsupported);
        captured.GetEnvCalls.Should().Be(1, "the sticky Unsupported flag must short-circuit before another GET");
    }

    [Fact]
    public async Task Ensure_NoCacheEntry_GetReturnsSessionNotFound_ReturnsSessionGone_AndSupportRemainsTrue()
    {
        using var baseDir = new SandboxEnvTestSupport.TempWorkspaceBase();
        await using var registry = SandboxEnvTestSupport.CreateRegistry(baseDir.Path, out var captured);

        var session = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws"));
        registry.ForgetSessionEnvStateForTests(session.SessionId);
        captured.GetEnvStatus = System.Net.HttpStatusCode.NotFound;
        captured.GetEnvBody = """{"error":"session not found","error_code":"session_not_found"}""";

        var result = await registry.EnsureSessionEnvAsync(
            session.SessionId,
            new Dictionary<string, string> { ["A"] = "1" },
            "t1"
        );

        result.Should().Be(SandboxEnvApplyResult.SessionGone);
        registry.SessionEnvSupported.Should().BeTrue();
    }

    /// <summary>
    /// The old-gateway degradation must live on the PATCH path too, not only on the confirming GET —
    /// a gateway that serves <c>GET /env</c> but not <c>PATCH /env</c> is a real shape, and before this
    /// was guarded the exception escaped <c>EnsureSessionEnvAsync</c> and surfaced as a 500 on workspace
    /// edit and a throw out of the agent build, which invokes this synchronously.
    /// </summary>
    [Fact]
    public async Task Ensure_PatchReturnsBare404_ReturnsUnsupported_RatherThanThrowing()
    {
        using var baseDir = new SandboxEnvTestSupport.TempWorkspaceBase();
        await using var registry = SandboxEnvTestSupport.CreateRegistry(baseDir.Path, out var captured);

        var session = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws"));
        captured.PatchEnvStatus = System.Net.HttpStatusCode.NotFound;

        var result = await registry.EnsureSessionEnvAsync(
            session.SessionId,
            new Dictionary<string, string> { ["A"] = "1" },
            "t1"
        );

        result.Should().Be(SandboxEnvApplyResult.Unsupported);
        registry.SessionEnvSupported.Should().BeFalse();
        // The PATCH, not the GET, is what must have failed here.
        captured.PatchedSessionIds.Should().ContainSingle().Which.Should().Be(session.SessionId);
    }

    /// <summary>
    /// A 405 is the other shape an absent route takes — the path exists but not the verb, which a
    /// gateway serving GET /env without PATCH /env answers. It classifies as Protocol rather than
    /// NotFound, so a catch keyed only on NotFound let it escape.
    /// </summary>
    [Fact]
    public async Task Ensure_PatchReturns405_ReturnsUnsupported_RatherThanThrowing()
    {
        using var baseDir = new SandboxEnvTestSupport.TempWorkspaceBase();
        await using var registry = SandboxEnvTestSupport.CreateRegistry(baseDir.Path, out var captured);

        var session = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws"));
        captured.PatchEnvStatus = System.Net.HttpStatusCode.MethodNotAllowed;

        var result = await registry.EnsureSessionEnvAsync(
            session.SessionId,
            new Dictionary<string, string> { ["A"] = "1" },
            "t1"
        );

        result.Should().Be(SandboxEnvApplyResult.Unsupported);
        registry.SessionEnvSupported.Should().BeFalse();
    }

    /// <summary>
    /// The over-refusal bound on the two tests above: a PATCH 404 that DOES name session_not_found is
    /// a missing session, not an old gateway, and must keep the feature enabled for every other
    /// session in the process. Without this, "return Unsupported on any 404" would pass both.
    /// </summary>
    [Fact]
    public async Task Ensure_PatchReturnsSessionNotFound_ReturnsSessionGone_AndSupportRemainsTrue()
    {
        using var baseDir = new SandboxEnvTestSupport.TempWorkspaceBase();
        await using var registry = SandboxEnvTestSupport.CreateRegistry(baseDir.Path, out var captured);

        var session = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws"));
        captured.PatchEnvStatus = System.Net.HttpStatusCode.NotFound;
        captured.PatchEnvJson = """{"error":"session not found","error_code":"session_not_found"}""";

        var result = await registry.EnsureSessionEnvAsync(
            session.SessionId,
            new Dictionary<string, string> { ["A"] = "1" },
            "t1"
        );

        result.Should().Be(SandboxEnvApplyResult.SessionGone);
        registry.SessionEnvSupported.Should().BeTrue();
    }

    /// <summary>
    /// A PATCH the gateway applied whose caller never saw the answer, because the caller stopped waiting or the
    /// reply was lost: the registry cannot know the session now carries the new map, so it must stop believing the
    /// old one. Believed, the old map made a sibling whose desired map equals it diff to nothing, and the session
    /// went on carrying the abandoned map. The sibling now reads the env back and PATCHes it to its own map. The
    /// entry itself stays, under the last confirmed activation, so an edit-time reapply still finds the session.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ensure_PatchAppliedButNeverAnswered_MakesTheNextCallReadTheEnvBack(bool callerStopsWaiting)
    {
        using var baseDir = new SandboxEnvTestSupport.TempWorkspaceBase();
        var gateway = new ApplyingEnvGateway();
        await using var registry = CreateRegistry(baseDir.Path, gateway);
        var session = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws"));
        var shared = new Dictionary<string, string> { ["A"] = "1" };
        (await registry.EnsureSessionEnvAsync(session.SessionId, shared, "t1"))
            .Should()
            .Be(SandboxEnvApplyResult.Patched);
        var readsBefore = gateway.GetCalls;

        var gate = gateway.AbandonNextPatch(failReply: !callerStopsWaiting);
        using var cancel = new CancellationTokenSource();
        var edit = registry.EnsureSessionEnvAsync(
            session.SessionId,
            new Dictionary<string, string> { ["A"] = "2" },
            "t2",
            cancel.Token
        );
        await gateway.WaitForAbandonedPatchAsync();
        if (callerStopsWaiting)
        {
            await cancel.CancelAsync();
            await ((Func<Task>)(() => edit)).Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            (await ((Func<Task>)(() => edit)).Should().ThrowAsync<SandboxException>())
                .Which.Kind.Should()
                .Be(SandboxErrorKind.TransportTimeout);
        }

        gate.SetResult();
        gateway.Env.Should().Equal(new Dictionary<string, string> { ["A"] = "2" }, "the gateway applied the PATCH");
        // Between the two, the edit-time reapply readers still find the session, under the last confirmed thread.
        registry
            .TryGetLastActivatedThread(session.SessionId, out var between)
            .Should()
            .BeTrue("the entry stays, so an edit-time reapply still reaches this live session");
        between.Should().Be("t1", "the unanswered PATCH confirmed nothing, so the stamp is the last confirmed one");

        var sibling = await registry.EnsureSessionEnvAsync(session.SessionId, shared, "t1");

        sibling.Should().Be(SandboxEnvApplyResult.Patched, "the session carries the abandoned map, not the sibling's");
        gateway.GetCalls.Should().Be(readsBefore + 1, "the next call reads the session's env back before diffing");
        gateway.Env.Should().Equal(shared);
        registry.TryGetLastActivatedThread(session.SessionId, out var last).Should().BeTrue();
        last.Should().Be("t1");
    }

    /// <summary>
    /// After an unanswered PATCH the cached map may be one the session no longer carries, so the read before the
    /// diff is required. When that read fails, the reconcile fails too: falling back to the cached map, as a
    /// create-time seed does, would diff a sibling with the old map to nothing and leave the abandoned map in
    /// place. The entry stays as it was, so the next call reads the env back and corrects it.
    /// </summary>
    [Fact]
    public async Task Ensure_AfterAnUnansweredPatch_AFailedReadFailsTheReconcile_InsteadOfDiffingAgainstTheOldMap()
    {
        using var baseDir = new SandboxEnvTestSupport.TempWorkspaceBase();
        var gateway = new ApplyingEnvGateway();
        await using var registry = CreateRegistry(baseDir.Path, gateway);
        var session = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws"));
        var shared = new Dictionary<string, string> { ["A"] = "1" };
        _ = await registry.EnsureSessionEnvAsync(session.SessionId, shared, "t1");
        _ = gateway.AbandonNextPatch(failReply: true);
        var edit = () =>
            registry.EnsureSessionEnvAsync(session.SessionId, new Dictionary<string, string> { ["A"] = "2" }, "t2");
        _ = await edit.Should().ThrowAsync<SandboxException>();

        gateway.FailGets = true;
        var unread = () => registry.EnsureSessionEnvAsync(session.SessionId, shared, "t1");

        _ = await unread.Should().ThrowAsync<SandboxException>("the session's env could not be read back");
        gateway.Env.Should().Equal(new Dictionary<string, string> { ["A"] = "2" });

        gateway.FailGets = false;
        (await registry.EnsureSessionEnvAsync(session.SessionId, shared, "t1"))
            .Should()
            .Be(SandboxEnvApplyResult.Patched);
        gateway.Env.Should().Equal(shared);
    }

    /// <summary>
    /// THE F-003 REGRESSION. Sessions are shared per (workspace, app), so two conversations — or a turn
    /// overlapping a workspace edit — reconcile the SAME session id concurrently. The body is
    /// read-cache, diff, <c>await</c> PATCH, write-cache; interleaved, the second writer stores its
    /// result over the first's and the loser's map becomes <c>LastApplied</c>. That is not a stale
    /// timestamp that self-heals: the next diff is computed against a map the gateway never had, so it
    /// under- or over-patches until the session dies.
    /// <para>
    /// The assertion is that the reconciles were SERIALISED, which is the fix. Each handler holds itself
    /// open for a beat, and the two calls are dispatched on separate threads (the stub handler completes
    /// synchronously, so awaiting them in sequence on one thread could never overlap and would make this
    /// vacuous).
    /// </para>
    /// </summary>
    [Fact]
    public async Task Ensure_TwoConcurrentCallsForTheSameSession_AreSerialised()
    {
        using var baseDir = new SandboxEnvTestSupport.TempWorkspaceBase();
        await using var registry = SandboxEnvTestSupport.CreateRegistry(baseDir.Path, out var captured);

        var session = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws"));
        captured.EnvCallDelay = TimeSpan.FromMilliseconds(200);

        var first = Task.Run(() =>
            registry.EnsureSessionEnvAsync(session.SessionId, new Dictionary<string, string> { ["A"] = "1" }, "t1")
        );
        var second = Task.Run(() =>
            registry.EnsureSessionEnvAsync(session.SessionId, new Dictionary<string, string> { ["B"] = "2" }, "t2")
        );

        await Task.WhenAll(first, second);

        captured
            .MaxConcurrentEnvCalls.Should()
            .Be(1, "the read-diff-PATCH-write sequence for one session must not interleave");
    }

    /// <summary>
    /// What the gate is FOR, rather than the mutual exclusion that implements it: after two concurrent
    /// reconciles, the gateway map, the registry's cache and the activation stamp all agree on whichever
    /// call was admitted last. Asserted without fixing the order, because the claim holds for either.
    /// Interleaved, both calls diff against the same empty baseline, neither unsets the other's key, and
    /// the gateway ends up holding A and B while the stamp names only one of them.
    /// </summary>
    [Fact]
    public async Task Ensure_TwoConcurrentCallsForTheSameSession_ConvergeOnTheLastAdmittedMap()
    {
        using var baseDir = new SandboxEnvTestSupport.TempWorkspaceBase();
        await using var registry = SandboxEnvTestSupport.CreateRegistry(baseDir.Path, out var captured);
        captured.StatefulEnv = true;

        var session = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws"));
        captured.EnvCallDelay = TimeSpan.FromMilliseconds(200);
        var desiredByThread = new Dictionary<string, Dictionary<string, string>>
        {
            ["t1"] = new() { ["A"] = "1" },
            ["t2"] = new() { ["B"] = "2" },
        };

        await Task.WhenAll(
            desiredByThread.Select(kv =>
                Task.Run(() => registry.EnsureSessionEnvAsync(session.SessionId, kv.Value, kv.Key))
            )
        );

        registry.TryGetLastActivatedThread(session.SessionId, out var lastThread).Should().BeTrue();
        lastThread.Should().BeOneOf("t1", "t2");
        captured
            .GatewayEnvFor(session.SessionId)
            .Should()
            .Equal(desiredByThread[lastThread!], "the gateway must hold exactly the last admitted map");

        // The cache agrees with the gateway: the same map again diffs to nothing and sends nothing.
        captured.EnvCallDelay = TimeSpan.Zero;
        var patchesBefore = captured.PatchedSessionIds.Count;
        var again = await registry.EnsureSessionEnvAsync(session.SessionId, desiredByThread[lastThread!], "t3");
        again.Should().Be(SandboxEnvApplyResult.Unchanged);
        captured.PatchedSessionIds.Should().HaveCount(patchesBefore);
    }

    /// <summary>
    /// The no-unremovable-key guarantee rests on <c>LastApplied</c> being what the GATEWAY reported, not
    /// what create asked for. Here the gateway carries a key the create-time seed does not know about.
    /// Treating the seed as confirmed would diff {B} against {} and never unset A, which would then
    /// outlive every later edit for the life of the session.
    /// </summary>
    [Fact]
    public async Task Ensure_GatewayCarriesAKeyTheCreateSeedDoesNot_UnsetsIt()
    {
        using var baseDir = new SandboxEnvTestSupport.TempWorkspaceBase();
        await using var registry = SandboxEnvTestSupport.CreateRegistry(baseDir.Path, out var captured);
        captured.StatefulEnv = true;

        var session = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws"));
        captured.GatewayEnvFor(session.SessionId)["A"] = "1";

        var result = await registry.EnsureSessionEnvAsync(
            session.SessionId,
            new Dictionary<string, string> { ["B"] = "2" },
            "t1"
        );

        result.Should().Be(SandboxEnvApplyResult.Patched);
        captured.LastPatchBody!.Value.GetProperty("A").ValueKind.Should().Be(JsonValueKind.Null);
        captured.GatewayEnvFor(session.SessionId).Should().Equal(new Dictionary<string, string> { ["B"] = "2" });
    }

    /// <summary>
    /// The over-refusal bound on the test above: the per-session gate must not become a global one.
    /// Two DIFFERENT sessions reconciling at the same time are independent and must still overlap, or
    /// every conversation in the process would queue behind one slow gateway call.
    /// </summary>
    [Fact]
    public async Task Ensure_ConcurrentCallsForDifferentSessions_StillOverlap()
    {
        using var baseDir = new SandboxEnvTestSupport.TempWorkspaceBase();
        await using var registry = SandboxEnvTestSupport.CreateRegistry(baseDir.Path, out var captured);

        var a = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws-a"));
        var b = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws-b"));
        a.SessionId.Should().NotBe(b.SessionId);
        captured.EnvCallDelay = TimeSpan.FromMilliseconds(200);

        var first = Task.Run(() =>
            registry.EnsureSessionEnvAsync(a.SessionId, new Dictionary<string, string> { ["A"] = "1" }, "t1")
        );
        var second = Task.Run(() =>
            registry.EnsureSessionEnvAsync(b.SessionId, new Dictionary<string, string> { ["B"] = "2" }, "t2")
        );

        await Task.WhenAll(first, second);

        captured.MaxConcurrentEnvCalls.Should().Be(2, "distinct sessions must not contend");
    }

    /// <summary>As <see cref="SandboxEnvTestSupport.CreateRegistry"/>, over <paramref name="gateway"/>.</summary>
    private static SandboxSessionRegistry CreateRegistry(string workspaceBasePath, HttpMessageHandler gateway)
    {
        var options = new SandboxGatewayOptions
        {
            BaseUrl = "http://localhost:3000",
            WorkspaceBasePath = workspaceBasePath,
            Workspace = SandboxEnvTestSupport.DefaultLeaf,
        };
        return new SandboxSessionRegistry(
            new SandboxGatewayLifetime(
                options,
                NullLogger<SandboxGatewayLifetime>.Instance,
                new HttpClient(new SandboxEnvTestSupport.StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)))
            ),
            options,
            NullLogger<SandboxSessionRegistry>.Instance,
            new HttpClient(gateway),
            new AuthOptions(),
            new SessionSecretStore(
                Path.Combine(Path.GetTempPath(), "lmstreaming-test-secrets", Guid.NewGuid().ToString("N")),
                NullLogger<SessionSecretStore>.Instance
            )
        );
    }

    /// <summary>
    /// One session's env, kept the way a gateway keeps it: a PATCH applies its diff (null unsets) and both env routes
    /// answer with the resulting map. <see cref="AbandonNextPatch"/> makes the next PATCH apply, then never answer:
    /// it waits until its caller stops waiting, or fails its reply.
    /// </summary>
    private sealed class ApplyingEnvGateway : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _env = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _abandonedPatches = new(0);
        private TaskCompletionSource? _abandonGate;
        private bool _failReply;
        private int _getCalls;

        public int GetCalls => Volatile.Read(ref _getCalls);

        /// <summary>While set, GET .../env answers 500 instead of the map.</summary>
        public bool FailGets { get; set; }

        public Dictionary<string, string> Env
        {
            get
            {
                lock (_env)
                {
                    return new Dictionary<string, string>(_env, StringComparer.Ordinal);
                }
            }
        }

        /// <summary>The next PATCH applies, then waits on the returned gate for as long as its caller waits, or, with
        /// <paramref name="failReply"/>, fails its reply at once.</summary>
        public TaskCompletionSource AbandonNextPatch(bool failReply)
        {
            _failReply = failReply;
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _abandonGate, gate);
            return gate;
        }

        public async Task WaitForAbandonedPatchAsync() =>
            (await _abandonedPatches.WaitAsync(TimeSpan.FromSeconds(10)))
                .Should()
                .BeTrue("the PATCH to abandon was expected");

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith("/api/v1/sandboxes", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(
                        new SandboxEnvTestSupport.CreateSandboxResponseProbe(
                            SessionId: "sess-1",
                            ContainerId: "container-1",
                            Volumes: new SandboxEnvTestSupport.VolumesProbe(
                                new SandboxEnvTestSupport.WorkspaceVolumeProbe("/workspace", ReadOnly: false)
                            )
                        )
                    ),
                };
            }

            if (!path.EndsWith("/env", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (request.Method == HttpMethod.Get)
            {
                _ = Interlocked.Increment(ref _getCalls);
                return FailGets ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : EnvResponse();
            }

            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            lock (_env)
            {
                foreach (var entry in body.RootElement.EnumerateObject())
                {
                    if (entry.Value.ValueKind == JsonValueKind.Null)
                    {
                        _ = _env.Remove(entry.Name);
                    }
                    else
                    {
                        _env[entry.Name] = entry.Value.GetString()!;
                    }
                }
            }

            if (Interlocked.Exchange(ref _abandonGate, null) is { } gate)
            {
                _ = _abandonedPatches.Release();
                if (_failReply)
                {
                    // The SDK maps this to a transport failure: no answer reached the caller.
                    throw new HttpRequestException("The PATCH reply was lost.");
                }

                await gate.Task.WaitAsync(cancellationToken);
            }

            return EnvResponse();
        }

        private HttpResponseMessage EnvResponse()
        {
            string json;
            lock (_env)
            {
                json = JsonSerializer.Serialize(new { env = _env });
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }
    }
}

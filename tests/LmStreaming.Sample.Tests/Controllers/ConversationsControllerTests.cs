using System.Collections.Immutable;
using AchieveAi.LmDotnetTools.GithubCopilotProvider.Models;
using AchieveAi.LmDotnetTools.LmCore.Agents;
using AchieveAi.LmDotnetTools.LmCore.Core;
using AchieveAi.LmDotnetTools.LmCore.Identity;
using AchieveAi.LmDotnetTools.LmCore.Middleware;
using AchieveAi.LmDotnetTools.LmCore.Models;
using AchieveAi.LmDotnetTools.LmMultiTurn.ClientTools;
using AchieveAi.LmDotnetTools.LmMultiTurn.SubAgents;
using AchieveAi.LmDotnetTools.LmMultiTurn.Triggers;
using AchieveAi.LmDotnetTools.LmMultiTurn.UsageAccounting;
using AchieveAi.LmDotnetTools.LmTestUtils;
using LmStreaming.Sample.Identity;
using LmStreaming.Sample.Services;
using LmStreaming.Sample.Tests.Agents;
using LmStreaming.Sample.Tests.Services;
using LmStreaming.Sample.Tests.TestDoubles;
using Microsoft.Extensions.Configuration;

namespace LmStreaming.Sample.Tests.Controllers;

public class ConversationsControllerTests
{
    /// <summary>
    /// Builds a controller. <c>SwitchMode</c>/<c>SwitchProvider</c> tests don't touch
    /// workspace/provider-registry/status-resolver, so stand-ins suffice there; tests exercising
    /// <c>Provision</c>/<c>SendMessage</c>/<c>GetStatus</c> pass the real pieces they need. When
    /// <paramref name="store"/> also implements <see cref="IRunLedgerStore"/> (e.g. a real
    /// <see cref="InMemoryConversationStore"/>), the default status resolver is wired to it so a
    /// test can seed ledger/accepted-input state through the same <paramref name="store"/> instance
    /// it hands the controller.
    /// </summary>
    internal static ConversationsController CreateController(
        IConversationStore store,
        MultiTurnAgentPool pool,
        IChatModeStore modeStore,
        IWorkspaceStore? workspaceStore = null,
        ProviderRegistry? providerRegistry = null,
        ConversationStatusResolver? statusResolver = null,
        SandboxSessionRegistry? sandboxSessionRegistry = null,
        SandboxEnvApplier? envApplier = null,
        ConversationAuthorizer? authorizer = null,
        LmStreaming.Sample.Configuration.WorkflowPublicationOptions? workflowPublication = null
    )
    {
        return new ConversationsController(
            store,
            pool,
            modeStore,
            workspaceStore ?? Mock.Of<IWorkspaceStore>(),
            providerRegistry ?? new FakeProviderRegistry(defaultProviderId: "test", available: ["test"]).ToReal(),
            statusResolver
                ?? new ConversationStatusResolver(store, store as IRunLedgerStore ?? new InMemoryConversationStore()),
            TimeProvider.System,
            new WorkflowRunRegistry(),
            authorizer ?? TestAuthorizers.Disabled(),
            NullLogger<ConversationsController>.Instance,
            NullLogger<AgentHierarchyService>.Instance,
            new SubAgentScanCoverageCache(),
            new ConversationDescendantScanner(store, NullLogger<ConversationDescendantScanner>.Instance),
            // Named, not positional: the controller has more than one optional trailing parameter, so a
            // positional argument here silently binds to whichever one happens to come first.
            sandboxSessionRegistry: sandboxSessionRegistry,
            envApplier: envApplier,
            workflowPublication: workflowPublication
        );
    }

    /// <summary>Resolves any real system mode id (default mode, math-helper, etc.) — for tests that
    /// need mode resolution to just work without stubbing one specific mode id.</summary>
    internal static IChatModeStore ModeStoreResolvingSystemModes()
    {
        var modeStore = new Mock<IChatModeStore>();
        modeStore
            .Setup(m => m.GetModeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string modeId, CancellationToken _) => SystemChatModes.GetById(modeId));
        return modeStore.Object;
    }

    [Fact]
    public async Task List_UsesOptionalListingRowsWithoutFullMetadataReads()
    {
        var store = new Mock<IConversationStore>(MockBehavior.Strict);
        var listing = store.As<IConversationListingStore>();
        listing
            .Setup(s =>
                s.ListConversationRowsAsync(
                    It.Is<IReadOnlySet<string>>(keys =>
                        keys.SetEquals(
                            new[]
                            {
                                "title",
                                "preview",
                                MultiTurnAgentPool.ProviderPropertyKey,
                                MultiTurnAgentPool.WorkspacePropertyKey,
                                MultiTurnAgentPool.ModePropertyKey,
                                ConversationLineage.PropertyKey,
                                ConversationClientTools.PropertyKey,
                            }
                        )
                    ),
                    null,
                    30,
                    0,
                    It.IsAny<ConversationListOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync([
                new ConversationListingRow
                {
                    ThreadId = "canonical",
                    LastUpdated = 42,
                    Properties = new Dictionary<string, string?>
                    {
                        ["title"] = "Projected title",
                        ["preview"] = "Projected preview",
                        [ConversationLineage.PropertyKey] = """{"schema_version":1,"deleted_at":5}""",
                    },
                },
            ]);
        await using var pool = CreatePool();
        var controller = CreateController(store.Object, pool, ModeStoreResolvingSystemModes());
        var response = Assert.IsType<OkObjectResult>(await controller.List(includeDeleted: true));
        var row = Assert.IsType<List<ConversationSummary>>(response.Value).Single();
        row.ThreadId.Should().Be("canonical");
        row.Title.Should().Be("Projected title");
        row.Preview.Should().Be("Projected preview");
        row.Deleted.Should().BeTrue("the lineage is read off the projected listing row");
        row.CanShare.Should().BeTrue();
        listing.VerifyAll();
        store.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SwitchMode_ReturnsConflict_WhenRunIsInProgress()
    {
        await using var pool = CreatePool();
        var modeStore = new Mock<IChatModeStore>();
        modeStore
            .Setup(m => m.GetModeAsync("math-helper", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SystemChatModes.GetById("math-helper"));

        var threadId = "thread-conflict";
        var currentMode = SystemChatModes.GetById(SystemChatModes.DefaultModeId)!;
        var agent = (FakeMultiTurnAgent)pool.GetOrCreateAgent(threadId, currentMode);
        agent.CurrentRunId = "run-active";

        var controller = CreateController(Mock.Of<IConversationStore>(), pool, modeStore.Object);

        var result = await controller.SwitchMode(
            threadId,
            new SwitchModeRequest { ModeId = "math-helper" },
            CancellationToken.None
        );

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        conflict.StatusCode.Should().Be(409);

        var payload = JsonSerializer.Serialize(conflict.Value);
        payload.Should().Contain("mode_switch_while_streaming");
        payload.Should().Contain(threadId);

        pool.GetAgentMode(threadId)!.Id.Should().Be(SystemChatModes.DefaultModeId);
    }

    [Fact]
    public async Task SwitchMode_ReturnsOk_WhenRunIsIdle()
    {
        await using var pool = CreatePool();
        var modeStore = new Mock<IChatModeStore>();
        modeStore
            .Setup(m => m.GetModeAsync("math-helper", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SystemChatModes.GetById("math-helper"));

        var threadId = "thread-idle";
        var currentMode = SystemChatModes.GetById(SystemChatModes.DefaultModeId)!;
        _ = (FakeMultiTurnAgent)pool.GetOrCreateAgent(threadId, currentMode);

        var controller = CreateController(Mock.Of<IConversationStore>(), pool, modeStore.Object);

        var result = await controller.SwitchMode(
            threadId,
            new SwitchModeRequest { ModeId = "math-helper" },
            CancellationToken.None
        );

        var ok = Assert.IsType<OkObjectResult>(result);
        var payload = JsonSerializer.Serialize(ok.Value);
        payload.Should().Contain("\"modeId\":\"math-helper\"");
        // No Wait is armed on the FakeMultiTurnAgent (HasArmedWaitAsync degrades to false for a
        // non-loop agent), so a clean switch must carry no warning.
        Assert.IsType<SwitchModeResponse>(ok.Value).Warning.Should().BeNull();
        pool.GetAgentMode(threadId)!.Id.Should().Be("math-helper");
    }

    [Fact]
    public async Task SwitchMode_ReturnsOk_WhenRunStateIsStale()
    {
        await using var pool = CreatePool();
        var modeStore = new Mock<IChatModeStore>();
        modeStore
            .Setup(m => m.GetModeAsync("math-helper", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SystemChatModes.GetById("math-helper"));

        var threadId = "thread-stale";
        var currentMode = SystemChatModes.GetById(SystemChatModes.DefaultModeId)!;
        var agent = (FakeMultiTurnAgent)pool.GetOrCreateAgent(threadId, currentMode);
        agent.CurrentRunId = "run-stale";
        agent.IsRunning = false;

        var controller = CreateController(Mock.Of<IConversationStore>(), pool, modeStore.Object);

        var result = await controller.SwitchMode(
            threadId,
            new SwitchModeRequest { ModeId = "math-helper" },
            CancellationToken.None
        );

        result.Should().BeOfType<OkObjectResult>();
        pool.GetAgentMode(threadId)!.Id.Should().Be("math-helper");
    }

    [Fact]
    public async Task SwitchMode_ReturnsNotFound_WhenModeDoesNotExist()
    {
        await using var pool = CreatePool();
        var modeStore = new Mock<IChatModeStore>();
        modeStore
            .Setup(m => m.GetModeAsync("missing-mode", It.IsAny<CancellationToken>()))
            .ReturnsAsync((ChatMode?)null);

        var controller = CreateController(Mock.Of<IConversationStore>(), pool, modeStore.Object);

        var result = await controller.SwitchMode(
            "thread-404",
            new SwitchModeRequest { ModeId = "missing-mode" },
            CancellationToken.None
        );

        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        var payload = JsonSerializer.Serialize(notFound.Value);
        payload.Should().Contain("missing-mode");
    }

    [Fact]
    public async Task SwitchMode_ReturnsConflict_WhenAskUserQuestionIsPending()
    {
        // #4 (mode-switch hard-block guard): FakeMultiTurnAgent always degrades HasPendingAskUserQuestionAsync
        // to false, so this guard can only be proven true with a REAL MultiTurnAgentLoop parked on a
        // deferred AskUserQuestion — not the run-in-progress conflict above, which is a different guard.
        const string threadId = "thread-mode-pending-question";
        const string toolCallId = "tc_mode_switch";
        await using var pool = await CreatePoolWithParkedAskUserQuestionAsync(threadId, toolCallId);

        var modeStore = new Mock<IChatModeStore>();
        modeStore
            .Setup(m => m.GetModeAsync("math-helper", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SystemChatModes.GetById("math-helper"));

        var controller = CreateController(Mock.Of<IConversationStore>(), pool, modeStore.Object);

        var result = await controller.SwitchMode(
            threadId,
            new SwitchModeRequest { ModeId = "math-helper" },
            CancellationToken.None
        );

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        conflict.StatusCode.Should().Be(409);
        var payload = JsonSerializer.Serialize(conflict.Value);
        payload.Should().Contain("mode_switch_blocked_by_pending_ask_user_question");
        payload.Should().Contain(threadId);

        // No recreate happened — the agent (and its mode) is still pooled and the deferred call is
        // still pending, untouched by the blocked switch attempt.
        pool.GetAgentMode(threadId)!.Id.Should().Be(SystemChatModes.DefaultModeId);
        (await pool.HasPendingAskUserQuestionAsync(threadId)).Should().BeTrue();
    }

    [Fact]
    public async Task SwitchMode_ReturnsConflict_WhenDescendantAskUserQuestionIsPending()
    {
        // #246: the guard must also fire when the pending question belongs to a live DIRECT CHILD,
        // not the primary itself — recreating the primary on a mode switch disposes the whole
        // descendant tree, which would otherwise silently orphan the child's unanswered question.
        const string threadId = "thread-mode-descendant-pending-question";
        const string toolCallId = "tc_child_mode_switch";
        await using var pool = await CreatePoolWithParkedChildAskUserQuestionAsync(threadId, toolCallId);

        var modeStore = new Mock<IChatModeStore>();
        modeStore
            .Setup(m => m.GetModeAsync("math-helper", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SystemChatModes.GetById("math-helper"));

        var controller = CreateController(Mock.Of<IConversationStore>(), pool, modeStore.Object);

        var result = await controller.SwitchMode(
            threadId,
            new SwitchModeRequest { ModeId = "math-helper" },
            CancellationToken.None
        );

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        conflict.StatusCode.Should().Be(409);
        var payload2 = JsonSerializer.Serialize(conflict.Value);
        payload2.Should().Contain("mode_switch_blocked_by_pending_ask_user_question");
        payload2.Should().Contain(threadId);

        // No recreate happened — the primary (and its mode) is still pooled, so the child it owns
        // was never disposed out from under its still-pending question.
        pool.GetAgentMode(threadId)!.Id.Should().Be(SystemChatModes.DefaultModeId);
    }

    /// <summary>
    /// Issue #246 test-review finding: unlike <c>SwitchMode</c>/<c>SwitchProvider</c> (which hard-block
    /// on a pending <see cref="AskUserQuestionToolProvider"/> question via
    /// <c>HasPendingAskUserQuestionAsync</c>), <see cref="ConversationsController.Delete"/> has NO such
    /// guard — it unconditionally calls <c>MultiTurnAgentPool.RemoveAgentAsync</c>, which disposes the
    /// agent regardless of any deferred tool call awaiting an answer. This is intentional "delete-as-cancel"
    /// semantics: deleting a conversation implicitly abandons any pending question rather than blocking
    /// the delete or synthesizing a resolution on the client's behalf. This test locks in that existing
    /// behavior as a deliberate contract (not an oversight): a pending question must not prevent Delete
    /// from succeeding, and once deleted the agent is gone from the pool entirely — so a
    /// <c>client_tool_result</c> that later arrives for that <c>toolCallId</c> hits the disposed-agent
    /// <c>not_found</c> path added to <c>ChatWebSocketManager</c>, not a resolvable agent.
    /// </summary>
    [Fact]
    public async Task Delete_WithPendingAskUserQuestion_RemovesAgentUnconditionally_PreservingDeleteAsCancelSemantics()
    {
        const string threadId = "thread-delete-pending-question";
        const string toolCallId = "tc_delete_pending";
        var store = new InMemoryConversationStore();
        await using var pool = await CreatePoolWithParkedAskUserQuestionAsync(threadId, toolCallId);

        // Precondition: the question really is pending before Delete runs.
        (await pool.HasPendingAskUserQuestionAsync(threadId))
            .Should()
            .BeTrue();

        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.Delete(threadId, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();

        // Delete neither blocked on nor attempted to resolve the pending question — the agent (and its
        // deferred call) is simply gone.
        pool.TryGet(threadId, out _).Should().BeFalse();
        pool.GetAgentMode(threadId).Should().BeNull();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Delete_CallerCancellation_StopsBeforeCommitAndFinishesAfterAnEmptyRegistryCommits(
        bool callerCancels,
        bool hostHasRegistry
    )
    {
        const string threadId = "thread-delete-without-registry";
        var backing = new InMemoryConversationStore();
        var metadata = new ThreadMetadata { ThreadId = threadId, LastUpdated = 1 };
        var message = MessagePersistenceConverter.ToPersistedMessage(
            new TextMessage { Role = Role.User, Text = "Keep unless deleted" },
            threadId,
            "run-1"
        );
        await backing.SaveMetadataAsync(threadId, metadata);
        await backing.AppendMessagesAsync(threadId, [message]);
        var persisted = (await backing.LoadMessagesAsync(threadId)).Should().ContainSingle().Which;

        using var caller = new CancellationTokenSource();
        var store = new Mock<IConversationStore>(MockBehavior.Strict);
        store
            .Setup(s => s.LoadMetadataAsync(threadId, It.IsAny<CancellationToken>()))
            .Returns(
                async (string id, CancellationToken token) =>
                {
                    var loaded = await backing.LoadMetadataAsync(id, token);
                    if (callerCancels && !hostHasRegistry)
                    {
                        await caller.CancelAsync();
                    }

                    return loaded;
                }
            );
        store
            .Setup(s => s.ListThreadsAsync(int.MaxValue, 0, null, It.IsAny<CancellationToken>()))
            .Returns(
                async (int limit, int offset, ConversationListOptions? options, CancellationToken token) =>
                {
                    // With the registry configured, this lookup begins only after its delete has committed.
                    if (callerCancels && hostHasRegistry)
                    {
                        await caller.CancelAsync();
                    }

                    token.ThrowIfCancellationRequested();
                    return await backing.ListThreadsAsync(limit, offset, options, token);
                }
            );
        store
            .Setup(s => s.DeleteThreadAsync(threadId, It.IsAny<CancellationToken>()))
            .Returns((string id, CancellationToken token) => backing.DeleteThreadAsync(id, token));
        await using var pool = CreatePool();
        using var workspace = hostHasRegistry ? new SandboxEnvTestSupport.TempWorkspaceBase() : null;
        await using var registry = workspace is null
            ? null
            : SandboxEnvTestSupport.CreateRegistry(workspace.Path, out _);
        var controller = CreateController(
            store.Object,
            pool,
            ModeStoreResolvingSystemModes(),
            sandboxSessionRegistry: registry
        );

        if (callerCancels && !hostHasRegistry)
        {
            await FluentActions
                .Awaiting(() => controller.Delete(threadId, caller.Token))
                .Should()
                .ThrowAsync<OperationCanceledException>();
            store.Verify(s => s.DeleteThreadAsync(threadId, It.IsAny<CancellationToken>()), Times.Never);
            (await backing.LoadMetadataAsync(threadId)).Should().BeEquivalentTo(metadata);
            (await backing.LoadMessagesAsync(threadId))
                .Should()
                .ContainSingle()
                .Which.Should()
                .BeEquivalentTo(persisted);
        }
        else
        {
            (await controller.Delete(threadId, caller.Token)).Should().BeOfType<NoContentResult>();
            caller.IsCancellationRequested.Should().Be(callerCancels);
            store.Verify(s => s.ListThreadsAsync(int.MaxValue, 0, null, It.IsAny<CancellationToken>()), Times.Once);
            (await backing.LoadMetadataAsync(threadId)).Should().BeNull();
            (await backing.LoadMessagesAsync(threadId)).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task List_ExcludesSubAgentThreads_FromTheConversationSidebar()
    {
        // Sub-agent conversations use the reserved "subagent-{agentId}" thread id and are surfaced
        // only through the sub-agent panel; they must never leak into the primary conversation list.
        var store = new InMemoryConversationStore();
        await store.SaveMetadataAsync(
            "thread-normal",
            new ThreadMetadata
            {
                ThreadId = "thread-normal",
                LastUpdated = 2,
                Properties = ImmutableDictionary<string, object>.Empty,
            }
        );
        await store.SaveMetadataAsync(
            "subagent-abc123",
            new ThreadMetadata
            {
                ThreadId = "subagent-abc123",
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>.Empty,
            }
        );
        await store.SaveMetadataAsync(
            "workflow-wf1-thread-normal",
            new ThreadMetadata
            {
                ThreadId = "workflow-wf1-thread-normal",
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>.Empty,
            }
        );

        await using var pool = CreatePool();
        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.List() as OkObjectResult;
        result.Should().NotBeNull();
        var summaries = (result!.Value as IEnumerable<ConversationSummary>)!.ToList();

        summaries.Select(s => s.ThreadId).Should().Contain("thread-normal");
        summaries
            .Select(s => s.ThreadId)
            .Should()
            .NotContain(id =>
                id.StartsWith("subagent-", StringComparison.Ordinal)
                || id.StartsWith("workflow-", StringComparison.Ordinal)
            );
    }

    #region List Paging Tests

    /// <summary>Page size the sidebar asks for, and this controller's default.</summary>
    private const int SidebarPageSize = 30;

    /// <summary>
    /// The sidebar gets a FULL page of real conversations even when agent-owned threads outnumber
    /// the page - the regression the exclusion-after-paging bug produced.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The test directly above this one seeds three threads against a page of thirty, so it passed
    /// throughout the entire lifetime of the defect: with every row inside the page, filtering
    /// before or after paging gives the same answer. It is kept because it still pins the exclusion
    /// itself; what it cannot pin is WHERE the exclusion happens, which is the only thing that was
    /// ever wrong.
    /// </para>
    /// <para>
    /// This seed reproduces the live deployment's shape instead: every agent-owned row is NEWER than
    /// every real one, and there are twice as many of them as fit in a page. Because
    /// <c>LastUpdated</c> is bumped on every completed run and background sub-agent and workflow
    /// runs are constant, that is not a contrived ordering - it is what 302 threads, 256 of them
    /// agent-owned, actually looked like. Against a controller that takes the page first, the store
    /// hands back thirty <c>subagent-*</c> rows, the post-filter deletes all thirty, and the sidebar
    /// renders EMPTY while forty real conversations sit in the store unreachable.
    /// </para>
    /// <para>
    /// Both halves of the assertion matter. The count says the page was not silently shortened; the
    /// content says it was not filled by readmitting the rows the sidebar must never show.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task List_ReturnsAFullPageOfRealConversations_WhenAgentOwnedThreadsOutnumberThePage()
    {
        const int AgentOwnedCount = 60;
        const int RealCount = 40;

        var store = new InMemoryConversationStore();

        for (var i = 0; i < RealCount; i++)
        {
            var threadId = $"thread-{1_000 + i}-real{i:D2}";
            await store.SaveMetadataAsync(
                threadId,
                new ThreadMetadata
                {
                    ThreadId = threadId,
                    LastUpdated = 1_000 + i,
                    Properties = ImmutableDictionary<string, object>.Empty,
                }
            );
        }

        // Newer than every real conversation, and more numerous than one page.
        for (var i = 0; i < AgentOwnedCount; i++)
        {
            var threadId = $"subagent-agent{i:D2}";
            await store.SaveMetadataAsync(
                threadId,
                new ThreadMetadata
                {
                    ThreadId = threadId,
                    LastUpdated = 100_000 + i,
                    Properties = ImmutableDictionary<string, object>.Empty,
                }
            );
        }

        await using var pool = CreatePool();
        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.List(limit: SidebarPageSize) as OkObjectResult;
        result.Should().NotBeNull();
        var summaries = (result!.Value as IEnumerable<ConversationSummary>)!.ToList();

        summaries.Should().HaveCount(SidebarPageSize);
        summaries.Should().OnlyContain(s => !SubAgentSummary.IsAgentOwnedThreadId(s.ThreadId));
    }

    /// <summary>
    /// Paging past the first page keeps working with the exclusion active: the second page continues
    /// where the first stopped, and no conversation is returned twice or skipped.
    /// </summary>
    /// <remarks>
    /// The exclusion has to be applied by the STORE for this to hold. Applied to the returned page
    /// instead, an offset counts rows the caller never saw, so page 2 starts somewhere arbitrary -
    /// which is how "everything older silently vanished" happened without any page ever reporting
    /// itself short.
    /// </remarks>
    [Fact]
    public async Task List_PagesThroughRealConversationsWithoutGaps_WhenAgentOwnedThreadsAreInterleaved()
    {
        const int RealCount = 40;

        var store = new InMemoryConversationStore();

        for (var i = 0; i < RealCount; i++)
        {
            var threadId = $"thread-{1_000 + i}-real{i:D2}";
            await store.SaveMetadataAsync(
                threadId,
                new ThreadMetadata
                {
                    ThreadId = threadId,
                    LastUpdated = 10_000 - (i * 2),
                    Properties = ImmutableDictionary<string, object>.Empty,
                }
            );

            var agentThreadId = $"subagent-agent{i:D2}";
            await store.SaveMetadataAsync(
                agentThreadId,
                new ThreadMetadata
                {
                    ThreadId = agentThreadId,
                    LastUpdated = 10_000 - (i * 2) - 1,
                    Properties = ImmutableDictionary<string, object>.Empty,
                }
            );
        }

        await using var pool = CreatePool();
        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var first = await controller.List(limit: SidebarPageSize) as OkObjectResult;
        var second = await controller.List(limit: SidebarPageSize, offset: SidebarPageSize) as OkObjectResult;

        var page1 = (first!.Value as IEnumerable<ConversationSummary>)!.Select(s => s.ThreadId).ToList();
        var page2 = (second!.Value as IEnumerable<ConversationSummary>)!.Select(s => s.ThreadId).ToList();

        page1.Should().HaveCount(SidebarPageSize);
        page2.Should().HaveCount(RealCount - SidebarPageSize);

        var paged = page1.Concat(page2).ToList();
        paged.Should().OnlyHaveUniqueItems();
        paged.Should().Equal(Enumerable.Range(0, RealCount).Select(i => $"thread-{1_000 + i}-real{i:D2}"));
    }

    /// <summary>
    /// <c>sort=created</c> orders by creation time rather than by last use.
    /// </summary>
    /// <remarks>
    /// The seed makes the two orderings exact reverses of one another, because a seed in which they
    /// agreed would pass against a controller that accepted the parameter and then ignored it.
    /// </remarks>
    [Fact]
    public async Task List_OrdersByCreationTime_WhenSortIsCreated()
    {
        var store = new InMemoryConversationStore();
        await store.SaveMetadataAsync(
            "thread-1000-aaa",
            new ThreadMetadata
            {
                ThreadId = "thread-1000-aaa",
                LastUpdated = 9_000,
                Properties = ImmutableDictionary<string, object>.Empty,
            }
        );
        await store.SaveMetadataAsync(
            "thread-2000-bbb",
            new ThreadMetadata
            {
                ThreadId = "thread-2000-bbb",
                LastUpdated = 8_000,
                Properties = ImmutableDictionary<string, object>.Empty,
            }
        );
        await store.SaveMetadataAsync(
            "thread-3000-ccc",
            new ThreadMetadata
            {
                ThreadId = "thread-3000-ccc",
                LastUpdated = 7_000,
                Properties = ImmutableDictionary<string, object>.Empty,
            }
        );

        await using var pool = CreatePool();
        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var lastUsed = await controller.List() as OkObjectResult;
        var created = await controller.List(sort: "CREATED") as OkObjectResult;

        (lastUsed!.Value as IEnumerable<ConversationSummary>)!
            .Select(s => s.ThreadId)
            .Should()
            .Equal("thread-1000-aaa", "thread-2000-bbb", "thread-3000-ccc");
        (created!.Value as IEnumerable<ConversationSummary>)!
            .Select(s => s.ThreadId)
            .Should()
            .Equal("thread-3000-ccc", "thread-2000-bbb", "thread-1000-aaa");
    }

    /// <summary>
    /// An unrecognised <c>sort</c>, a negative offset, or an out-of-range limit is refused.
    /// </summary>
    /// <remarks>
    /// A silently ignored sort parameter is indistinguishable from a working one: a client that
    /// misspelled it would receive a perfectly plausible list, in the wrong order, forever, with
    /// nothing anywhere to notice. The same reasoning covers the paging bounds - a negative offset
    /// that quietly became zero would serve page 1 while the client believed it had gone backwards.
    /// </remarks>
    [Fact]
    public async Task List_AllowsOneThousandSummariesWithoutIncludingAgentOwnedThreads()
    {
        var store = new InMemoryConversationStore();
        for (var index = 0; index < 1001; index++)
        {
            var threadId = $"thread-{index:D4}";
            await store.SaveMetadataAsync(threadId, new ThreadMetadata { ThreadId = threadId, LastUpdated = index });
        }

        await store.SaveMetadataAsync(
            "subagent-newer",
            new ThreadMetadata { ThreadId = "subagent-newer", LastUpdated = 10_000 }
        );
        await using var pool = CreatePool();
        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var first = await controller.List(limit: 1000) as OkObjectResult;
        var second = await controller.List(limit: 1000, offset: 1000) as OkObjectResult;

        first.Should().NotBeNull();
        second.Should().NotBeNull();
        var page = ((IEnumerable<ConversationSummary>)first!.Value!).ToList();
        page.Should().HaveCount(1000);
        page.Should().OnlyContain(summary => !SubAgentSummary.IsAgentOwnedThreadId(summary.ThreadId));
        page.Select(summary => summary.ThreadId)
            .Concat(((IEnumerable<ConversationSummary>)second!.Value!).Select(summary => summary.ThreadId))
            .Should()
            .Equal(Enumerable.Range(0, 1001).Reverse().Select(index => $"thread-{index:D4}"));
    }

    [Theory]
    [InlineData(30, 0, "lastUsedish")]
    [InlineData(30, 0, "createdAt")]
    [InlineData(30, -1, null)]
    [InlineData(0, 0, null)]
    [InlineData(1001, 0, null)]
    public async Task List_ReturnsBadRequest_ForAnUnusableQuery(int limit, int offset, string? sort)
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.List(limit, offset, sort);

        result.Should().BeOfType<BadRequestObjectResult>();
    }

    /// <summary>
    /// The default page size is the one the client pages at, so an unparameterised call and an
    /// explicit <c>limit=30</c> return the same page.
    /// </summary>
    /// <remarks>
    /// Pinned against the seed that exceeds it, because a default of 50 and a default of 30 are
    /// indistinguishable on any store holding fewer than 31 conversations - which is every other
    /// listing test in this file.
    /// </remarks>
    [Fact]
    public async Task List_DefaultsToTheClientPageSize()
    {
        var store = new InMemoryConversationStore();
        for (var i = 0; i < 45; i++)
        {
            var threadId = $"thread-{1_000 + i}-real{i:D2}";
            await store.SaveMetadataAsync(
                threadId,
                new ThreadMetadata
                {
                    ThreadId = threadId,
                    LastUpdated = 1_000 + i,
                    Properties = ImmutableDictionary<string, object>.Empty,
                }
            );
        }

        await using var pool = CreatePool();
        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.List() as OkObjectResult;

        (result!.Value as IEnumerable<ConversationSummary>)!.Should().HaveCount(SidebarPageSize);
    }

    #endregion

    /// <summary>
    /// Every stored visibility reaches the wire as its NAME, and a row that predates the field reads
    /// as private - which is what <c>metadata.Visibility ?? Visibility.Private</c> already means
    /// everywhere the server decides with it, not a default invented for the client.
    /// </summary>
    /// <remarks>
    /// The name matters as much as the value: <see cref="Visibility"/> carries no
    /// <c>JsonStringEnumConverter</c>, so an enum put straight on the DTO would serialize as
    /// <c>0</c>/<c>1</c>/<c>2</c> and a client switching on <c>"shared"</c> would silently never
    /// match. Asserting the JSON kind is a string pins that.
    /// </remarks>
    [Theory]
    [InlineData(null, "private")]
    [InlineData(Visibility.Private, "private")]
    [InlineData(Visibility.Shared, "shared")]
    [InlineData(Visibility.TenantPublished, "tenant-published")]
    public async Task List_PutsEachStoredVisibilityOnTheWireAsItsName(Visibility? stored, string expected)
    {
        var store = new InMemoryConversationStore();
        await store.SaveMetadataAsync(
            "thread-visible",
            new ThreadMetadata
            {
                ThreadId = "thread-visible",
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>.Empty,
                Visibility = stored,
            }
        );

        await using var pool = CreatePool();
        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = Assert.IsType<OkObjectResult>(await controller.List());
        using var document = JsonDocument.Parse(
            JsonSerializer.Serialize(
                result.Value,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }
            )
        );

        var summary = document.RootElement.EnumerateArray().Single();
        var hasVisibility = summary.TryGetProperty("visibility", out var visibility);
        hasVisibility
            .Should()
            .BeTrue("the conversation listing is the only conversation-shaped document the client reads");
        visibility.ValueKind.Should().Be(JsonValueKind.String);
        visibility.GetString().Should().Be(expected);
    }

    [Fact]
    public async Task GetUsage_ReturnsPersistedAggregate_IncludingTotals()
    {
        var store = new InMemoryConversationStore();
        var ledger = new UsageLedger("usage-thread");
        ledger.UpsertAttempt(
            new UsageRecord
            {
                LogicalCallId = "a1",
                ProviderAttemptId = "a1",
                RootConversationId = "usage-thread",
                RequestedModel = "model-A",
                InputTokens = 100,
                OutputTokens = 40,
            }
        );
        await ConversationUsageProjection.SaveAsync(store, ledger.Snapshot());

        await using var pool = CreatePool();
        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.GetUsage("usage-thread");

        var ok = Assert.IsType<OkObjectResult>(result);
        var aggregate = Assert.IsType<ConversationUsageAggregate>(ok.Value);
        aggregate.TotalTokens.Should().Be(140);
        aggregate.PerModel.Should().ContainSingle(m => m.ModelId == "model-A");
    }

    [Fact]
    public async Task GetUsage_ReturnsNotFound_WhenNoUsageRecorded()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.GetUsage("no-usage-thread");

        Assert.IsType<NotFoundResult>(result);
    }

    internal static MultiTurnAgentPool CreatePool()
    {
        return new MultiTurnAgentPool(
            (threadId, _, _) => new MultiTurnAgentPool.AgentCreationResult(new FakeMultiTurnAgent(threadId)),
            NullLogger<MultiTurnAgentPool>.Instance
        );
    }

    private static MultiTurnAgentPool CreatePoolWithRegistry(
        FakeProviderRegistry registry,
        InMemoryConversationStore store
    )
    {
        return new MultiTurnAgentPool(
            context => new MultiTurnAgentPool.AgentCreationResult(new FakeMultiTurnAgent(context.ThreadId)),
            registry.ToReal(),
            store,
            NullLogger<MultiTurnAgentPool>.Instance
        );
    }

    /// <summary>
    /// Builds a pool-registered REAL <see cref="MultiTurnAgentLoop"/> (not <see cref="FakeMultiTurnAgent"/>,
    /// which always degrades <c>HasPendingAskUserQuestionAsync</c> to false) whose mock LLM emits a
    /// single <c>AskUserQuestion</c> tool call, parking a deferred placeholder and ending the run.
    /// Patterned on <c>ChatWebSocketManagerClientToolResultTests.CreatePoolWithParkedAskUserQuestionAsync</c>.
    /// </summary>
    internal static async Task<MultiTurnAgentPool> CreatePoolWithParkedAskUserQuestionAsync(
        string threadId,
        string toolCallId
    )
    {
        var toolCall = new ToolCallMessage
        {
            FunctionName = AskUserQuestionToolProvider.ToolName,
            FunctionArgs = JsonSerializer.Serialize(
                new
                {
                    context = "Need to know which color to use.",
                    questions = new[]
                    {
                        new
                        {
                            prompt = "Which color?",
                            options = new object[] { new { label = "Red" }, new { label = "Blue" } },
                        },
                    },
                }
            ),
            ToolCallId = toolCallId,
            Role = Role.Assistant,
        };

        var mockAgent = new Mock<IStreamingAgent>();
        mockAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns(() => Task.FromResult(ToAsyncEnumerable(toolCall)));

        var pool = new MultiTurnAgentPool(
            (tid, _, _) =>
                new MultiTurnAgentPool.AgentCreationResult(
                    new MultiTurnAgentLoop(
                        mockAgent.Object,
                        new FunctionRegistry(),
                        tid,
                        logger: NullLogger<MultiTurnAgentLoop>.Instance
                    )
                ),
            NullLogger<MultiTurnAgentPool>.Instance
        );

        var mode = SystemChatModes.GetById(SystemChatModes.DefaultModeId)!;
        var loop = (MultiTurnAgentLoop)pool.GetOrCreateAgent(threadId, mode);

        var userInput = new UserInput([new TextMessage { Text = "Which color should I use?", Role = Role.User }]);
        await foreach (var _ in loop.ExecuteRunAsync(userInput))
        {
            // drain until the run parks on the deferred AskUserQuestion
        }

        return pool;
    }

    /// <summary>
    /// Builds a pool-registered REAL <see cref="MultiTurnAgentLoop"/> primary whose own mock LLM never
    /// emits anything (no pending question of its own) but which spawns ONE background sub-agent
    /// child whose mock LLM emits a single <c>AskUserQuestion</c> tool call, parking the CHILD on a
    /// deferred placeholder. Proves the #246 guard walks into the live descendant tree rather than
    /// only checking the primary's own deferred calls.
    /// </summary>
    private static async Task<MultiTurnAgentPool> CreatePoolWithParkedChildAskUserQuestionAsync(
        string threadId,
        string toolCallId
    )
    {
        const string templateName = "asker";

        var childAskCall = new ToolCallMessage
        {
            FunctionName = AskUserQuestionToolProvider.ToolName,
            FunctionArgs = JsonSerializer.Serialize(
                new
                {
                    context = "Need to know which color to use.",
                    questions = new[]
                    {
                        new
                        {
                            prompt = "Which color?",
                            options = new object[] { new { label = "Red" }, new { label = "Blue" } },
                        },
                    },
                }
            ),
            ToolCallId = toolCallId,
            Role = Role.Assistant,
        };

        var childAgent = new Mock<IStreamingAgent>();
        childAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns(() => Task.FromResult(ToAsyncEnumerable(childAskCall)));

        var parentRunStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentAgent = new Mock<IStreamingAgent>();
        parentAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns(() =>
            {
                _ = parentRunStarted.TrySetResult();
                return Task.FromResult(ToAsyncEnumerable());
            });

        var subAgentOptions = new SubAgentOptions
        {
            Templates = new Dictionary<string, SubAgentTemplate>
            {
                [templateName] = new SubAgentTemplate
                {
                    Name = templateName,
                    SystemPrompt = "You ask the user a clarifying question.",
                    AgentFactory = () => childAgent.Object,
                },
            },
            MaxConcurrentSubAgents = 5,
        };

        var pool = new MultiTurnAgentPool(
            (tid, _, _) =>
                new MultiTurnAgentPool.AgentCreationResult(
                    new MultiTurnAgentLoop(
                        parentAgent.Object,
                        new FunctionRegistry(),
                        tid,
                        subAgentOptions: subAgentOptions,
                        logger: NullLogger<MultiTurnAgentLoop>.Instance
                    )
                ),
            NullLogger<MultiTurnAgentPool>.Instance
        );

        var mode = SystemChatModes.GetById(SystemChatModes.DefaultModeId)!;
        var loop = (MultiTurnAgentLoop)pool.GetOrCreateAgent(threadId, mode);

        var spawnJson = await loop.SubAgentManager!.SpawnAsync(
            templateName,
            "ask the user",
            name: "asker",
            runInBackground: true
        );
        using var doc = JsonDocument.Parse(spawnJson);
        var agentId = doc.RootElement.GetProperty("agent_id").GetString()!;

        // Longer than both 30 s waits below together, so a wait that never holds fails with its own
        // named timeout rather than as an anonymous cancellation of this token.
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        await WaitUntilChildAwaitingQuestionAsync(loop.SubAgentManager!, agentId, ct.Token);
        await Wait.UntilAsync(
            () => !pool.IsRunInProgress(threadId),
            "the parent notification turn settled before testing the pending-question guard",
            TimeSpan.FromSeconds(10),
            TimeSpan.FromMilliseconds(20),
            cancellationToken: ct.Token
        );

        // The parked background child also relays "[AwaitingAnswer]" to the primary, which starts a
        // short primary run. Wait for that run to start and finish, or SwitchMode can land inside it
        // and the run-in-progress guard answers before the pending-question guard under test.
        await parentRunStarted.Task.WaitAsync(ct.Token);
        await Wait.UntilAsync(
            () => !pool.GetRunStateInfo(threadId).IsInProgress,
            "the primary finished the run the child's [AwaitingAnswer] relay started",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(20),
            cancellationToken: ct.Token
        );

        return pool;
    }

    /// <summary>
    /// Waits for a spawned sub-agent to park on its own <c>AskUserQuestion</c> call. Since the
    /// <c>SubAgentManager</c> fix that keeps a parked AskUserQuestion non-terminal, <c>state.Completion</c>
    /// (what <see cref="SubAgentManager.ObserveCompletionAsync"/> awaits) is deliberately never resolved
    /// while parked — only the answer-triggered run performs the one true final completion. So tests that
    /// need the child parked (not finished) must instead poll the child loop's own deferred-call registry
    /// directly, mirroring the production-side <c>HasPendingAskUserQuestionAsync</c> check, rather than
    /// waiting on a completion that will never come.
    /// </summary>
    private static Task WaitUntilChildAwaitingQuestionAsync(
        SubAgentManager subAgentManager,
        string agentId,
        CancellationToken ct
    )
    {
        return Wait.UntilAsync(
            async () =>
                subAgentManager.TryGetAgent(agentId, out var childAgent)
                && childAgent is MultiTurnAgentLoop childLoop
                && (await childLoop.GetDeferredToolCallsAsync(ct)).Count > 0,
            $"the spawned child '{agentId}' parked on its own AskUserQuestion, i.e. registered a deferred tool call",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(20),
            cancellationToken: ct
        );
    }

    private static async IAsyncEnumerable<IMessage> ToAsyncEnumerable(params IMessage[] messages)
    {
        foreach (var msg in messages)
        {
            yield return msg;
            await Task.Yield();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetCapabilities_AdvertisesRootReasoningEffortWithoutOverstatingStoreIdempotency(
        bool supportsIdempotency
    )
    {
        await using var pool = CreatePool();
        IConversationStore store = supportsIdempotency
            ? new InMemoryConversationStore()
            : Mock.Of<IConversationStore>();
        var controller = CreateController(store, pool, Mock.Of<IChatModeStore>());

        var result = controller.GetCapabilities();

        var response = Assert.IsType<ConversationCapabilitiesResponse>(Assert.IsType<OkObjectResult>(result).Value);
        response.SchemaVersion.Should().Be(1);
        response.RootReasoningEffort.Should().BeTrue();
        response.SpawnSuppression.Should().BeTrue();
        response.ActionToolSuppression.Should().BeTrue();
        response.MessageIdempotency.Should().Be(supportsIdempotency);
        response.ModelFallbackSourceProviders.Should().BeEmpty();
        // No sandbox registry is wired into this controller, so nothing here could apply env to a
        // session. It used to report true regardless — a claim about the BUILD rather than about the
        // running gateway, which is what a client gates its env editors on. See
        // GetCapabilities_SandboxEnv_FollowsTheRegistrysObservedGatewaySupport below for the pair
        // that pins both answers.
        response.SandboxEnv.Should().BeFalse();
    }

    [Fact]
    public async Task GetCapabilities_ReportsResponsesPricingOnlyWhenBothGpt62EntriesAreConfigured()
    {
        await using var pool = CreatePool();
        var controller = CreateController(new InMemoryConversationStore(), pool, Mock.Of<IChatModeStore>());
        var pricing = new Mock<IPricingResolver>();
        var rate = new ModelPricing
        {
            ModelId = "gpt-6.2-sol",
            PromptPerMillion = 2m,
            CompletionPerMillion = 10m,
            ResponsesCacheWrite30mPerMillion = 2.5m,
            ResponsesCacheWrite12hPerMillion = 5m,
            UnobservedCacheWritesFromInputTokens = 1024,
        };
        pricing.Setup(r => r.Resolve("gpt-6.2-sol")).Returns(rate);
        ReadCapabilities(controller.GetCapabilities(pricing.Object)).ResponsesCacheWritePricing.Should().BeFalse();

        pricing.Setup(r => r.Resolve("gpt-6.2-astra")).Returns(rate with { ModelId = "gpt-6.2-astra" });
        ReadCapabilities(controller.GetCapabilities(pricing.Object)).ResponsesCacheWritePricing.Should().BeTrue();
    }

    [Fact]
    public async Task GetCapabilities_ReportsConfiguredSourcesWithAvailableTargets()
    {
        await using var pool = CreatePool();
        var registry = new ProviderRegistry(
            new FakeFileSystemProbe(),
            () => false,
            [
                new CopilotModelInfo(
                    "gpt-6.2-astra",
                    "GPT-6.2 Astra",
                    CopilotModelVendor.OpenAI,
                    CopilotModelTransport.Responses
                ),
            ],
            copilotTokenAvailable: () => true
        );
        var controller = CreateController(
            new InMemoryConversationStore(),
            pool,
            Mock.Of<IChatModeStore>(),
            providerRegistry: registry
        );
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["LmStreaming:ModelFallback:gpt-6.2-astra:0"] = "test",
                    ["LmStreaming:ModelFallback:gpt-6.2-sol:0"] = "unknown-provider",
                    ["LmStreaming:ModelFallback:gpt-6.2-luna:0"] = "test",
                }
            )
            .Build();

        var response = ReadCapabilities(controller.GetCapabilities(configuration: configuration));

        response.ModelFallbackSourceProviders.Should().Equal("gpt-6.2-astra", "gpt-6.2-luna");
    }

    /// <summary>
    /// <c>sandboxEnv</c> reports what the REGISTRY has observed about the live gateway, in both
    /// directions.
    /// <para>
    /// The registry trips its flag the first time the gateway answers that it has no session-env
    /// route (a pre-0.1.11 image). A client that trusted a hardcoded <c>true</c> would offer env
    /// editors on exactly that deployment and collect variables the gateway can never apply —
    /// silently, since nothing downstream fails.
    /// </para>
    /// </summary>
    [Fact]
    public async Task GetCapabilities_SandboxEnv_FollowsTheRegistrysObservedGatewaySupport()
    {
        await using var pool = CreatePool();
        using var baseDir = new SandboxEnvTestSupport.TempWorkspaceBase();
        await using var registry = SandboxEnvTestSupport.CreateRegistry(baseDir.Path, out var captured);

        var supported = CreateController(
            new InMemoryConversationStore(),
            pool,
            Mock.Of<IChatModeStore>(),
            sandboxSessionRegistry: registry
        );

        ReadCapabilities(supported.GetCapabilities())
            .SandboxEnv.Should()
            .BeTrue("nothing has yet contradicted the gateway supporting env");

        // Drive the registry into the unsupported state the same way a real pre-0.1.11 gateway does.
        var session = await registry.GetOrCreateSessionAsync(new WorkspaceRef("ws"));
        captured.PatchEnvStatus = System.Net.HttpStatusCode.NotFound;
        _ = await registry.EnsureSessionEnvAsync(
            session.SessionId,
            new Dictionary<string, string> { ["A"] = "1" },
            "t1"
        );
        registry.SessionEnvSupported.Should().BeFalse("guard: the arrangement must actually have tripped it");

        ReadCapabilities(supported.GetCapabilities())
            .SandboxEnv.Should()
            .BeFalse("the report must follow the gateway, not the build");
    }

    private static ConversationCapabilitiesResponse ReadCapabilities(IActionResult result) =>
        Assert.IsType<ConversationCapabilitiesResponse>(Assert.IsType<OkObjectResult>(result).Value);

    [Fact]
    public async Task SwitchProvider_ReturnsConflict_WhenRunIsInProgress()
    {
        await using var pool = CreatePool();
        var threadId = "thread-prov-conflict";
        var currentMode = SystemChatModes.GetById(SystemChatModes.DefaultModeId)!;
        var agent = (FakeMultiTurnAgent)pool.GetOrCreateAgent(threadId, currentMode);
        agent.CurrentRunId = "run-active";

        var controller = CreateController(Mock.Of<IConversationStore>(), pool, Mock.Of<IChatModeStore>());

        var result = await controller.SwitchProvider(
            threadId,
            new SwitchProviderRequest { ProviderId = "openai" },
            CancellationToken.None
        );

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        conflict.StatusCode.Should().Be(409);
        var payload = JsonSerializer.Serialize(conflict.Value);
        payload.Should().Contain("provider_switch_while_streaming");
        payload.Should().Contain(threadId);

        // No recreate happened — the agent (and its mode) is still pooled.
        pool.GetAgentMode(threadId)!.Id.Should().Be(SystemChatModes.DefaultModeId);
    }

    [Fact]
    public async Task SwitchProvider_ReturnsConflict_WhenAskUserQuestionIsPending()
    {
        // #4 (provider-switch hard-block guard), mirroring the SwitchMode test above: needs a REAL
        // MultiTurnAgentLoop parked on a deferred AskUserQuestion since FakeMultiTurnAgent always
        // degrades HasPendingAskUserQuestionAsync to false.
        const string threadId = "thread-prov-pending-question";
        const string toolCallId = "tc_provider_switch";
        await using var pool = await CreatePoolWithParkedAskUserQuestionAsync(threadId, toolCallId);

        var controller = CreateController(Mock.Of<IConversationStore>(), pool, Mock.Of<IChatModeStore>());

        var result = await controller.SwitchProvider(
            threadId,
            new SwitchProviderRequest { ProviderId = "openai" },
            CancellationToken.None
        );

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        conflict.StatusCode.Should().Be(409);
        var payload = JsonSerializer.Serialize(conflict.Value);
        payload.Should().Contain("provider_switch_blocked_by_pending_ask_user_question");
        payload.Should().Contain(threadId);

        // No recreate happened — the agent (and its mode) is still pooled and the deferred call is
        // still pending, untouched by the blocked switch attempt.
        pool.GetAgentMode(threadId)!.Id.Should().Be(SystemChatModes.DefaultModeId);
        (await pool.HasPendingAskUserQuestionAsync(threadId)).Should().BeTrue();
    }

    [Fact]
    public async Task SwitchProvider_ReturnsOk_AndPersistsProvider_WhenRunIsIdle()
    {
        var registry = new FakeProviderRegistry(defaultProviderId: "test", available: ["test", "openai"]);
        var store = new InMemoryConversationStore();
        await using var pool = CreatePoolWithRegistry(registry, store);

        var threadId = "thread-prov-idle";
        var currentMode = SystemChatModes.GetById(SystemChatModes.DefaultModeId)!;
        _ = (FakeMultiTurnAgent)
            pool.GetOrCreateAgent(
                threadId,
                currentMode,
                requestedProviderId: "test",
                requestResponseDumpFileName: null
            );

        var controller = CreateController(store, pool, Mock.Of<IChatModeStore>());

        var result = await controller.SwitchProvider(
            threadId,
            new SwitchProviderRequest { ProviderId = "openai" },
            CancellationToken.None
        );

        var ok = Assert.IsType<OkObjectResult>(result);
        JsonSerializer.Serialize(ok.Value).Should().Contain("\"providerId\":\"openai\"");
        // No armed Wait on the FakeMultiTurnAgent → the successful switch reports no warning.
        Assert.IsType<SwitchProviderResponse>(ok.Value).Warning.Should().BeNull();
        pool.GetEffectiveProviderId(threadId, null).Should().Be("openai"); // persisted overwrite
        pool.GetAgentMode(threadId)!.Id.Should().Be(SystemChatModes.DefaultModeId); // mode preserved
    }

    [Fact]
    public async Task SwitchProvider_Returns503_WhenProviderUnavailable()
    {
        // "openai" is NOT in the registry's available set → RecreateAgentWithProviderAsync throws
        // ProviderUnavailableException → the controller maps it to a clean 503.
        var registry = new FakeProviderRegistry(defaultProviderId: "test", available: ["test"]);
        var store = new InMemoryConversationStore();
        await using var pool = CreatePoolWithRegistry(registry, store);

        var threadId = "thread-prov-503";
        var currentMode = SystemChatModes.GetById(SystemChatModes.DefaultModeId)!;
        _ = (FakeMultiTurnAgent)
            pool.GetOrCreateAgent(
                threadId,
                currentMode,
                requestedProviderId: "test",
                requestResponseDumpFileName: null
            );

        var controller = CreateController(store, pool, Mock.Of<IChatModeStore>());

        var result = await controller.SwitchProvider(
            threadId,
            new SwitchProviderRequest { ProviderId = "openai" },
            CancellationToken.None
        );

        var obj = Assert.IsType<ObjectResult>(result);
        obj.StatusCode.Should().Be(503);
        var payload = JsonSerializer.Serialize(obj.Value);
        payload.Should().Contain("provider_unavailable");
        payload.Should().Contain("openai");
        pool.GetEffectiveProviderId(threadId, null).Should().Be("test"); // untouched
    }

    [Fact]
    public async Task SwitchProvider_ReturnsOk_WhenRunStateIsStale()
    {
        var registry = new FakeProviderRegistry(defaultProviderId: "test", available: ["test", "openai"]);
        var store = new InMemoryConversationStore();
        await using var pool = CreatePoolWithRegistry(registry, store);

        var threadId = "thread-prov-stale";
        var currentMode = SystemChatModes.GetById(SystemChatModes.DefaultModeId)!;
        var agent = (FakeMultiTurnAgent)
            pool.GetOrCreateAgent(
                threadId,
                currentMode,
                requestedProviderId: "test",
                requestResponseDumpFileName: null
            );
        agent.CurrentRunId = "run-stale";
        agent.IsRunning = false;

        var controller = CreateController(store, pool, Mock.Of<IChatModeStore>());

        var result = await controller.SwitchProvider(
            threadId,
            new SwitchProviderRequest { ProviderId = "openai" },
            CancellationToken.None
        );

        result.Should().BeOfType<OkObjectResult>();
        pool.GetEffectiveProviderId(threadId, null).Should().Be("openai");
    }

    [Fact]
    public async Task SwitchProvider_ReturnsOk_ViaPersistedModeFallback_WhenAgentNotPooled()
    {
        // The real-world switch-after-refresh path: the agent was evicted from the pool
        // (GetAgentMode == null), but the thread's mode was persisted. The controller must recover the
        // mode from metadata + the mode store and preserve it across the provider swap. This exercises
        // the fallback chain (metadata → mode store) that the live-agent tests never reach.
        var registry = new FakeProviderRegistry(defaultProviderId: "test", available: ["test", "openai"]);
        var store = new InMemoryConversationStore();
        await store.SaveMetadataAsync(
            "thread-prov-refresh",
            new ThreadMetadata
            {
                ThreadId = "thread-prov-refresh",
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>
                    .Empty.SetItem(MultiTurnAgentPool.ModePropertyKey, "math-helper")
                    .SetItem(MultiTurnAgentPool.ProviderPropertyKey, "test"),
            }
        );
        await using var pool = CreatePoolWithRegistry(registry, store);

        var modeStore = new Mock<IChatModeStore>();
        modeStore
            .Setup(m => m.GetModeAsync("math-helper", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SystemChatModes.GetById("math-helper"));

        // No live agent for this thread → forces the persisted-mode fallback chain in the controller.
        var controller = CreateController(store, pool, modeStore.Object);

        var result = await controller.SwitchProvider(
            "thread-prov-refresh",
            new SwitchProviderRequest { ProviderId = "openai" },
            CancellationToken.None
        );

        var ok = Assert.IsType<OkObjectResult>(result);
        JsonSerializer.Serialize(ok.Value).Should().Contain("\"providerId\":\"openai\"");
        // Provider switched AND the recovered mode was preserved on the recreated agent.
        pool.GetEffectiveProviderId("thread-prov-refresh", null).Should().Be("openai");
        pool.GetAgentMode("thread-prov-refresh")!.Id.Should().Be("math-helper");
    }

    [Fact]
    public async Task SwitchProvider_Returns500_WhenNoModeCanBeResolved()
    {
        // Agent evicted from the pool (GetAgentMode == null) AND the mode store resolves nothing —
        // neither a persisted mode nor the system default. The controller cannot preserve a mode across
        // the swap, so it answers a clean 500 rather than recreating the agent with an unknown mode.
        var registry = new FakeProviderRegistry(defaultProviderId: "test", available: ["test", "openai"]);
        var store = new InMemoryConversationStore();
        await using var pool = CreatePoolWithRegistry(registry, store);

        var modeStore = new Mock<IChatModeStore>();
        // GetById on an unknown id returns null (typed ChatMode?), so every resolution attempt fails.
        modeStore
            .Setup(m => m.GetModeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SystemChatModes.GetById("__no_such_mode__"));

        // No agent is created for this thread and no metadata is persisted → GetAgentMode is null and
        // the fallback chain resolves nothing.
        var controller = CreateController(store, pool, modeStore.Object);

        var result = await controller.SwitchProvider(
            "thread-prov-nomode",
            new SwitchProviderRequest { ProviderId = "openai" },
            CancellationToken.None
        );

        var obj = Assert.IsType<ObjectResult>(result);
        obj.StatusCode.Should().Be(500);
        JsonSerializer.Serialize(obj.Value).Should().Contain("Could not resolve the conversation");
        // The failed switch left the thread's persisted provider untouched.
        pool.GetEffectiveProviderId("thread-prov-nomode", null).Should().Be("test");
    }

    private static Workspace TestWorkspace(string id) =>
        new()
        {
            Id = id,
            Name = id,
            DirectoryRelPath = id,
        };

    [Fact]
    public async Task Provision_ReturnsOk_AndPersistsMetadata()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var workspaceStore = new Mock<IWorkspaceStore>();
        workspaceStore
            .Setup(w => w.GetAsync("ws-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestWorkspace("ws-1"));
        var registry = new FakeProviderRegistry(defaultProviderId: "test", available: ["test"]).ToReal();

        var controller = CreateController(
            store,
            pool,
            ModeStoreResolvingSystemModes(),
            workspaceStore: workspaceStore.Object,
            providerRegistry: registry
        );

        var result = await controller.Provision(
            new ProvisionConversationRequest
            {
                WorkspaceId = "ws-1",
                ProviderId = "test",
                ModeId = SystemChatModes.DefaultModeId,
                ReasoningEffort = "xhigh",
            },
            CancellationToken.None
        );

        var ok = Assert.IsType<OkObjectResult>(result);
        var response = Assert.IsType<ProvisionConversationResponse>(ok.Value);
        response.ThreadId.Should().StartWith("thread-");
        response.ReasoningEffortAccepted.Should().BeTrue();

        var metadata = await store.LoadMetadataAsync(response.ThreadId, CancellationToken.None);
        metadata.Should().NotBeNull();
        metadata!.Properties![MultiTurnAgentPool.ProviderPropertyKey].Should().Be("test");
        metadata.Properties[MultiTurnAgentPool.WorkspacePropertyKey].Should().Be("ws-1");
        metadata.Properties[MultiTurnAgentPool.ModePropertyKey].Should().Be(SystemChatModes.DefaultModeId);
        metadata.Properties[ConversationRootReasoningEffort.PropertyKey].Should().Be("xhigh");
    }

    [Theory]
    [InlineData(".worktrees/Nova-0", ".worktrees/Nova-0")]
    [InlineData("./.worktrees//Nova-1/", ".worktrees/Nova-1")]
    [InlineData(".", ".")]
    [InlineData(null, null)]
    public async Task Provision_PersistsNormalizedConversationCwdWithoutChangingWorkspace(string? cwd, string? expected)
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var workspaces = new Mock<IWorkspaceStore>();
        workspaces.Setup(w => w.GetAsync("ws-1", It.IsAny<CancellationToken>())).ReturnsAsync(TestWorkspace("ws-1"));
        // An explicit working directory needs a sandbox mode and a host sandbox registry.
        using var workspace = new SandboxEnvTestSupport.TempWorkspaceBase();
        await using var registry = SandboxEnvTestSupport.CreateRegistry(workspace.Path, out _);
        var controller = CreateController(
            store,
            pool,
            ModeStoreResolvingSystemModes(),
            workspaceStore: workspaces.Object,
            providerRegistry: new FakeProviderRegistry(defaultProviderId: "test", available: ["test"]).ToReal(),
            sandboxSessionRegistry: registry
        );
        var result = await controller.Provision(
            new ProvisionConversationRequest
            {
                WorkspaceId = "ws-1",
                ProviderId = "test",
                ModeId = SystemChatModes.WorkspaceAgentModeId,
                WorkingDirectoryRelPath = cwd,
            },
            default
        );
        var response = Assert.IsType<ProvisionConversationResponse>(Assert.IsType<OkObjectResult>(result).Value);
        (await ConversationWorkingDirectory.ReadAsync(store, response.ThreadId)).Should().Be(expected);
        (await store.LoadMetadataAsync(response.ThreadId, default))!
            .Properties![MultiTurnAgentPool.WorkspacePropertyKey]
            .Should()
            .Be("ws-1");
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("/absolute")]
    [InlineData("C:/outside")]
    [InlineData(".worktrees\\Nova-0")]
    public async Task Provision_RejectsUnsafeConversationCwd(string cwd)
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var workspaces = new Mock<IWorkspaceStore>();
        workspaces.Setup(w => w.GetAsync("ws-1", It.IsAny<CancellationToken>())).ReturnsAsync(TestWorkspace("ws-1"));
        var controller = CreateController(
            store,
            pool,
            ModeStoreResolvingSystemModes(),
            workspaceStore: workspaces.Object,
            providerRegistry: new FakeProviderRegistry(defaultProviderId: "test", available: ["test"]).ToReal()
        );
        var result = await controller.Provision(
            new ProvisionConversationRequest
            {
                WorkspaceId = "ws-1",
                ProviderId = "test",
                ModeId = SystemChatModes.DefaultModeId,
                WorkingDirectoryRelPath = cwd,
            },
            default
        );
        var bad = Assert.IsType<BadRequestObjectResult>(result);
        System.Text.Json.JsonSerializer.Serialize(bad.Value).Should().Contain("working_directory_invalid");
    }

    [Fact]
    public async Task Provision_PersistsAndAcknowledgesExplicitEmptyReasoningEffort()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var workspaceStore = new Mock<IWorkspaceStore>();
        workspaceStore
            .Setup(w => w.GetAsync("ws-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestWorkspace("ws-1"));
        var registry = new FakeProviderRegistry(defaultProviderId: "test", available: ["test"]).ToReal();
        var controller = CreateController(
            store,
            pool,
            ModeStoreResolvingSystemModes(),
            workspaceStore: workspaceStore.Object,
            providerRegistry: registry
        );

        var result = await controller.Provision(
            new ProvisionConversationRequest
            {
                WorkspaceId = "ws-1",
                ProviderId = "test",
                ModeId = SystemChatModes.DefaultModeId,
                ReasoningEffort = string.Empty,
            },
            CancellationToken.None
        );

        var response = Assert.IsType<ProvisionConversationResponse>(Assert.IsType<OkObjectResult>(result).Value);
        response.ReasoningEffortAccepted.Should().BeTrue();
        var metadata = await store.LoadMetadataAsync(response.ThreadId, CancellationToken.None);
        metadata!.Properties.Should().ContainKey(ConversationRootReasoningEffort.PropertyKey);
        metadata.Properties![ConversationRootReasoningEffort.PropertyKey].Should().Be(string.Empty);
    }

    [Theory]
    [InlineData("turbo")]
    [InlineData("2")]
    [InlineData("Low,High")]
    public async Task Provision_ReturnsBadRequest_AndDoesNotPersistUnsupportedReasoningEffort(string effort)
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var workspaceStore = new Mock<IWorkspaceStore>();
        workspaceStore
            .Setup(w => w.GetAsync("ws-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestWorkspace("ws-1"));
        var registry = new FakeProviderRegistry(defaultProviderId: "test", available: ["test"]).ToReal();
        var controller = CreateController(
            store,
            pool,
            ModeStoreResolvingSystemModes(),
            workspaceStore: workspaceStore.Object,
            providerRegistry: registry
        );

        var result = await controller.Provision(
            new ProvisionConversationRequest
            {
                WorkspaceId = "ws-1",
                ProviderId = "test",
                ModeId = SystemChatModes.DefaultModeId,
                ReasoningEffort = effort,
            },
            CancellationToken.None
        );

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        JsonSerializer.Serialize(badRequest.Value).Should().Contain("reasoning_effort_invalid");
        (await store.ListThreadsAsync(ct: CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task Provision_PersistsTheCallerInstructions_AndTheAgentBuildReadsThemBack()
    {
        // The link that did not exist. The daemon's whole review methodology, output contract and
        // sub-agent-dispatch protocol ride this one property, and for the entire life of the field it was
        // stored at provision and read by nothing — so every S2S review ran under the bare mode prompt.
        // The assertion deliberately goes through ReadAppendixAsync, the same call the agent build makes,
        // because asserting only that the property was STORED is what passed all along.
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var workspaceStore = new Mock<IWorkspaceStore>();
        workspaceStore
            .Setup(w => w.GetAsync("ws-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestWorkspace("ws-1"));
        var registry = new FakeProviderRegistry(defaultProviderId: "test", available: ["test"]).ToReal();

        var controller = CreateController(
            store,
            pool,
            ModeStoreResolvingSystemModes(),
            workspaceStore: workspaceStore.Object,
            providerRegistry: registry
        );

        var result = await controller.Provision(
            new ProvisionConversationRequest
            {
                WorkspaceId = "ws-1",
                ProviderId = "test",
                ModeId = SystemChatModes.DefaultModeId,
                SystemPromptAppendix = "REVIEW METHODOLOGY",
            },
            CancellationToken.None
        );

        var threadId = Assert
            .IsType<ProvisionConversationResponse>(Assert.IsType<OkObjectResult>(result).Value)
            .ThreadId;

        var readBack = await SystemPromptAugmenter.ReadAppendixAsync(store, threadId, CancellationToken.None);
        readBack.Should().Be("REVIEW METHODOLOGY");

        // And it must land LAST, after the mode prompt — recency is the whole reason the augmenter appends
        // rather than prepends, and a caller's task instructions losing to the generic mode prompt is the
        // failure this is guarding. Asserted through ComposeAsync because that is the single call the agent
        // factory makes; testing read and append separately would leave the join untested, and the join is
        // what was missing.
        var composed = await SystemPromptAugmenter.ComposeAsync(
            store,
            threadId,
            "MODE PROMPT",
            ct: CancellationToken.None
        );
        composed.Should().Be("MODE PROMPT\n\nREVIEW METHODOLOGY");
    }

    [Fact]
    public async Task ComposedPrompt_PutsTheCallerInstructionsAfterEveryHostBuiltSection()
    {
        // Ordering is a property here, not a detail. The caller's instructions must come LAST — after the
        // mode prompt, the workspace-path suffix and the discovered CLAUDE.md/AGENTS.md block — because
        // recency is what gives a headless caller's task its pull against a generic mode prompt that is
        // trying to be a chat agent. An ordering claim nobody asserts is how the previous one of these went
        // wrong, so this pins the sequence rather than just the presence.
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var workspaceStore = new Mock<IWorkspaceStore>();
        workspaceStore
            .Setup(w => w.GetAsync("ws-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestWorkspace("ws-1"));
        var registry = new FakeProviderRegistry(defaultProviderId: "test", available: ["test"]).ToReal();

        var controller = CreateController(
            store,
            pool,
            ModeStoreResolvingSystemModes(),
            workspaceStore: workspaceStore.Object,
            providerRegistry: registry
        );

        var result = await controller.Provision(
            new ProvisionConversationRequest
            {
                WorkspaceId = "ws-1",
                ProviderId = "test",
                ModeId = SystemChatModes.DefaultModeId,
                SystemPromptAppendix = "CALLER-INSTRUCTIONS",
            },
            CancellationToken.None
        );

        var threadId = Assert
            .IsType<ProvisionConversationResponse>(Assert.IsType<OkObjectResult>(result).Value)
            .ThreadId;

        // The prompt as the host has it by the time the loop is built: mode, then workspace suffix, then
        // the discovered-context block. ComposeAsync receives exactly this and may only append.
        const string HostBuilt = "MODE-PROMPT\n\nWORKSPACE-SUFFIX\n\nDISCOVERED-CONTEXT";
        var composed = await SystemPromptAugmenter.ComposeAsync(store, threadId, HostBuilt, ct: CancellationToken.None);

        composed.Should().StartWith(HostBuilt, "the host-built prompt must survive intact, not be replaced");
        composed.Should().EndWith("CALLER-INSTRUCTIONS", "the caller's task has to be the last thing read");
        composed
            .IndexOf("CALLER-INSTRUCTIONS", StringComparison.Ordinal)
            .Should()
            .BeGreaterThan(
                composed.IndexOf("DISCOVERED-CONTEXT", StringComparison.Ordinal),
                "the appendix goes after the discovered CLAUDE.md/AGENTS.md block, not before it"
            );
    }

    [Fact]
    public async Task Provision_WithoutCallerInstructions_LeavesTheModePromptAlone()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var workspaceStore = new Mock<IWorkspaceStore>();
        workspaceStore
            .Setup(w => w.GetAsync("ws-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestWorkspace("ws-1"));
        var registry = new FakeProviderRegistry(defaultProviderId: "test", available: ["test"]).ToReal();

        var controller = CreateController(
            store,
            pool,
            ModeStoreResolvingSystemModes(),
            workspaceStore: workspaceStore.Object,
            providerRegistry: registry
        );

        var result = await controller.Provision(
            new ProvisionConversationRequest
            {
                WorkspaceId = "ws-1",
                ProviderId = "test",
                ModeId = SystemChatModes.DefaultModeId,
            },
            CancellationToken.None
        );

        var threadId = Assert
            .IsType<ProvisionConversationResponse>(Assert.IsType<OkObjectResult>(result).Value)
            .ThreadId;

        var readBack = await SystemPromptAugmenter.ReadAppendixAsync(store, threadId, CancellationToken.None);
        readBack.Should().BeNull("every UI-created chat provisions without instructions");
        var composed = await SystemPromptAugmenter.ComposeAsync(
            store,
            threadId,
            "MODE PROMPT",
            ct: CancellationToken.None
        );
        composed.Should().Be("MODE PROMPT");
    }

    /// <summary>
    ///     A provisioned thread id must carry a parseable creation timestamp, so the <c>created</c>
    ///     ordering has an immutable key for every conversation the app makes.
    /// </summary>
    /// <remarks>
    ///     The assertion is deliberately made AFTER moving <see cref="ThreadMetadata.LastUpdated"/>,
    ///     because <see cref="ConversationListOptions.CreationTimestampOf"/> falls back to that field
    ///     for an id it cannot parse. Asserting against a freshly provisioned row would pass either
    ///     way - at provisioning time the fallback and the real creation instant are the same value,
    ///     which is exactly the coincidence that let a bare <c>thread-{guid:N}</c> ship unnoticed.
    ///     Bumping LastUpdated separates them: a parseable id keeps reporting the creation instant,
    ///     an unparseable one now reports the bumped value and fails here.
    /// </remarks>
    [Fact]
    public async Task Provision_MintsThreadId_CarryingAnImmutableCreationTimestamp()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var workspaceStore = new Mock<IWorkspaceStore>();
        workspaceStore
            .Setup(w => w.GetAsync("ws-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestWorkspace("ws-1"));
        var registry = new FakeProviderRegistry(defaultProviderId: "test", available: ["test"]).ToReal();

        var controller = CreateController(
            store,
            pool,
            ModeStoreResolvingSystemModes(),
            workspaceStore: workspaceStore.Object,
            providerRegistry: registry
        );

        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var result = await controller.Provision(
            new ProvisionConversationRequest
            {
                WorkspaceId = "ws-1",
                ProviderId = "test",
                ModeId = SystemChatModes.DefaultModeId,
            },
            CancellationToken.None
        );
        var after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var ok = Assert.IsType<OkObjectResult>(result);
        var threadId = Assert.IsType<ProvisionConversationResponse>(ok.Value).ThreadId;

        // A run completes much later and bumps LastUpdated. Creation order must not move with it.
        const long BumpedLastUpdated = 4_102_444_800_000; // 2100-01-01, far past any real "now".
        await store.UpdateMetadataAsync(
            threadId,
            existing => existing! with { LastUpdated = BumpedLastUpdated },
            CancellationToken.None
        );

        var metadata = await store.LoadMetadataAsync(threadId, CancellationToken.None);
        var createdAt = ConversationListOptions.CreationTimestampOf(metadata!);

        createdAt
            .Should()
            .NotBe(
                BumpedLastUpdated,
                "an id without a parseable timestamp falls back to LastUpdated, which is the mutable key "
                    + "the created sort exists to avoid"
            );
        createdAt.Should().BeInRange(before, after, "the id must encode the instant the conversation was provisioned");
    }

    [Fact]
    public async Task Provision_PersistsTheSubAgentModel_AndTheAgentBuildReadsItBack()
    {
        // The round trip is the point. Asserting only that the property was STORED would pass even if
        // nothing ever read it back — which is precisely the state this knob and its sibling
        // SystemPromptAppendix were both in: accepted at provision, driving nothing. So the assertion goes
        // through ConversationSubAgentModel.ReadAsync, the same call the agent build makes.
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var workspaceStore = new Mock<IWorkspaceStore>();
        workspaceStore
            .Setup(w => w.GetAsync("ws-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestWorkspace("ws-1"));
        var registry = new FakeProviderRegistry(defaultProviderId: "test", available: ["test"]).ToReal();

        var controller = CreateController(
            store,
            pool,
            ModeStoreResolvingSystemModes(),
            workspaceStore: workspaceStore.Object,
            providerRegistry: registry
        );

        var result = await controller.Provision(
            new ProvisionConversationRequest
            {
                WorkspaceId = "ws-1",
                ProviderId = "test",
                ModeId = SystemChatModes.DefaultModeId,
                SubAgentModelId = "gpt-5.6-sol",
            },
            CancellationToken.None
        );

        var threadId = Assert
            .IsType<ProvisionConversationResponse>(Assert.IsType<OkObjectResult>(result).Value)
            .ThreadId;

        var readBack = await ConversationSubAgentModel.ReadAsync(store, threadId, CancellationToken.None);
        readBack
            .Should()
            .Be("gpt-5.6-sol", "the model the caller configured at provision must be the one the agent build resolves");
    }

    [Fact]
    public async Task Provision_WithoutASubAgentModel_LeavesEveryChildOnTheInheritedModel()
    {
        // The default path, and the one that must stay unchanged: every conversation the UI creates, and
        // every conversation provisioned before this field existed, reads back as "no conversation
        // default" rather than as a blank model id.
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var workspaceStore = new Mock<IWorkspaceStore>();
        workspaceStore
            .Setup(w => w.GetAsync("ws-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestWorkspace("ws-1"));
        var registry = new FakeProviderRegistry(defaultProviderId: "test", available: ["test"]).ToReal();

        var controller = CreateController(
            store,
            pool,
            ModeStoreResolvingSystemModes(),
            workspaceStore: workspaceStore.Object,
            providerRegistry: registry
        );

        var result = await controller.Provision(
            new ProvisionConversationRequest
            {
                WorkspaceId = "ws-1",
                ProviderId = "test",
                ModeId = SystemChatModes.DefaultModeId,
            },
            CancellationToken.None
        );

        var threadId = Assert
            .IsType<ProvisionConversationResponse>(Assert.IsType<OkObjectResult>(result).Value)
            .ThreadId;

        var readBack = await ConversationSubAgentModel.ReadAsync(store, threadId, CancellationToken.None);
        readBack.Should().BeNull();
        (await ConversationClientTools.ReadDisabledAsync(store, threadId, CancellationToken.None))
            .Should()
            .BeFalse("a UI or legacy conversation keeps its client tools");
    }

    [Fact]
    public async Task Provision_WithDisableClientTools_IsReadBackByTheAgentBuild()
    {
        // Same round trip as the sub-agent model: the assertion goes through the reader the agent build
        // calls, so a flag stored and never read fails here.
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var workspaceStore = new Mock<IWorkspaceStore>();
        workspaceStore
            .Setup(w => w.GetAsync("ws-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestWorkspace("ws-1"));
        var registry = new FakeProviderRegistry(defaultProviderId: "test", available: ["test"]).ToReal();

        var controller = CreateController(
            store,
            pool,
            ModeStoreResolvingSystemModes(),
            workspaceStore: workspaceStore.Object,
            providerRegistry: registry
        );

        var result = await controller.Provision(
            new ProvisionConversationRequest
            {
                WorkspaceId = "ws-1",
                ProviderId = "test",
                ModeId = SystemChatModes.DefaultModeId,
                DisableClientTools = true,
            },
            CancellationToken.None
        );

        var threadId = Assert
            .IsType<ProvisionConversationResponse>(Assert.IsType<OkObjectResult>(result).Value)
            .ThreadId;

        (await ConversationClientTools.ReadDisabledAsync(store, threadId, CancellationToken.None)).Should().BeTrue();
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task Provision_ReadOnlyEgress_IsStoredAndAcknowledged_OnlyForASandboxedThread(
        bool readOnlyEgress,
        bool sandboxMode,
        bool hostHasRegistry
    )
    {
        // The ack is the caller's only proof the host will enforce the flag, so a host that cannot give the
        // thread a sandbox must refuse it rather than store a bit nothing enforces.
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        using var baseDir = new SandboxEnvTestSupport.TempWorkspaceBase();
        await using var sandbox = SandboxEnvTestSupport.CreateRegistry(baseDir.Path, out _);
        var workspaceStore = new Mock<IWorkspaceStore>();
        workspaceStore
            .Setup(w => w.GetAsync("ws-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestWorkspace("ws-1"));
        var controller = CreateController(
            store,
            pool,
            ModeStoreResolvingSystemModes(),
            workspaceStore: workspaceStore.Object,
            providerRegistry: new FakeProviderRegistry(defaultProviderId: "test", available: ["test"]).ToReal(),
            sandboxSessionRegistry: hostHasRegistry ? sandbox : null
        );

        var result = await controller.Provision(
            new ProvisionConversationRequest
            {
                WorkspaceId = "ws-1",
                ProviderId = "test",
                ModeId = sandboxMode ? SystemChatModes.WorkspaceAgentModeId : SystemChatModes.DefaultModeId,
                ReadOnlyEgress = readOnlyEgress,
            },
            CancellationToken.None
        );

        if (readOnlyEgress && !(sandboxMode && hostHasRegistry))
        {
            Assert
                .IsType<BadRequestObjectResult>(result)
                .Value.Should()
                .BeEquivalentTo(new { code = "read_only_egress_unsupported" });
            return;
        }

        var response = Assert.IsType<ProvisionConversationResponse>(Assert.IsType<OkObjectResult>(result).Value);
        response.ReadOnlyEgressAccepted.Should().Be(readOnlyEgress);
        response.ReadOnlyGitHubAccepted.Should().Be(readOnlyEgress);
        (await ConversationReadOnlyEgress.ReadAsync(store, response.ThreadId)).Should().Be(readOnlyEgress);
        (await store.LoadMetadataAsync(response.ThreadId))!
            .Properties!.ContainsKey(ConversationReadOnlyEgress.PropertyKey)
            .Should()
            .Be(readOnlyEgress, "the flag is written only when true");
    }

    [Fact]
    public async Task List_ReportsWhetherEachConversationWasProvisionedHeadless()
    {
        // Reviewd reuses a conversation only when this field says it has no client tools; a thread
        // provisioned before the flag existed must read false so it is replaced, not continued.
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var workspaceStore = new Mock<IWorkspaceStore>();
        workspaceStore
            .Setup(w => w.GetAsync("ws-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestWorkspace("ws-1"));
        var registry = new FakeProviderRegistry(defaultProviderId: "test", available: ["test"]).ToReal();
        var controller = CreateController(
            store,
            pool,
            ModeStoreResolvingSystemModes(),
            workspaceStore: workspaceStore.Object,
            providerRegistry: registry
        );

        async Task<string> ProvisionAsync(bool headless) =>
            Assert
                .IsType<ProvisionConversationResponse>(
                    Assert
                        .IsType<OkObjectResult>(
                            await controller.Provision(
                                new ProvisionConversationRequest
                                {
                                    WorkspaceId = "ws-1",
                                    ProviderId = "test",
                                    ModeId = SystemChatModes.DefaultModeId,
                                    DisableClientTools = headless,
                                },
                                CancellationToken.None
                            )
                        )
                        .Value
                )
                .ThreadId;

        var headlessThread = await ProvisionAsync(headless: true);
        var plainThread = await ProvisionAsync(headless: false);

        var rows = Assert.IsType<List<ConversationSummary>>(
            Assert.IsType<OkObjectResult>(await controller.List()).Value
        );
        rows.Single(r => r.ThreadId == headlessThread).ClientToolsDisabled.Should().BeTrue();
        rows.Single(r => r.ThreadId == plainThread).ClientToolsDisabled.Should().BeFalse();
    }

    [Fact]
    public async Task Provision_ReturnsNotFound_WhenWorkspaceMissing()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var workspaceStore = new Mock<IWorkspaceStore>();
        workspaceStore
            .Setup(w => w.GetAsync("missing-ws", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Workspace?)null);

        var controller = CreateController(
            store,
            pool,
            ModeStoreResolvingSystemModes(),
            workspaceStore: workspaceStore.Object
        );

        var result = await controller.Provision(
            new ProvisionConversationRequest
            {
                WorkspaceId = "missing-ws",
                ProviderId = "test",
                ModeId = SystemChatModes.DefaultModeId,
            },
            CancellationToken.None
        );

        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        JsonSerializer.Serialize(notFound.Value).Should().Contain("missing-ws");
    }

    [Fact]
    public async Task Provision_ReturnsNotFound_WhenModeMissing()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var workspaceStore = new Mock<IWorkspaceStore>();
        workspaceStore
            .Setup(w => w.GetAsync("ws-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestWorkspace("ws-1"));
        var modeStore = new Mock<IChatModeStore>();
        modeStore
            .Setup(m => m.GetModeAsync("missing-mode", It.IsAny<CancellationToken>()))
            .ReturnsAsync((ChatMode?)null);

        var controller = CreateController(store, pool, modeStore.Object, workspaceStore: workspaceStore.Object);

        var result = await controller.Provision(
            new ProvisionConversationRequest
            {
                WorkspaceId = "ws-1",
                ProviderId = "test",
                ModeId = "missing-mode",
            },
            CancellationToken.None
        );

        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        JsonSerializer.Serialize(notFound.Value).Should().Contain("missing-mode");
    }

    [Fact]
    public async Task Provision_Returns503_WhenProviderUnavailable()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var workspaceStore = new Mock<IWorkspaceStore>();
        workspaceStore
            .Setup(w => w.GetAsync("ws-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestWorkspace("ws-1"));
        // "openai" is not in the registry's available set → provider_unavailable, and no thread is minted.
        var registry = new FakeProviderRegistry(defaultProviderId: "test", available: ["test"]).ToReal();

        var controller = CreateController(
            store,
            pool,
            ModeStoreResolvingSystemModes(),
            workspaceStore: workspaceStore.Object,
            providerRegistry: registry
        );

        var result = await controller.Provision(
            new ProvisionConversationRequest
            {
                WorkspaceId = "ws-1",
                ProviderId = "openai",
                ModeId = SystemChatModes.DefaultModeId,
            },
            CancellationToken.None
        );

        var obj = Assert.IsType<ObjectResult>(result);
        obj.StatusCode.Should().Be(503);
        var payload = JsonSerializer.Serialize(obj.Value);
        payload.Should().Contain("provider_unavailable");
        payload.Should().Contain("openai");
        (await store.ListThreadsAsync(50, 0, ct: CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task SendMessage_ReturnsNotFound_WhenThreadUnprovisioned()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.SendMessage(
            "thread-send-missing",
            new SendMessageRequest { Text = "hello" },
            CancellationToken.None
        );

        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        JsonSerializer.Serialize(notFound.Value).Should().Contain("unknown_thread");
    }

    [Fact]
    public async Task SendMessage_ReturnsAccepted_WithInputIdAndNoRunId()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var threadId = "thread-send-ok";
        await store.SaveMetadataAsync(
            threadId,
            new ThreadMetadata
            {
                ThreadId = threadId,
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>.Empty.SetItem(
                    MultiTurnAgentPool.ModePropertyKey,
                    SystemChatModes.DefaultModeId
                ),
            }
        );

        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.SendMessage(
            threadId,
            new SendMessageRequest { Text = "hello" },
            CancellationToken.None
        );

        var accepted = Assert.IsType<AcceptedResult>(result);
        var response = Assert.IsType<SendMessageResponse>(accepted.Value);
        response.InputId.Should().NotBeNullOrEmpty();
        response.Queued.Should().BeTrue();

        // The DTO has no RunId member at all — belt-and-suspenders check on the wire shape too.
        JsonSerializer.Serialize(accepted.Value).Should().NotContain("runId");

        // #418. The caller now holds a receipt, and the agent has not picked the input up: no run id,
        // not running. A grantee handoff arriving at this instant used to read that as idle and
        // dispose the entry with this turn on it. Since #442 the accept is announced by the AGENT, so
        // what this pins is that the controller reaches it through an accept path rather than a raw
        // enqueue — asking the pool is what proves it, because a fixture that merely returned 202
        // would look identical on the wire.
        pool.TryGetHandoffState(threadId, out var handoff).Should().BeTrue();
        handoff
            .IsBusy.Should()
            .BeTrue(
                "an accepted turn the agent has not started is work in hand, and the send is the only "
                    + "place that knows it was accepted"
            );
    }

    /// <summary>
    /// F-002's wiring half. A workspace's sandbox session is shared by every conversation in it, so
    /// "whose env is live" changes underneath a POOLED agent that is never rebuilt. Applying env only at
    /// agent construction therefore left the first conversation running with the second's variables; the
    /// turn path has to reconcile. What the reconcile does is covered in <c>SandboxEnvApplierTests</c> —
    /// this pins that the dispatch surface calls it at all, for the thread being dispatched.
    /// </summary>
    [Fact]
    public async Task SendMessage_ReconcilesTheThreadsSandboxEnv_BeforeDispatch()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        const string ThreadId = "thread-send-env";
        await store.SaveMetadataAsync(
            ThreadId,
            new ThreadMetadata
            {
                ThreadId = ThreadId,
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>.Empty.SetItem(
                    MultiTurnAgentPool.ModePropertyKey,
                    SystemChatModes.DefaultModeId
                ),
            }
        );

        var envApplier = new RecordingActivationEnvApplier();
        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes(), envApplier: envApplier);

        var result = await controller.SendMessage(
            ThreadId,
            new SendMessageRequest { Text = "hello" },
            CancellationToken.None
        );

        Assert.IsType<AcceptedResult>(result);
        envApplier.ActivatedThreadIds.Should().Equal(ThreadId);
    }

    /// <summary>
    /// The non-vacuity partner: a send that never reaches dispatch must not reconcile either. Without
    /// this, an unconditional call at the top of the method would satisfy the test above.
    /// </summary>
    [Fact]
    public async Task SendMessage_DoesNotReconcileEnv_WhenTheThreadIsUnknown()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();

        var envApplier = new RecordingActivationEnvApplier();
        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes(), envApplier: envApplier);

        var result = await controller.SendMessage(
            "thread-that-was-never-provisioned",
            new SendMessageRequest { Text = "hello" },
            CancellationToken.None
        );

        Assert.IsType<NotFoundObjectResult>(result);
        envApplier.ActivatedThreadIds.Should().BeEmpty();
    }

    [Fact]
    public async Task SendMessage_DoesNotClaimWorkInHand_WhenTheInputQueueWasFull()
    {
        // The non-vacuity partner. A send that was REFUSED leaves nothing queued, so marking the
        // entry busy would refuse every later handoff for a turn that never existed. The ledger has
        // to be written on the success path only, and an unconditional call at the top of the send
        // would pass the test above while failing this one.
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        const string ThreadId = "thread-send-full";
        await store.SaveMetadataAsync(
            ThreadId,
            new ThreadMetadata
            {
                ThreadId = ThreadId,
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>.Empty.SetItem(
                    MultiTurnAgentPool.ModePropertyKey,
                    SystemChatModes.DefaultModeId
                ),
            }
        );

        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());
        var agent = (FakeMultiTurnAgent)
            pool.GetOrCreateAgent(ThreadId, SystemChatModes.GetById(SystemChatModes.DefaultModeId)!);
        agent.CurrentRunId = null;
        agent.IsRunning = false;
        agent.RejectAsQueueFull = true;

        var result = await controller.SendMessage(
            ThreadId,
            new SendMessageRequest { Text = "hello" },
            CancellationToken.None
        );

        Assert.IsType<ObjectResult>(result).StatusCode.Should().Be(503);

        pool.TryGetHandoffState(ThreadId, out var handoff).Should().BeTrue();
        handoff.IsBusy.Should().BeFalse("nothing was queued, so nothing is in hand");
    }

    /// <summary>
    /// A workspace plugin-selection change replaces the sandbox session under a pooled agent. When
    /// that agent is MID-RUN the pool cannot swap it, so <c>EnsureCurrentAgentAsync</c> answers
    /// <c>RefreshDeferred</c> and hands back the OLD agent — still bound to the superseded session.
    /// Dispatching on it would queue this turn into a session the migration's retirement grace is
    /// about to destroy, so REST must refuse with the retryable 503 rather than accept the message.
    /// The WebSocket path emits the same "sandbox_session_refresh_deferred" name to a connected
    /// client; REST is one-shot and has only the status code.
    /// </summary>
    [Fact]
    public async Task SendMessage_Returns503_WhenSandboxSessionRefreshIsDeferredByAnActiveRun()
    {
        var store = new InMemoryConversationStore();
        var credential = new SandboxCredential("owner", "key");

        await using var pool = new MultiTurnAgentPool(
            context => new MultiTurnAgentPool.AgentCreationResult(new FakeMultiTurnAgent(context.ThreadId))
            {
                StagedBinding = new SandboxEstablishedBinding(
                    new WorkspaceRef("workspace-1"),
                    credential,
                    // The controller has no HttpContext here, so it passes a null caller credential;
                    // the entry must be created the same way or EnsureCallerMatches would raise a
                    // credential conflict instead of reaching the refresh path under test.
                    CallerCredential: null,
                    SessionId: "sess-old"
                ),
            },
            providerRegistry: null,
            conversationStore: null,
            NullLogger<MultiTurnAgentPool>.Instance,
            bindingSink: null,
            // The live session has already moved on — this is the migration having replaced it.
            liveSessionResolver: (_, _) =>
                Task.FromResult(new SandboxSession("workspace-1", "sess-new", "workspace", "/workspace"))
        );

        var threadId = "thread-send-refresh-deferred";
        await store.SaveMetadataAsync(
            threadId,
            new ThreadMetadata
            {
                ThreadId = threadId,
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>.Empty.SetItem(
                    MultiTurnAgentPool.ModePropertyKey,
                    SystemChatModes.DefaultModeId
                ),
            }
        );

        var agent = (FakeMultiTurnAgent)
            pool.GetOrCreateAgent(
                threadId,
                SystemChatModes.GetById(SystemChatModes.DefaultModeId)!,
                requestedProviderId: null,
                requestResponseDumpFileName: null,
                requestedWorkspaceId: "workspace-1",
                callerCredential: null
            );

        // An active run is what makes the pool DEFER rather than replace (IsEntryInProgress).
        agent.CurrentRunId = "run-1";
        agent.IsRunning = true;

        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.SendMessage(
            threadId,
            new SendMessageRequest { Text = "hello" },
            CancellationToken.None
        );

        var obj = Assert.IsType<ObjectResult>(result);
        obj.StatusCode.Should().Be(503);
        JsonSerializer.Serialize(obj.Value).Should().Contain("sandbox_session_refresh_deferred");
    }

    [Fact]
    public async Task SendMessage_DispatchesToRefreshedAgent_WhenSandboxSessionWasReplaced()
    {
        // A workspace plugin-selection migration replaces the sandbox session underneath a pooled
        // agent. GetOrCreateAgent hands back whatever is pooled without examining session liveness,
        // so the REST/S2S turn must be dispatched off EnsureCurrentAgentAsync — exactly as the
        // WebSocket setup path does — or it lands in a destroyed session.
        //
        // This cannot be built on CreatePool(): that helper wires no liveSessionResolver, so the
        // refresh always short-circuits to Current and the test would pass against either
        // implementation. The pool below supplies the two things the pool's liveness check needs —
        // a staged binding and a resolver — so a replacement genuinely occurs.
        var store = new InMemoryConversationStore();
        var threadId = "thread-send-refresh";
        var credential = new SandboxCredential("owner", "key");
        var created = new List<FakeMultiTurnAgent>();

        await using var pool = new MultiTurnAgentPool(
            context =>
            {
                // The first entry is bound to a session the registry no longer serves; every later
                // entry is built against the live one. The refresh therefore fires exactly once, and
                // the replacement it produces is itself current.
                var sessionId = created.Count == 0 ? "sess-stale" : "sess-live";
                var agent = new FakeMultiTurnAgent(context.ThreadId);
                created.Add(agent);
                return new MultiTurnAgentPool.AgentCreationResult(agent)
                {
                    StagedBinding = new SandboxEstablishedBinding(
                        new WorkspaceRef("workspace-1"),
                        credential,
                        credential,
                        sessionId
                    ),
                };
            },
            providerRegistry: null,
            conversationStore: null,
            NullLogger<MultiTurnAgentPool>.Instance,
            liveSessionResolver: (_, _) =>
                Task.FromResult(new SandboxSession("workspace-1", "sess-live", "workspace", "/workspace"))
        );

        await store.SaveMetadataAsync(
            threadId,
            new ThreadMetadata
            {
                ThreadId = threadId,
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>.Empty.SetItem(
                    MultiTurnAgentPool.ModePropertyKey,
                    SystemChatModes.DefaultModeId
                ),
            }
        );

        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.SendMessage(
            threadId,
            new SendMessageRequest { Text = "hello" },
            CancellationToken.None
        );

        Assert.IsType<AcceptedResult>(result);

        // Identity, not just a status code: a 202 alone is returned on both sides of this behaviour.
        // Two creations prove the stale entry was rebuilt, and SendCount proves the turn was handed
        // to the REBUILT agent rather than the stale one GetOrCreateAgent returned.
        created.Should().HaveCount(2, "the stale entry must be rebuilt before the turn is dispatched");
        created[0].SendCount.Should().Be(0, "the turn must not reach the agent bound to the replaced session");
        created[1].SendCount.Should().Be(1, "the refreshed agent is the one that must receive the turn");
    }

    [Fact]
    public async Task SendMessage_Returns503_WhenQueueFull()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var threadId = "thread-send-full";
        var currentMode = SystemChatModes.GetById(SystemChatModes.DefaultModeId)!;
        var agent = (FakeMultiTurnAgent)pool.GetOrCreateAgent(threadId, currentMode);
        agent.RejectAsQueueFull = true;

        await store.SaveMetadataAsync(
            threadId,
            new ThreadMetadata
            {
                ThreadId = threadId,
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>.Empty.SetItem(
                    MultiTurnAgentPool.ModePropertyKey,
                    SystemChatModes.DefaultModeId
                ),
            }
        );

        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.SendMessage(
            threadId,
            new SendMessageRequest { Text = "hello" },
            CancellationToken.None
        );

        var obj = Assert.IsType<ObjectResult>(result);
        obj.StatusCode.Should().Be(503);
        JsonSerializer.Serialize(obj.Value).Should().Contain("queue_full");
    }

    [Fact]
    public async Task SendMessage_Returns503_WhenTheAgentWasReplacedMidSend()
    {
        // #442's swap-race residual, from the caller's side. The agent resolved for this request was
        // replaced while its send was reporting the accept, so the pool refused the accept and nothing
        // was queued. A bare throw would surface as a 500 - "something broke" - for a request that was
        // well-formed against a healthy deployment and that succeeds on the very next attempt. It is
        // answered as a retryable 503 with its own code, so a client can tell it apart from queue_full
        // (which means "this agent is busy") and retry into a freshly resolved agent.
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var threadId = "thread-send-replaced";
        var currentMode = SystemChatModes.GetById(SystemChatModes.DefaultModeId)!;
        var agent = (FakeMultiTurnAgent)pool.GetOrCreateAgent(threadId, currentMode);
        agent.RefuseAccepts = true;

        await store.SaveMetadataAsync(
            threadId,
            new ThreadMetadata
            {
                ThreadId = threadId,
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>.Empty.SetItem(
                    MultiTurnAgentPool.ModePropertyKey,
                    SystemChatModes.DefaultModeId
                ),
            }
        );

        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.SendMessage(
            threadId,
            new SendMessageRequest { Text = "hello" },
            CancellationToken.None
        );

        var obj = Assert.IsType<ObjectResult>(result);
        obj.StatusCode.Should().Be(503);
        var body = JsonSerializer.Serialize(obj.Value);
        body.Should().Contain("agent_replaced");
        body.Should()
            .NotContain(
                "queue_full",
                "the two 503s mean opposite things about whether retrying THIS agent can ever work"
            );

        agent.SendCount.Should().Be(0, "a refused accept never reached the enqueue");
    }

    [Fact]
    public async Task SendMessage_Throws_WhenDurableWriteFails()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var threadId = "thread-send-fail";
        var currentMode = SystemChatModes.GetById(SystemChatModes.DefaultModeId)!;
        var agent = (FakeMultiTurnAgent)pool.GetOrCreateAgent(threadId, currentMode);
        agent.ThrowOnTrySend = true;

        await store.SaveMetadataAsync(
            threadId,
            new ThreadMetadata
            {
                ThreadId = threadId,
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>.Empty.SetItem(
                    MultiTurnAgentPool.ModePropertyKey,
                    SystemChatModes.DefaultModeId
                ),
            }
        );

        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        Func<Task> act = () =>
            controller.SendMessage(threadId, new SendMessageRequest { Text = "hello" }, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task SendMessage_Returns503_WhenPersistedProviderUnavailable()
    {
        // Persisting an unavailable provider id is enough to trigger the 503 — GetOrCreateAgent
        // resolves the persisted provider before ever looking at the requested (null) one.
        var registry = new FakeProviderRegistry(defaultProviderId: "test", available: ["test"]);
        var store = new InMemoryConversationStore();
        await using var pool = CreatePoolWithRegistry(registry, store);

        var threadId = "thread-send-prov-503";
        await store.SaveMetadataAsync(
            threadId,
            new ThreadMetadata
            {
                ThreadId = threadId,
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>
                    .Empty.SetItem(MultiTurnAgentPool.ModePropertyKey, SystemChatModes.DefaultModeId)
                    .SetItem(MultiTurnAgentPool.ProviderPropertyKey, "openai"),
            }
        );

        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.SendMessage(
            threadId,
            new SendMessageRequest { Text = "hello" },
            CancellationToken.None
        );

        var obj = Assert.IsType<ObjectResult>(result);
        obj.StatusCode.Should().Be(503);
        var payload = JsonSerializer.Serialize(obj.Value);
        payload.Should().Contain("provider_unavailable");
        payload.Should().Contain("openai");
    }

    [Fact]
    public async Task GetStatus_ReturnsBadRequest_WhenNeitherIdProvided()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.GetStatus("thread-x", runId: null, inputId: null, CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        JsonSerializer.Serialize(badRequest.Value).Should().Contain("Exactly one of");
    }

    [Fact]
    public async Task GetStatus_ReturnsBadRequest_WhenBothIdsProvided()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.GetStatus("thread-x", runId: "run-1", inputId: "input-1", CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        JsonSerializer.Serialize(badRequest.Value).Should().Contain("Exactly one of");
    }

    [Fact]
    public async Task GetStatus_ReturnsNotFound_WhenThreadUnprovisioned()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.GetStatus(
            "thread-status-missing",
            runId: "run-1",
            inputId: null,
            CancellationToken.None
        );

        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        JsonSerializer.Serialize(notFound.Value).Should().Contain("unknown_thread");
    }

    [Fact]
    public async Task GetStatus_ReturnsNotFound_WhenRunIdUnknown()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var threadId = "thread-status-runid-404";
        await store.SaveMetadataAsync(
            threadId,
            new ThreadMetadata
            {
                ThreadId = threadId,
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>.Empty,
            }
        );

        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.GetStatus(threadId, runId: "run-unknown", inputId: null, CancellationToken.None);

        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        var payload = JsonSerializer.Serialize(notFound.Value);
        payload.Should().Contain("unknown_runId");
        payload.Should().Contain("run-unknown");
    }

    /// <summary>
    ///     The two 404s <c>GetStatus</c> can return must stay tellable apart by their <c>code</c>.
    /// </summary>
    /// <remarks>
    ///     The two tests above each pin one branch, which leaves the pair free to converge on a
    ///     single code without either of them noticing. The client's <c>conversationExists</c> probe
    ///     reads exactly this difference: it asks about a thread using a run id that cannot resolve,
    ///     and takes <c>unknown_runId</c> to mean "the conversation is real, only the run id was
    ///     bogus". Collapse the two codes and that probe silently reports every conversation as
    ///     missing, which is the deep-link failure it was added to fix.
    ///     <para>
    ///     Note what is NOT asserted: that a MISSING thread and a FORBIDDEN one differ. Those two are
    ///     answered identically on purpose, so the route cannot be used as an existence oracle. The
    ///     distinction pinned here is between a thread-level and a run-level miss on a thread the
    ///     caller may already read.
    ///     </para>
    /// </remarks>
    [Fact]
    public async Task GetStatus_UsesDistinctCodes_ForUnknownThreadAndUnknownRunId()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var existingThreadId = "thread-status-discriminator";
        await store.SaveMetadataAsync(
            existingThreadId,
            new ThreadMetadata
            {
                ThreadId = existingThreadId,
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>.Empty,
            }
        );

        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var missingThread = Assert.IsType<NotFoundObjectResult>(
            await controller.GetStatus("thread-never-minted", runId: "run-x", inputId: null, CancellationToken.None)
        );
        var missingRun = Assert.IsType<NotFoundObjectResult>(
            await controller.GetStatus(existingThreadId, runId: "run-x", inputId: null, CancellationToken.None)
        );

        var missingThreadCode = CodeOf(missingThread.Value);
        var missingRunCode = CodeOf(missingRun.Value);

        missingThreadCode.Should().Be("unknown_thread");
        missingRunCode.Should().Be("unknown_runId");
        missingRunCode
            .Should()
            .NotBe(
                missingThreadCode,
                "a client cannot tell an absent conversation from a bad run id once these codes agree"
            );

        static string? CodeOf(object? body) =>
            JsonSerializer
                .Deserialize<Dictionary<string, string>>(JsonSerializer.Serialize(body))
                ?.GetValueOrDefault("code");
    }

    [Fact]
    public async Task GetStatus_ReturnsNotFound_WhenInputIdUnknown()
    {
        // Distinct 404 from the unprovisioned-thread case: this thread IS provisioned, but the
        // inputId was never accepted nor folded into any run ledger entry.
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var threadId = "thread-status-inputid-404";
        await store.SaveMetadataAsync(
            threadId,
            new ThreadMetadata
            {
                ThreadId = threadId,
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>.Empty,
            }
        );

        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.GetStatus(
            threadId,
            runId: null,
            inputId: "input-unknown",
            CancellationToken.None
        );

        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        var payload = JsonSerializer.Serialize(notFound.Value);
        payload.Should().Contain("unknown_inputId");
        payload.Should().Contain("input-unknown");
    }

    [Fact]
    public async Task GetStatus_ReturnsOk_ResolvingByRunId()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var threadId = "thread-status-runid-ok";
        await store.SaveMetadataAsync(
            threadId,
            new ThreadMetadata
            {
                ThreadId = threadId,
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>.Empty,
            }
        );

        var now = DateTimeOffset.UtcNow;
        await store.UpsertRunLedgerAsync(
            new RunLedgerEntry(threadId, "run-ok", RunStatus.InProgress, ["input-ok"], now, now)
        );
        // A live agent holds the conversation, so the store's in-progress row stands.
        _ = pool.GetOrCreateAgent(threadId, SystemChatModes.GetById(SystemChatModes.DefaultModeId)!);

        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.GetStatus(threadId, runId: "run-ok", inputId: null, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var response = Assert.IsType<ConversationStatusResponse>(ok.Value);
        response.ThreadId.Should().Be(threadId);
        response.RunId.Should().Be("run-ok");
        response.Status.Should().Be(nameof(ConversationRunStatus.InProgress));
    }

    [Fact]
    public async Task GetStatus_ReportsAnInProgressRun_AsInterrupted_WhenNoLiveAgentHoldsTheConversation()
    {
        // The host was killed mid-run, so the ledger row still says in progress. A review batch polled it
        // for 15 hours.
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        const string threadId = "thread-status-killed-host";
        const string childThreadId = "subagent-status-killed-host-agent-1";
        var now = DateTimeOffset.UtcNow;
        foreach (var id in new[] { threadId, childThreadId })
        {
            await store.SaveMetadataAsync(
                id,
                new ThreadMetadata
                {
                    ThreadId = id,
                    LastUpdated = 1,
                    Properties = ImmutableDictionary<string, object>.Empty,
                }
            );
            await store.UpsertRunLedgerAsync(
                new RunLedgerEntry(id, $"run-{id}", RunStatus.InProgress, [$"input-{id}"], now, now)
            );
        }

        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        async Task<string> StatusAsync(string id, string? runId, string? inputId) =>
            Assert
                .IsType<ConversationStatusResponse>(
                    Assert
                        .IsType<OkObjectResult>(await controller.GetStatus(id, runId, inputId, CancellationToken.None))
                        .Value
                )
                .Status;

        (await StatusAsync(threadId, $"run-{threadId}", null)).Should().Be(nameof(ConversationRunStatus.Interrupted));
        (await StatusAsync(threadId, null, $"input-{threadId}")).Should().Be(nameof(ConversationRunStatus.Interrupted));
        (await StatusAsync(childThreadId, $"run-{childThreadId}", null))
            .Should()
            .Be(nameof(ConversationRunStatus.InProgress), "a sub-agent runs in its parent's loop, not the pool");
    }

    [Fact]
    public async Task GetStatus_ReturnsOk_NotStarted_ForAcceptedButUnledgeredInputId()
    {
        var store = new InMemoryConversationStore();
        await using var pool = CreatePool();
        var threadId = "thread-status-inputid-notstarted";
        await store.SaveMetadataAsync(
            threadId,
            new ThreadMetadata
            {
                ThreadId = threadId,
                LastUpdated = 1,
                Properties = ImmutableDictionary<string, object>.Empty,
            }
        );

        await store.RecordAcceptedInputAsync(threadId, "input-queued", DateTimeOffset.UtcNow);

        var controller = CreateController(store, pool, ModeStoreResolvingSystemModes());

        var result = await controller.GetStatus(threadId, runId: null, inputId: "input-queued", CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var response = Assert.IsType<ConversationStatusResponse>(ok.Value);
        response.ThreadId.Should().Be(threadId);
        response.RunId.Should().BeNull();
        response.Status.Should().Be(nameof(ConversationRunStatus.NotStarted));
    }

    // ---------------------------------------------------------------------------------------------
    // What a switch REPORTS now that there are two branches (in-place reconfigure vs recreate).
    //
    // The armed-Wait warning is a statement about a TEARDOWN: the old loop's trigger runtime went
    // away with it, so the park-and-wake the user set up is gone. In place nothing is torn down and
    // the wait is still armed, so returning the warning there would tell the user their wait was
    // discarded when it is sitting right where they left it. Both halves are pinned below, from one
    // arrangement that differs only in what the factory returns.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task SwitchMode_WarnsAboutTheArmedWait_WhenTheSwitchRecreatedTheAgent()
    {
        const string threadId = "thread-wait-recreate";
        await using var pool = await CreatePoolWithArmedWaitAsync(threadId, servesSwitchInPlace: false);
        var controller = CreateController(Mock.Of<IConversationStore>(), pool, ModeStoreResolvingSystemModes());

        var result = await controller.SwitchMode(
            threadId,
            new SwitchModeRequest { ModeId = "math-helper" },
            CancellationToken.None
        );

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert
            .IsType<SwitchModeResponse>(ok.Value)
            .Warning.Should()
            .NotBeNull("a recreate disposes the loop that armed the wait, so the caller has to be told");
    }

    [Fact]
    public async Task SwitchMode_DoesNotWarnAboutTheArmedWait_WhenTheSwitchWasServedInPlace()
    {
        const string threadId = "thread-wait-inplace";
        await using var pool = await CreatePoolWithArmedWaitAsync(threadId, servesSwitchInPlace: true);
        var controller = CreateController(Mock.Of<IConversationStore>(), pool, ModeStoreResolvingSystemModes());

        // Guard: the arrangement must actually still hold an armed wait, or this test would pass for
        // the trivial reason that there was nothing to warn about in the first place.
        (await pool.HasArmedWaitAsync(threadId))
            .Should()
            .BeTrue();

        var result = await controller.SwitchMode(
            threadId,
            new SwitchModeRequest { ModeId = "math-helper" },
            CancellationToken.None
        );

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert
            .IsType<SwitchModeResponse>(ok.Value)
            .Warning.Should()
            .BeNull("the loop and its trigger runtime were kept, so the wait is still armed");
        (await pool.HasArmedWaitAsync(threadId)).Should().BeTrue("and it really did survive");
    }

    // A recreate that also failed to stage the mode's skill tiers owes the caller BOTH warnings: one
    // replacing the other would hide either the lost wait or the inert tiers. Both endpoints build the
    // same text, so each one is pinned.
    [Theory]
    [InlineData("mode")]
    [InlineData("provider")]
    public async Task Switch_ReturnsTheArmedWaitThenTheTierSetupWarning_WhenBothApply(string endpoint)
    {
        var threadId = $"thread-wait-tiers-{endpoint}";
        await using var pool = await CreatePoolWithArmedWaitAsync(threadId, servesSwitchInPlace: false);
        var controller = CreateController(Mock.Of<IConversationStore>(), pool, ModeStoreResolvingSystemModes());
        // Stands in for the agent factory, which notes on the request that the tiers did not fully take.
        var httpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        httpContext.Items[ConversationsController.TierSetupWarningItem] = "The skill tiers did not take.";
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var result =
            endpoint == "mode"
                ? await controller.SwitchMode(
                    threadId,
                    new SwitchModeRequest { ModeId = "math-helper" },
                    CancellationToken.None
                )
                : await controller.SwitchProvider(
                    threadId,
                    new SwitchProviderRequest { ProviderId = "test" },
                    CancellationToken.None
                );

        var warning = Assert.IsType<OkObjectResult>(result).Value switch
        {
            SwitchModeResponse mode => mode.Warning,
            SwitchProviderResponse provider => provider.Warning,
            var other => throw new InvalidOperationException($"Unexpected switch response {other}."),
        };
        warning
            .Should()
            .Be(
                "A pending Wait was armed on this conversation; it was discarded when the agent was recreated for the switch. The skill tiers did not take.",
                "both apply, so the caller is told both: the discarded wait first, then the tier warning, one space apart"
            );
    }

    [Fact]
    public async Task SwitchMode_ReturnsConflict_WhenTheFactoryRefusesABusyInPlaceSwitch()
    {
        const string threadId = "thread-busy-mode";
        await using var pool = CreatePoolRefusingSwitchesAsBusy(threadId);
        _ = pool.GetOrCreateAgent(threadId, SystemChatModes.GetById(SystemChatModes.DefaultModeId)!);

        var controller = CreateController(Mock.Of<IConversationStore>(), pool, ModeStoreResolvingSystemModes());

        var result = await controller.SwitchMode(
            threadId,
            new SwitchModeRequest { ModeId = "math-helper" },
            CancellationToken.None
        );

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        conflict.StatusCode.Should().Be(409);
        var payload = JsonSerializer.Serialize(conflict.Value);
        payload.Should().Contain("mode_switch_while_streaming");
        payload.Should().Contain(threadId);
    }

    [Fact]
    public async Task SwitchProvider_ReturnsConflict_WhenTheFactoryRefusesABusyInPlaceSwitch()
    {
        const string threadId = "thread-busy-provider";
        await using var pool = CreatePoolRefusingSwitchesAsBusy(threadId);
        _ = pool.GetOrCreateAgent(threadId, SystemChatModes.GetById(SystemChatModes.DefaultModeId)!);

        var controller = CreateController(Mock.Of<IConversationStore>(), pool, ModeStoreResolvingSystemModes());

        var result = await controller.SwitchProvider(
            threadId,
            new SwitchProviderRequest { ProviderId = "openai" },
            CancellationToken.None
        );

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        conflict.StatusCode.Should().Be(409);
        var payload = JsonSerializer.Serialize(conflict.Value);
        payload.Should().Contain("provider_switch_while_streaming");
        payload.Should().Contain(threadId);
    }

    /// <summary>
    /// A pool holding a REAL <see cref="MultiTurnAgentLoop"/> parked on a long timer <c>Wait</c>, so
    /// <see cref="MultiTurnAgentPool.HasArmedWaitAsync"/> answers true. The only difference between the
    /// two arrangements is what the factory returns on the switch call: the live agent (in place) or a
    /// freshly built one (recreate) — which is exactly the distinction the warning now turns on.
    /// </summary>
    private static async Task<MultiTurnAgentPool> CreatePoolWithArmedWaitAsync(
        string threadId,
        bool servesSwitchInPlace
    )
    {
        var waitCall = new ToolCallMessage
        {
            FunctionName = WaitToolProvider.WaitToolName,
            FunctionArgs = JsonSerializer.Serialize(
                new
                {
                    kind = "timer",
                    args = new { delay = "10m" },
                    timeout = "30m",
                }
            ),
            ToolCallId = "tc-armed-wait",
            Role = Role.Assistant,
        };

        var provider = new Mock<IStreamingAgent>();
        provider
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns(() => Task.FromResult(ToAsyncEnumerable(waitCall)));

        var pool = new MultiTurnAgentPool(
            context =>
                servesSwitchInPlace && context.Existing is { } existing
                    ? new MultiTurnAgentPool.AgentCreationResult(existing.Agent)
                    : new MultiTurnAgentPool.AgentCreationResult(
                        new MultiTurnAgentLoop(
                            provider.Object,
                            new FunctionRegistry(),
                            context.ThreadId,
                            triggerOptions: new TriggerOptions(),
                            logger: NullLogger<MultiTurnAgentLoop>.Instance
                        )
                    ),
            providerRegistry: null,
            conversationStore: null,
            NullLogger<MultiTurnAgentPool>.Instance
        );

        var loop = (MultiTurnAgentLoop)
            pool.GetOrCreateAgent(threadId, SystemChatModes.GetById(SystemChatModes.DefaultModeId)!);
        await foreach (
            var _ in loop.ExecuteRunAsync(new UserInput([new TextMessage { Text = "wait", Role = Role.User }]))
        )
        {
            // drain until the run parks on the deferred Wait
        }

        return pool;
    }

    /// <summary>
    /// A pool whose factory refuses every switch the way the sample's does when the live loop is
    /// mid-run: with <see cref="AgentBusyException"/>, leaving the thread untouched.
    /// </summary>
    private static MultiTurnAgentPool CreatePoolRefusingSwitchesAsBusy(string threadId) =>
        new(
            context =>
                context.Existing is not null
                    ? throw new AgentBusyException(threadId)
                    : new MultiTurnAgentPool.AgentCreationResult(new FakeMultiTurnAgent(context.ThreadId)),
            providerRegistry: null,
            conversationStore: null,
            NullLogger<MultiTurnAgentPool>.Instance
        );
}

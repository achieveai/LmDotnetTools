using System.Collections.Immutable;
using LmStreaming.Sample.Tests.TestDoubles;

namespace LmStreaming.Sample.Tests.Controllers;

/// <summary>
/// What <c>POST /conversations/{id}/messages</c> answers while the conversation's agent refuses new input
/// because its store is not saving the transcript (#1038).
/// </summary>
public class ConversationsControllerTranscriptStoreTests
{
    [Fact]
    public async Task SendMessage_Returns503WithItsOwnCode_AndAnIdempotentRetryIsTakenOnceTheStoreCatchesUp()
    {
        // A bare throw would be a 500, "something broke", for a request that succeeds once the store has caught
        // up. Its own code tells a client this is neither queue_full nor agent_replaced: retrying at once will
        // not help. The admission is released, so the same idempotency key is taken afterwards rather than
        // reconciled to a turn that never ran.
        const string ThreadId = "thread-send-store-behind";
        var store = new InMemoryConversationStore();
        await using var pool = new MultiTurnAgentPool(
            (threadId, _, _) => new MultiTurnAgentPool.AgentCreationResult(new BackloggedAgent(threadId)),
            NullLogger<MultiTurnAgentPool>.Instance
        );
        var agent = (BackloggedAgent)
            pool.GetOrCreateAgent(ThreadId, SystemChatModes.GetById(SystemChatModes.DefaultModeId)!);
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
        var controller = ConversationsControllerTests.CreateController(
            store,
            pool,
            ConversationsControllerTests.ModeStoreResolvingSystemModes()
        );
        var request = new SendMessageRequest { Text = "hello", IdempotencyKey = "retry-me" };

        var refused = await controller.SendMessage(ThreadId, request, CancellationToken.None);

        var obj = Assert.IsType<ObjectResult>(refused);
        obj.StatusCode.Should().Be(503);
        var body = JsonSerializer.Serialize(obj.Value);
        body.Should().Contain("\"code\":\"transcript_store_unresponsive\"");
        body.Should().Contain(ThreadId);
        agent.SendCount.Should().Be(0, "nothing was queued");

        agent.Backlogged = false;
        var retried = await controller.SendMessage(ThreadId, request, CancellationToken.None);

        Assert.IsType<AcceptedResult>(retried);
        agent.SendCount.Should().Be(1, "the retry reached the agent instead of reconciling to the refused send");
    }

    [Fact]
    public async Task A_duplicate_that_arrives_while_the_first_send_is_refused_is_not_told_it_was_accepted()
    {
        // The first send holds the key's admission while its agent refuses it, then gives the admission back. A
        // duplicate arriving in between found that record still pending and was answered 202 (queued: false), so
        // its caller held an input id for a turn that never ran. No receipt exists yet, so it is told to retry.
        const string ThreadId = "thread-send-store-behind-duplicate";
        var store = new InMemoryConversationStore();
        await using var pool = new MultiTurnAgentPool(
            (threadId, _, _) => new MultiTurnAgentPool.AgentCreationResult(new BackloggedAgent(threadId)),
            NullLogger<MultiTurnAgentPool>.Instance
        );
        var agent = (BackloggedAgent)
            pool.GetOrCreateAgent(ThreadId, SystemChatModes.GetById(SystemChatModes.DefaultModeId)!);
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
        ConversationsController Controller() =>
            ConversationsControllerTests.CreateController(
                store,
                pool,
                ConversationsControllerTests.ModeStoreResolvingSystemModes()
            );
        var request = new SendMessageRequest { Text = "hello", IdempotencyKey = "sent-twice" };
        agent.SendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = Controller().SendMessage(ThreadId, request, CancellationToken.None);
        await agent.SendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var duplicate = await Controller().SendMessage(ThreadId, request, CancellationToken.None);

        var pending = duplicate.Should().BeAssignableTo<ObjectResult>().Subject;
        pending.StatusCode.Should().Be(503, "no receipt says the input was queued, and it never will be");
        JsonSerializer.Serialize(pending.Value).Should().Contain("\"code\":\"admission_pending\"");

        agent.SendGate.SetResult();
        var refused = (await first).Should().BeAssignableTo<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(503);
        JsonSerializer.Serialize(refused.Value).Should().Contain("\"code\":\"transcript_store_unresponsive\"");
        agent.SendCount.Should().Be(0, "neither send queued anything");
    }
}

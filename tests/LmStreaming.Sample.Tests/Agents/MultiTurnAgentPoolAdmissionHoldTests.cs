using LmStreaming.Sample.Tests.TestDoubles;

namespace LmStreaming.Sample.Tests.Agents;

/// <summary>
/// Covers <see cref="MultiTurnAgentPool.TryHoldAdmissionWhileNotPooled"/>, which a conversation delete holds from
/// before it reads the conversation's sandboxes until the conversation is deleted (#1001).
/// </summary>
[Collection("EnvironmentVariables")]
public class MultiTurnAgentPoolAdmissionHoldTests
{
    /// <summary>
    /// While a hold is taken, every way of building the thread's agent from nothing (a turn, a mode switch, a provider
    /// switch) is refused before the factory runs, and other threads are untouched. The hold opens only once every
    /// overlapping hold is released, and releasing one twice counts once.
    /// </summary>
    [Theory]
    [InlineData("turn")]
    [InlineData("mode switch")]
    [InlineData("provider switch")]
    public async Task A_held_thread_builds_no_agent_until_every_hold_is_released(string build)
    {
        var registry = new FakeProviderRegistry(defaultProviderId: "test", available: ["test", "openai"]);
        var built = new List<string>();
        await using var pool = new MultiTurnAgentPool(
            context =>
            {
                built.Add(context.ThreadId);
                return new MultiTurnAgentPool.AgentCreationResult(new FakeMultiTurnAgent(context.ThreadId));
            },
            registry.ToReal(),
            new InMemoryConversationStore(),
            NullLogger<MultiTurnAgentPool>.Instance
        );
        var mode = SystemChatModes.GetById(SystemChatModes.DefaultModeId)!;
        Task Build(string threadId) =>
            build switch
            {
                "turn" => Task.FromResult(pool.GetOrCreateAgent(threadId, mode)),
                "mode switch" => pool.SwitchModeAsync(threadId, mode),
                _ => pool.SwitchProviderAsync(threadId, "openai", mode),
            };

        var ran = 0;
        var first = pool.TryHoldAdmissionWhileNotPooled("held", () => ran++);
        var second = pool.TryHoldAdmissionWhileNotPooled("held", () => ran++);
        first.Should().NotBeNull();
        second.Should().NotBeNull();
        ran.Should().Be(2);

        await FluentActions
            .Awaiting(() => Build("held"))
            .Should()
            .ThrowAsync<ConversationAdmissionClosedException>()
            .Where(ex => ex.ThreadId == "held");
        await Build("other");
        built.Should().Equal(["other"], "a refused build runs no factory, and another thread is not held");

        first!.Dispose();
        first.Dispose();
        await FluentActions
            .Awaiting(() => Build("held"))
            .Should()
            .ThrowAsync<ConversationAdmissionClosedException>("the second hold still closes the thread");

        second!.Dispose();
        await Build("held");
        built.Should().Equal(["other", "held"]);
        pool.HasAgent("held").Should().BeTrue();

        pool.TryHoldAdmissionWhileNotPooled("held", () => ran++).Should().BeNull("a pooled agent refuses the hold");
        ran.Should().Be(2, "a refused hold runs nothing");
    }
}

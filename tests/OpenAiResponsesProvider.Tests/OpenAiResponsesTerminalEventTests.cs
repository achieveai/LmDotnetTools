using System.Runtime.CompilerServices;
using AchieveAi.LmDotnetTools.LmCore.Core;
using AchieveAi.LmDotnetTools.LmCore.Http;
using AchieveAi.LmDotnetTools.LmCore.Messages;
using AchieveAi.LmDotnetTools.LmCore.Middleware;
using AchieveAi.LmDotnetTools.LmCore.Models;
using AchieveAi.LmDotnetTools.LmMultiTurn;
using AchieveAi.LmDotnetTools.LmMultiTurn.Messages;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence;
using AchieveAi.LmDotnetTools.LmTestUtils.Logging;
using AchieveAi.LmDotnetTools.OpenAiResponsesProvider.Agents;
using AchieveAi.LmDotnetTools.OpenAiResponsesProvider.Models;
using FluentAssertions;
using Microsoft.Extensions.Logging;

namespace AchieveAi.LmDotnetTools.OpenAiResponsesProvider.Tests;

/// <summary>
///     How a response that did not complete reaches the caller: a failed one as an error, an incomplete one as a
///     cut answer, each with the usage its event carries. Before, both events were skipped and the stream just ended.
/// </summary>
public sealed class OpenAiResponsesTerminalEventTests
{
    private const string Created = """{"type":"response.created","response":{"id":"resp_1"}}""";
    private const string TextStarted =
        """{"type":"response.output_text.delta","item_id":"m1","output_index":0,"content_index":0,"delta":"Half an ans"}""";
    private const string CallStarted =
        """{"type":"response.output_item.added","output_index":1,"item":{"type":"function_call","id":"f1","call_id":"call_1","name":"delete_files"}}""";
    private const string CallArgumentsStarted =
        """{"type":"response.function_call_arguments.delta","item_id":"f1","output_index":1,"delta":"{\"path\":\"/"}""";
    private const string UsageJson =
        """{"input_tokens":120,"output_tokens":30,"total_tokens":150,"output_tokens_details":{"reasoning_tokens":8}}""";

    [Fact]
    public async Task Failed_response_yields_its_usage_then_throws_the_providers_error()
    {
        var (messages, error, _) = await RunAsync(
            Created,
            TextStarted,
            $$$"""{"type":"response.failed","response":{"id":"resp_1","status":"failed","error":{"code":"server_error","message":"broke on: my secret question"},"usage":{{{UsageJson}}}}}"""
        );

        var usage = messages.OfType<UsageMessage>().Should().ContainSingle().Which.Usage;
        (usage.PromptTokens, usage.CompletionTokens, usage.TotalTokens).Should().Be((120, 30, 150));
        messages.OfType<TextMessage>().Should().BeEmpty("a failed response finished no message");

        var failure = error.Should().BeOfType<ProviderResponseFailedException>().Subject;
        failure.ErrorCode.Should().Be("server_error");
        failure.Usage.Should().Be(usage);
        failure.GetProviderText().Should().Contain("my secret question");
    }

    [Theory]
    [InlineData("""{"error":{"code":"server_error"}}""", 0)]
    [InlineData("""{"error":{"code":"server_error"},"usage":null}""", 0)]
    [InlineData("""{"error":{"code":"server_error"},"usage":{"input_tokens":1.5}}""", 1)]
    public async Task Failed_response_with_no_readable_usage_still_throws_the_providers_error(
        string response,
        int expectedWarnings
    )
    {
        var (messages, error, logger) = await RunAsync(
            Created,
            $$"""{"type":"response.failed","response":{{response}}}"""
        );

        messages.OfType<UsageMessage>().Should().BeEmpty("unknown usage must not read as a free call");
        var failure = error.Should().BeOfType<ProviderResponseFailedException>().Subject;
        failure.ErrorCode.Should().Be("server_error");
        failure.Usage.Should().BeNull();
        logger.WarningCount("usage could not be read").Should().Be(expectedWarnings);
    }

    [Theory]
    [InlineData("""{"type":"error","code":"rate_limit_exceeded","message":"slow down","param":null}""")]
    [InlineData("""{"type":"error","error":{"code":"rate_limit_exceeded","message":"slow down"}}""")]
    public async Task Error_event_throws_the_providers_error(string errorEvent)
    {
        var (_, error, _) = await RunAsync(Created, errorEvent);

        var failure = error.Should().BeOfType<ProviderResponseFailedException>().Subject;
        failure.ErrorCode.Should().Be("rate_limit_exceeded");
        failure.GetProviderText().Should().Contain("slow down");
    }

    [Fact]
    public async Task Incomplete_response_ends_normally_with_the_text_so_far_and_marked_usage()
    {
        // The answer is cut before its output_text.done, and a tool call is cut inside its arguments.
        var (messages, error, _) = await RunAsync(
            Created,
            TextStarted,
            CallStarted,
            CallArgumentsStarted,
            $$$"""{"type":"response.incomplete","response":{"id":"resp_1","status":"incomplete","incomplete_details":{"reason":"max_output_tokens"},"usage":{{{UsageJson}}}}}"""
        );

        error.Should().BeNull("a cut answer is an answer");
        messages.OfType<TextMessage>().Should().ContainSingle().Which.Text.Should().Be("Half an ans");
        messages.OfType<ToolsCallMessage>().Should().BeEmpty("half an instruction must not run");
        var usage = messages.Last().Should().BeOfType<UsageMessage>().Subject.Usage;
        (usage.PromptTokens, usage.CompletionTokens).Should().Be((120, 30));
        usage.GetExtraProperty<string>(Usage.IncompleteReasonExtraProperty).Should().Be("max_output_tokens");
    }

    [Theory]
    // The provider ends the response with the call still open.
    [InlineData(null, 0)]
    // The provider closes the call it cut, with the arguments it has.
    [InlineData("""{"call_id":"call_1","name":"delete_files","arguments":"{\"path\":\"/","status":"incomplete"}""", 0)]
    // A call that was finished before the cut is a whole instruction.
    [InlineData(
        """{"call_id":"call_1","name":"delete_files","arguments":"{\"path\":\"/tmp\"}","status":"completed"}""",
        1
    )]
    public async Task Tool_call_cut_inside_its_arguments_leaves_no_trace_in_the_agent_loop(
        string? closedCall,
        int expectedCalls
    )
    {
        string[] callClosed = closedCall is null
            ? []
            :
            [
                $$$"""{"type":"response.output_item.done","output_index":1,"item":{"type":"function_call",{{{closedCall[1..]}}}}""",
            ];
        using var client = new WireEventsClient([
            Created,
            TextStarted,
            CallStarted,
            CallArgumentsStarted,
            .. callClosed,
            $$$"""{"type":"response.incomplete","response":{"incomplete_details":{"reason":"max_output_tokens"},"usage":{{{UsageJson}}}}}""",
        ]);
        using var agent = new OpenAiResponsesAgent("test", client);
        var handlerCalls = 0;
        var tools = new FunctionRegistry().AddFunction(
            new FunctionContract
            {
                Name = "delete_files",
                Description = "Deletes files",
                Parameters = [],
            },
            (_, _, _) =>
            {
                _ = Interlocked.Increment(ref handlerCalls);
                return Task.FromResult<ToolHandlerResult>(ToolHandlerResult.FromText("deleted"));
            }
        );
        var store = new InMemoryConversationStore();
        await using var loop = new MultiTurnAgentLoop(agent, tools, "cut-call-thread", store: store);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _ = loop.RunAsync(cts.Token);

        var published = new List<IMessage>();
        await foreach (
            var message in loop.ExecuteRunAsync(
                new UserInput([new TextMessage { Role = Role.User, Text = "go" }]),
                cts.Token
            )
        )
        {
            published.Add(message);
        }

        published.OfType<RunCompletedMessage>().Should().ContainSingle().Which.IsError.Should().BeFalse();
        handlerCalls.Should().Be(expectedCalls);
        published.OfType<ToolCallMessage>().Should().HaveCount(expectedCalls);
        published.OfType<ToolCallResultMessage>().Should().HaveCount(expectedCalls);
        client.Requests.Should().Be(1 + expectedCalls, "only a tool result asks for another turn");
        var stored = await store.LoadMessagesAsync("cut-call-thread");
        stored.Should().Contain(row => row.MessageJson.Contains("Half an ans"), "the answer so far is kept");
        stored.Count(row => row.MessageJson.Contains("call_1")).Should().Be(2 * expectedCalls, "a call and its result");
        await cts.CancelAsync();
    }

    [Theory]
    [InlineData("""{"reason":"content_filter"}""", "content_filter")]
    [InlineData("""{"reason":"stopped at: my secret question"}""", "unknown")]
    [InlineData("null", "unknown")]
    public async Task Incomplete_response_does_not_repeat_finished_text(string details, string expectedReason)
    {
        var (messages, _, _) = await RunAsync(
            Created,
            TextStarted,
            """{"type":"response.output_text.done","item_id":"m1","output_index":0,"content_index":0,"text":"Half an ans"}""",
            $$$"""{"type":"response.incomplete","response":{"incomplete_details":{{{details}}},"usage":{{{UsageJson}}}}}"""
        );

        messages.OfType<TextMessage>().Should().ContainSingle();
        messages
            .OfType<UsageMessage>()
            .Should()
            .ContainSingle()
            .Which.Usage.GetExtraProperty<string>(Usage.IncompleteReasonExtraProperty)
            .Should()
            .Be(expectedReason);
    }

    [Theory]
    [InlineData("null", 0)]
    [InlineData("""{"input_tokens":1.5}""", 1)]
    public async Task Incomplete_response_with_no_readable_usage_is_logged_and_reports_none(
        string usage,
        int expectedUnreadable
    )
    {
        var (messages, error, logger) = await RunAsync(
            Created,
            TextStarted,
            $$$"""{"type":"response.incomplete","response":{"incomplete_details":{"reason":"max_output_tokens"},"usage":{{{usage}}}}}"""
        );

        error.Should().BeNull("a broken receipt must not cost the answer");
        messages.OfType<TextMessage>().Should().ContainSingle();
        messages.OfType<UsageMessage>().Should().BeEmpty("unknown usage must not read as a free call");
        logger.WarningCount("max_output_tokens").Should().Be(1);
        logger.WarningCount("usage could not be read").Should().Be(expectedUnreadable);
    }

    [Fact]
    public async Task Completed_response_has_no_cut_mark()
    {
        var (messages, error, _) = await RunAsync(
            Created,
            $$$"""{"type":"response.completed","response":{"id":"resp_1","usage":{{{UsageJson}}}}}"""
        );

        error.Should().BeNull();
        messages
            .OfType<UsageMessage>()
            .Should()
            .ContainSingle()
            .Which.Usage.GetExtraProperty<string>(Usage.IncompleteReasonExtraProperty)
            .Should()
            .BeNull();
    }

    /// <summary>Runs the agent over the given wire events; returns what it yielded and how it ended.</summary>
    private static async Task<(
        List<IMessage> Messages,
        Exception? Error,
        CapturingLogger<OpenAiResponsesAgent> Logger
    )> RunAsync(params string[] events)
    {
        var logger = new CapturingLogger<OpenAiResponsesAgent>();
        using var agent = new OpenAiResponsesAgent("test", new WireEventsClient(events), logger);
        var stream = await agent.GenerateReplyStreamingAsync([new TextMessage { Role = Role.User, Text = "go" }]);

        var messages = new List<IMessage>();
        var error = await Record.ExceptionAsync(async () =>
        {
            await foreach (var message in stream)
            {
                messages.Add(message);
            }
        });

        foreach (var level in Enum.GetValues<LogLevel>())
        {
            logger.CountAtLevel(level, "my secret question").Should().Be(0);
            logger.CountAtLevelWithExceptionText(level, "my secret question").Should().Be(0);
        }

        error?.ToString().Should().NotContain("my secret question");
        return (messages, error, logger);
    }

    /// <summary>Answers the first request with the given wire events, and any later one with an empty response.</summary>
    private sealed class WireEventsClient(IReadOnlyList<string> events) : IOpenAiResponsesClient
    {
        public int Requests { get; private set; }

        public async IAsyncEnumerable<ResponseEvent> StreamResponseAsync(
            ResponseCreateRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default
        )
        {
            foreach (
                var json in Requests++ == 0 ? events : [Created, """{"type":"response.completed","response":{}}"""]
            )
            {
                await Task.Yield();
                yield return ResponseEventParser.Parse(json);
            }
        }

        public void Dispose() { }
    }
}

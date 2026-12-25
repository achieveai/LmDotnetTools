using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AchieveAi.LmDotnetTools.LmCore.Agents;
using AchieveAi.LmDotnetTools.LmCore.Core;
using AchieveAi.LmDotnetTools.LmCore.Http;
using AchieveAi.LmDotnetTools.LmCore.Messages;
using AchieveAi.LmDotnetTools.LmCore.Middleware;
using AchieveAi.LmDotnetTools.LmCore.Models;
using AchieveAi.LmDotnetTools.LmLifecycle;
using AchieveAi.LmDotnetTools.LmLifecycle.Payloads;
using AchieveAi.LmDotnetTools.LmMultiTurn;
using AchieveAi.LmDotnetTools.LmMultiTurn.Lifecycle;
using AchieveAi.LmDotnetTools.LmMultiTurn.Messages;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence;
using AchieveAi.LmDotnetTools.LmTestUtils.Logging;
using FluentAssertions;
using LmMultiTurn.Tests.Lifecycle;
using LmMultiTurn.Tests.Persistence;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace LmMultiTurn.Tests;

/// <summary>
/// Tests for MultiTurnAgentLoop (raw LLM implementation).
/// </summary>
public class MultiTurnAgentLoopTests
{
    private readonly Mock<IStreamingAgent> _mockAgent = new();
    private readonly Mock<ILogger<MultiTurnAgentLoop>> _loggerMock = new();

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    public async Task Tool_images_reach_provider_but_not_history_or_next_run(int maxTurnsPerRun)
    {
        var requests = new List<IMessage[]>();
        _mockAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns<IEnumerable<IMessage>, GenerateReplyOptions, CancellationToken>(
                (messages, _, _) =>
                {
                    requests.Add([.. messages]);
                    IMessage reply =
                        requests.Count == 1
                            ? new ToolCallMessage
                            {
                                FunctionName = "screenshot",
                                FunctionArgs = "{}",
                                ToolCallId = "image-call",
                                Role = Role.Assistant,
                            }
                            : new TextMessage { Text = "Image inspected", Role = Role.Assistant };
                    return Task.FromResult(ToAsyncEnumerable([reply]));
                }
            );
        var registry = new FunctionRegistry();
        registry.AddFunction(
            new FunctionContract
            {
                Name = "screenshot",
                Description = "Read screenshot",
                Parameters = [],
            },
            (_, _, _) =>
                Task.FromResult<ToolHandlerResult>(
                    ToolHandlerResult.FromMultiModal(
                        "Screenshot evidence",
                        [new ImageToolResultBlock { Data = "AQID", MimeType = "image/png" }]
                    )
                )
        );
        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            registry,
            "image-thread",
            maxTurnsPerRun: maxTurnsPerRun
        );
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var runTask = loop.RunAsync(cts.Token);
        await foreach (
            var _ in loop.ExecuteRunAsync(
                new UserInput([new TextMessage { Text = "Inspect image", Role = Role.User }]),
                cts.Token
            )
        ) { }
        static IEnumerable<ToolCallResult> Results(IEnumerable<IMessage> messages) =>
            messages.SelectMany<IMessage, ToolCallResult>(m =>
                m switch
                {
                    ToolCallResultMessage single => new[] { single.ToToolCallResult() },
                    ToolsCallResultMessage batch => batch.ToolCallResults,
                    _ => [],
                }
            );
        Results(requests[1])
            .Single()
            .ContentBlocks.Should()
            .ContainSingle()
            .Which.Should()
            .BeOfType<ImageToolResultBlock>();
        if (maxTurnsPerRun == 1)
        {
            requests[1]
                .OfType<TextMessage>()
                .Should()
                .Contain(m => m.Text.Contains("maximum number of tool-use turns"));
        }
        loop.GetHistorySnapshot().OfType<ToolCallResultMessage>().Should().OnlyContain(r => r.ContentBlocks == null);
        await foreach (
            var _ in loop.ExecuteRunAsync(
                new UserInput([new TextMessage { Text = "Next run", Role = Role.User }]),
                cts.Token
            )
        ) { }
        Results(requests[2]).Should().OnlyContain(r => r.ContentBlocks == null);
        await cts.CancelAsync();
        await runTask;
    }

    [Fact]
    public async Task Tool_images_respect_the_4_MiB_single_and_8_MiB_run_budgets_at_their_boundaries()
    {
        const int MiB = 1024 * 1024;
        // One screenshot per turn: exactly 4 MiB (kept), 4 MiB + 1 (over the single-image cap), exactly
        // 4 MiB again (fills the run budget to exactly 8 MiB, kept), then 1 byte (over the run budget).
        int[] sizes = [4 * MiB, (4 * MiB) + 1, 4 * MiB, 1];
        var requests = new List<IMessage[]>();
        _mockAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns<IEnumerable<IMessage>, GenerateReplyOptions, CancellationToken>(
                (messages, _, _) =>
                {
                    requests.Add([.. messages]);
                    var turn = requests.Count - 1;
                    IMessage reply =
                        turn < sizes.Length
                            ? new ToolCallMessage
                            {
                                FunctionName = "screenshot",
                                FunctionArgs = $$"""{"size":{{sizes[turn]}}}""",
                                ToolCallId = $"image-{turn}",
                                Role = Role.Assistant,
                            }
                            : new TextMessage { Text = "Images inspected", Role = Role.Assistant };
                    return Task.FromResult(ToAsyncEnumerable([reply]));
                }
            );
        var registry = new FunctionRegistry();
        registry.AddFunction(
            new FunctionContract
            {
                Name = "screenshot",
                Description = "Read screenshot",
                Parameters = [],
            },
            (args, _, _) =>
            {
                var size = System.Text.Json.JsonDocument.Parse(args).RootElement.GetProperty("size").GetInt32();
                return Task.FromResult<ToolHandlerResult>(
                    ToolHandlerResult.FromMultiModal(
                        "Screenshot evidence",
                        [new ImageToolResultBlock { Data = new string('A', size), MimeType = "image/png" }]
                    )
                );
            }
        );
        await using var loop = new MultiTurnAgentLoop(_mockAgent.Object, registry, "budget-thread");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var runTask = loop.RunAsync(cts.Token);
        await foreach (
            var _ in loop.ExecuteRunAsync(
                new UserInput([new TextMessage { Text = "Inspect images", Role = Role.User }]),
                cts.Token
            )
        ) { }

        requests.Should().HaveCount(sizes.Length + 1);
        var withImages = requests[^1]
            .SelectMany<IMessage, ToolCallResult>(m =>
                m switch
                {
                    ToolCallResultMessage single => new[] { single.ToToolCallResult() },
                    ToolsCallResultMessage batch => batch.ToolCallResults,
                    _ => [],
                }
            )
            .Where(r => r.ContentBlocks is { Count: > 0 })
            .Select(r => r.ToolCallId);
        withImages.Should().BeEquivalentTo(["image-0", "image-2"]);
        await cts.CancelAsync();
        await runTask;
    }

    [Fact]
    public void Constructor_ThrowsOnNullProviderAgent()
    {
        // Arrange
        var registry = new FunctionRegistry();

        // Act & Assert
        var act = () => new MultiTurnAgentLoop(null!, registry, "thread-1");
        act.Should().Throw<ArgumentNullException>().WithParameterName("providerAgent");
    }

    [Fact]
    public void Constructor_ThrowsOnNullFunctionRegistry()
    {
        // Arrange & Act & Assert
        var act = () => new MultiTurnAgentLoop(_mockAgent.Object, null!, "thread-1");
        act.Should().Throw<ArgumentNullException>().WithParameterName("functionRegistry");
    }

    [Fact]
    public void Constructor_ThrowsOnNullThreadId()
    {
        // Arrange
        var registry = new FunctionRegistry();

        // Act & Assert
        var act = () => new MultiTurnAgentLoop(_mockAgent.Object, registry, null!);
        act.Should().Throw<ArgumentNullException>().WithParameterName("threadId");
    }

    [Fact]
    public async Task ExecuteRunAsync_ProcessesSimpleTextResponse()
    {
        // Arrange
        var responseMessage = new TextMessage { Text = "Hello! How can I help you?", Role = Role.Assistant };

        SetupMockAgentResponse([responseMessage]);

        var registry = new FunctionRegistry();
        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            registry,
            "test-thread",
            logger: _loggerMock.Object
        );

        using var cts = new CancellationTokenSource();
        var runTask = loop.RunAsync(cts.Token);

        // Act
        var userInput = new UserInput([new TextMessage { Text = "Hi", Role = Role.User }], InputId: "test-input");

        var messages = new List<IMessage>();
        await foreach (var msg in loop.ExecuteRunAsync(userInput, cts.Token))
        {
            messages.Add(msg);
        }

        // Assert
        messages.OfType<RunAssignmentMessage>().Should().NotBeEmpty();
        messages.OfType<TextMessage>().Should().Contain(m => m.Text == "Hello! How can I help you?");
        messages.OfType<RunCompletedMessage>().Should().NotBeEmpty();

        // Cleanup
        await cts.CancelAsync();
    }

    [Fact]
    public async Task ExecuteRunAsync_HandlesToolCalls()
    {
        // Arrange
        var toolCallMessage = new ToolCallMessage
        {
            FunctionName = "get_weather",
            FunctionArgs = "{\"location\": \"Seattle\"}",
            ToolCallId = "call_123",
            Role = Role.Assistant,
        };

        var finalMessage = new TextMessage { Text = "The weather in Seattle is sunny!", Role = Role.Assistant };

        // First call returns tool call, second call returns final message
        var callCount = 0;
        _mockAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns<IEnumerable<IMessage>, GenerateReplyOptions, CancellationToken>(
                (_, _, ct) =>
                {
                    callCount++;
                    if (callCount == 1)
                    {
                        return Task.FromResult(ToAsyncEnumerable([toolCallMessage]));
                    }

                    return Task.FromResult(ToAsyncEnumerable([finalMessage]));
                }
            );

        var registry = new FunctionRegistry();
        var weatherContract = new FunctionContract
        {
            Name = "get_weather",
            Description = "Get weather for a location",
            Parameters =
            [
                new FunctionParameterContract
                {
                    Name = "location",
                    Description = "The location to get weather for",
                    ParameterType = new JsonSchemaObject { Type = JsonSchemaTypeHelper.ToType("string") },
                    IsRequired = true,
                },
            ],
        };
        registry.AddFunction(
            weatherContract,
            (_, _, _) =>
                Task.FromResult<ToolHandlerResult>(
                    ToolHandlerResult.FromText("{\"temperature\": \"72F\", \"condition\": \"sunny\"}")
                )
        );

        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            registry,
            "test-thread",
            logger: _loggerMock.Object
        );

        using var cts = new CancellationTokenSource();
        var runTask = loop.RunAsync(cts.Token);

        // Act
        var userInput = new UserInput([new TextMessage { Text = "What's the weather in Seattle?", Role = Role.User }]);

        var messages = new List<IMessage>();
        await foreach (var msg in loop.ExecuteRunAsync(userInput, cts.Token))
        {
            messages.Add(msg);
        }

        // Assert
        messages.OfType<RunAssignmentMessage>().Should().NotBeEmpty();
        messages.OfType<ToolCallMessage>().Should().Contain(tc => tc.FunctionName == "get_weather");
        messages.OfType<ToolCallResultMessage>().Should().NotBeEmpty();
        messages.OfType<TextMessage>().Should().Contain(m => m.Text == "The weather in Seattle is sunny!");
        messages.OfType<RunCompletedMessage>().Should().NotBeEmpty();

        // Cleanup
        await cts.CancelAsync();
    }

    // BUG H3b: tool_call_result messages must carry a non-null MessageOrderIdx consistent with
    // their ordering, so the client merge/order logic (keyed partly on messageOrderIdx) does not
    // drop them. The loop publishes locally-executed tool results out-of-band (not through the
    // MessageTransformation middleware that stamps ordering), so without an explicit stamp they
    // reach subscribers with MessageOrderIdx == null.
    [Fact]
    public async Task ExecuteRunAsync_LocalToolResult_CarriesMessageOrderIdx()
    {
        // Arrange
        // GenerationId present so the pipeline assigns ordering, as it does for a real run.
        var toolCallMessage = new ToolCallMessage
        {
            FunctionName = "get_weather",
            FunctionArgs = "{\"location\": \"Seattle\"}",
            ToolCallId = "call_123",
            Role = Role.Assistant,
            GenerationId = "gen1",
        };
        var finalMessage = new TextMessage
        {
            Text = "Done!",
            Role = Role.Assistant,
            GenerationId = "gen1",
        };

        var callCount = 0;
        _mockAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns<IEnumerable<IMessage>, GenerateReplyOptions, CancellationToken>(
                (_, _, _) =>
                {
                    callCount++;
                    return Task.FromResult(
                        callCount == 1 ? ToAsyncEnumerable([toolCallMessage]) : ToAsyncEnumerable([finalMessage])
                    );
                }
            );

        var registry = new FunctionRegistry();
        var weatherContract = new FunctionContract
        {
            Name = "get_weather",
            Description = "Get weather for a location",
            Parameters =
            [
                new FunctionParameterContract
                {
                    Name = "location",
                    Description = "The location to get weather for",
                    ParameterType = new JsonSchemaObject { Type = JsonSchemaTypeHelper.ToType("string") },
                    IsRequired = true,
                },
            ],
        };
        registry.AddFunction(
            weatherContract,
            (_, _, _) => Task.FromResult<ToolHandlerResult>(ToolHandlerResult.FromText("{\"temperature\": \"72F\"}"))
        );

        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            registry,
            "test-thread",
            logger: _loggerMock.Object
        );

        using var cts = new CancellationTokenSource();
        var runTask = loop.RunAsync(cts.Token);

        var userInput = new UserInput([new TextMessage { Text = "What's the weather in Seattle?", Role = Role.User }]);

        var messages = new List<IMessage>();
        await foreach (var msg in loop.ExecuteRunAsync(userInput, cts.Token))
        {
            messages.Add(msg);
        }

        // Assert — the published tool result carries a non-null MessageOrderIdx.
        var results = messages.OfType<ToolCallResultMessage>().ToList();
        results.Should().NotBeEmpty();
        results.Should().OnlyContain(r => r.MessageOrderIdx != null);

        await cts.CancelAsync();
    }

    // Multi-turn message identity: each agentic TURN within a run must advertise a DISTINCT
    // generationId via options.GenerationId. The client merge key is
    // kind-runId-generationId-messageOrderIdx and messageOrderIdx resets every turn (a fresh
    // OrderingState per streaming invocation), so a run-scoped generationId makes turn N and turn N+1
    // collide — later turns' reasoning/text collapse onto the first block (#105/H1 over-corrected
    // from per-message to per-run; per-turn is the correct middle). A per-turn generationId stays
    // consistent WITHIN a turn (so a turn's tool_call + tool_call_result still share an id — the
    // #105 grouping requirement) while keeping turns distinct.
    [Fact]
    public async Task ExecuteRunAsync_MultiTurn_AssignsDistinctGenerationIdPerTurn()
    {
        // Arrange: turn 1 emits a tool call (forces a 2nd turn); turn 2 emits final text.
        var toolCallMessage = new ToolCallMessage
        {
            FunctionName = "get_weather",
            FunctionArgs = "{\"location\": \"Seattle\"}",
            ToolCallId = "call_123",
            Role = Role.Assistant,
        };
        var finalMessage = new TextMessage { Text = "Done!", Role = Role.Assistant };

        var capturedGenerationIds = new List<string?>();
        var callCount = 0;
        _mockAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns<IEnumerable<IMessage>, GenerateReplyOptions, CancellationToken>(
                (_, options, _) =>
                {
                    capturedGenerationIds.Add(options.GenerationId);
                    callCount++;
                    return Task.FromResult(
                        callCount == 1 ? ToAsyncEnumerable([toolCallMessage]) : ToAsyncEnumerable([finalMessage])
                    );
                }
            );

        var registry = new FunctionRegistry();
        var weatherContract = new FunctionContract
        {
            Name = "get_weather",
            Description = "Get weather for a location",
            Parameters =
            [
                new FunctionParameterContract
                {
                    Name = "location",
                    Description = "The location to get weather for",
                    ParameterType = new JsonSchemaObject { Type = JsonSchemaTypeHelper.ToType("string") },
                    IsRequired = true,
                },
            ],
        };
        registry.AddFunction(
            weatherContract,
            (_, _, _) => Task.FromResult<ToolHandlerResult>(ToolHandlerResult.FromText("{\"temperature\": \"72F\"}"))
        );

        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            registry,
            "test-thread",
            logger: _loggerMock.Object
        );

        using var cts = new CancellationTokenSource();
        var runTask = loop.RunAsync(cts.Token);

        var userInput = new UserInput([new TextMessage { Text = "What's the weather in Seattle?", Role = Role.User }]);

        var messages = new List<IMessage>();
        await foreach (var msg in loop.ExecuteRunAsync(userInput, cts.Token))
        {
            messages.Add(msg);
        }

        // Assert — two turns ran, each advertised a non-empty generationId, and they DIFFER.
        capturedGenerationIds.Should().HaveCount(2, "the tool call should force a second turn");
        capturedGenerationIds
            .Should()
            .OnlyContain(
                g => !string.IsNullOrEmpty(g),
                "every turn must advertise a run generationId so WithIds can stamp it onto messages"
            );
        capturedGenerationIds[0]
            .Should()
            .NotBe(
                capturedGenerationIds[1],
                "each agentic turn must advertise a DISTINCT generationId so the client merge key "
                    + "(kind-runId-generationId-messageOrderIdx) stays unique across turns when messageOrderIdx resets"
            );

        await cts.CancelAsync();
    }

    [Fact]
    public async Task ExecuteRunAsync_WithProviderServerToolCall_DoesNotExecuteLocalToolHandler()
    {
        var providerToolCall = new ToolCallMessage
        {
            FunctionName = "web_search",
            FunctionArgs = """{"query":"latest ai news"}""",
            ToolCallId = "srvtoolu_123",
            ExecutionTarget = ExecutionTarget.ProviderServer,
            Role = Role.Assistant,
        };

        var finalMessage = new TextMessage
        {
            Text = "I searched the web and found the latest updates.",
            Role = Role.Assistant,
        };

        _mockAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns(Task.FromResult(ToAsyncEnumerable([providerToolCall, finalMessage])));

        var registry = new FunctionRegistry();
        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            registry,
            "test-thread",
            logger: _loggerMock.Object
        );

        using var cts = new CancellationTokenSource();
        var runTask = loop.RunAsync(cts.Token);

        var userInput = new UserInput([new TextMessage { Text = "Find latest AI news", Role = Role.User }]);

        var messages = new List<IMessage>();
        await foreach (var msg in loop.ExecuteRunAsync(userInput, cts.Token))
        {
            messages.Add(msg);
        }

        messages
            .OfType<ToolCallMessage>()
            .Should()
            .ContainSingle(tc =>
                tc.ToolCallId == "srvtoolu_123" && tc.ExecutionTarget == ExecutionTarget.ProviderServer
            );
        messages.OfType<ToolCallResultMessage>().Should().BeEmpty();
        messages
            .OfType<TextMessage>()
            .Should()
            .Contain(m => m.Text == "I searched the web and found the latest updates.");

        _mockAgent.Verify(
            a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                ),
            Times.Once
        );

        await cts.CancelAsync();
    }

    [Fact]
    public async Task SendAsync_ReturnsRunAssignment()
    {
        // Arrange
        SetupMockAgentResponse([new TextMessage { Text = "OK", Role = Role.Assistant }]);

        var registry = new FunctionRegistry();
        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            registry,
            "test-thread",
            logger: _loggerMock.Object
        );

        using var cts = new CancellationTokenSource();
        var runTask = loop.RunAsync(cts.Token);

        // Act
        var messages = new List<IMessage>
        {
            new TextMessage { Text = "Hello", Role = Role.User },
        };
        var receipt = await loop.SendAsync(messages, "my-input-id");

        // Assert - SendAsync returns SendReceipt (fire-and-forget), not RunAssignment
        receipt.Should().NotBeNull();
        receipt.ReceiptId.Should().NotBeNullOrEmpty();
        receipt.InputId.Should().Be("my-input-id");

        // Wait for processing
        await Task.Delay(200);

        // Cleanup
        await cts.CancelAsync();
    }

    [Fact]
    public async Task SubscribeAsync_ReceivesAllMessages()
    {
        // Arrange
        var responseMessage = new TextMessage { Text = "Response", Role = Role.Assistant };
        SetupMockAgentResponse([responseMessage]);

        var registry = new FunctionRegistry();
        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            registry,
            "test-thread",
            logger: _loggerMock.Object
        );

        using var cts = new CancellationTokenSource();
        var runTask = loop.RunAsync(cts.Token);

        // A concurrent collection, not a List: the subscriber loop below appends from a thread-pool
        // thread while the assertions read here, and List<T> is not safe across that boundary.
        var receivedMessages = new System.Collections.Concurrent.ConcurrentQueue<IMessage>();
        var subscribeTask = Task.Run(async () =>
        {
            await foreach (var msg in loop.SubscribeAsync(cts.Token))
            {
                receivedMessages.Enqueue(msg);
            }
        });

        // Give time for subscription
        await Task.Delay(100);

        // Act
        await loop.SendAsync([new TextMessage { Text = "Hi", Role = Role.User }]);

        // Poll for the run's completion rather than sleeping a fixed 300 ms and hoping. That fixed
        // wait is exactly what failed on CI: RunAssignment and the assistant text had both arrived,
        // and only RunCompletedMessage had not — the run was still finishing, not broken.
        IMessage[] received = [];
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            received = [.. receivedMessages];
            if (received.OfType<RunCompletedMessage>().Any())
            {
                break;
            }

            await Task.Delay(25);
        }

        // Assert
        received.Should().NotBeEmpty();
        received.OfType<RunAssignmentMessage>().Should().NotBeEmpty();
        received.OfType<TextMessage>().Should().NotBeEmpty();
        received.OfType<RunCompletedMessage>().Should().NotBeEmpty();

        // Cleanup
        await cts.CancelAsync();
    }

    // Wrap-up on turn-cap hit: when a run exhausts its turn budget while the model is still
    // calling tools, the loop must run one final synthesizing turn so the run ends on an assistant
    // status message instead of a bare tool result left mid-stream. Here the wrap-up turn's model
    // call DOES produce text, so that text becomes the final message.
    [Fact]
    public async Task ExecuteRunAsync_CapHit_RunsWrapUpTurn_WithModelSummary()
    {
        // Arrange: a tool call the loop will execute, and a wrap-up summary the model returns once
        // it is told not to call more tools (the turn AFTER the cap is hit).
        var toolCallMessage = new ToolCallMessage
        {
            FunctionName = "get_weather",
            FunctionArgs = "{\"location\": \"Seattle\"}",
            ToolCallId = "call_loop",
            Role = Role.Assistant,
        };
        var wrapUpSummary = new TextMessage
        {
            Text = "I gathered the weather but ran out of turns; here is the final status.",
            Role = Role.Assistant,
        };

        // Every normal turn returns a tool call (so the run never completes naturally and burns the
        // whole budget). The wrap-up turn is the extra call AFTER the cap; return the summary there.
        var callCount = 0;
        _mockAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns<IEnumerable<IMessage>, GenerateReplyOptions, CancellationToken>(
                (msgs, _, _) =>
                {
                    callCount++;
                    // The wrap-up turn is identifiable by its injected instruction (a trailing user
                    // message telling the model not to call more tools).
                    var isWrapUp = msgs.OfType<TextMessage>()
                        .Any(m => m.Role == Role.User && m.Text.Contains("maximum number of tool-use turns"));
                    return Task.FromResult(
                        isWrapUp ? ToAsyncEnumerable([wrapUpSummary]) : ToAsyncEnumerable([toolCallMessage])
                    );
                }
            );

        var registry = new FunctionRegistry();
        registry.AddFunction(
            new FunctionContract
            {
                Name = "get_weather",
                Description = "Get weather for a location",
                Parameters =
                [
                    new FunctionParameterContract
                    {
                        Name = "location",
                        Description = "The location to get weather for",
                        ParameterType = new JsonSchemaObject { Type = JsonSchemaTypeHelper.ToType("string") },
                        IsRequired = true,
                    },
                ],
            },
            (_, _, _) => Task.FromResult<ToolHandlerResult>(ToolHandlerResult.FromText("{\"temperature\": \"72F\"}"))
        );

        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            registry,
            "test-thread",
            maxTurnsPerRun: 2,
            logger: _loggerMock.Object
        );

        using var cts = new CancellationTokenSource();
        var runTask = loop.RunAsync(cts.Token);

        var userInput = new UserInput([new TextMessage { Text = "What's the weather in Seattle?", Role = Role.User }]);

        // Act
        var messages = new List<IMessage>();
        await foreach (var msg in loop.ExecuteRunAsync(userInput, cts.Token))
        {
            messages.Add(msg);
        }

        // Assert: the run ends on the model's wrap-up text (not a bare tool result), and completes.
        messages.OfType<TextMessage>().Should().Contain(m => m.Text == wrapUpSummary.Text);
        messages.OfType<RunCompletedMessage>().Should().NotBeEmpty();

        // The last content message before completion is assistant text, not a tool result.
        var lastContent = messages.LastOrDefault(m => m is TextMessage or ToolCallResultMessage);
        lastContent.Should().BeOfType<TextMessage>();

        await cts.CancelAsync();
    }

    [Fact]
    public async Task ExecuteRunAsync_CapHit_ReportsWrapUpAsLifecycleTurn()
    {
        var toolCall = new ToolCallMessage
        {
            FunctionName = "get_weather",
            FunctionArgs = "{\"location\":\"Seattle\"}",
            ToolCallId = "call_lifecycle",
            Role = Role.Assistant,
        };
        var callCount = 0;
        _mockAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns<IEnumerable<IMessage>, GenerateReplyOptions, CancellationToken>(
                (messages, _, _) =>
                {
                    callCount++;
                    var wrapUp = messages
                        .OfType<TextMessage>()
                        .Any(m => m.Role == Role.User && m.Text.Contains("maximum number of tool-use turns"));
                    List<IMessage> reply = wrapUp
                        ? [new TextMessage { Text = "final", Role = Role.Assistant }]
                        : [toolCall];
                    return Task.FromResult(ToAsyncEnumerable(reply));
                }
            );

        var registry = new FunctionRegistry();
        registry.AddFunction(
            new FunctionContract
            {
                Name = "get_weather",
                Description = "weather",
                Parameters =
                [
                    new FunctionParameterContract
                    {
                        Name = "location",
                        ParameterType = JsonSchemaObject.String(),
                        IsRequired = true,
                    },
                ],
            },
            (_, _, _) => Task.FromResult<ToolHandlerResult>(ToolHandlerResult.FromText("ok"))
        );
        var publisher = new RecordingLifecyclePublisher();
        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            registry,
            "wrap-lifecycle-thread",
            maxTurnsPerRun: 1,
            lifecycleServices: new MultiTurnLifecycleServices { Publisher = publisher }
        );
        using var cts = new CancellationTokenSource();
        _ = loop.RunAsync(cts.Token);

        await foreach (
            var _ in loop.ExecuteRunAsync(new UserInput([new TextMessage { Text = "go", Role = Role.User }]), cts.Token)
        ) { }

        publisher.EventTypes.Count(t => t == LifecycleEventTypes.TurnCompleted).Should().Be(2);
        var wrapUpTurn = publisher.Payloads<TurnCompletedPayload>(LifecycleEventTypes.TurnCompleted)[1];
        wrapUpTurn.MessageCount.Should().Be(1);
        wrapUpTurn.ToolCallCount.Should().Be(0);
        publisher
            .Payloads<RunCompletedPayload>(LifecycleEventTypes.RunCompleted)
            .Should()
            .ContainSingle()
            .Which.TurnCount.Should()
            .Be(2);
        callCount.Should().Be(2);
        await cts.CancelAsync();
    }

    [Fact]
    public async Task ExecuteRunAsync_CapHit_WrapUpProviderFailureReportsErrorTurn()
    {
        var toolCall = new ToolCallMessage
        {
            FunctionName = "get_weather",
            FunctionArgs = "{\"location\":\"Seattle\"}",
            ToolCallId = "call_error",
            Role = Role.Assistant,
        };
        var callCount = 0;
        _mockAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns<IEnumerable<IMessage>, GenerateReplyOptions, CancellationToken>(
                (_, _, _) =>
                {
                    if (Interlocked.Increment(ref callCount) == 2)
                    {
                        throw new InvalidOperationException("wrap-up failed");
                    }

                    return Task.FromResult(ToAsyncEnumerable([toolCall]));
                }
            );
        var registry = new FunctionRegistry();
        registry.AddFunction(
            new FunctionContract
            {
                Name = "get_weather",
                Description = "weather",
                Parameters =
                [
                    new FunctionParameterContract
                    {
                        Name = "location",
                        ParameterType = JsonSchemaObject.String(),
                        IsRequired = true,
                    },
                ],
            },
            (_, _, _) => Task.FromResult<ToolHandlerResult>(ToolHandlerResult.FromText("ok"))
        );
        var publisher = new RecordingLifecyclePublisher();
        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            registry,
            "wrap-error-thread",
            maxTurnsPerRun: 1,
            lifecycleServices: new MultiTurnLifecycleServices { Publisher = publisher }
        );
        using var cts = new CancellationTokenSource();
        _ = loop.RunAsync(cts.Token);

        await foreach (
            var _ in loop.ExecuteRunAsync(new UserInput([new TextMessage { Text = "go", Role = Role.User }]), cts.Token)
        ) { }

        var wrapUpTurn = publisher.Payloads<TurnCompletedPayload>(LifecycleEventTypes.TurnCompleted)[1];
        wrapUpTurn.Outcome.Should().Be(LifecycleTurnOutcomes.Error);
        wrapUpTurn.MessageCount.Should().Be(1, "the deterministic fallback is still observed");
        await cts.CancelAsync();
    }

    // Wrap-up on turn-cap hit, fallback path: if the model keeps emitting tool calls even in the
    // wrap-up turn (ignoring the instruction), the loop must NOT execute them and must still close
    // the run on a deterministic assistant status message so it never dead-ends on a tool result.
    [Fact]
    public async Task ExecuteRunAsync_CapHit_WrapUpModelStillCallsTools_PublishesFallbackStatus()
    {
        // Arrange: EVERY turn (including the wrap-up turn) returns only a tool call.
        var toolCallMessage = new ToolCallMessage
        {
            FunctionName = "get_weather",
            FunctionArgs = "{\"location\": \"Seattle\"}",
            ToolCallId = "call_loop",
            Role = Role.Assistant,
        };

        var toolExecutions = 0;
        _mockAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns(Task.FromResult(ToAsyncEnumerable([toolCallMessage])));

        var registry = new FunctionRegistry();
        registry.AddFunction(
            new FunctionContract
            {
                Name = "get_weather",
                Description = "Get weather for a location",
                Parameters =
                [
                    new FunctionParameterContract
                    {
                        Name = "location",
                        Description = "The location to get weather for",
                        ParameterType = new JsonSchemaObject { Type = JsonSchemaTypeHelper.ToType("string") },
                        IsRequired = true,
                    },
                ],
            },
            (_, _, _) =>
            {
                Interlocked.Increment(ref toolExecutions);
                return Task.FromResult<ToolHandlerResult>(ToolHandlerResult.FromText("{\"temperature\": \"72F\"}"));
            }
        );

        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            registry,
            "test-thread",
            maxTurnsPerRun: 2,
            logger: _loggerMock.Object
        );

        using var cts = new CancellationTokenSource();
        var runTask = loop.RunAsync(cts.Token);

        var userInput = new UserInput([new TextMessage { Text = "What's the weather in Seattle?", Role = Role.User }]);

        // Act
        var messages = new List<IMessage>();
        await foreach (var msg in loop.ExecuteRunAsync(userInput, cts.Token))
        {
            messages.Add(msg);
        }

        // Assert: a deterministic assistant status message closes the run.
        var finalText = messages.OfType<TextMessage>().LastOrDefault(m => m.Role == Role.Assistant);
        finalText.Should().NotBeNull();
        finalText!.Text.Should().Contain("maximum number of tool-use turns");
        messages.OfType<RunCompletedMessage>().Should().NotBeEmpty();

        // The last content message is the fallback assistant status, not a tool result.
        var lastContent = messages.LastOrDefault(m => m is TextMessage or ToolCallResultMessage);
        lastContent.Should().BeOfType<TextMessage>();

        // The wrap-up turn's tool call must NOT have been executed: exactly the budgeted turns ran
        // a tool (maxTurnsPerRun = 2), and the wrap-up turn added none.
        toolExecutions.Should().Be(2);

        await cts.CancelAsync();
    }

    // #693 — the context-window remediation suffix must be earned by the EXCEPTION, not by the size of
    // the history alone. A large history used to turn every failure (a disposed HttpClient, a deferred-
    // tool programming error) into "reduce scope or use a bigger-window model".
    private const string OverflowAdvice = "bigger-window model";

    // ~600k serialized chars → ~150k tokens est: comfortably past the 100k "large conversation" bar.
    private const int LargeHistoryChars = 600_000;

    [Fact]
    public async Task ExecuteRunAsync_LargeHistory_ObjectDisposedException_GetsNoOverflowAdvice()
    {
        var error = await RunFailingProviderAsync(new ObjectDisposedException("HttpClient"), LargeHistoryChars);

        error.Should().NotBeNull();
        error!.Message.Should().Contain("HttpClient", "the real failure must still be reported");
        error.Message.Should().NotContain(OverflowAdvice, "a disposed client is a lifecycle defect, not an overflow");
    }

    [Fact]
    public async Task ExecuteRunAsync_LargeHistory_TransportAbort_KeepsLikelyOverflowAdvice()
    {
        // Message-only shape (HttpRequestError left Unknown) so the in-turn ResponseEnded retry does not
        // absorb it and it reaches the run-level classification.
        var error = await RunFailingProviderAsync(
            new HttpRequestException("The response ended prematurely."),
            LargeHistoryChars
        );

        error.Should().NotBeNull();
        error!.Message.Should().Contain(OverflowAdvice, "a stream abort on a huge history is the overflow shape");
        error.Message.Should().Contain("likely exceeded");
    }

    [Fact]
    public async Task ExecuteRunAsync_SmallHistory_ProviderOverflow400_GetsOverflowAdvice()
    {
        // The exception HttpRetryHelper throws for a non-retryable status, with Anthropic's overflow body.
        var overflow = new ProviderHttpException(
            HttpStatusCode.BadRequest,
            "Bad Request",
            """{"type":"error","error":{"type":"invalid_request_error","message":"prompt is too long: 213462 tokens > 200000 maximum"}}"""
        );

        var error = await RunFailingProviderAsync(overflow, inputChars: 10);

        error.Should().NotBeNull();
        error!
            .Message.Should()
            .Contain(OverflowAdvice, "a provider that SAYS it overflowed does not need a big history");
    }

    [Fact]
    public async Task ExecuteRunAsync_ResponseFailedInsideTheStream_FailsTheRun_KeepsItsUsage_AndHidesTheProvidersText()
    {
        const string secret = "SECRET-PROMPT-TEXT";
        var usage = new Usage
        {
            PromptTokens = 120,
            CompletionTokens = 30,
            TotalTokens = 150,
        };
        async IAsyncEnumerable<IMessage> FailedResponse()
        {
            yield return new TextUpdateMessage { Text = "Half", Role = Role.Assistant };
            yield return new UsageMessage { Usage = usage, Role = Role.Assistant };
            await Task.Yield();
            throw new ProviderResponseFailedException(
                JsonSerializer.Deserialize<JsonElement>(
                    $$$"""{"error":{"code":"server_error","message":"broke on {{{secret}}}"}}"""
                ),
                usage
            );
        }

        _mockAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns(() => Task.FromResult(FailedResponse()));

        var (turn, run) = await RunFailingRunAsync(inputChars: 10);

        turn.Outcome.Should().Be(LifecycleTurnOutcomes.Error);
        turn.Usage.Should().NotBeNull();
        turn.Usage!.TotalTokens.Should().Be(150, "the provider charged for the failed response once");
        run.Error!.Message.Should().Contain("server_error").And.NotContain(secret);
    }

    /// <summary>
    /// Drives one run whose provider call throws <paramref name="providerFailure"/> after a user message of
    /// <paramref name="inputChars"/> characters has entered history, and returns the run_completed error.
    /// </summary>
    private async Task<LifecycleError?> RunFailingProviderAsync(Exception providerFailure, int inputChars)
    {
        _mockAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ThrowsAsync(providerFailure);

        return (await RunFailingRunAsync(inputChars)).Run.Error;
    }

    /// <summary>Runs one turn on the mock agent as set up, and returns how the turn and its failed run ended.</summary>
    private async Task<(TurnCompletedPayload Turn, RunCompletedPayload Run)> RunFailingRunAsync(int inputChars)
    {
        var publisher = new RecordingLifecyclePublisher();
        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            new FunctionRegistry(),
            "overflow-classification-thread",
            lifecycleServices: new MultiTurnLifecycleServices { Publisher = publisher }
        );
        using var cts = new CancellationTokenSource();
        _ = loop.RunAsync(cts.Token);

        var input = new UserInput([new TextMessage { Text = new string('x', inputChars), Role = Role.User }]);
        await foreach (var _ in loop.ExecuteRunAsync(input, cts.Token)) { }

        var completed = publisher
            .Payloads<RunCompletedPayload>(LifecycleEventTypes.RunCompleted)
            .Should()
            .ContainSingle()
            .Which;
        completed.Outcome.Should().Be(LifecycleRunOutcomes.Error);
        await cts.CancelAsync();
        return (publisher.Payloads<TurnCompletedPayload>(LifecycleEventTypes.TurnCompleted).Single(), completed);
    }

    private void SetupMockAgentResponse(List<IMessage> messages)
    {
        _mockAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns(Task.FromResult(ToAsyncEnumerable(messages)));
    }

    /// <summary>The save-wait budget these tests configure.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(200);

    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Run_completion_is_published_only_once_the_runs_rows_are_in_the_store()
    {
        // A sub-agent roster reports a child finished from its RunCompletedMessage, and the focus view then
        // replays the child's transcript from the store. A slow store write used to lose that race: the
        // completion went out while the answer was still being saved, and the replay came back without it.
        const string ThreadId = "held-answer-thread";
        SetupMockAgentResponse([new TextMessage { Text = "answer", Role = Role.Assistant }]);
        var store = new AppendGateStore(new InMemoryConversationStore(), holds: IsAnswer);
        var logger = new CapturingLogger<MultiTurnAgentLoop>();
        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            new FunctionRegistry(),
            ThreadId,
            store: store,
            logger: logger
        );
        var probe = new RunCompletionProbe<IReadOnlyList<string>>(
            loop,
            _ => SaveWait.StoredTextsAsync(store, ThreadId)
        );
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _ = loop.RunAsync(cts.Token);
        try
        {
            var run = SaveWait.RunAsync(loop, "hi", cts.Token);

            // The run has reached its end while the answer's save is held open.
            await store.FirstHeld.WaitAsync(cts.Token);
            await probe.Waiting.WaitAsync(cts.Token);
            // Unfixed, the completion is published at once; fixed, it is not while the row is held.
            await Task.Delay(250, cts.Token);
            probe.Published.Should().BeEmpty("the run must not report completion while its answer is unsaved");

            store.Release();
            var completed = await run.WaitAsync(cts.Token);

            completed.IsError.Should().BeFalse();
            probe
                .Published.Should()
                .ContainSingle()
                .Which.Observed.Should()
                .Equal(["hi", "answer"], "a reader acting on the completion must find the whole run saved");
            logger.WarningCount(SaveWait.Unfinished).Should().Be(0, "a released save finishes well inside the budget");
        }
        finally
        {
            store.Release();
            await cts.CancelAsync();
        }
    }

    [Fact]
    public async Task A_store_that_refuses_every_append_still_lets_the_run_complete_promptly()
    {
        // Each failed save is caught and logged where it happens, so completion has nothing left to wait for.
        // Metadata writes go through untouched.
        const string ThreadId = "refused-append-thread";
        SetupMockAgentResponse([new TextMessage { Text = "answer", Role = Role.Assistant }]);
        var store = new AppendGateStore(new InMemoryConversationStore(), refuse: true);
        var logger = new CapturingLogger<MultiTurnAgentLoop>();
        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            new FunctionRegistry(),
            ThreadId,
            store: store,
            logger: logger
        );
        var probe = new RunCompletionProbe<IReadOnlyList<string>>(
            loop,
            _ => SaveWait.StoredTextsAsync(store, ThreadId)
        );
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _ = loop.RunAsync(cts.Token);

        // Well inside the 10 s save-wait budget, so a completion that only came by timing out fails here.
        var completed = await SaveWait.RunAsync(loop, "hi", cts.Token).WaitAsync(Watchdog, cts.Token);

        completed.IsError.Should().BeFalse(completed.ErrorMessage);
        store.Refused.Should().BeGreaterThanOrEqualTo(2, "the user row and the answer were both refused");
        probe.Published.Should().ContainSingle().Which.Observed.Should().BeEmpty();
        logger
            .WarningCount("Failed to persist message")
            .Should()
            .BeGreaterThanOrEqualTo(2, "each refused save is reported where it fails");
        logger
            .WarningCount(SaveWait.Unfinished)
            .Should()
            .Be(0, "a refused save fails at once; nothing is left pending");
        await cts.CancelAsync();
    }

    [Fact]
    public async Task A_save_that_never_finishes_holds_completion_only_for_the_budget_even_across_a_restart()
    {
        const string ThreadId = "unanswered-append-thread";
        SetupMockAgentResponse([new TextMessage { Text = "answer", Role = Role.Assistant }]);
        var inner = new InMemoryConversationStore();
        var store = new AppendGateStore(inner, holds: IsAnswer);
        var logger = new CapturingLogger<MultiTurnAgentLoop>();
        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            new FunctionRegistry(),
            ThreadId,
            store: store,
            persistRunLedger: true,
            lifecycleServices: new MultiTurnLifecycleServices { LifecycleStore = inner },
            logger: logger
        );
        loop.IssuedSavesWaitBudget.Should().Be(TimeSpan.FromSeconds(10), "a new loop waits up to 10 s by default");
        // Time moves only when the test says so: the deadline is checked exactly, with no wall-clock bound.
        var clock = new SaveWaitTestClock();
        loop.SaveWaitClock = clock;
        var probe = new RunCompletionProbe<(RunStatus? Ledger, string? Lifecycle)>(
            loop,
            async c =>
                (
                    (await inner.LoadRunLedgerAsync(c.CompletedRunId))?.Status,
                    (await inner.LoadRunLifecycleAsync(c.CompletedRunId))?.Outcome
                )
        );
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var running = loop.RunAsync(cts.Token);
        try
        {
            var run = SaveWait.RunAsync(loop, "hi", cts.Token);
            // Held until the default 10 s budget runs out, and not a moment less.
            await clock.RunOutAsync(TimeSpan.FromSeconds(10), probe, publishedBefore: 0, cts.Token);
            var first = await run.WaitAsync(Watchdog, cts.Token);

            first.IsError.Should().BeFalse(first.ErrorMessage);
            var atFirst = probe.Published.Should().ContainSingle().Subject;
            atFirst
                .Observed.Should()
                .Be(
                    (RunStatus.Completed, LifecycleRunOutcomes.Completed),
                    "the run's terminal state is written before its completion goes out"
                );
            logger
                .WarningCount(SaveWait.Unfinished)
                .Should()
                .Be(1, "the run went ahead once the budget ran out, and said so");

            // The same loop, stopped and started again, still owes the first run's answer. The next run's rows
            // are saved behind it, so its completion does not wait the budget out a second time.
            await loop.StopAsync(Watchdog);
            try
            {
                await running;
            }
            catch (OperationCanceledException) { }

            running = loop.RunAsync(cts.Token);
            var second = await SaveWait.RunAsync(loop, "again", cts.Token).WaitAsync(Watchdog, cts.Token);

            second.IsError.Should().BeFalse(second.ErrorMessage);
            probe.Published.Should().HaveCount(2);
            probe.Published[1].Observed.Ledger.Should().Be(RunStatus.Completed);
            // Outcomes, not wall time: the second run skipped the wait instead of running out a second budget.
            logger.WarningCount(SaveWait.NotWaitingAgain).Should().Be(1, "the expired wait is not repeated");
            logger.WarningCount(SaveWait.Unfinished).Should().Be(1, "no second budget ran out");

            // The held saves were never abandoned: once the store answers, every row lands in history order,
            // stamped when it was issued rather than when the held save let it through.
            await Task.Delay(20, cts.Token);
            var releasedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            store.Release();
            (await SaveWait.StoredTextsEventuallyAsync(store, ThreadId, 4, cts.Token))
                .Should()
                .Equal(["hi", "answer", "again", "answer"]);
            (await inner.LoadMessagesAsync(ThreadId, cts.Token))
                .Should()
                .OnlyContain(r => r.Timestamp < releasedAt, "a queued row keeps the time it was issued");
        }
        finally
        {
            store.Release();
            await cts.CancelAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stopping_a_run_while_it_waits_for_its_row_saves_never_reports_it_completed(
        bool afterTheBudgetRanOut
    )
    {
        const string ThreadId = "stopped-while-saving-thread";
        SetupMockAgentResponse([new TextMessage { Text = "answer", Role = Role.Assistant }]);
        var store = new AppendGateStore(new InMemoryConversationStore(), holds: IsAnswer);
        var logger = new CapturingLogger<MultiTurnAgentLoop>();
        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            new FunctionRegistry(),
            ThreadId,
            store: store,
            logger: logger
        );
        // Time moves only when the test says so: a budget measured on the wall clock could look a tick short.
        var clock = new SaveWaitTestClock();
        loop.SaveWaitClock = clock;
        loop.IssuedSavesWaitBudget = Budget;
        var probe = new RunCompletionProbe<bool>(loop, _ => Task.FromResult(true));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var running = loop.RunAsync(cts.Token);
        try
        {
            var stopping = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (afterTheBudgetRanOut)
            {
                // The stop lands just after the budget ran out, before completion acts on that.
                loop.SaveWaitExpiredForTest = () => stopping.TrySetResult(loop.StopAsync(Watchdog));
            }

            // Only run completion publishes a successful RunCompletedMessage, and the probe sees each one it
            // publishes, so the stream of this stopped run need not be read.
            _ = Task.Run(() => SaveWait.RunAsync(loop, "hi", cts.Token), cts.Token);
            await probe.Waiting.WaitAsync(cts.Token);
            if (afterTheBudgetRanOut)
            {
                await clock.RunOutAsync(Budget, probe, publishedBefore: 0, cts.Token);
            }
            else
            {
                await clock.NextTimerAsync(cts.Token).WaitAsync(Watchdog, cts.Token);
                _ = stopping.TrySetResult(loop.StopAsync(Watchdog));
            }

            var stop = await stopping.Task.WaitAsync(cts.Token);
            await stop;
            try
            {
                await running;
            }
            catch (OperationCanceledException) { }

            loop.SaveWaitExpiredForTest = null;
            probe.Published.Should().BeEmpty("a stopped run must not be reported completed");
            loop.ExpiredSaveWaitForTest.IsCompleted.Should()
                .Be(
                    !afterTheBudgetRanOut,
                    "a wait that ran out stays recorded whatever stopped the run, and one stopped first does not"
                );

            // The answer is still held. Restarted, the next run waits out the budget then completes, unless the
            // stopped run's wait had already run out: then it skips the wait instead of running out a second one.
            running = loop.RunAsync(cts.Token);
            var again = SaveWait.RunAsync(loop, "again", cts.Token);
            if (!afterTheBudgetRanOut)
            {
                await clock.RunOutAsync(Budget, probe, publishedBefore: 0, cts.Token);
            }

            var second = await again.WaitAsync(Watchdog, cts.Token);

            second.IsError.Should().BeFalse(second.ErrorMessage);
            probe.Published.Should().ContainSingle();
            logger.WarningCount(SaveWait.Unfinished).Should().Be(afterTheBudgetRanOut ? 0 : 1);
            logger.WarningCount(SaveWait.NotWaitingAgain).Should().Be(afterTheBudgetRanOut ? 1 : 0);

            store.Release();
            (await SaveWait.StoredTextsEventuallyAsync(store, ThreadId, 4, cts.Token))
                .Should()
                .Equal(["hi", "answer", "again", "answer"]);
        }
        finally
        {
            store.Release();
            await cts.CancelAsync();
        }
    }

    [Fact]
    public async Task Each_stop_and_restart_while_a_row_save_is_held_shares_the_one_join_over_issued_saves()
    {
        // Every completion wait used to build its own join over the issued saves, and each join stays attached
        // to a save the store never finishes. A stop during the wait left that join behind, so every stop and
        // restart against a stuck store added one more (#1039).
        const string ThreadId = "restarted-while-saving-thread";
        const int Restarts = 3;
        SetupMockAgentResponse([new TextMessage { Text = "answer", Role = Role.Assistant }]);
        var store = new AppendGateStore(new InMemoryConversationStore(), holds: IsAnswer);
        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            new FunctionRegistry(),
            ThreadId,
            store: store,
            logger: new CapturingLogger<MultiTurnAgentLoop>()
        );
        // Time never moves, so no wait runs out: each one is ended by the stop alone.
        var clock = new SaveWaitTestClock();
        loop.SaveWaitClock = clock;
        loop.IssuedSavesWaitBudget = Budget;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            for (var i = 0; i < Restarts; i++)
            {
                var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                loop.WaitingForIssuedSavesForTest = () => waiting.TrySetResult();
                var running = loop.RunAsync(cts.Token);
                _ = Task.Run(() => SaveWait.RunAsync(loop, $"turn {i}", cts.Token), cts.Token);
                await waiting.Task.WaitAsync(Watchdog, cts.Token);
                await clock.NextTimerAsync(cts.Token).WaitAsync(Watchdog, cts.Token);

                await loop.StopAsync(Watchdog);
                try
                {
                    await running;
                }
                catch (OperationCanceledException) { }
            }

            store.FirstHeld.IsCompleted.Should().BeTrue("non-vacuity: the first answer's save was held throughout");
            loop.IssuedJoinRoundsForTest.Should().Be(1, "every wait shared the join the first one started");

            // Shared, the join still covers what the later runs issued: once the store answers, every row lands in
            // the order it was issued.
            store.Release();
            (await SaveWait.StoredTextsEventuallyAsync(store, ThreadId, 2 * Restarts, cts.Token))
                .Should()
                .Equal(["turn 0", "answer", "turn 1", "answer", "turn 2", "answer"]);
        }
        finally
        {
            store.Release();
            await cts.CancelAsync();
        }
    }

    [Fact]
    public async Task A_wait_sharing_an_older_join_stays_pending_until_the_row_issued_after_that_join_began_is_saved()
    {
        // A later completion shares the join an earlier one started (#1039). That join must still cover the rows
        // issued since it began: the earlier row going through on its own gate must not end the later wait while
        // its own row is still held on another.
        const string ThreadId = "shared-join-later-row-thread";
        SetupMockAgentResponse([new TextMessage { Text = "answer", Role = Role.Assistant }]);
        var inner = new InMemoryConversationStore();
        var firstGate = new AppendGateStore(inner, holds: IsAnswer);
        var holdSecond = false;
        var secondGate = new AppendGateStore(firstGate, holds: row => Volatile.Read(ref holdSecond) && IsAnswer(row));
        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            new FunctionRegistry(),
            ThreadId,
            store: secondGate,
            logger: new CapturingLogger<MultiTurnAgentLoop>()
        );
        // Time never moves, so no wait runs out.
        var clock = new SaveWaitTestClock();
        loop.SaveWaitClock = clock;
        loop.IssuedSavesWaitBudget = Budget;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            // The first run's completion starts the join, its answer held on the first gate. A stop ends that wait
            // and leaves the join running.
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            loop.WaitingForIssuedSavesForTest = () => waiting.TrySetResult();
            var running = loop.RunAsync(cts.Token);
            _ = Task.Run(() => SaveWait.RunAsync(loop, "first", cts.Token), cts.Token);
            await waiting.Task.WaitAsync(Watchdog, cts.Token);
            await clock.NextTimerAsync(cts.Token).WaitAsync(Watchdog, cts.Token);
            await loop.StopAsync(Watchdog);
            try
            {
                await running;
            }
            catch (OperationCanceledException) { }

            // The second run's answer is held on a gate of its own, and its completion shares the join.
            Volatile.Write(ref holdSecond, true);
            var probe = new RunCompletionProbe<IReadOnlyList<string>>(
                loop,
                _ => SaveWait.StoredTextsAsync(inner, ThreadId)
            );
            _ = loop.RunAsync(cts.Token);
            var second = SaveWait.RunAsync(loop, "second", cts.Token);
            await probe.Waiting.WaitAsync(Watchdog, cts.Token);
            await clock.NextTimerAsync(cts.Token).WaitAsync(Watchdog, cts.Token);
            loop.IssuedJoinRoundsForTest.Should().Be(1, "non-vacuity: the second wait shares the first one's join");

            // The first answer goes through on its own gate, and the join's first round ends with it.
            firstGate.Release();
            await secondGate.FirstHeld.WaitAsync(Watchdog, cts.Token);
            await AchieveAi.LmDotnetTools.LmTestUtils.Wait.UntilAsync(
                () => loop.IssuedJoinRoundsForTest > 1 || probe.Published.Count > 0,
                "the shared join has finished its first round",
                Watchdog,
                cancellationToken: cts.Token
            );
            probe.Published.Should().BeEmpty("the second completion waits while its own answer is held");

            secondGate.Release();
            var completed = await second.WaitAsync(Watchdog, cts.Token);

            completed.IsError.Should().BeFalse(completed.ErrorMessage);
            probe
                .Published.Should()
                .ContainSingle()
                .Which.Observed.Should()
                .Equal(["first", "answer", "second", "answer"], "the completion waited for its own answer");
        }
        finally
        {
            firstGate.Release();
            secondGate.Release();
            await cts.CancelAsync();
        }
    }

    [Fact]
    public async Task A_row_that_cannot_be_saved_still_waits_its_turn_so_the_row_after_it_cannot_overtake_a_held_one()
    {
        // A row whose conversion fails used to finish its save at once, without waiting for the row before it,
        // so the next row went to the store while an earlier one was still held (#1038).
        const string ThreadId = "unsaveable-row-thread";
        SetupMockAgentResponse([
            new TextMessage { Text = "answer", Role = Role.Assistant },
            new NaNMetadataMessage(),
            new TextMessage { Text = "after", Role = Role.Assistant },
        ]);
        var inner = new InMemoryConversationStore();
        var store = new AppendGateStore(inner, holds: IsAnswer);
        var logger = new CapturingLogger<MultiTurnAgentLoop>();
        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            new FunctionRegistry(),
            ThreadId,
            store: store,
            logger: logger
        );
        var clock = new SaveWaitTestClock();
        loop.SaveWaitClock = clock;
        loop.IssuedSavesWaitBudget = Budget;
        var probe = new RunCompletionProbe<bool>(loop, _ => Task.FromResult(true));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _ = loop.RunAsync(cts.Token);
        try
        {
            var run = SaveWait.RunAsync(loop, "hi", cts.Token);
            await clock.RunOutAsync(Budget, probe, publishedBefore: 0, cts.Token);
            (await run.WaitAsync(Watchdog, cts.Token)).IsError.Should().BeFalse();

            (await SaveWait.StoredTextsAsync(inner, ThreadId, cts.Token))
                .Should()
                .Equal(["hi"], "nothing may reach the store ahead of the held answer");

            store.Release();
            (await SaveWait.StoredTextsEventuallyAsync(inner, ThreadId, 3, cts.Token))
                .Should()
                .Equal(["hi", "answer", "after"]);
            await loop.ExpiredSaveWaitForTest.WaitAsync(Watchdog, cts.Token);
            logger
                .WarningCount("Failed to persist message")
                .Should()
                .Be(1, "the row that could not be converted is reported once, where it failed");
        }
        finally
        {
            store.Release();
            await cts.CancelAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stopping_a_run_that_skips_the_wait_behind_an_expired_one_never_reports_it_completed(
        bool duringTheSkipWarning
    )
    {
        // Once a wait has run out, later completions skip waiting while it is still unfinished. A stop that
        // lands there, before the skip or while it is being logged, must still stop the run.
        const string ThreadId = "stopped-behind-expired-wait-thread";
        SetupMockAgentResponse([new TextMessage { Text = "answer", Role = Role.Assistant }]);
        var store = new AppendGateStore(new InMemoryConversationStore(), holds: IsAnswer);
        var logger = new CapturingLogger<MultiTurnAgentLoop>();
        Action<string>? onLog = null;
        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            new FunctionRegistry(),
            ThreadId,
            store: store,
            logger: new HookedLogger<MultiTurnAgentLoop>(logger, message => onLog?.Invoke(message))
        );
        loop.IssuedSavesWaitBudget = Budget;
        var probe = new RunCompletionProbe<bool>(loop, _ => Task.FromResult(true));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var running = loop.RunAsync(cts.Token);
        try
        {
            var first = await SaveWait.RunAsync(loop, "hi", cts.Token).WaitAsync(Watchdog, cts.Token);
            first.IsError.Should().BeFalse(first.ErrorMessage);
            probe.Published.Should().ContainSingle("the first run completed once its wait ran out");

            // The next run's completion reaches its save wait with the first answer still held; the stop lands
            // as it gets there, or while it logs that it skips the wait.
            var stopping = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (duringTheSkipWarning)
            {
                onLog = message =>
                {
                    if (message.Contains(SaveWait.NotWaitingAgain, StringComparison.Ordinal))
                    {
                        _ = stopping.TrySetResult(loop.StopAsync(Watchdog));
                    }
                };
            }
            else
            {
                var probing = loop.WaitingForIssuedSavesForTest;
                loop.WaitingForIssuedSavesForTest = () =>
                {
                    probing?.Invoke();
                    _ = stopping.TrySetResult(loop.StopAsync(Watchdog));
                };
            }
            _ = Task.Run(() => SaveWait.RunAsync(loop, "again", cts.Token), cts.Token);
            await await stopping.Task.WaitAsync(cts.Token);
            try
            {
                await running;
            }
            catch (OperationCanceledException) { }

            probe.Published.Should().ContainSingle("a stopped run must not be reported completed");
            logger
                .WarningCount(SaveWait.NotWaitingAgain)
                .Should()
                .Be(duringTheSkipWarning ? 1 : 0, "a stop before the skip is seen before it is logged");

            store.Release();
            (await SaveWait.StoredTextsEventuallyAsync(store, ThreadId, 4, cts.Token))
                .Should()
                .Equal(["hi", "answer", "again", "answer"]);
        }
        finally
        {
            store.Release();
            await cts.CancelAsync();
        }
    }

    [Fact]
    public async Task Once_an_expired_save_wait_finishes_the_next_completion_waits_for_its_rows_again()
    {
        const string ThreadId = "rewait-after-expiry-thread";
        SetupMockAgentResponse([new TextMessage { Text = "answer", Role = Role.Assistant }]);
        // Two gates: the inner one holds the first run's answer, the outer one the second run's.
        var firstGate = new AppendGateStore(new InMemoryConversationStore(), holds: IsAnswer);
        var holdSecond = false;
        var secondGate = new AppendGateStore(firstGate, holds: row => Volatile.Read(ref holdSecond) && IsAnswer(row));
        var logger = new CapturingLogger<MultiTurnAgentLoop>();
        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            new FunctionRegistry(),
            ThreadId,
            store: secondGate,
            logger: logger
        );
        var clock = new SaveWaitTestClock();
        loop.SaveWaitClock = clock;
        loop.IssuedSavesWaitBudget = Budget;
        var probe = new RunCompletionProbe<IReadOnlyList<string>>(
            loop,
            _ => SaveWait.StoredTextsAsync(firstGate, ThreadId)
        );
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _ = loop.RunAsync(cts.Token);
        try
        {
            var run = SaveWait.RunAsync(loop, "hi", cts.Token);
            await clock.RunOutAsync(Budget, probe, publishedBefore: 0, cts.Token);
            (await run.WaitAsync(Watchdog, cts.Token)).IsError.Should().BeFalse();
            logger.WarningCount(SaveWait.Unfinished).Should().Be(1, "the first run's wait ran out");

            // The store answers, so the wait that ran out finishes with the held answer saved.
            firstGate.Release();
            (await SaveWait.StoredTextsEventuallyAsync(firstGate, ThreadId, 2, cts.Token))
                .Should()
                .Equal(["hi", "answer"]);
            // The rows show in the store a moment before the wait over them completes, and a completion that
            // came in between would still skip its wait. Start the second run only once it has completed.
            await loop.ExpiredSaveWaitForTest.WaitAsync(Watchdog, cts.Token);

            // The second run's answer is held on its own gate. Its completion must start a fresh wait (a new
            // timer) and publish only once that answer is saved; time never moves, so the wait cannot run out.
            Volatile.Write(ref holdSecond, true);
            run = SaveWait.RunAsync(loop, "again", cts.Token);
            await secondGate.FirstHeld.WaitAsync(Watchdog, cts.Token);
            await clock.NextTimerAsync(cts.Token).WaitAsync(Watchdog, cts.Token);
            await Task.Delay(100, cts.Token);
            probe.Published.Should().ContainSingle("the second completion waits while its answer is held");

            secondGate.Release();
            var second = await run.WaitAsync(Watchdog, cts.Token);

            second.IsError.Should().BeFalse(second.ErrorMessage);
            logger.WarningCount(SaveWait.NotWaitingAgain).Should().Be(0, "a wait that has finished is not skipped");
            probe
                .Published.Should()
                .HaveCount(2)
                .And.Subject.Last()
                .Observed.Should()
                .Equal(["hi", "answer", "again", "answer"], "the completion waited for its own rows again");
        }
        finally
        {
            firstGate.Release();
            secondGate.Release();
            await cts.CancelAsync();
        }
    }

    [Fact]
    public async Task A_run_completed_ahead_of_its_answer_save_tells_readers_once_the_answer_is_stored()
    {
        // A completion whose save wait ran out goes ahead while the answer is still on its way, so a reader that
        // loads the transcript on it misses the answer. A store append publishes nothing, so the notice that the
        // held saves finished is the one thing that can send that reader back for it (#1033).
        const string ThreadId = "late-answer-notice-thread";
        SetupMockAgentResponse([new TextMessage { Text = "answer", Role = Role.Assistant }]);
        var store = new AppendGateStore(new InMemoryConversationStore(), holds: IsAnswer);
        await using var loop = new MultiTurnAgentLoop(
            _mockAgent.Object,
            new FunctionRegistry(),
            ThreadId,
            store: store,
            logger: new CapturingLogger<MultiTurnAgentLoop>()
        );
        var clock = new SaveWaitTestClock();
        loop.SaveWaitClock = clock;
        loop.IssuedSavesWaitBudget = Budget;
        var probe = new RunCompletionProbe<bool>(loop, _ => Task.FromResult(true));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // Each notice is recorded inside the loop as it is published, with whether the store still held the
        // answer then: a reader that runs late cannot hide a notice published early, before or after the
        // completion. The loop's decision on the wait that ran out is the explicit end of the story.
        var released = false;
        var publishedWhileHeld = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        loop.PublishingTranscriptSettledForTest = () => publishedWhileHeld.Enqueue(!Volatile.Read(ref released));
        var decided = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.SettlementDecidedForTest = waiting => decided.TrySetResult(waiting);

        // The notice is live-only, so the reader subscribes before the run. The first MoveNextAsync registers it
        // before it returns; the rest of the stream is read in the background. The reader reads the store the
        // moment a notice arrives, which is what a reader the notice sends back finds.
        var notices = new System.Collections.Concurrent.ConcurrentQueue<(
            string? ThreadId,
            IReadOnlyList<string> Stored
        )>();
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscription = loop.SubscribeAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        var registered = subscription.MoveNextAsync();
        _ = Task.Run(
            async () =>
            {
                for (var more = await registered; more; more = await subscription.MoveNextAsync())
                {
                    if (subscription.Current is TranscriptSettledMessage notice)
                    {
                        notices.Enqueue((notice.ThreadId, await SaveWait.StoredTextsAsync(store, ThreadId, cts.Token)));
                        _ = settled.TrySetResult();
                    }
                }
            },
            cts.Token
        );

        _ = loop.RunAsync(cts.Token);
        try
        {
            var run = SaveWait.RunAsync(loop, "hi", cts.Token);
            await clock.RunOutAsync(Budget, probe, publishedBefore: 0, cts.Token);
            (await run.WaitAsync(Watchdog, cts.Token)).IsError.Should().BeFalse();
            publishedWhileHeld.Should().BeEmpty("the answer is still held, so the transcript has not settled");

            Volatile.Write(ref released, true);
            store.Release();

            // The wait that ran out decides once its saves have finished, after publishing. With no row left
            // waiting it owes nothing, so no later notice can follow the one it sent.
            (await decided.Task.WaitAsync(Watchdog, cts.Token))
                .Should()
                .Be(0);
            publishedWhileHeld
                .Should()
                .ContainSingle("one notice, sent once the answer is saved")
                .Which.Should()
                .BeFalse("no notice may go out while the store still holds the answer");

            await settled.Task.WaitAsync(Watchdog, cts.Token);
            var (threadId, stored) = notices.Should().ContainSingle().Subject;
            threadId.Should().Be(ThreadId);
            stored.Should().Equal(["hi", "answer"], "the answer was stored when the notice arrived");
        }
        finally
        {
            store.Release();
            await cts.CancelAsync();
        }
    }

    /// <summary>Passes every entry to <paramref name="inner"/>, then hands its rendered message to <paramref name="onLog"/>.</summary>
    private sealed class HookedLogger<T>(ILogger<T> inner, Action<string> onLog) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            inner.Log(logLevel, eventId, state, exception, formatter);
            onLog(formatter(state, exception));
        }
    }

    private static bool IsAnswer(PersistedMessage row) =>
        row.MessageJson.Contains("\"answer\"", StringComparison.Ordinal);

    /// <summary>
    /// An assistant message no store can take. The built-in messages leave their metadata out of their JSON,
    /// so this one writes its own, and that holds a NaN, which JSON has no number for.
    /// </summary>
    private sealed record NaNMetadataMessage : IMessage
    {
        public Role Role => Role.Assistant;

        public string? FromAgent => null;

        public string? GenerationId => null;

        public System.Collections.Immutable.ImmutableDictionary<string, object>? Metadata { get; } =
            System.Collections.Immutable.ImmutableDictionary<string, object>.Empty.Add("score", double.NaN);
    }

    private static async IAsyncEnumerable<IMessage> ToAsyncEnumerable(
        List<IMessage> messages,
        [EnumeratorCancellation] CancellationToken ct = default
    )
    {
        foreach (var msg in messages)
        {
            ct.ThrowIfCancellationRequested();
            yield return msg;
            await Task.Yield();
        }
    }
}

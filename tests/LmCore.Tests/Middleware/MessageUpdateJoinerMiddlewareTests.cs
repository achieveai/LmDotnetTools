using System.Text.Json;
using AchieveAi.LmDotnetTools.LmCore.Core;
using AchieveAi.LmDotnetTools.LmCore.Http;
using AchieveAi.LmDotnetTools.LmCore.Models;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Serilog;

namespace AchieveAi.LmDotnetTools.LmCore.Tests.Middleware;

public class MessageUpdateJoinerMiddlewareTests
{
    [Fact]
    public async Task InvokeAsync_ShouldPassThrough_ForNonStreamingRequests()
    {
        // Arrange
        var middleware = new MessageUpdateJoinerMiddleware();
        var cancellationToken = CancellationToken.None;

        // Create a regular non-streaming message
        var message = new TextMessage { Text = "This is a non-streaming response" };

        // Mock the agent to return our test message
        var mockAgent = new Mock<IAgent>();
        _ = mockAgent
            .Setup(a =>
                a.GenerateReplyAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync([message]);

        // Create context with empty messages
        var context = new MiddlewareContext([], new GenerateReplyOptions());

        // Act
        var result = await middleware.InvokeAsync(context, mockAgent.Object, cancellationToken);

        // Assert
        Assert.NotNull(result);
        var firstMessage = result.FirstOrDefault();
        Assert.NotNull(firstMessage);
        Assert.Equal(message.Text, ((ICanGetText)firstMessage).GetText());

        // Verify the agent was called exactly once
        mockAgent.Verify(
            a =>
                a.GenerateReplyAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                ),
            Times.Once
        );
    }

    [Fact]
    public async Task InvokeStreamingAsync_JoinTextMessages()
    {
        // Arrange
        var testString = "This is a test";
        // Default behavior is to not preserve update messages
        var middleware = new MessageUpdateJoinerMiddleware();
        var cancellationToken = CancellationToken.None;

        // Create updates from the test string
        var updateMessages = CreateTextUpdateMessages(SplitStringPreservingSpaces(testString));

        // Set up mock streaming agent to return our updates as an async enumerable
        var mockStreamingAgent = new Mock<IStreamingAgent>();
        _ = mockStreamingAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(updateMessages.ToAsyncEnumerable());

        // Create context with empty messages
        var context = new MiddlewareContext([], new GenerateReplyOptions());

        // Act - Get the stream from the middleware
        var resultStream = await middleware.InvokeStreamingAsync(context, mockStreamingAgent.Object, cancellationToken);

        // Manually collect all messages from the stream
        var results = new List<IMessage>();
        await foreach (var message in resultStream)
        {
            results.Add(message);
        }

        // Assert - With current implementation of ProcessTextUpdate, no update messages should be emitted
        // since it just returns the original message and preserveUpdateMessages is false
        _ = Assert.Single(results);

        Assert.Equal(testString, ((ICanGetText)results[0]).GetText());

        // Verify the streaming agent was called exactly once
        mockStreamingAgent.Verify(
            a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                ),
            Times.Once
        );
    }

    [Fact]
    public async Task InvokeStreaminAsync_ValidateUsage()
    {
        // Arrange
        var testString = "This is a test";
        // Set preserveUpdateMessages to true to see all messages
        var middleware = new MessageUpdateJoinerMiddleware();
        var cancellationToken = CancellationToken.None;

        // Create updates from the test string
        var textUpdates = CreateTextUpdateMessages(SplitStringPreservingSpaces(testString));

        // Add a UsageMessage at the end
        var usage = new Usage
        {
            PromptTokens = 10,
            CompletionTokens = 10,
            TotalTokens = 20,
            OutputTokenDetails = null,
        };

        var usageMessage = new UsageMessage
        {
            Usage = usage,
            FromAgent = "test-agent",
            Role = Role.Assistant,
        };

        var updateMessages = new List<IMessage>(textUpdates) { usageMessage };

        // Set up mock streaming agent to return our updates as an async enumerable
        var mockStreamingAgent = new Mock<IStreamingAgent>();
        _ = mockStreamingAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(updateMessages.ToAsyncEnumerable());

        // Create context with empty messages
        var context = new MiddlewareContext([], new GenerateReplyOptions());

        // Act - Get the stream from the middleware
        var resultStream = await middleware.InvokeStreamingAsync(context, mockStreamingAgent.Object, cancellationToken);

        // Manually collect all messages from the stream
        var results = new List<IMessage>();
        await foreach (var message in resultStream)
        {
            results.Add(message);
        }

        // Assert - Now we expect two messages: the text message and a separate usage message
        Assert.Equal(2, results.Count);

        // Check that the first message is the text message with the complete text
        var textMessage = results[0];
        _ = Assert.IsType<TextMessage>(textMessage);
        Assert.NotNull(textMessage);
        Assert.Equal(testString, ((ICanGetText)textMessage).GetText());

        // Verify that the text message doesn't have usage metadata
        Assert.Null(textMessage.Metadata);

        // Check that the second message is a usage message
        var usageMessageResult = results[1];
        _ = Assert.IsType<UsageMessage>(usageMessageResult);
        var typedUsageMessage = (UsageMessage)usageMessageResult;

        // Verify the usage data is correct
        Assert.NotNull(typedUsageMessage.Usage);
        Assert.Equal(10, typedUsageMessage.Usage.PromptTokens);
        Assert.Equal(10, typedUsageMessage.Usage.CompletionTokens);
        Assert.Equal(20, typedUsageMessage.Usage.TotalTokens);

        // Verify the streaming agent was called exactly once
        mockStreamingAgent.Verify(
            a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                ),
            Times.Once
        );
    }

    [Fact]
    public async Task InvokeStreamingAsync_TextDeltasFollowedByFinalizingTextMessage_YieldsSingleTextMessage()
    {
        // Regression (GPT-5.5 / Copilot Responses duplicate bubble): a provider streams text deltas and
        // then emits its OWN finalizing complete TextMessage. The joiner must NOT also emit the
        // synthesized "built" copy — otherwise the same answer is persisted/forwarded twice, which
        // renders as two identical assistant bubbles and bloats the next turn's prompt.
        // Arrange
        var middleware = new MessageUpdateJoinerMiddleware();
        var stream = new List<IMessage>
        {
            new TextUpdateMessage
            {
                Text = "Hello",
                Role = Role.Assistant,
                GenerationId = "gen1",
            },
            new TextUpdateMessage
            {
                Text = " World",
                Role = Role.Assistant,
                GenerationId = "gen1",
            },
            new TextMessage
            {
                Text = "Hello World",
                Role = Role.Assistant,
                GenerationId = "gen1",
            },
        };
        var mockStreamingAgent = new Mock<IStreamingAgent>();
        _ = mockStreamingAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(stream.ToAsyncEnumerable());
        var context = new MiddlewareContext([], new GenerateReplyOptions());

        // Act
        var resultStream = await middleware.InvokeStreamingAsync(context, mockStreamingAgent.Object);
        var results = new List<IMessage>();
        await foreach (var message in resultStream)
        {
            results.Add(message);
        }

        // Assert — exactly ONE text message (the provider's finalizing message), not two.
        var textMessages = results.OfType<TextMessage>().ToList();
        _ = Assert.Single(textMessages);
        Assert.Equal("Hello World", ((ICanGetText)textMessages[0]).GetText());
    }

    [Fact]
    public async Task InvokeStreamingAsync_TextDeltasFollowedByDifferentKindComplete_StillEmitsBuiltText()
    {
        // Guard against over-suppression: when text deltas are followed by a complete message of a
        // DIFFERENT kind, the joiner must still emit the built TextMessage — the deltas were not
        // superseded by a same-kind finalizer, so dropping them would lose the streamed text.
        // Arrange
        var middleware = new MessageUpdateJoinerMiddleware();
        var stream = new List<IMessage>
        {
            new TextUpdateMessage
            {
                Text = "Hello",
                Role = Role.Assistant,
                GenerationId = "gen1",
            },
            new TextUpdateMessage
            {
                Text = " World",
                Role = Role.Assistant,
                GenerationId = "gen1",
            },
            new ReasoningMessage
            {
                Reasoning = "afterthought",
                Role = Role.Assistant,
                GenerationId = "gen1",
            },
        };
        var mockStreamingAgent = new Mock<IStreamingAgent>();
        _ = mockStreamingAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(stream.ToAsyncEnumerable());
        var context = new MiddlewareContext([], new GenerateReplyOptions());

        // Act
        var resultStream = await middleware.InvokeStreamingAsync(context, mockStreamingAgent.Object);
        var results = new List<IMessage>();
        await foreach (var message in resultStream)
        {
            results.Add(message);
        }

        // Assert — the built text message is preserved, alongside the reasoning message.
        var textMessages = results.OfType<TextMessage>().ToList();
        _ = Assert.Single(textMessages);
        Assert.Equal("Hello World", ((ICanGetText)textMessages[0]).GetText());
        _ = Assert.Single(results.OfType<ReasoningMessage>());
    }

    [Fact]
    public async Task DuplicateBubbleRegression_DeltasPlusFinalizingText_ThroughTransformationAndJoiner_YieldsSingleMergedText()
    {
        // Simplest end-to-end-at-unit-level reproduction of the GPT-5.5 / Copilot "duplicate assistant
        // bubble" bug. A provider streams text deltas and then its OWN finalizing TextMessage (same
        // generationId). Run that through the real downstream "for history" pipeline the app assembles
        // — MessageTransformation (assigns messageOrderIdx) then MessageUpdateJoiner — and the result
        // MUST be exactly ONE TextMessage whose messageOrderIdx equals the deltas' (so the live UI
        // merges them by generationId+messageOrderIdx, and history persists the answer once).
        //
        // Before the fix this produced TWO TextMessages: a joiner-built copy AND the finalizing copy,
        // with mismatched messageOrderIdx (0 vs 1). The single assertion below catches both fixes:
        //   - Assert.Single  -> guards MessageUpdateJoinerMiddleware (no synthesized duplicate)
        //   - MessageOrderIdx -> guards MessageTransformationMiddleware (finalizer shares deltas' idx)
        // Arrange
        var agentMessages = new List<IMessage>
        {
            new TextUpdateMessage
            {
                Text = "The capital of France ",
                Role = Role.Assistant,
                GenerationId = "gen1",
            },
            new TextUpdateMessage
            {
                Text = "is Paris.",
                Role = Role.Assistant,
                GenerationId = "gen1",
            },
            new TextMessage
            {
                Text = "The capital of France is Paris.",
                Role = Role.Assistant,
                GenerationId = "gen1",
            },
        };
        var mockStreamingAgent = new Mock<IStreamingAgent>();
        _ = mockStreamingAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(agentMessages.ToAsyncEnumerable());

        // The same downstream history pipeline MultiTurnAgentLoop assembles.
        var pipeline = mockStreamingAgent
            .Object.WithMessageTransformation()
            .WithMiddleware(new MessageUpdateJoinerMiddleware());

        // Act
        var resultStream = await pipeline.GenerateReplyStreamingAsync([], new GenerateReplyOptions());
        var results = new List<IMessage>();
        await foreach (var message in resultStream)
        {
            results.Add(message);
        }

        // Assert — exactly one assistant text representation, carrying the deltas' messageOrderIdx (0).
        var textMessages = results.OfType<TextMessage>().ToList();
        _ = Assert.Single(textMessages);
        Assert.Equal("The capital of France is Paris.", ((ICanGetText)textMessages[0]).GetText());
        Assert.Equal(0, textMessages[0].MessageOrderIdx);
    }

    [Fact]
    public async Task DuplicateBubbleRegression_PipelineEmitsServerSideDedupDecisionLogs()
    {
        // Closes the server-side log-visibility gap: the middleware that prevents the duplicate now
        // LOGS its decision. Drive the repro through the pipeline with real loggers writing
        // DuckDB-queryable CompactJson JSONL, then assert (a) the behavior (one TextMessage) and
        // (b) that both decision logs are present — so a future regression is debuggable from logs,
        // not just from code-reading.
        // Arrange
        var logPath = Path.Combine(AppContext.BaseDirectory, "logs", $"dup-bubble-decisions-{Guid.NewGuid():N}.jsonl");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        var serilog = new Serilog.LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.File(new Serilog.Formatting.Compact.CompactJsonFormatter(), logPath)
            .CreateLogger();
        using var loggerFactory = new Serilog.Extensions.Logging.SerilogLoggerFactory(serilog, dispose: false);

        var agentMessages = new List<IMessage>
        {
            new TextUpdateMessage
            {
                Text = "The capital of France ",
                Role = Role.Assistant,
                GenerationId = "gen1",
            },
            new TextUpdateMessage
            {
                Text = "is Paris.",
                Role = Role.Assistant,
                GenerationId = "gen1",
            },
            new TextMessage
            {
                Text = "The capital of France is Paris.",
                Role = Role.Assistant,
                GenerationId = "gen1",
            },
        };
        var mockStreamingAgent = new Mock<IStreamingAgent>();
        _ = mockStreamingAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(agentMessages.ToAsyncEnumerable());

        var pipeline = mockStreamingAgent
            .Object.WithMessageTransformation(loggerFactory.CreateLogger<MessageTransformationMiddleware>())
            .WithMiddleware(
                new MessageUpdateJoinerMiddleware(logger: loggerFactory.CreateLogger<MessageUpdateJoinerMiddleware>())
            );

        // Act
        var resultStream = await pipeline.GenerateReplyStreamingAsync([], new GenerateReplyOptions());
        var results = new List<IMessage>();
        await foreach (var message in resultStream)
        {
            results.Add(message);
        }
        serilog.Dispose(); // flush the JSONL to disk

        // Assert — behavior: a single merged text message.
        _ = Assert.Single(results.OfType<TextMessage>());

        // Assert — the de-dup decisions are now visible in the structured logs (DuckDB-queryable).
        var logText = await File.ReadAllTextAsync(logPath);
        Assert.Contains("Joiner suppressed synthesized", logText);
        Assert.Contains("Finalizing TextMessage reuses streamed messageOrderIdx", logText);
    }

    [Fact]
    public async Task InvokeStreamingAsync_FinalizingTextFromDifferentGeneration_DoesNotSuppressBuiltText()
    {
        // Guard for the generationId match: a finalizing TextMessage from a DIFFERENT generation must
        // NOT suppress the active builder's accumulated text (otherwise interleaved generations cause
        // silent data loss). Both texts must survive.
        // Arrange
        var middleware = new MessageUpdateJoinerMiddleware();
        var stream = new List<IMessage>
        {
            new TextUpdateMessage
            {
                Text = "gen1 ",
                Role = Role.Assistant,
                GenerationId = "gen1",
            },
            new TextUpdateMessage
            {
                Text = "text",
                Role = Role.Assistant,
                GenerationId = "gen1",
            },
            new TextMessage
            {
                Text = "gen2 complete",
                Role = Role.Assistant,
                GenerationId = "gen2",
            },
        };
        var mockStreamingAgent = new Mock<IStreamingAgent>();
        _ = mockStreamingAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(stream.ToAsyncEnumerable());
        var context = new MiddlewareContext([], new GenerateReplyOptions());

        // Act
        var resultStream = await middleware.InvokeStreamingAsync(context, mockStreamingAgent.Object);
        var results = new List<IMessage>();
        await foreach (var message in resultStream)
        {
            results.Add(message);
        }

        // Assert — gen1's built accumulation AND gen2's finalizing message both survive.
        var textMessages = results.OfType<TextMessage>().ToList();
        Assert.Equal(2, textMessages.Count);
        Assert.Contains(textMessages, t => ((ICanGetText)t).GetText() == "gen1 text");
        Assert.Contains(textMessages, t => ((ICanGetText)t).GetText() == "gen2 complete");
    }

    [Fact]
    public async Task InvokeStreamingAsync_SkipsEmptyServerToolCall_AndItsEmptyResult()
    {
        // The "empty web_search loop": a provider/model emits a web_search server_tool_use with empty
        // {} input. The Anthropic parser streams it as ToolCallUpdateMessage(s) for the joiner to build
        // into a single ToolCallMessage (see AnthropicStreamParser.FinalizeServerToolUseBlock). The
        // joiner must NOT create that message for an empty server-tool call, and must drop its orphaned
        // empty result — so neither half is persisted or replayed.
        var stream = new List<IMessage>
        {
            // content_block_start: server_tool_use web_search, no input yet.
            new ToolCallUpdateMessage
            {
                ToolCallId = "srvtoolu_1",
                Index = 0,
                FunctionName = "web_search",
                FunctionArgs = null,
                ExecutionTarget = ExecutionTarget.ProviderServer,
                Role = Role.Assistant,
            },
            // content_block_stop: finalized with empty {} input.
            new ToolCallUpdateMessage
            {
                ToolCallId = "srvtoolu_1",
                Index = 0,
                FunctionName = "web_search",
                FunctionArgs = "{}",
                ExecutionTarget = ExecutionTarget.ProviderServer,
                Role = Role.Assistant,
            },
            // The empty server-tool result paired with the (skipped) call.
            new ToolCallResultMessage
            {
                ToolCallId = "srvtoolu_1",
                ToolName = "web_search",
                Result = "[]",
                ExecutionTarget = ExecutionTarget.ProviderServer,
                Role = Role.Assistant,
            },
            // The model's actual answer.
            new TextMessage
            {
                Text = "Here is the answer.",
                Role = Role.Assistant,
                GenerationId = "g1",
            },
        };

        var results = await RunThroughJoinerAsync(stream);

        Assert.DoesNotContain(results, m => m is ToolCallMessage);
        Assert.DoesNotContain(results, m => m is ToolCallResultMessage);
        Assert.Contains(results, m => m is TextMessage t && t.Text == "Here is the answer.");
    }

    [Fact]
    public async Task InvokeStreamingAsync_KeepsRealQueryBearingServerToolCall_AndResult()
    {
        // A genuine, query-bearing web_search must build normally — call and result both survive.
        var stream = new List<IMessage>
        {
            new ToolCallUpdateMessage
            {
                ToolCallId = "srvtoolu_2",
                Index = 0,
                FunctionName = "web_search",
                FunctionArgs = null,
                ExecutionTarget = ExecutionTarget.ProviderServer,
                Role = Role.Assistant,
            },
            new ToolCallUpdateMessage
            {
                ToolCallId = "srvtoolu_2",
                Index = 0,
                FunctionName = "web_search",
                FunctionArgs = """{"query":"latest news"}""",
                ExecutionTarget = ExecutionTarget.ProviderServer,
                Role = Role.Assistant,
            },
            new ToolCallResultMessage
            {
                ToolCallId = "srvtoolu_2",
                ToolName = "web_search",
                Result = """[{"type":"web_search_result","url":"https://example.com","title":"News"}]""",
                ExecutionTarget = ExecutionTarget.ProviderServer,
                Role = Role.Assistant,
            },
            new TextMessage
            {
                Text = "Based on the search...",
                Role = Role.Assistant,
                GenerationId = "g2",
            },
        };

        var results = await RunThroughJoinerAsync(stream);

        var call = Assert.Single(results.OfType<ToolCallMessage>());
        Assert.Equal("web_search", call.FunctionName);
        Assert.Equal("srvtoolu_2", call.ToolCallId);
        _ = Assert.Single(results.OfType<ToolCallResultMessage>());
        Assert.Contains(results, m => m is TextMessage t && t.Text == "Based on the search...");
    }

    [Fact]
    public async Task Joiner_preserves_text_block_identity_and_thinking_boundaries()
    {
        var results = await RunThroughJoinerAsync([
            new TextUpdateMessage
            {
                Text = "think",
                IsThinking = true,
                GenerationId = "g",
                ThreadId = "thread",
                RunId = "run",
                ParentRunId = "parent",
                MessageOrderIdx = 0,
            },
            new TextUpdateMessage
            {
                Text = "answer",
                GenerationId = "g",
                ThreadId = "thread",
                RunId = "run",
                ParentRunId = "parent",
                MessageOrderIdx = 1,
            },
            new TextMessage
            {
                Text = "separate",
                GenerationId = "g",
                ThreadId = "thread",
                RunId = "run",
                ParentRunId = "parent",
                MessageOrderIdx = 2,
            },
        ]);

        results
            .OfType<TextMessage>()
            .Select(m => (m.Text, m.IsThinking, m.MessageOrderIdx))
            .Should()
            .Equal(("think", true, 0), ("answer", false, 1), ("separate", false, 2));
        results
            .OfType<TextMessage>()
            .Select(m => (m.ThreadId, m.RunId, m.ParentRunId))
            .Should()
            .OnlyContain(ids => ids.ThreadId == "thread" && ids.RunId == "run" && ids.ParentRunId == "parent");
    }

    [Fact]
    public async Task Joiner_preserves_reasoning_visibility_and_block_identity()
    {
        var results = await RunThroughJoinerAsync([
            new ReasoningUpdateMessage
            {
                Reasoning = "plain",
                GenerationId = "g",
                ThreadId = "thread",
                RunId = "run",
                ParentRunId = "parent",
                MessageOrderIdx = 0,
            },
            new ReasoningUpdateMessage
            {
                Reasoning = "signature",
                Visibility = ReasoningVisibility.Encrypted,
                GenerationId = "g",
                ThreadId = "thread",
                RunId = "run",
                ParentRunId = "parent",
                MessageOrderIdx = 0,
            },
            new ReasoningUpdateMessage
            {
                Reasoning = "next",
                GenerationId = "g",
                ThreadId = "thread",
                RunId = "run",
                ParentRunId = "parent",
                MessageOrderIdx = 1,
            },
        ]);

        results
            .OfType<ReasoningMessage>()
            .Select(m => (m.Reasoning, m.Visibility))
            .Should()
            .Equal(
                ("plain", ReasoningVisibility.Plain),
                ("signature", ReasoningVisibility.Encrypted),
                ("next", ReasoningVisibility.Plain)
            );
        results
            .OfType<ReasoningMessage>()
            .Select(m => (m.ThreadId, m.RunId, m.ParentRunId))
            .Should()
            .OnlyContain(ids => ids.ThreadId == "thread" && ids.RunId == "run" && ids.ParentRunId == "parent");
    }

    [Fact]
    public async Task Joiner_finalized_tool_supersedes_its_deltas_once()
    {
        var results = await RunThroughJoinerAsync([
            new ToolCallUpdateMessage
            {
                ToolCallId = "call-1",
                FunctionName = "lookup",
                FunctionArgs = "{",
                GenerationId = "g",
            },
            new ToolCallMessage
            {
                ToolCallId = "call-1",
                FunctionName = "lookup",
                FunctionArgs = "{}",
                GenerationId = "g",
            },
        ]);

        results.OfType<ToolCallMessage>().Should().ContainSingle().Which.FunctionArgs.Should().Be("{}");
    }

    #region Helper Methods

    // Run a scripted provider stream through the joiner middleware and collect the joined output.
    [Fact]
    public async Task Encrypted_row_survives_summary_double_finalize()
    {
        static ReasoningMessage Summary() =>
            new()
            {
                Reasoning = "summary",
                Visibility = ReasoningVisibility.Summary,
                GenerationId = "g",
                MessageOrderIdx = 0,
            };

        var results = await RunThroughJoinerAsync([
            new ReasoningUpdateMessage
            {
                Reasoning = "summary",
                Visibility = ReasoningVisibility.Summary,
                GenerationId = "g",
                MessageOrderIdx = 0,
            },
            Summary(),
            // The output_item.done repeat of the same summary.
            Summary(),
            new ReasoningMessage
            {
                Reasoning = "BLOB",
                Visibility = ReasoningVisibility.Encrypted,
                EncryptedOrigin = "responses:m",
                GenerationId = "g",
                MessageOrderIdx = 0,
            },
        ]);

        results
            .OfType<ReasoningMessage>()
            .Select(m => (m.Reasoning, m.Visibility, m.EncryptedOrigin))
            .Should()
            .Equal(
                ("summary", ReasoningVisibility.Summary, null),
                ("BLOB", ReasoningVisibility.Encrypted, "responses:m")
            );
    }

    [Fact]
    public async Task ProviderReportedFailure_EmitsTheFinalUsage_ThenRethrows()
    {
        // The joiner holds usage back to the end of the stream; a failed response's usage must not be lost there.
        var failure = new ProviderResponseFailedException(
            JsonSerializer.Deserialize<JsonElement>("""{"error":{"code":"server_error"}}""")
        );

        var (results, thrown) = await RunFailingStreamThroughJoinerAsync(failure);

        thrown.Should().BeSameAs(failure);
        results.Should().ContainSingle("a failed response finished no message").Which.Should().BeOfType<UsageMessage>();
        ((UsageMessage)results[0]).Usage.TotalTokens.Should().Be(15);
    }

    [Fact]
    public async Task TransportFailure_EmitsNoUsage()
    {
        // Usage seen before a dropped connection is not final: reporting it would understate the spend.
        var failure = new IOException("connection reset");

        var (results, thrown) = await RunFailingStreamThroughJoinerAsync(failure);

        thrown.Should().BeSameAs(failure);
        results.Should().BeEmpty();
    }

    /// <summary>Streams half a text and a usage, then throws <paramref name="failure"/>.</summary>
    private static async Task<(List<IMessage> Results, Exception? Thrown)> RunFailingStreamThroughJoinerAsync(
        Exception failure
    )
    {
        async IAsyncEnumerable<IMessage> Source()
        {
            yield return new TextUpdateMessage { Text = "Half", Role = Role.Assistant };
            yield return new UsageMessage
            {
                Usage = new Usage
                {
                    PromptTokens = 12,
                    CompletionTokens = 3,
                    TotalTokens = 15,
                },
            };
            await Task.Yield();
            throw failure;
        }

        var results = new List<IMessage>();
        var thrown = await Record.ExceptionAsync(async () =>
        {
            await foreach (var message in await StreamThroughJoinerAsync(Source()))
            {
                results.Add(message);
            }
        });
        return (results, thrown);
    }

    private static async Task<List<IMessage>> RunThroughJoinerAsync(IEnumerable<IMessage> stream)
    {
        var results = new List<IMessage>();
        await foreach (var message in await StreamThroughJoinerAsync(stream.ToAsyncEnumerable()))
        {
            results.Add(message);
        }

        return results;
    }

    private static Task<IAsyncEnumerable<IMessage>> StreamThroughJoinerAsync(IAsyncEnumerable<IMessage> stream)
    {
        var middleware = new MessageUpdateJoinerMiddleware();
        var mockStreamingAgent = new Mock<IStreamingAgent>();
        _ = mockStreamingAgent
            .Setup(a =>
                a.GenerateReplyStreamingAsync(
                    It.IsAny<IEnumerable<IMessage>>(),
                    It.IsAny<GenerateReplyOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(stream);

        var context = new MiddlewareContext([], new GenerateReplyOptions());
        return middleware.InvokeStreamingAsync(context, mockStreamingAgent.Object, CancellationToken.None);
    }

    // Helper method to split string on spaces while including spaces in the parts
    private static List<string> SplitStringPreservingSpaces(string input)
    {
        var result = new List<string>();
        var words = input.Split(' ');

        // Add first word
        result.Add(words[0]);

        // Add remaining words with preceding space
        for (var i = 1; i < words.Length; i++)
        {
            result.Add(" " + words[i]);
        }

        return result;
    }

    // Create a series of text update messages
    public static List<IMessage> CreateTextUpdateMessages(IEnumerable<string> parts)
    {
        var messages = new List<IMessage>();

        foreach (var part in parts)
        {
            messages.Add(new TextUpdateMessage { Text = part, Role = Role.Assistant });
        }

        return messages;
    }

    #endregion
}

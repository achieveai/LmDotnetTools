using System.Net;
using AchieveAi.LmDotnetTools.LmCore.Http;
using AchieveAi.LmDotnetTools.LmCore.Performance;
using AchieveAi.LmDotnetTools.LmTestUtils;
using AchieveAi.LmDotnetTools.LmTestUtils.Logging;
using AchieveAi.LmDotnetTools.LmTestUtils.TestMode;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;

namespace AchieveAi.LmDotnetTools.AnthropicProvider.Tests.Agents;

/// <summary>
///     HTTP-level unit tests for AnthropicClient using shared test infrastructure
///     Tests retry logic, performance tracking, validation, and Anthropic-specific usage mapping
/// </summary>
public class AnthropicClientHttpTests : LoggingTestBase
{
    private readonly ILogger<AnthropicClient> _anthropicClientLogger;
    private readonly IPerformanceTracker _performanceTracker;

    public AnthropicClientHttpTests(ITestOutputHelper output)
        : base(output)
    {
        _anthropicClientLogger = LoggerFactory.CreateLogger<AnthropicClient>();
        _performanceTracker = new PerformanceTracker();
    }

    [Fact]
    public async Task CreateChatCompletionsAsync_WithRetryOnTransientFailure_ShouldSucceed()
    {
        // Arrange
        var httpClient = TestModeHttpClientFactory.CreateAnthropicTestClient(
            LoggerFactory,
            statusSequence: [HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK],
            chunkDelayMs: 0
        );
        var client = new AnthropicClient(
            httpClient,
            performanceTracker: _performanceTracker,
            logger: _anthropicClientLogger
        );

        var request = new AnthropicRequest
        {
            Model = "claude-3-sonnet-20240229",
            MaxTokens = 1000,
            Messages =
            [
                new AnthropicMessage
                {
                    Role = "user",
                    Content = [new AnthropicContent { Type = "text", Text = "Hello Claude" }],
                },
            ],
        };

        // Act
        var response = await client.CreateChatCompletionsAsync(request);

        // Assert
        Assert.NotNull(response);
        var textContent = response.Content[0] as AnthropicResponseTextContent;
        Assert.NotNull(textContent);
        Assert.False(string.IsNullOrWhiteSpace(textContent.Text));

        // Verify performance tracking with Anthropic-specific usage mapping
        var metrics = _performanceTracker.GetProviderStatistics("Anthropic");
        Assert.NotNull(metrics);
        Assert.Equal(1, metrics.TotalRequests);
        Assert.Equal(1, metrics.SuccessfulRequests);
        Assert.True(metrics.AverageRequestDuration > TimeSpan.Zero);
        Assert.True(metrics.TotalTokensProcessed > 0);
    }

    [Fact]
    public void CreateChatCompletionsAsync_WithInvalidApiKey_ShouldThrowValidationException()
    {
        // Arrange & Act & Assert
        var exception = Assert.Throws<ArgumentException>(() => new AnthropicClient(""));

        Assert.Contains("Value cannot be null, empty, or whitespace", exception.Message);
    }

    [Fact]
    public async Task CreateChatCompletionsAsync_WithEmptyMessages_ShouldThrowValidationException()
    {
        // Arrange
        var httpClient = TestModeHttpClientFactory.CreateAnthropicTestClient(LoggerFactory, chunkDelayMs: 0);
        var client = new AnthropicClient(
            httpClient,
            performanceTracker: _performanceTracker,
            logger: _anthropicClientLogger
        );

        var request = new AnthropicRequest
        {
            Model = "claude-3-sonnet-20240229",
            MaxTokens = 1000,
            Messages = [], // Empty messages
        };

        // Act & Assert
        _ = await Assert.ThrowsAsync<ArgumentException>(() => client.CreateChatCompletionsAsync(request));
    }

    [Theory]
    [MemberData(nameof(GetRetryScenarios))]
    public async Task CreateChatCompletionsAsync_RetryScenarios_ShouldHandleCorrectly(
        HttpStatusCode[] statusCodes,
        bool shouldSucceed
    )
    {
        // Arrange
        var httpClient = TestModeHttpClientFactory.CreateAnthropicTestClient(
            LoggerFactory,
            statusSequence: statusCodes,
            chunkDelayMs: 0
        );
        var client = new AnthropicClient(
            httpClient,
            performanceTracker: _performanceTracker,
            logger: _anthropicClientLogger
        );

        var request = new AnthropicRequest
        {
            Model = "claude-3-sonnet-20240229",
            MaxTokens = 1000,
            Messages =
            [
                new AnthropicMessage
                {
                    Role = "user",
                    Content = [new AnthropicContent { Type = "text", Text = "Test" }],
                },
            ],
        };

        // Act & Assert
        if (shouldSucceed)
        {
            var response = await client.CreateChatCompletionsAsync(request);
            Assert.NotNull(response);
        }
        else
        {
            _ = await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.CreateChatCompletionsAsync(request));
        }

        // Verify performance tracking captured the metrics
        var metrics = _performanceTracker.GetProviderStatistics("Anthropic");
        Assert.NotNull(metrics);
        Assert.True(metrics.TotalRequests > 0);
    }

    [Fact]
    public async Task CreateChatCompletionsAsync_AnthropicUsageMapping_ShouldMapTokensCorrectly()
    {
        // Arrange
        var httpClient = TestModeHttpClientFactory.CreateAnthropicTestClient(LoggerFactory, chunkDelayMs: 0);
        var client = new AnthropicClient(
            httpClient,
            performanceTracker: _performanceTracker,
            logger: _anthropicClientLogger
        );

        var request = new AnthropicRequest
        {
            Model = "claude-3-sonnet-20240229",
            MaxTokens = 1000,
            Messages =
            [
                new AnthropicMessage
                {
                    Role = "user",
                    Content = [new AnthropicContent { Type = "text", Text = "Hello" }],
                },
            ],
        };

        // Act
        var response = await client.CreateChatCompletionsAsync(request);

        // Assert - Verify Anthropic-specific usage mapping
        var metrics = _performanceTracker.GetProviderStatistics("Anthropic");
        Assert.NotNull(metrics);
        Assert.NotNull(response.Usage);

        // Anthropic InputTokens → LmCore PromptTokens, OutputTokens → CompletionTokens
        Assert.Equal(response.Usage.InputTokens + response.Usage.OutputTokens, metrics.TotalTokensProcessed);

        // Verify response usage
        Assert.True(response.Usage.InputTokens > 0);
        Assert.True(response.Usage.OutputTokens > 0);
    }

    [Fact]
    public async Task StreamingChatCompletionsAsync_WithRetryOnFailure_ShouldSucceed()
    {
        // Arrange
        var httpClient = TestModeHttpClientFactory.CreateAnthropicTestClient(
            LoggerFactory,
            statusSequence: [HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK],
            chunkDelayMs: 0
        );
        var client = new AnthropicClient(
            httpClient,
            performanceTracker: _performanceTracker,
            logger: _anthropicClientLogger
        );

        var request = new AnthropicRequest
        {
            Model = "claude-3-sonnet-20240229",
            MaxTokens = 1000,
            Stream = true,
            Messages =
            [
                new AnthropicMessage
                {
                    Role = "user",
                    Content = [new AnthropicContent { Type = "text", Text = "Hello" }],
                },
            ],
        };

        // Act
        var responseStream = await client.StreamingChatCompletionsAsync(request);
        var events = new List<AnthropicStreamEvent>();

        await foreach (var streamEvent in responseStream)
        {
            events.Add(streamEvent);
        }

        // Assert
        Assert.NotEmpty(events);

        // Verify performance tracking for streaming
        var metrics = _performanceTracker.GetProviderStatistics("Anthropic");
        Assert.NotNull(metrics);
        Assert.Equal(1, metrics.TotalRequests);
        Assert.Equal(1, metrics.SuccessfulRequests);
    }

    [Fact]
    public async Task StreamErrors_AreLogged_WithoutTheProvidersText()
    {
        // Both an event that does not parse and an error event can quote the prompt.
        const string secret = "SECRET-PROMPT-TEXT";
        using var httpClient = new HttpClient(
            FakeHttpMessageHandler.CreateSseStreamHandler([
                new SseEvent { Event = "message_start", Data = $"{{\"type\": {secret}" },
                new SseEvent
                {
                    Event = "error",
                    Data = $$$"""{"type":"error","error":{"type":"overloaded_error","message":"{{{secret}}}"}}""",
                },
            ])
        );
        var logger = new CapturingLogger<AnthropicClient>();
        var client = new AnthropicClient(httpClient, logger: logger);
        var parser = new AnthropicStreamParser(logger);

        await foreach (
            var streamEvent in await client.StreamingChatCompletionsAsync(
                new AnthropicRequest
                {
                    Model = "claude-3-sonnet-20240229",
                    Messages =
                    [
                        new AnthropicMessage
                        {
                            Role = "user",
                            Content = [new AnthropicContent { Type = "text", Text = "Hello" }],
                        },
                    ],
                }
            )
        )
        {
            _ = parser.ProcessStreamEvent(streamEvent);
        }

        Assert.Equal(1, logger.WarningCount("Error parsing an SSE event of type message_start"));
        Assert.Equal(1, logger.CountAtLevel(LogLevel.Error, "overloaded_error"));
        foreach (var level in Enum.GetValues<LogLevel>())
        {
            Assert.Equal(0, logger.CountAtLevel(level, secret));
            Assert.Equal(0, logger.CountAtLevelWithExceptionText(level, secret));
        }
    }

    /// <summary>
    ///     Verify-only (#114): the Copilot-Anthropic path already retries a transient pre-stream 502 via
    ///     <see cref="AnthropicClient"/> streaming. Confirms a 502-then-200 sequence streams successfully
    ///     using <see cref="RetryOptions.FastForTests"/> (no separate fix needed for that transport).
    /// </summary>
    [Fact]
    public async Task StreamingChatCompletionsAsync_RetriesTransient502_ShouldSucceed()
    {
        // Arrange
        var httpClient = TestModeHttpClientFactory.CreateAnthropicTestClient(
            LoggerFactory,
            statusSequence: [HttpStatusCode.BadGateway, HttpStatusCode.OK],
            chunkDelayMs: 0
        );
        var client = new AnthropicClient(
            httpClient,
            performanceTracker: _performanceTracker,
            logger: _anthropicClientLogger,
            retryOptions: RetryOptions.FastForTests
        );

        var request = new AnthropicRequest
        {
            Model = "claude-3-sonnet-20240229",
            MaxTokens = 1000,
            Stream = true,
            Messages =
            [
                new AnthropicMessage
                {
                    Role = "user",
                    Content = [new AnthropicContent { Type = "text", Text = "Hello" }],
                },
            ],
        };

        // Act
        var responseStream = await client.StreamingChatCompletionsAsync(request);
        var events = new List<AnthropicStreamEvent>();
        await foreach (var streamEvent in responseStream)
        {
            events.Add(streamEvent);
        }

        // Assert — the 502 was retried and the stream completed.
        Assert.NotEmpty(events);

        var metrics = _performanceTracker.GetProviderStatistics("Anthropic");
        Assert.NotNull(metrics);
        Assert.Equal(1, metrics.SuccessfulRequests);
    }

    /// <summary>
    ///     Tests streaming with InstructionChainParser pattern.
    ///     Uses AnthropicTestSseMessageHandler for unified test setup.
    /// </summary>
    [Fact]
    public async Task StreamingChatCompletionsAsync_WithInstructionChain_ShouldSucceed()
    {
        // Arrange - Using AnthropicTestSseMessageHandler with instruction chain in user message
        Logger.LogInformation("Starting StreamingChatCompletionsAsync_WithInstructionChain_ShouldSucceed test");

        var httpClient = TestModeHttpClientFactory.CreateAnthropicTestClient(
            LoggerFactory,
            wordsPerChunk: 3,
            chunkDelayMs: 10
        );

        // Create AnthropicClient with test handler
        var client = new AnthropicClient("test-api-key", httpClient: httpClient);

        Logger.LogDebug("Created AnthropicClient with AnthropicTestSseMessageHandler");

        // User message with instruction chain embedded
        var userMessage = """
            Hello Claude, can you help me with a task?
            <|instruction_start|>
            {"instruction_chain": [
                {"id_message": "Anthropic streaming test response", "messages":[{"text_message":{"length":20}}]}
            ]}
            <|instruction_end|>
            """;

        var request = new AnthropicRequest
        {
            Model = "claude-3-sonnet-20240229",
            MaxTokens = 1000,
            Stream = true,
            Messages =
            [
                new AnthropicMessage
                {
                    Role = "user",
                    Content = [new AnthropicContent { Type = "text", Text = userMessage }],
                },
            ],
        };

        Logger.LogDebug("Created AnthropicRequest with instruction chain");

        // Act
        var responseStream = await client.StreamingChatCompletionsAsync(request);
        var events = new List<AnthropicStreamEvent>();
        var allContent = new System.Text.StringBuilder();

        await foreach (var streamEvent in responseStream)
        {
            events.Add(streamEvent);

            // Extract text content from content_block_delta events
            if (
                streamEvent is AnthropicContentBlockDeltaEvent deltaEvent
                && deltaEvent.Delta is AnthropicTextDelta textDelta
            )
            {
                allContent.Append(textDelta.Text);
            }
        }

        Logger.LogInformation(
            "Received {EventCount} events, total content: {Content}",
            events.Count,
            allContent.ToString()
        );

        // Assert
        Assert.NotEmpty(events);
        Assert.True(allContent.Length > 0, "Should have received text content from instruction chain");

        // Verify we got proper Anthropic event types
        Assert.Contains(events, e => e.Type == "message_start");
        Assert.Contains(events, e => e.Type == "content_block_start");
        Assert.Contains(events, e => e.Type == "content_block_delta");
        Assert.Contains(events, e => e.Type == "message_stop");

        Logger.LogInformation(
            "StreamingChatCompletionsAsync_WithInstructionChain_ShouldSucceed completed successfully"
        );
    }

    [Fact]
    public async Task CreateChatCompletionsAsync_PerformanceTracking_ShouldRecordDetailedMetrics()
    {
        // Arrange
        var httpClient = TestModeHttpClientFactory.CreateAnthropicTestClient(LoggerFactory, chunkDelayMs: 0);
        var client = new AnthropicClient(
            httpClient,
            performanceTracker: _performanceTracker,
            logger: _anthropicClientLogger
        );

        var request = new AnthropicRequest
        {
            Model = "claude-3-sonnet-20240229",
            MaxTokens = 1000,
            Messages =
            [
                new AnthropicMessage
                {
                    Role = "user",
                    Content = [new AnthropicContent { Type = "text", Text = "Complex reasoning task" }],
                },
            ],
        };

        // Act
        var response = await client.CreateChatCompletionsAsync(request);

        // Assert comprehensive performance metrics
        var metrics = _performanceTracker.GetProviderStatistics("Anthropic");
        Assert.NotNull(metrics);
        Assert.Equal(1, metrics.TotalRequests);
        Assert.Equal(1, metrics.SuccessfulRequests);
        Assert.Equal(0, metrics.FailedRequests);
        Assert.True(metrics.AverageRequestDuration > TimeSpan.Zero);
        Assert.Equal(150, metrics.TotalTokensProcessed); // 100 input + 50 output

        // Verify the actual response
        Assert.NotNull(response);
        Assert.NotNull(response.Usage);
        Assert.Equal(100, response.Usage.InputTokens);
        Assert.Equal(50, response.Usage.OutputTokens);
    }

    private static AnthropicResponse CreateAnthropicSuccessResponse()
    {
        return new AnthropicResponse
        {
            Id = "msg_test123",
            Type = "message",
            Role = "assistant",
            Model = "claude-3-sonnet-20240229",
            Content = [new AnthropicResponseTextContent { Type = "text", Text = "Test response from Claude" }],
            Usage = new AnthropicUsage { InputTokens = 10, OutputTokens = 5 },
        };
    }

    private static AnthropicResponse CreateAnthropicSuccessResponseWithUsage(int inputTokens, int outputTokens)
    {
        return new AnthropicResponse
        {
            Id = "msg_test123",
            Type = "message",
            Role = "assistant",
            Model = "claude-3-sonnet-20240229",
            Content = [new AnthropicResponseTextContent { Type = "text", Text = "Test response with specific usage" }],
            Usage = new AnthropicUsage { InputTokens = inputTokens, OutputTokens = outputTokens },
        };
    }

    private static IEnumerable<string> CreateAnthropicStreamingResponse()
    {
        yield return "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"msg_123\",\"type\":\"message\",\"role\":\"assistant\",\"content\":[],\"model\":\"claude-3-sonnet-20240229\"}}\n\n";
        yield return "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n";
        yield return "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"Streaming\"}}\n\n";
        yield return "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\" response\"}}\n\n";
        yield return "event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n";
        yield return "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\",\"stop_sequence\":null},\"usage\":{\"output_tokens\":15}}\n\n";
        yield return "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";
    }

    public static IEnumerable<object[]> GetRetryScenarios()
    {
        // Scenario: Transient failures that should retry and eventually succeed
        yield return new object[]
        {
            new[] { HttpStatusCode.ServiceUnavailable, HttpStatusCode.TooManyRequests, HttpStatusCode.OK },
            true, // should succeed
        };

        // Scenario: Non-retryable error (Bad Request)
        yield return new object[]
        {
            new[] { HttpStatusCode.BadRequest },
            false, // should fail
        };

        // Scenario: Max retries exceeded (BaseHttpService.ExecuteHttpWithRetryAsync has maxRetries=5)
        yield return new object[]
        {
            new[]
            {
                HttpStatusCode.ServiceUnavailable,
                HttpStatusCode.ServiceUnavailable,
                HttpStatusCode.ServiceUnavailable,
                HttpStatusCode.ServiceUnavailable,
                HttpStatusCode.ServiceUnavailable,
                HttpStatusCode.ServiceUnavailable,
            },
            false, // should fail after max retries (1 initial + 5 retries = 6 attempts needed to exhaust)
        };

        // Scenario: Success on first try
        yield return new object[]
        {
            new[] { HttpStatusCode.OK },
            true, // should succeed
        };
    }

    /// <summary>
    ///     Creates an Anthropic-specific successful response JSON
    /// </summary>
    private static string CreateAnthropicSuccessResponse(
        string content = "Hello! How can I help you today?",
        string model = "claude-3-sonnet-20240229"
    )
    {
        var response = new
        {
            type = "message", // Must be first property for polymorphic deserialization
            id = "msg_test123",
            role = "assistant",
            content = new[]
            {
                new
                {
                    type = "text", // Must be first property for polymorphic deserialization
                    text = content,
                },
            },
            model,
            stop_reason = "end_turn",
            stop_sequence = (string?)null,
            usage = new { input_tokens = 10, output_tokens = 20 },
        };

        return JsonSerializer.Serialize(response);
    }

    /// <summary>
    ///     Creates an Anthropic-specific successful response JSON with specific usage
    /// </summary>
    private static string CreateAnthropicSuccessResponseWithSpecificUsage(int inputTokens, int outputTokens)
    {
        var response = new
        {
            type = "message", // Must be first property for polymorphic deserialization
            id = "msg_test123",
            role = "assistant",
            content = new[]
            {
                new
                {
                    type = "text", // Must be first property for polymorphic deserialization
                    text = "Test response with specific usage",
                },
            },
            model = "claude-3-sonnet-20240229",
            stop_reason = "end_turn",
            stop_sequence = (string?)null,
            usage = new { input_tokens = inputTokens, output_tokens = outputTokens },
        };

        return JsonSerializer.Serialize(response);
    }
}

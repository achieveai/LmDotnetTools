using System.Net;
using System.Text;
using System.Text.Json;
using AchieveAi.LmDotnetTools.LmCore.Messages;
using AchieveAi.LmDotnetTools.LmTestUtils;
using AchieveAi.LmDotnetTools.OpenAIProvider.Agents;
using AchieveAi.LmDotnetTools.OpenAIProvider.Models;

namespace AchieveAi.LmDotnetTools.OpenAIProvider.Tests.Agents;

/// <summary>
///     A streamed chat completion reports its token usage on OpenAI and a few others only when the request asks
///     for it with <c>stream_options.include_usage</c>. Some other providers refuse a field they do not know, so
///     the client asks only a provider it knows to support it, or as its caller says.
/// </summary>
public sealed class StreamUsageRequestTests
{
    // OpenAI's documented shape: every chunk has "usage": null, then one chunk has the usage and no choices.
    private static readonly string[] s_streamWithUsageChunk =
    [
        """{"id":"c1","object":"chat.completion.chunk","model":"m","choices":[{"index":0,"delta":{"role":"assistant","content":"hi"},"finish_reason":null}],"usage":null}""",
        """{"id":"c1","object":"chat.completion.chunk","model":"m","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":null}""",
        """{"id":"c1","object":"chat.completion.chunk","model":"m","choices":[],"usage":{"prompt_tokens":12,"completion_tokens":3,"total_tokens":15,"prompt_tokens_details":{"cached_tokens":4}}}""",
        "[DONE]",
    ];

    [Theory]
    [InlineData("https://api.openai.com/v1", StreamUsageRequest.ByProvider, true)]
    [InlineData("https://eu.api.openai.com/v1", StreamUsageRequest.ByProvider, true)]
    [InlineData("https://api.groq.com/openai/v1", StreamUsageRequest.ByProvider, true)]
    [InlineData("https://api.cerebras.ai/v1", StreamUsageRequest.ByProvider, true)]
    [InlineData("https://API.DeepSeek.com", StreamUsageRequest.ByProvider, true)]
    [InlineData("https://openrouter.ai/api/v1", StreamUsageRequest.ByProvider, false)]
    [InlineData("https://api.mistral.ai/v1", StreamUsageRequest.ByProvider, false)]
    [InlineData("http://localhost:11434/v1", StreamUsageRequest.ByProvider, false)]
    [InlineData("https://proxy.example/api.openai.com/v1", StreamUsageRequest.ByProvider, false)]
    [InlineData("https://notapi.openai.com.example/v1", StreamUsageRequest.ByProvider, false)]
    [InlineData("https://proxy.example/v1", StreamUsageRequest.Always, true)]
    [InlineData("https://api.openai.com/v1", StreamUsageRequest.Never, false)]
    public async Task Streamed_request_asks_for_usage_where_the_provider_supports_it(
        string baseUrl,
        StreamUsageRequest streamUsage,
        bool asks
    )
    {
        var body = await SendStreamedAsync(baseUrl, streamUsage, Request());

        Assert.True(body.GetProperty("stream").GetBoolean());
        Assert.Equal(asks, body.TryGetProperty("stream_options", out var options));
        if (asks)
        {
            Assert.Equal("""{"include_usage":true}""", options.GetRawText());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Request_that_is_not_streamed_never_carries_stream_options(bool callerSetThem)
    {
        // OpenAI and DeepSeek answer 400 to stream_options without stream: true.
        using var httpClient = new HttpClient(
            FakeHttpMessageHandler.CreateRequestCaptureHandler(
                """{"id":"c1","object":"chat.completion","created":0,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"hi"},"finish_reason":"stop"}]}""",
                out var captured
            )
        );
        using var client = new OpenClient(httpClient, "https://api.openai.com/v1")
        {
            StreamUsage = StreamUsageRequest.Always,
        };

        var request = Request();
        _ = await client.CreateChatCompletionsAsync(
            callerSetThem ? request with { StreamOptions = new StreamOptions { IncludeUsage = true } } : request
        );

        Assert.DoesNotContain("stream_options", captured.RequestBody);
    }

    [Theory]
    [InlineData(StreamUsageRequest.Always, false)]
    [InlineData(StreamUsageRequest.Never, true)]
    public async Task Callers_own_stream_options_win(StreamUsageRequest streamUsage, bool includeUsage)
    {
        var request = Request() with { StreamOptions = new StreamOptions { IncludeUsage = includeUsage } };

        var body = await SendStreamedAsync("https://api.openai.com/v1", streamUsage, request);

        Assert.Equal(includeUsage, body.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
    }

    [Fact]
    public async Task Usage_chunk_without_choices_becomes_one_usage_message()
    {
        using var httpClient = new HttpClient(
            FakeHttpMessageHandler.CreateSimpleSseStreamHandler(s_streamWithUsageChunk)
        );
        using var agent = new OpenClientAgent("test", new OpenClient(httpClient, "https://api.openai.com/v1"));

        var messages = new List<IMessage>();
        await foreach (
            var message in await agent.GenerateReplyStreamingAsync([new TextMessage { Role = Role.User, Text = "hi" }])
        )
        {
            messages.Add(message);
        }

        var usage = Assert.Single(messages.OfType<UsageMessage>()).Usage;
        Assert.Equal((12, 3, 15), (usage.PromptTokens, usage.CompletionTokens, usage.TotalTokens));
        Assert.Equal(4, usage.TotalCachedTokens);
        Assert.IsType<UsageMessage>(messages[^1]);
        Assert.Equal("hi", string.Concat(messages.OfType<TextUpdateMessage>().Select(m => m.Text)));
    }

    [Fact]
    public async Task Unreadable_stream_chunk_fails_without_quoting_it()
    {
        using var httpClient = new HttpClient(
            FakeHttpMessageHandler.CreateSimpleSseStreamHandler(["""{"choices": my secret question"""])
        );
        using var client = new OpenClient(httpClient, "https://api.openai.com/v1");

        var error = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await foreach (var _ in client.StreamingChatCompletionsAsync(Request())) { }
        });

        Assert.Contains("Failed to deserialize an SSE response", error.Message);
        Assert.DoesNotContain("my secret question", error.ToString());
    }

    private static ChatCompletionRequest Request() =>
        new("m", [new ChatMessage { Role = RoleEnum.User, Content = ChatMessage.CreateContent("hi") }]);

    private static async Task<JsonElement> SendStreamedAsync(
        string baseUrl,
        StreamUsageRequest streamUsage,
        ChatCompletionRequest request
    )
    {
        var body = string.Empty;
        using var httpClient = new HttpClient(
            new FakeHttpMessageHandler(
                async (message, cancellationToken) =>
                {
                    body = await message.Content!.ReadAsStringAsync(cancellationToken);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("data: [DONE]\n\n", Encoding.UTF8, "text/event-stream"),
                    };
                }
            )
        );
        using var client = new OpenClient(httpClient, baseUrl) { StreamUsage = streamUsage };

        await foreach (var _ in client.StreamingChatCompletionsAsync(request)) { }

        return JsonDocument.Parse(body).RootElement;
    }
}

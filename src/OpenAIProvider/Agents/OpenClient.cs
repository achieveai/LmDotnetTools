using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AchieveAi.LmDotnetTools.LmCore.Http;
using AchieveAi.LmDotnetTools.LmCore.Models;
using AchieveAi.LmDotnetTools.LmCore.Performance;
using AchieveAi.LmDotnetTools.LmCore.Utils;
using AchieveAi.LmDotnetTools.LmCore.Validation;
using AchieveAi.LmDotnetTools.OpenAIProvider.Models;
using AchieveAi.LmDotnetTools.OpenAIProvider.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AchieveAi.LmDotnetTools.OpenAIProvider.Agents;

public class OpenClient : BaseHttpService, IOpenClient
{
    private const string ProviderName = "OpenAI";

    // Providers whose documentation or SDK lists stream_options.include_usage and which send no usage without
    // it. OpenRouter, Fireworks and DeepInfra always send it. Any other may answer an unknown field with a 400.
    private static readonly string[] s_usageOnRequestHosts =
    [
        "api.openai.com",
        "api.groq.com",
        "api.cerebras.ai",
        "api.deepseek.com",
    ];

    public static readonly JsonSerializerOptions S_jsonSerializerOptions =
        OpenAIJsonSerializerOptionsFactory.CreateForProduction();

    private readonly string _baseUrl;
    private readonly bool _disposeHttpClient;
    private readonly IPerformanceTracker _performanceTracker;
    private readonly RetryOptions _retryOptions;
    private bool _httpClientDisposed;

    public OpenClient(
        string apiKey,
        string baseUrl,
        IPerformanceTracker? performanceTracker = null,
        ILogger? logger = null,
        RetryOptions? retryOptions = null
    )
        : base(logger ?? NullLogger.Instance, CreateHttpClient(apiKey, baseUrl))
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        ValidationHelper.ValidateApiKey(apiKey, nameof(apiKey));
        ValidationHelper.ValidateBaseUrl(baseUrl, nameof(baseUrl));

        _baseUrl = baseUrl.TrimEnd('/');
        _performanceTracker = performanceTracker ?? new PerformanceTracker();
        _retryOptions = retryOptions ?? RetryOptions.Default;

        // Log client initialization with provider details
        Logger.LogInformation(
            "OpenAI Client initialized - Provider: {ProviderName}, Endpoint: {BaseUrl}",
            GetProviderName(_baseUrl),
            _baseUrl
        );
    }

    /// <summary>
    ///     Sends requests through an injected <paramref name="httpClient"/> that this instance does not own,
    ///     so disposing it leaves the client (for example one managed by DI) to its owner.
    /// </summary>
    /// <param name="httpClient">The client to send requests through.</param>
    /// <param name="baseUrl">The API base URL.</param>
    /// <param name="performanceTracker">Optional performance tracker.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="retryOptions">Optional retry configuration.</param>
    /// <remarks>
    ///     Kept with this exact signature so assemblies compiled against it still bind; the ownership opt-in
    ///     is a separate overload rather than an optional parameter here.
    /// </remarks>
    public OpenClient(
        HttpClient httpClient,
        string baseUrl,
        IPerformanceTracker? performanceTracker = null,
        ILogger? logger = null,
        RetryOptions? retryOptions = null
    )
        : this(httpClient, baseUrl, performanceTracker, logger, retryOptions, disposeHttpClient: false) { }

    /// <param name="httpClient">The client to send requests through.</param>
    /// <param name="baseUrl">The API base URL.</param>
    /// <param name="performanceTracker">Optional performance tracker.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="retryOptions">Optional retry configuration.</param>
    /// <param name="disposeHttpClient">
    ///     <c>true</c> when this instance owns <paramref name="httpClient"/> and must dispose it; <c>false</c>
    ///     leaves an injected client (for example one managed by DI) to its owner.
    /// </param>
    public OpenClient(
        HttpClient httpClient,
        string baseUrl,
        IPerformanceTracker? performanceTracker,
        ILogger? logger,
        RetryOptions? retryOptions,
        bool disposeHttpClient
    )
        : base(logger ?? NullLogger.Instance, httpClient)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        ValidationHelper.ValidateBaseUrl(baseUrl, nameof(baseUrl));

        _disposeHttpClient = disposeHttpClient;
        _baseUrl = baseUrl.TrimEnd('/');
        _performanceTracker = performanceTracker ?? new PerformanceTracker();
        _retryOptions = retryOptions ?? RetryOptions.Default;

        // Log client initialization with provider details
        Logger.LogInformation(
            "OpenAI Client initialized (with HttpClient) - Provider: {ProviderName}, Endpoint: {BaseUrl}",
            GetProviderName(_baseUrl),
            _baseUrl
        );
    }

    /// <summary>
    ///     When a streamed request asks the provider to report its token usage. Set <see cref="StreamUsageRequest.Always" />
    ///     for a provider this client does not know but that supports <c>stream_options.include_usage</c>, such as
    ///     a proxy in front of OpenAI. A request's own <see cref="ChatCompletionRequest.StreamOptions" /> wins.
    /// </summary>
    public StreamUsageRequest StreamUsage { get; init; } = StreamUsageRequest.ByProvider;

    public async Task<ChatCompletionResponse> CreateChatCompletionsAsync(
        ChatCompletionRequest chatCompletionRequest,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(chatCompletionRequest);

        var providerName = GetProviderName(_baseUrl);
        var requestId = Guid.NewGuid().ToString("N")[..8];

        // Log request details
        Logger.LogInformation(
            "Chat completion request - Provider: {Provider}, Model: {Model}, RequestId: {RequestId}, Endpoint: {Endpoint}",
            providerName,
            chatCompletionRequest.Model,
            requestId,
            _baseUrl
        );

        Logger.LogDebug(
            "Request details - RequestId: {RequestId}, Temperature: {Temperature}, MaxTokens: {MaxTokens}, Messages: {MessageCount}",
            requestId,
            chatCompletionRequest.Temperature,
            chatCompletionRequest.MaxTokens,
            chatCompletionRequest.Messages.Count
        );

        var metrics = RequestMetrics.StartNew(ProviderName, chatCompletionRequest.Model, "ChatCompletion");

        try
        {
            // OpenAI and DeepSeek answer 400 to stream_options on a request that is not streamed.
            chatCompletionRequest = chatCompletionRequest with
            {
                Stream = false,
                StreamOptions = null,
            };

            var response = await ExecuteHttpWithRetryAsync(
                async () =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/chat/completions");
                    var jsonContent = JsonSerializer.Serialize(chatCompletionRequest, S_jsonSerializerOptions);
                    request.Content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

                    Logger.LogTrace(
                        "Sending request - RequestId: {RequestId}, PayloadSize: {PayloadSize}",
                        requestId,
                        jsonContent.Length
                    );

                    return await HttpClient.SendAsync(request, cancellationToken);
                },
                async httpResponse =>
                {
                    _ = httpResponse.EnsureSuccessStatusCode();
                    var responseStream = await httpResponse.Content.ReadAsStreamAsync(cancellationToken);
                    var chatResponse =
                        await JsonSerializer.DeserializeAsync<ChatCompletionResponse>(
                            responseStream,
                            S_jsonSerializerOptions,
                            cancellationToken
                        ) ?? throw new Exception("Failed to deserialize response");

                    // Log response details
                    Logger.LogTrace(
                        "Chat completion response - Provider: {Provider}, Model: {Model}, CompletionId: {CompletionId}, RequestId: {RequestId}",
                        providerName,
                        chatResponse.Model ?? chatCompletionRequest.Model,
                        chatResponse.Id,
                        requestId
                    );

                    if (chatResponse.Usage != null)
                    {
                        Logger.LogTrace(
                            "Usage data received - RequestId: {RequestId}, CompletionId: {CompletionId}, PromptTokens: {PromptTokens}, CompletionTokens: {CompletionTokens}, TotalTokens: {TotalTokens}, HasCost: {HasCost}",
                            requestId,
                            chatResponse.Id,
                            chatResponse.Usage.PromptTokens,
                            chatResponse.Usage.CompletionTokens,
                            chatResponse.Usage.TotalTokens,
                            chatResponse.Usage.ExtraProperties?.ContainsKey("estimated_cost") == true
                        );
                    }
                    else
                    {
                        Logger.LogWarning(
                            "No usage data in response - Provider: {Provider}, Model: {Model}, CompletionId: {CompletionId}, RequestId: {RequestId}",
                            providerName,
                            chatResponse.Model ?? chatCompletionRequest.Model,
                            chatResponse.Id,
                            requestId
                        );
                    }

                    return chatResponse;
                },
                _retryOptions,
                cancellationToken
            );

            // Track successful request metrics
            var completedMetrics = metrics.Complete(
                200,
                response.Usage != null
                    ? new Usage
                    {
                        PromptTokens = response.Usage.PromptTokens,
                        CompletionTokens = response.Usage.CompletionTokens,
                        TotalTokens = response.Usage.TotalTokens,
                    }
                    : null
            );

            _performanceTracker.TrackRequest(completedMetrics);

            Logger.LogInformation(
                "Request completed successfully - Provider: {Provider}, Model: {Model}, CompletionId: {CompletionId}, RequestId: {RequestId}, Duration: {Duration}ms",
                providerName,
                response.Model ?? chatCompletionRequest.Model,
                response.Id,
                requestId,
                completedMetrics.Duration.TotalMilliseconds
            );

            return response;
        }
        catch (Exception ex)
        {
            // Track failed request metrics
            var completedMetrics = metrics.Complete(0, errorMessage: ex.Message, exceptionType: ex.GetType().Name);

            _performanceTracker.TrackRequest(completedMetrics);

            Logger.LogError(
                ex,
                "Request failed - Provider: {Provider}, Model: {Model}, RequestId: {RequestId}, Error: {ErrorMessage}",
                providerName,
                chatCompletionRequest.Model,
                requestId,
                ex.Message
            );

            throw;
        }
    }

    public async IAsyncEnumerable<ChatCompletionResponse> StreamingChatCompletionsAsync(
        ChatCompletionRequest chatCompletionRequest,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(chatCompletionRequest);

        var providerName = GetProviderName(_baseUrl);
        var requestId = Guid.NewGuid().ToString("N")[..8];

        // Log streaming request details
        Logger.LogInformation(
            "Streaming chat completion request - Provider: {Provider}, Model: {Model}, RequestId: {RequestId}, Endpoint: {Endpoint}",
            providerName,
            chatCompletionRequest.Model,
            requestId,
            _baseUrl
        );

        var metrics = RequestMetrics.StartNew(ProviderName, chatCompletionRequest.Model, "StreamingChatCompletion");

        chatCompletionRequest = AskForUsage(chatCompletionRequest with { Stream = true });

        // Setup the HTTP request and get the stream
        var streamEnumerable = await SetupStreamingRequestAsync(
            chatCompletionRequest,
            metrics,
            requestId,
            cancellationToken
        );

        // Enumerate the stream and yield results
        await foreach (var response in streamEnumerable.WithCancellation(cancellationToken))
        {
            yield return response;
        }
    }

    /// <summary>
    ///     Adds <c>stream_options.include_usage</c> when <see cref="StreamUsage" /> says so. For a streamed request
    ///     only: providers refuse the field without <c>stream: true</c>.
    /// </summary>
    private ChatCompletionRequest AskForUsage(ChatCompletionRequest request)
    {
        var ask = StreamUsage switch
        {
            StreamUsageRequest.Always => true,
            StreamUsageRequest.Never => false,
            _ => ReportsUsageOnRequest(_baseUrl),
        };

        return ask && request.StreamOptions is null
            ? request with
            {
                StreamOptions = new StreamOptions { IncludeUsage = true },
            }
            : request;
    }

    /// <summary>Compares the host itself, regional ones included, so a proxy with the name in its path is not matched.</summary>
    private static bool ReportsUsageOnRequest(string baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
        && s_usageOnRequestHosts.Any(host =>
            uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase)
        );

    private static HttpClient CreateHttpClient(string apiKey, string baseUrl)
    {
        return HttpClientFactory.CreateForOpenAI(apiKey, baseUrl);
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        // The base never disposes HttpClient, so an owned client is released here, exactly once.
        if (disposing && _disposeHttpClient && !_httpClientDisposed)
        {
            _httpClientDisposed = true;
            HttpClient.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>
    ///     Determines provider name based on base URL
    /// </summary>
    private static string GetProviderName(string baseUrl)
    {
        return baseUrl.Contains("openrouter.ai") ? "OpenRouter"
            : baseUrl.Contains("api.openai.com") ? "OpenAI"
            : baseUrl.Contains("api.deepinfra.com") ? "DeepInfra"
            : baseUrl.Contains("api.together.xyz") ? "Together"
            : baseUrl.Contains("api.fireworks.ai") ? "Fireworks"
            : baseUrl.Contains("groq.com") ? "Groq"
            : baseUrl.Contains("cerebras.ai") ? "Cerebras"
            : baseUrl.Contains("api.anthropic.com") ? "Anthropic"
            : "Unknown";
    }

    private async Task<IAsyncEnumerable<ChatCompletionResponse>> SetupStreamingRequestAsync(
        ChatCompletionRequest chatCompletionRequest,
        RequestMetrics metrics,
        string requestId,
        CancellationToken cancellationToken
    )
    {
        var providerName = GetProviderName(_baseUrl);

        try
        {
            var streamResponse = await ExecuteHttpWithRetryAsync(
                async () =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/chat/completions");
                    var jsonContent = JsonSerializer.Serialize(chatCompletionRequest, S_jsonSerializerOptions);
                    request.Content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

                    Logger.LogTrace(
                        "Sending streaming request - RequestId: {RequestId}, PayloadSize: {PayloadSize}",
                        requestId,
                        jsonContent.Length
                    );

                    return await HttpClient.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        cancellationToken
                    );
                },
                async httpResponse =>
                {
                    var stream = await httpResponse.Content.ReadAsStreamAsync(cancellationToken);

                    Logger.LogInformation(
                        "Streaming response started - Provider: {Provider}, Model: {Model}, RequestId: {RequestId}",
                        providerName,
                        chatCompletionRequest.Model,
                        requestId
                    );

                    return (httpResponse, stream);
                },
                _retryOptions,
                cancellationToken
            );

            // Track successful setup
            var successMetrics = metrics.Complete(200);
            _performanceTracker.TrackRequest(successMetrics);

            return ProcessStreamingResponseAsync(
                streamResponse.stream,
                streamResponse.httpResponse,
                requestId,
                cancellationToken
            );
        }
        catch (Exception ex)
        {
            // Track failed streaming request metrics
            var completedMetrics = metrics.Complete(0, errorMessage: ex.Message, exceptionType: ex.GetType().Name);

            _performanceTracker.TrackRequest(completedMetrics);

            Logger.LogError(
                ex,
                "Streaming request failed - Provider: {Provider}, Model: {Model}, RequestId: {RequestId}, Error: {ErrorMessage}",
                providerName,
                chatCompletionRequest.Model,
                requestId,
                ex.Message
            );

            throw;
        }
    }

    private async IAsyncEnumerable<ChatCompletionResponse> ProcessStreamingResponseAsync(
        Stream stream,
        HttpResponseMessage response,
        string requestId,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        try
        {
            await foreach (var sseItem in SseParser.Create(stream).EnumerateAsync(cancellationToken))
            {
                // Skip "[DONE]" event which indicates the end of the stream
                if (sseItem.Data == "[DONE]")
                {
                    break;
                }

                // Parse the SSE data as JSON into a ChatCompletionResponse
                ChatCompletionResponse? res = null;
                try
                {
                    res = JsonSerializer.Deserialize<ChatCompletionResponse>(sseItem.Data, S_jsonSerializerOptions);

                    if (res == null)
                    {
                        continue;
                    }

                    // Add default assistant role if not present. Fill the delta in place: the final chunk
                    // can still carry tool calls or reasoning, which a replacement delta would drop.
                    if (res.Choices?.Count > 0 && res.Choices[0].FinishReason != null)
                    {
                        var delta = res.Choices[0].Delta ??= new ChatMessage();
                        if (!delta.Role.HasValue)
                        {
                            delta.Role = RoleEnum.Assistant;
                            delta.Content ??= new Union<string, Union<TextContent, ImageContent>[]>(string.Empty);
                        }
                    }
                }
                catch (Exception ex)
                {
                    // Not the data itself: a chunk can hold the answer or quote the prompt.
                    throw new Exception(
                        $"Failed to deserialize an SSE response of {sseItem.Data.Length} characters: {ex.Message}",
                        ex
                    );
                }

                if (res != null)
                {
                    // Log streaming chunk details
                    if (res.Id != null && !string.IsNullOrEmpty(res.Id))
                    {
                        Logger.LogTrace(
                            "Streaming chunk received - RequestId: {RequestId}, CompletionId: {CompletionId}, Model: {Model}",
                            requestId,
                            res.Id,
                            res.Model
                        );
                    }

                    // Apply filtering logic to reduce noise in streaming output
                    if (ShouldSkipStreamingResponse(res))
                    {
                        continue;
                    }

                    yield return res;
                }
            }
        }
        finally
        {
            stream?.Dispose();
            response?.Dispose();
        }
    }

    /// <summary>
    ///     Determines whether a streaming response should be skipped to reduce noise.
    /// </summary>
    /// <param name="response">The streaming response to evaluate</param>
    /// <returns>True if the response should be skipped, false otherwise</returns>
    private static bool ShouldSkipStreamingResponse(ChatCompletionResponse response)
    {
        // Zero-token usage entries are uninformative and unnecessarily bloat the stream. Providers
        // often emit dozens or hundreds of these fragments before the real (non-zero) usage summary
        // arrives, so a chunk is dropped when it carries zero-token usage and nothing else. Some
        // providers attach that zero-token usage to every chunk, so the delta must be checked first:
        // skipping on usage alone drops the text, reasoning and tool calls riding with it.
        if (!IsNoneUsage(response.Usage))
        {
            return false;
        }

        var delta = response.Choices?.Count > 0 ? response.Choices[0].Delta : null;
        if (delta == null)
        {
            return true;
        }

        // Check if content is empty or null
        var hasContent = false;
        if (delta.Content != null)
        {
            if (delta.Content.Is<string>())
            {
                var contentStr = delta.Content.Get<string>();
                hasContent = !string.IsNullOrEmpty(contentStr);
            }
            else
            {
                // For non-string content (like image arrays), consider it as having content
                hasContent = true;
            }
        }

        var hasReasoning = !string.IsNullOrEmpty(delta.Reasoning) || delta.ReasoningDetails?.Count > 0;
        var hasToolCalls = delta.ToolCalls?.Count > 0;

        return !hasContent && !hasReasoning && !hasToolCalls;
    }

    private static bool IsNoneUsage(OpenAIProviderUsage? usage)
    {
        return usage != null && usage.PromptTokens == 0 && usage.CompletionTokens == 0 && usage.TotalTokens == 0;
    }
}

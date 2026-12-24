using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AchieveAi.LmDotnetTools.LmCore.Agents;
using AchieveAi.LmDotnetTools.LmCore.Core;
using AchieveAi.LmDotnetTools.LmCore.Http;
using AchieveAi.LmDotnetTools.LmCore.Messages;
using AchieveAi.LmDotnetTools.LmCore.Models;
using AchieveAi.LmDotnetTools.LmCore.Utils;
using AchieveAi.LmDotnetTools.OpenAiResponsesProvider.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AchieveAi.LmDotnetTools.OpenAiResponsesProvider.Agents;

/// <summary>
///     Streaming agent that maps the unified <see cref="IMessage"/> model onto the OpenAI
///     Responses API's <c>response.create</c> request and consumes the resulting event stream
///     as text/tool-call updates.
/// </summary>
/// <remarks>
///     <para>
///     The agent is intentionally thin: text deltas surface as <see cref="TextUpdateMessage"/>,
///     a finalized text part surfaces as <see cref="TextMessage"/>, and a completed
///     function-call output_item surfaces as <see cref="ToolsCallMessage"/>. Server-side tools
///     (<c>web_search_call</c>, <c>codex.rate_limits</c>) are out of scope and pass through as
///     ignored events; see issue #34 follow-ups.
///     </para>
///     <para>
///     A failed response throws <see cref="ProviderResponseFailedException"/>, after the usage it
///     reported. A cut one ends normally: the text so far, then usage marked with
///     <see cref="Usage.IncompleteReasonExtraProperty"/>.
///     </para>
/// </remarks>
public sealed class OpenAiResponsesAgent : IStreamingAgent, IDisposable
{
    private readonly IOpenAiResponsesClient _client;
    private readonly ILogger<OpenAiResponsesAgent> _logger;

    /// <param name="name">The agent's name.</param>
    /// <param name="client">The Responses transport.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="replayReasoning">
    ///     Ask for the model's encrypted reasoning, keep it, and send it back to the same model (#769). Off by
    ///     default because a backend may refuse a replayed item. Off means the request and history match the
    ///     behaviour without this feature, and rows kept earlier are simply not sent.
    /// </param>
    public OpenAiResponsesAgent(
        string name,
        IOpenAiResponsesClient client,
        ILogger<OpenAiResponsesAgent>? logger = null,
        bool replayReasoning = false
    )
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _logger = logger ?? NullLogger<OpenAiResponsesAgent>.Instance;
        ReplaysReasoning = replayReasoning;
    }

    public string Name { get; }

    /// <summary>True when this agent was built to keep and replay encrypted reasoning (#769).</summary>
    public bool ReplaysReasoning { get; }

    public void Dispose()
    {
        _client.Dispose();
    }

    /// <inheritdoc />
    public async Task<IEnumerable<IMessage>> GenerateReplyAsync(
        IEnumerable<IMessage> messages,
        GenerateReplyOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        var stream = await GenerateReplyStreamingAsync(messages, options, cancellationToken).ConfigureAwait(false);

        var aggregateText = new StringBuilder();
        var generationId = string.IsNullOrEmpty(options?.GenerationId)
            ? Guid.NewGuid().ToString("N")
            : options.GenerationId;
        var resultMessages = new List<IMessage>();

        await foreach (var update in stream.ConfigureAwait(false))
        {
            switch (update)
            {
                case TextUpdateMessage tu:
                    _ = aggregateText.Append(tu.Text);
                    if (tu.GenerationId is not null)
                    {
                        generationId = tu.GenerationId;
                    }

                    break;
                case TextMessage tm:
                    resultMessages.Add(tm);
                    _ = aggregateText.Clear();
                    break;
                case ToolsCallMessage tc:
                    resultMessages.Add(tc);
                    break;
                default:
                    resultMessages.Add(update);
                    break;
            }
        }

        if (aggregateText.Length > 0)
        {
            resultMessages.Add(
                new TextMessage
                {
                    Text = aggregateText.ToString(),
                    Role = Role.Assistant,
                    FromAgent = Name,
                    GenerationId = generationId,
                }.WithIds(options)
            );
        }

        return resultMessages;
    }

    /// <inheritdoc />
    public Task<IAsyncEnumerable<IMessage>> GenerateReplyStreamingAsync(
        IEnumerable<IMessage> messages,
        GenerateReplyOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(messages);

        // The logger is passed so a dropped orphan is not a silent repair: the sweep is a backstop against a
        // defect upstream, and a backstop nobody can see firing is a defect that never gets found.
        var request = MessageMapper.BuildRequest(messages, options, _logger, ReplaysReasoning);
        _logger.LogDebug(
            "OpenAiResponsesAgent.GenerateReplyStreamingAsync model={Model} inputItems={Count} inputTypes=[{InputTypes}] tools={ToolCount}",
            request.Model,
            request.Input.Count,
            string.Join(",", request.Input.Select(i => i.Type)),
            request.Tools?.Count ?? 0
        );

        // Same opt-in diagnostic dump OpenAgent/AnthropicAgent honour (the sample's ?record=1 sets it):
        // the request as serialized for the wire, then every event payload verbatim as received. The
        // raw payloads are what make a "the model sent X" claim checkable without a proxy.
        var dumpWriter = RequestResponseDumpWriter.Create(
            options?.RequestResponseDumpFileName,
            OpenAiResponsesClient.s_serializerOptions,
            _logger
        );
        dumpWriter?.WriteRequest(request with { Stream = true });

        var eventStream = DumpRawEvents(_client.StreamResponseAsync(request, cancellationToken), dumpWriter);
        var mapped = EventStreamToMessages(
            eventStream,
            Name,
            options?.GenerationId,
            MessageMapper.ReplayOrigin(ReplaysReasoning, request.Model),
            _logger,
            cancellationToken
        );
        // The agent constructs messages itself, so (unlike OpenAgent/AnthropicAgent) it must stamp the
        // run's RunId/ParentRunId/ThreadId explicitly — otherwise every emitted message carries a null
        // RunId and the client merge key (kind, runId, generationId, messageOrderIdx) loses a segment.
        // WithIds preserves the GenerationId already set above (BUG H1), only overriding it when the run
        // advertises one — which equals the id the messages already carry.
        return Task.FromResult(StampRunIds(mapped, options, cancellationToken));
    }

    private static async IAsyncEnumerable<ResponseEvent> DumpRawEvents(
        IAsyncEnumerable<ResponseEvent> source,
        RequestResponseDumpWriter? dumpWriter
    )
    {
        await foreach (var ev in source.ConfigureAwait(false))
        {
            // Events built in code (tests, scripted clients) carry no wire text; fall back to a
            // re-serialization so the dump still records that the event happened.
            dumpWriter?.AppendRawResponseLine(ev.RawJson ?? ResponseEventParser.ToJsonObject(ev).ToJsonString());

            yield return ev;
        }
    }

    private static async IAsyncEnumerable<IMessage> StampRunIds(
        IAsyncEnumerable<IMessage> source,
        GenerateReplyOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await foreach (var message in source.ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return message.WithIds(options);
        }
    }

    private static async IAsyncEnumerable<IMessage> EventStreamToMessages(
        IAsyncEnumerable<ResponseEvent> events,
        string fromAgent,
        string? runGenerationId,
        string? replayOrigin,
        ILogger logger,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        // Prefer the run's GenerationId so every message emitted in a run shares one id — the client
        // merge key is kind-runId-generationId-messageOrderIdx, and the provider's opaque per-response
        // id never matches the run, which breaks tool-call grouping (the pillbox bug). Fall back to a
        // synthetic id only when the run advertises none.
        var generationId = string.IsNullOrEmpty(runGenerationId) ? Guid.NewGuid().ToString("N") : runGenerationId;
        var pendingFunctionCalls = new Dictionary<string, PendingFunctionCall>(StringComparer.Ordinal);
        var textBuffers = new Dictionary<int, StringBuilder>();
        // Tool calls already surfaced, keyed by call_id, so the delta-correlated path and the
        // output_item.done fallback don't double-emit the same call.
        var emittedToolCallIds = new HashSet<string>(StringComparer.Ordinal);

        await foreach (var ev in events.ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            switch (ev)
            {
                case ResponseLifecycleEvent lifecycle when lifecycle.Type == ResponseEventTypes.ResponseCreated:
                    // Only adopt the provider's opaque response id when the run advertised no
                    // GenerationId; otherwise the run's id must win so messages stay groupable.
                    if (
                        string.IsNullOrEmpty(runGenerationId)
                        && TryReadString(lifecycle.Response, "id", out var responseId)
                    )
                    {
                        generationId = responseId;
                    }

                    break;

                case ResponseOutputItemEvent itemEvent when itemEvent.Type == ResponseEventTypes.OutputItemAdded:
                    if (
                        TryReadString(itemEvent.Item, "type", out var itemType)
                        && itemType == "function_call"
                        && TryReadString(itemEvent.Item, "id", out var fnItemId)
                    )
                    {
                        pendingFunctionCalls[fnItemId] = new PendingFunctionCall(
                            ItemId: fnItemId,
                            CallId: TryReadString(itemEvent.Item, "call_id", out var cid) ? cid : null,
                            Name: TryReadString(itemEvent.Item, "name", out var fnName) ? fnName : string.Empty,
                            ArgsBuilder: new StringBuilder(
                                TryReadString(itemEvent.Item, "arguments", out var startArgs) ? startArgs : string.Empty
                            ),
                            OutputIndex: itemEvent.OutputIndex
                        );
                    }

                    break;

                case ResponseOutputItemEvent itemEvent
                    when itemEvent.Type == ResponseEventTypes.OutputItemDone
                        && TryReadString(itemEvent.Item, "type", out var reasoningItemType)
                        && reasoningItemType == "reasoning":
                    // With replay on, an Encrypted result is the blob, and the tagged row below carries it.
                    if (
                        TryExtractReasoning(itemEvent.Item, out var reasoning, out var visibility)
                        && (replayOrigin is null || visibility != ReasoningVisibility.Encrypted)
                    )
                    {
                        yield return new ReasoningMessage
                        {
                            Reasoning = reasoning,
                            Visibility = visibility,
                            Role = Role.Assistant,
                            FromAgent = fromAgent,
                            GenerationId = generationId,
                            MessageOrderIdx = itemEvent.OutputIndex,
                        };
                    }

                    // TryExtractReasoning stops at the summary, so the blob is read on its own.
                    if (
                        replayOrigin is not null
                        && TryReadString(itemEvent.Item, "encrypted_content", out var blob)
                        && !string.IsNullOrEmpty(blob)
                    )
                    {
                        yield return new ReasoningMessage
                        {
                            Reasoning = blob,
                            Visibility = ReasoningVisibility.Encrypted,
                            EncryptedOrigin = replayOrigin,
                            Role = Role.Assistant,
                            FromAgent = fromAgent,
                            GenerationId = generationId,
                            MessageOrderIdx = itemEvent.OutputIndex,
                        };
                    }

                    break;

                case ResponseReasoningSummaryTextDeltaEvent reasoningDelta:
                    // Reasoning summary streams as its own event channel (the reasoning output_item's
                    // summary array stays empty until done) — surface each delta as a reasoning update.
                    // These are provider SUMMARIES, not full chain-of-thought: emit them as
                    // ReasoningVisibility.Summary so an Anthropic-format replay serializes them as text
                    // (AnthropicRequest's Summary branch) instead of an unsigned thinking block (400).
                    yield return new ReasoningUpdateMessage
                    {
                        Reasoning = reasoningDelta.Delta,
                        Visibility = ReasoningVisibility.Summary,
                        Role = Role.Assistant,
                        FromAgent = fromAgent,
                        GenerationId = generationId,
                        MessageOrderIdx = reasoningDelta.OutputIndex,
                    };

                    break;

                case ResponseReasoningSummaryTextDoneEvent reasoningDone:
                    yield return new ReasoningMessage
                    {
                        Reasoning = reasoningDone.Text,
                        Visibility = ReasoningVisibility.Summary,
                        Role = Role.Assistant,
                        FromAgent = fromAgent,
                        GenerationId = generationId,
                        MessageOrderIdx = reasoningDone.OutputIndex,
                    };

                    break;

                case ResponseOutputTextDeltaEvent deltaEvent:
                    if (!textBuffers.TryGetValue(deltaEvent.OutputIndex, out var textBuf))
                    {
                        textBuf = new StringBuilder();
                        textBuffers[deltaEvent.OutputIndex] = textBuf;
                    }

                    _ = textBuf.Append(deltaEvent.Delta);
                    yield return new TextUpdateMessage
                    {
                        Text = deltaEvent.Delta,
                        Role = Role.Assistant,
                        FromAgent = fromAgent,
                        GenerationId = generationId,
                        MessageOrderIdx = deltaEvent.OutputIndex,
                    };
                    break;

                case ResponseOutputTextDoneEvent doneEvent:
                    var finalText = doneEvent.Text;
                    if (
                        string.IsNullOrEmpty(finalText)
                        && textBuffers.TryGetValue(doneEvent.OutputIndex, out var accumulated)
                    )
                    {
                        finalText = accumulated.ToString();
                    }

                    _ = textBuffers.Remove(doneEvent.OutputIndex);
                    if (string.IsNullOrEmpty(finalText))
                    {
                        break;
                    }

                    yield return new TextMessage
                    {
                        Text = finalText,
                        Role = Role.Assistant,
                        FromAgent = fromAgent,
                        GenerationId = generationId,
                        MessageOrderIdx = doneEvent.OutputIndex,
                    };
                    break;

                case ResponseFunctionCallArgumentsDeltaEvent argsDelta:
                    if (pendingFunctionCalls.TryGetValue(argsDelta.ItemId, out var pending))
                    {
                        _ = pending.ArgsBuilder.Append(argsDelta.Delta);
                    }

                    break;

                case ResponseFunctionCallArgumentsDoneEvent argsDone:
                    if (pendingFunctionCalls.Remove(argsDone.ItemId, out var completed))
                    {
                        var argsJson = string.IsNullOrEmpty(argsDone.Arguments)
                            ? completed.ArgsBuilder.ToString()
                            : argsDone.Arguments;
                        var callId = completed.CallId ?? completed.ItemId;
                        _ = emittedToolCallIds.Add(callId);

                        yield return new ToolsCallMessage
                        {
                            ToolCalls =
                            [
                                new ToolCall
                                {
                                    FunctionName = completed.Name,
                                    FunctionArgs = argsJson,
                                    ToolCallId = callId,
                                    Index = completed.OutputIndex,
                                },
                            ],
                            Role = Role.Assistant,
                            FromAgent = fromAgent,
                            GenerationId = generationId,
                            MessageOrderIdx = completed.OutputIndex,
                        };
                    }

                    break;

                // Fallback / primary path for backends that rotate the per-event item_id so the
                // delta-correlated path above can't match. The terminal
                // output_item.done carries the complete function_call item (name, call_id, arguments),
                // which is all we need. Deduped by call_id against the delta path.
                case ResponseOutputItemEvent fnDone
                    when fnDone.Type == ResponseEventTypes.OutputItemDone
                        && TryReadString(fnDone.Item, "type", out var fnDoneType)
                        && fnDoneType == "function_call":
                    // The provider closes a call it cut mid-arguments with this status, before response.incomplete.
                    if (TryReadString(fnDone.Item, "status", out var fnDoneStatus) && fnDoneStatus == "incomplete")
                    {
                        break;
                    }

                    var doneCallId =
                        TryReadString(fnDone.Item, "call_id", out var doneCid) ? doneCid
                        : TryReadString(fnDone.Item, "id", out var doneIid) ? doneIid
                        : null;
                    if (doneCallId is not null && emittedToolCallIds.Add(doneCallId))
                    {
                        yield return new ToolsCallMessage
                        {
                            ToolCalls =
                            [
                                new ToolCall
                                {
                                    FunctionName = TryReadString(fnDone.Item, "name", out var doneName)
                                        ? doneName
                                        : string.Empty,
                                    FunctionArgs = TryReadString(fnDone.Item, "arguments", out var doneArgs)
                                        ? doneArgs
                                        : "{}",
                                    ToolCallId = doneCallId,
                                    Index = fnDone.OutputIndex,
                                },
                            ],
                            Role = Role.Assistant,
                            FromAgent = fromAgent,
                            GenerationId = generationId,
                            MessageOrderIdx = fnDone.OutputIndex,
                        };
                    }

                    break;

                case ResponseLifecycleEvent completedLifecycle
                    when completedLifecycle.Type == ResponseEventTypes.ResponseCompleted:
                    if (TryExtractUsage(completedLifecycle.Response, out var usage))
                    {
                        yield return new UsageMessage
                        {
                            Usage = usage,
                            Role = Role.Assistant,
                            FromAgent = fromAgent,
                            GenerationId = generationId,
                        };
                    }

                    break;

                case ResponseLifecycleEvent failed when failed.Type == ResponseEventTypes.ResponseFailed:
                    var failedUsage = ReadUsageOfUnfinished(failed.Response, logger);
                    if (failedUsage is not null)
                    {
                        yield return new UsageMessage
                        {
                            Usage = failedUsage,
                            Role = Role.Assistant,
                            FromAgent = fromAgent,
                            GenerationId = generationId,
                        };
                    }

                    throw new ProviderResponseFailedException(failed.Response, failedUsage);

                case GenericResponseEvent error when error.Type == ResponseEventTypes.Error:
                    throw new ProviderResponseFailedException(
                        JsonSerializer.SerializeToElement(ResponseEventParser.ToJsonObject(error))
                    );

                case ResponseLifecycleEvent cut when cut.Type == ResponseEventTypes.ResponseIncomplete:
                    // Text the provider never closed. A tool call cut mid-arguments is dropped: running it
                    // would act on half an instruction.
                    foreach (var (outputIndex, unfinished) in textBuffers.OrderBy(entry => entry.Key))
                    {
                        if (unfinished.Length > 0)
                        {
                            yield return new TextMessage
                            {
                                Text = unfinished.ToString(),
                                Role = Role.Assistant,
                                FromAgent = fromAgent,
                                GenerationId = generationId,
                                MessageOrderIdx = outputIndex,
                            };
                        }
                    }

                    var cutReason =
                        ProviderErrorIdentity.ReadIdentifier(ReadObject(cut.Response, "incomplete_details"), "reason")
                        ?? "unknown";
                    if (ReadUsageOfUnfinished(cut.Response, logger) is { } cutUsage)
                    {
                        yield return new UsageMessage
                        {
                            Usage = cutUsage.SetExtraProperty(Usage.IncompleteReasonExtraProperty, cutReason),
                            Role = Role.Assistant,
                            FromAgent = fromAgent,
                            GenerationId = generationId,
                        };
                    }
                    else
                    {
                        // The mark travels on the usage, and a made-up zero usage would read as a free call.
                        logger.LogWarning(
                            "The provider cut the response short ({IncompleteReason}) and reported no readable usage",
                            cutReason
                        );
                    }

                    break;

                default:
                    // Unmodeled or pass-through event (response.content_part.*, server-tool events). No
                    // native message mapping in v1; the agent silently skips while consumers can still
                    // read the raw stream via IOpenAiResponsesClient.
                    break;
            }
        }
    }

    private static bool TryReadString(JsonElement element, string property, out string value)
    {
        value = string.Empty;
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var prop))
        {
            return false;
        }

        if (prop.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = prop.GetString() ?? string.Empty;
        return true;
    }

    private static bool TryExtractReasoning(JsonElement item, out string reasoning, out ReasoningVisibility visibility)
    {
        reasoning = string.Empty;
        visibility = ReasoningVisibility.Plain;

        if (item.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (item.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.Array)
        {
            var builder = new StringBuilder();
            foreach (var summaryItem in summary.EnumerateArray())
            {
                if (TryReadString(summaryItem, "text", out var text) && !string.IsNullOrEmpty(text))
                {
                    if (builder.Length > 0)
                    {
                        _ = builder.AppendLine();
                    }

                    _ = builder.Append(text);
                }
            }

            if (builder.Length > 0)
            {
                reasoning = builder.ToString();
                // The summary array carries the provider's human-readable SUMMARY, not full
                // chain-of-thought — mark it Summary so it never replays as an unsigned Anthropic
                // thinking block (the encrypted_content path below stays Encrypted).
                visibility = ReasoningVisibility.Summary;
                return true;
            }
        }

        if (
            TryReadString(item, "encrypted_content", out var encryptedContent)
            && !string.IsNullOrEmpty(encryptedContent)
        )
        {
            reasoning = encryptedContent;
            visibility = ReasoningVisibility.Encrypted;
            return true;
        }

        return false;
    }

    /// <summary>The usage of a failed or cut response, or null when it has none or it is unreadable.</summary>
    private static Usage? ReadUsageOfUnfinished(JsonElement response, ILogger logger)
    {
        try
        {
            return TryExtractUsage(response, out var usage) ? usage : null;
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            // The provider's error or the cut answer is what the caller needs, not a complaint about token counts.
            logger.LogWarning(ex, "The unfinished response's usage could not be read");
            return null;
        }
    }

    private static bool TryExtractUsage(JsonElement responseElement, out Usage usage)
    {
        usage = new Usage();
        if (
            responseElement.ValueKind != JsonValueKind.Object
            || !responseElement.TryGetProperty("usage", out var usageEl)
            || usageEl.ValueKind != JsonValueKind.Object
        )
        {
            return false;
        }

        var reportedInput = ReadOptionalInt(usageEl, "input_tokens");
        if (usageEl.TryGetProperty("input_tokens", out _) && reportedInput is null or < 0)
        {
            throw new JsonException("Responses usage input_tokens must be a nonnegative 32-bit integer.");
        }

        var inputTokens = reportedInput ?? 0;
        var outputTokens =
            usageEl.TryGetProperty("output_tokens", out var outEl) && outEl.ValueKind == JsonValueKind.Number
                ? outEl.GetInt32()
                : 0;
        var totalTokens =
            usageEl.TryGetProperty("total_tokens", out var totEl) && totEl.ValueKind == JsonValueKind.Number
                ? totEl.GetInt32()
                : inputTokens + outputTokens;

        // The Responses API reports prompt-cache hits and reasoning spend in NESTED detail objects.
        // Surface them so consumers see real cache/reasoning counts (otherwise every cache hit reads 0).
        var inputDetails = ReadObject(usageEl, "input_tokens_details");
        var reportedCached = ReadNonNegativeCount(inputDetails, "cached_tokens");
        var cachedTokens = reportedCached is <= int.MaxValue ? (int)reportedCached.Value : 0;
        var reasoningTokens = ReadOptionalInt(ReadObject(usageEl, "output_tokens_details"), "reasoning_tokens") ?? 0;

        usage = new Usage
        {
            PromptTokens = inputTokens,
            CompletionTokens = outputTokens,
            TotalTokens = totalTokens,
        }.WithTokenDetails(cachedTokens, reasoningTokens);

        // Copilot counts writes inside input_tokens. Preserve them only when the read and write counts
        // form a valid input partition; an omitted cached_tokens field cannot establish that partition.
        if (
            reportedInput is >= 0
            && reportedCached is { } cached
            && ReadNonNegativeCount(inputDetails, "cache_write_tokens") is { } writes
            && writes <= inputTokens - cached
        )
        {
            var write12h = ReadCacheWrite12h(inputDetails, writes);
            if (writes == 0 && write12h is null)
            {
                // A conflicting or malformed split cannot prove there were no writes.
                return true;
            }

            usage = usage with
            {
                InputTokenDetails = (usage.InputTokenDetails ?? new InputTokenDetails()) with
                {
                    ResponsesCacheWriteTokens = writes,
                    ResponsesCacheWrite12hTokens = write12h,
                },
            };
        }

        return true;
    }

    // This agent never asks for extended (12h) prompt-cache retention, so every write it causes is a 30m write.
    // A response with no split, or with a 30m count covering every write, is therefore exact at 0 twelve-hour
    // writes, as the Anthropic provider reads a missing split on a 5-minute request. Copilot omits the split
    // on some responses; reading those as unknown left whole conversations Partial and froze every Reviewd judge
    // on its fail-closed cost cap. A split that is present but malformed or self-contradicting stays unknown.
    private static long? ReadCacheWrite12h(JsonElement inputDetails, long writes)
    {
        if (!inputDetails.TryGetProperty("cache_write_tokens_details", out var split))
        {
            return 0;
        }

        var thirtyMinutes = ReadNonNegativeCount(split, "ttl_30m_tokens");
        var twelveHours = ReadNonNegativeCount(split, "ttl_12h_tokens");
        // Only an omitted 12h count is inferred; a present but invalid one (-1, null) stays unknown.
        // A 30m count was read, so the split is an object here.
        if (thirtyMinutes == writes && !split.TryGetProperty("ttl_12h_tokens", out _))
        {
            return 0;
        }

        return thirtyMinutes is { } shortWrite && twelveHours == writes - shortWrite ? twelveHours : null;
    }

    private static JsonElement ReadObject(JsonElement parent, string property) =>
        parent.ValueKind == JsonValueKind.Object
        && parent.TryGetProperty(property, out var child)
        && child.ValueKind == JsonValueKind.Object
            ? child
            : default;

    private static int? ReadOptionalInt(JsonElement parent, string property)
    {
        return
            parent.ValueKind == JsonValueKind.Object
            && parent.TryGetProperty(property, out var number)
            && number.ValueKind == JsonValueKind.Number
            && number.TryGetInt32(out var value)
            ? value
            : null;
    }

    private static long? ReadNonNegativeCount(JsonElement parent, string property) =>
        parent.ValueKind == JsonValueKind.Object
        && parent.TryGetProperty(property, out var number)
        && number.ValueKind == JsonValueKind.Number
        && number.TryGetInt64(out var value)
        && value >= 0
            ? value
            : null;

    private sealed record PendingFunctionCall(
        string ItemId,
        string? CallId,
        string Name,
        StringBuilder ArgsBuilder,
        int OutputIndex
    );
}

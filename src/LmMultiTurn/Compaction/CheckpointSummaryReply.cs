using System.Text.Json;
using System.Text.Json.Serialization;
using AchieveAi.LmDotnetTools.LmCore.Messages;
using AchieveAi.LmDotnetTools.LmCore.Models;

namespace AchieveAi.LmDotnetTools.LmMultiTurn.Compaction;

/// <summary>
///     Reads the summary out of a model's reply. The model's own shape mistakes cost only the part they are in: a
///     section or an item that does not have the asked shape is left out and named in
///     <see cref="CheckpointSummaryResponse.DroppedFields" />. Only an answer with no JSON object, or with no readable
///     narrative, is unusable.
/// </summary>
internal static class CheckpointSummaryReply
{
    /// <summary>The value of <see cref="Usage.IncompleteReasonExtraProperty" /> for an answer that ran out of room.</summary>
    private const string OutOfTokens = "max_output_tokens";

    /// <summary>The fields the prompt asks for: the only names <see cref="CheckpointSummaryResponse.DroppedFields" /> gets here.</summary>
    public static readonly IReadOnlySet<string> FieldNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "instructions",
        "goals",
        "decisions",
        "tasks",
        "artifacts",
        "headlines",
        "agent_outcomes",
        "narrative",
    };

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    // An item is read again from its own text, so it needs the document's tolerance too.
    private static readonly JsonSerializerOptions ItemOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    ///     Also takes <c>"seq": "12"</c>. For quotes only: the validator checks each against the row it names, and nothing
    ///     checks an artifact's origin.
    /// </summary>
    private static readonly JsonSerializerOptions QuoteOptions = new(ItemOptions)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    /// <summary>The summary and usage of <paramref name="reply" />.</summary>
    /// <exception cref="CheckpointSummaryException">The reply holds no usable summary.</exception>
    public static CheckpointSummaryResponse Read(IReadOnlyList<IMessage> reply, int? maxOutputTokens)
    {
        var usage = reply.OfType<UsageMessage>().LastOrDefault();
        var text = VisibleText(reply);
        var summary = Parse(text, out var dropped, out var failure);
        return summary is not null
            ? new CheckpointSummaryResponse(summary, usage) { DroppedFields = dropped }
            // A whole object without a narrative was not cut off, whatever the call used.
            : throw Unusable(
                failure != CheckpointSummaryFailures.NoNarrative && WasCutOff(usage?.Usage, maxOutputTokens)
                    ? CheckpointSummaryFailures.CutOff
                    : failure,
                reply
            );
    }

    /// <summary>The exception for <paramref name="reply" />, with what the call used and the reply's sizes.</summary>
    public static CheckpointSummaryException Unusable(string failure, IReadOnlyList<IMessage> reply) =>
        new(failure, reply.OfType<UsageMessage>().LastOrDefault())
        {
            ReplyChars = VisibleText(reply).Length,
            ThinkingChars = reply.Where(IsThinking).OfType<ICanGetText>().Sum(m => m.GetText()?.Length ?? 0),
        };

    /// <summary>The reply without its usage row and the model's thinking, which may hold braces of its own.</summary>
    private static string VisibleText(IEnumerable<IMessage> reply) =>
        string.Concat(
            reply.Where(m => m is not UsageMessage && !IsThinking(m)).OfType<ICanGetText>().Select(m => m.GetText())
        );

    private static bool IsThinking(IMessage message) =>
        message
            is ReasoningMessage
                or ReasoningUpdateMessage
                or TextMessage { IsThinking: true }
                or TextUpdateMessage { IsThinking: true };

    private static bool WasCutOff(Usage? usage, int? maxOutputTokens) =>
        usage is not null
        && (
            usage.CompletionTokens >= maxOutputTokens
            || string.Equals(
                usage.GetExtraProperty<string>(Usage.IncompleteReasonExtraProperty),
                OutOfTokens,
                StringComparison.Ordinal
            )
        );

    /// <summary>
    ///     The model's JSON object, tolerating code fences and prose around it; null with the
    ///     <paramref name="failure" /> when there is none to use.
    /// </summary>
    internal static CheckpointSummary? Parse(string text, out IReadOnlyList<string> dropped, out string failure)
    {
        dropped = [];
        failure = string.IsNullOrWhiteSpace(text) ? CheckpointSummaryFailures.NoText : CheckpointSummaryFailures.NoJson;
        var start = text.IndexOf('{', StringComparison.Ordinal);
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(text.AsMemory(start, end - start + 1), DocumentOptions);
            var fields = new FieldReader(document.RootElement);
            var narrative = fields.Text("narrative");
            var summary = new CheckpointSummary
            {
                Instructions = fields.List<QuotedItem>("instructions", q => q.Quote is not null, QuoteOptions),
                Goals = fields.List<string>("goals", _ => true),
                Decisions = fields.List<QuotedItem>("decisions", q => q.Quote is not null, QuoteOptions),
                Tasks = fields.List<TaskRef>("tasks", t => t.Title is not null && t.Status is not null),
                Artifacts = fields.List<ArtifactRef>("artifacts", a => a.Path is not null),
                Headlines = fields.Map("headlines"),
                AgentOutcomes = fields.Map("agent_outcomes"),
                Narrative = narrative ?? string.Empty,
            };
            dropped = fields.Dropped;
            failure = CheckpointSummaryFailures.NoNarrative;
            return string.IsNullOrWhiteSpace(narrative) ? null : summary;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            // ArgumentException: the text itself holds half of a surrogate pair.
            failure = CheckpointSummaryFailures.InvalidJson;
            return null;
        }
    }

    /// <summary>Reads the known fields of one object and remembers which of them lost something.</summary>
    private sealed class FieldReader(JsonElement root)
    {
        private readonly SortedSet<string> _dropped = new(StringComparer.Ordinal);

        public IReadOnlyList<string> Dropped => [.. _dropped];

        /// <summary>The last readable text of the field that is not blank.</summary>
        public string? Text(string field) =>
            Find(field, JsonValueKind.String)
                .Select(value => Read<string>(field, value))
                .LastOrDefault(text => !string.IsNullOrWhiteSpace(text));

        /// <summary>The last array of the field with a readable item, or that is empty on purpose.</summary>
        public List<T> List<T>(string field, Func<T, bool> isWhole, JsonSerializerOptions? options = null)
            where T : class
        {
            foreach (var array in Find(field, JsonValueKind.Array).AsEnumerable().Reverse())
            {
                var items = new List<T>();
                foreach (var element in array.EnumerateArray())
                {
                    if (Read<T>(field, element, options) is not { } item)
                    {
                        continue;
                    }

                    // A required member can still be an explicit null.
                    if (isWhole(item))
                    {
                        items.Add(item);
                    }
                    else
                    {
                        _ = _dropped.Add(field);
                    }
                }

                if (items.Count > 0 || array.GetArrayLength() == 0)
                {
                    return items;
                }
            }

            return [];
        }

        /// <summary>The last object of the field with a readable entry, or that is empty on purpose.</summary>
        public Dictionary<string, string> Map(string field)
        {
            foreach (var map in Find(field, JsonValueKind.Object).AsEnumerable().Reverse())
            {
                var entries = new Dictionary<string, string>(StringComparer.Ordinal);
                var isEmpty = true;
                foreach (var entry in map.EnumerateObject())
                {
                    isEmpty = false;
                    if (Read<string>(field, entry.Value) is { } value && NameOf(entry) is { } name)
                    {
                        entries[name] = value;
                    }
                    else
                    {
                        _ = _dropped.Add(field);
                    }
                }

                if (entries.Count > 0 || isEmpty)
                {
                    return entries;
                }
            }

            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        /// <summary>
        ///     The field's values of the asked kind, in order: a model may write a field twice, and the last one it wrote
        ///     well is the one to use. One of another kind is noted as dropped; null is like absent.
        /// </summary>
        private List<JsonElement> Find(string field, JsonValueKind kind)
        {
            var found = new List<JsonElement>();
            foreach (var property in root.EnumerateObject())
            {
                if (!string.Equals(NameOf(property), field, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (property.Value.ValueKind == kind)
                {
                    found.Add(property.Value);
                }
                else if (property.Value.ValueKind != JsonValueKind.Null)
                {
                    _ = _dropped.Add(field);
                }
            }

            return found;
        }

        private T? Read<T>(string field, JsonElement element, JsonSerializerOptions? options = null)
            where T : class
        {
            try
            {
                if (element.Deserialize<T>(options ?? ItemOptions) is { } value)
                {
                    return value;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // Not the asked shape, or text with half of a surrogate pair.
            }

            _ = _dropped.Add(field);
            return null;
        }

        /// <summary>The property's name, or null when it holds half of a surrogate pair.</summary>
        private static string? NameOf(JsonProperty property)
        {
            try
            {
                return property.Name;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }
}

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

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions ItemOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        // "seq": "12" is a seq; the validator still checks the quote against that row.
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
            : throw new CheckpointSummaryException(
                WasCutOff(usage?.Usage, maxOutputTokens) ? CheckpointSummaryFailures.CutOff : failure,
                usage
            )
            {
                ReplyChars = text.Length,
                ThinkingChars = reply.Where(IsThinking).OfType<ICanGetText>().Sum(m => m.GetText()?.Length ?? 0),
            };
    }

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
                Instructions = fields.List<QuotedItem>("instructions", q => q.Quote is not null),
                Goals = fields.List<string>("goals", _ => true),
                Decisions = fields.List<QuotedItem>("decisions", q => q.Quote is not null),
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

        public string? Text(string field) => Find(field) is { } value ? Read<string>(field, value) : null;

        public List<T> List<T>(string field, Func<T, bool> isWhole)
            where T : class
        {
            var items = new List<T>();
            if (Find(field, JsonValueKind.Array) is not { } array)
            {
                return items;
            }

            foreach (var element in array.EnumerateArray())
            {
                if (Read<T>(field, element) is not { } item)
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

            return items;
        }

        public Dictionary<string, string> Map(string field)
        {
            var entries = new Dictionary<string, string>(StringComparer.Ordinal);
            if (Find(field, JsonValueKind.Object) is not { } map)
            {
                return entries;
            }

            foreach (var entry in map.EnumerateObject())
            {
                if (Read<string>(field, entry.Value) is { } value && NameOf(entry) is { } name)
                {
                    entries[name] = value;
                }
                else
                {
                    _ = _dropped.Add(field);
                }
            }

            return entries;
        }

        /// <summary>The field's value; null when it is absent or null, or, noted as dropped, of another kind.</summary>
        private JsonElement? Find(string field, JsonValueKind? kind = null)
        {
            JsonElement? found = null;
            foreach (var property in root.EnumerateObject())
            {
                if (string.Equals(NameOf(property), field, StringComparison.OrdinalIgnoreCase))
                {
                    found = property.Value;
                }
            }

            if (found is not { ValueKind: not JsonValueKind.Null } value)
            {
                return null;
            }

            if (kind is null || value.ValueKind == kind)
            {
                return value;
            }

            _ = _dropped.Add(field);
            return null;
        }

        private T? Read<T>(string field, JsonElement element)
            where T : class
        {
            try
            {
                if (element.Deserialize<T>(ItemOptions) is { } value)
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

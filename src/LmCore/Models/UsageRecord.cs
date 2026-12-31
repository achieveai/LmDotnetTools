using System.Text.Json.Serialization;

namespace AchieveAi.LmDotnetTools.LmCore.Models;

/// <summary>
///     Provenance of a resolved cost figure.
/// </summary>
public enum CostProvenance
{
    /// <summary>No cost could be resolved (unknown / retired / free / reseller-priced model).</summary>
    Unavailable,

    /// <summary>Cost estimated from the public pricing catalog.</summary>
    PublicEstimate,

    /// <summary>Cost reported directly by the provider.</summary>
    ProviderReported,
}

/// <summary>
///     The execution context that produced a usage record, for attribution within a conversation tree.
/// </summary>
public enum UsageExecutionKind
{
    /// <summary>The primary (root) agent turn.</summary>
    Primary,

    /// <summary>A directly spawned sub-agent.</summary>
    SubAgent,

    /// <summary>An LmWorkflow controller loop.</summary>
    WorkflowController,

    /// <summary>An LmWorkflow task agent.</summary>
    WorkflowTask,

    /// <summary>A continuation / restart of an existing execution.</summary>
    Continuation,

    /// <summary>
    ///     A context-compaction summarization pass (#682/#683): one provider call made by a loop on its own
    ///     thread to produce a checkpoint, attributed like any descendant record and carrying
    ///     <see cref="UsageRecord.CompactionCheckpointId" />.
    /// </summary>
    Compaction,
}

/// <summary>
///     A durable, idempotent record of the token usage and cost for a single billable provider attempt.
///     This is the canonical accounting fact for conversation-wide usage (issue #196): the parent
///     conversation aggregate is a pure fold of these records.
/// </summary>
/// <remarks>
///     <para>
///         Records are deduplicated by <see cref="ProviderAttemptId" />. Cumulative streaming updates,
///         retries, reconnects, and replays for the same attempt <b>replace</b> (never add to) the prior
///         record for that key — the highest <see cref="Revision" /> wins.
///     </para>
///     <para>
///         Money is stored in integer micro-units (1e-6 of <see cref="Currency" />) for deterministic
///         arithmetic — never cumulative binary floating point.
///     </para>
///     <para>
///         Token semantics (normative): <see cref="CacheReadTokens" /> ⊆ <see cref="InputTokens" />,
///         <see cref="ReasoningTokens" /> ⊆ <see cref="OutputTokens" />, and
///         <see cref="CacheWriteTokens" /> is additive, so
///         <see cref="TotalTokens" /> = input + cache-write + output.
///     </para>
/// </remarks>
public sealed record UsageRecord
{
    // --- Identity ---

    /// <summary>Identifier of the intended model call — stable across retries/fallbacks/replays.</summary>
    public required string LogicalCallId { get; init; }

    /// <summary>Identifier of a single separately-billable provider attempt. The dedup key.</summary>
    public required string ProviderAttemptId { get; init; }

    /// <summary>Per-conversation monotonic revision assigned when this record is (re)written.</summary>
    public long Revision { get; init; }

    // --- Timing ---

    /// <summary>
    ///     Wall-clock UTC time at which this billable attempt was observed, or null when unknown.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Nullable on purpose. Records persisted before this field existed carry no such value, and a
    ///         non-nullable <see cref="DateTimeOffset" /> would deserialize them to <c>0001-01-01</c> and
    ///         silently file them into a per-period rollup bucket. Null is the truth ("unknown") and forces
    ///         a rollup to handle the legacy case explicitly.
    ///     </para>
    ///     <para>
    ///         First-wins across every merge path (see <see cref="EarliestOccurredAt" />): cumulative
    ///         streaming updates re-observe the same <see cref="ProviderAttemptId" /> many times, so the
    ///         earliest known value is preserved. Last-wins would record when the final chunk arrived rather
    ///         than when the attempt happened, misfiling an attempt that straddles a UTC-day boundary.
    ///     </para>
    /// </remarks>
    public DateTimeOffset? OccurredAtUtc { get; init; }

    // --- Lineage ---

    /// <summary>The root conversation this attempt is attributed to.</summary>
    public required string RootConversationId { get; init; }

    /// <summary>The parent execution id (null for the root).</summary>
    public string? ParentExecutionId { get; init; }

    /// <summary>How this attempt was produced (primary / sub-agent / workflow / continuation).</summary>
    public UsageExecutionKind ExecutionKind { get; init; } = UsageExecutionKind.Primary;

    // --- Model ---

    /// <summary>The model the caller requested.</summary>
    public required string RequestedModel { get; init; }

    /// <summary>The effective / actual provider model, when it differs from the requested one.</summary>
    public string? EffectiveModel { get; init; }

    /// <summary>The model id used for grouping — the effective model when present, else requested.</summary>
    public string EffectiveModelId => string.IsNullOrEmpty(EffectiveModel) ? RequestedModel : EffectiveModel;

    // --- Token counts (64-bit) ---

    /// <summary>Billed input tokens (includes <see cref="CacheReadTokens" />).</summary>
    public long InputTokens { get; init; }

    /// <summary>Billed output tokens (includes <see cref="ReasoningTokens" />).</summary>
    public long OutputTokens { get; init; }

    /// <summary>Cached-read tokens — a subset of <see cref="InputTokens" />.</summary>
    public long CacheReadTokens { get; init; }

    /// <summary>Cache-creation tokens — billed separately, additive to the total.</summary>
    public long CacheWriteTokens { get; init; }

    /// <summary>
    ///     The portion of <see cref="CacheWriteTokens" /> written with a 1-hour TTL, when the provider reports
    ///     the split; the remainder was written with the 5-minute TTL. The Anthropic provider reports it when the
    ///     response has a split, and reports 0 for a 5-minute request without one, which is exact. A 1-hour
    ///     request without a split leaves it null. Null also
    ///     when a provider reports only the combined count, in which case a public estimate prices every
    ///     write at the 5m rate and is <see cref="CostCompleteness.Partial" /> (#682).
    /// </summary>
    public long? CacheWrite1hTokens { get; init; }

    /// <summary>
    ///     Responses cache-write tokens already included in <see cref="InputTokens" />.
    ///     Null means the provider's write count was unavailable. An explicit zero means no writes.
    /// </summary>
    public long? ResponsesCacheWriteTokens { get; init; }

    /// <summary>
    ///     The 12-hour portion of <see cref="ResponsesCacheWriteTokens" />. When both counts are known,
    ///     the remainder used 30-minute retention. Null means the split was unavailable.
    /// </summary>
    public long? ResponsesCacheWrite12hTokens { get; init; }

    /// <summary>Whether this input snapshot had conflicting Responses cache-write observations.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ResponsesCacheWriteConflict { get; init; }

    /// <summary>Reasoning tokens — a subset of <see cref="OutputTokens" />.</summary>
    public long ReasoningTokens { get; init; }

    /// <summary>Total billable tokens: input + cache-write + output.</summary>
    public long TotalTokens => InputTokens + CacheWriteTokens + OutputTokens;

    // --- Cost (micro-units) ---

    /// <summary>Public-pricing cost estimate in micro-units, or null when unavailable.</summary>
    public long? EstimatedPublicCostMicros { get; init; }

    /// <summary>Provider-reported cost in micro-units, or null when the provider reports none.</summary>
    public long? ProviderReportedCostMicros { get; init; }

    /// <summary>ISO currency code for the cost figures.</summary>
    public string Currency { get; init; } = "USD";

    /// <summary>
    ///     Which source produced a RESOLVED (non-null) cost, when one exists (issue #367):
    ///     <see cref="CostProvenance.ProviderReported" /> when the provider supplied the figure,
    ///     <see cref="CostProvenance.PublicEstimate" /> when a pricing resolver filled it in — never
    ///     downgrading an existing provider-reported provenance. Stamped where cost is resolved.
    /// </summary>
    /// <remarks>
    ///     <see cref="CostProvenance.Unavailable" /> does NOT further distinguish "no pricing known for
    ///     this model" from "the provider reports none" from "nothing ever tried to estimate it" — all
    ///     three collapse to the same value today. This field answers "which source, given a cost", not
    ///     "why is there no cost"; the latter would need its own field if a consumer ever needs it.
    /// </remarks>
    public CostProvenance CostProvenance { get; init; } = CostProvenance.Unavailable;

    /// <summary>
    ///     Whether <see cref="EstimatedPublicCostMicros" /> covers every billed category of this record
    ///     (#682). <see cref="CostCompleteness.Partial" /> means the figure is a lower bound over the
    ///     categories that had a rate; consumers must not render it as an exact total. Stamped where the
    ///     estimate is computed; the default is <see cref="CostCompleteness.Unavailable" /> so a row persisted
    ///     before the field existed is never mistaken for a complete one.
    /// </summary>
    public CostCompleteness CostCompleteness { get; init; } = CostCompleteness.Unavailable;

    /// <summary>
    ///     The preferred display amount: the provider's own figure when it reported one, else the public
    ///     estimate, else null ("unavailable"). Both underlying figures stay queryable in their own fields.
    /// </summary>
    public long? PreferredCostMicros => ProviderReportedCostMicros ?? EstimatedPublicCostMicros;

    /// <summary>
    ///     For a <see cref="UsageExecutionKind.Compaction" /> attempt, the checkpoint the summarization call was
    ///     made for, which may never have come to use; null for every other kind.
    /// </summary>
    public string? CompactionCheckpointId { get; init; }

    // --- Finalization ---

    /// <summary>True once the terminal (final accumulated) usage for this attempt has been observed.</summary>
    public bool Finalized { get; init; }

    /// <summary>
    ///     First-wins merge of two <see cref="OccurredAtUtc" /> values: the earlier of the two when both are
    ///     known, the known one when only one is, else null. The single definition of the rule, shared by
    ///     every path that collapses observations of one provider attempt into one record.
    /// </summary>
    public static DateTimeOffset? EarliestOccurredAt(DateTimeOffset? left, DateTimeOffset? right)
    {
        if (left is null)
        {
            return right;
        }

        if (right is null)
        {
            return left;
        }

        return left.Value <= right.Value ? left : right;
    }
}

using System.Diagnostics;
using AchieveAi.LmDotnetTools.LmCore.Http;
using AchieveAi.LmDotnetTools.LmCore.Messages;
using AchieveAi.LmDotnetTools.LmCore.Models;
using AchieveAi.LmDotnetTools.LmMultiTurn.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AchieveAi.LmDotnetTools.LmMultiTurn.Compaction;

/// <summary>Everything a checkpoint is built from, once the policy has a legal cut.</summary>
internal sealed record CheckpointBuildRequest
{
    public required string ThreadId { get; init; }

    /// <summary>The run the checkpoint row is persisted under.</summary>
    public required string RunId { get; init; }

    public required string CheckpointId { get; init; }

    /// <summary>Every canonical row of the thread, store-derived (ids are needed for V2 and the boundary).</summary>
    public required IReadOnlyList<SequencedMessage> Rows { get; init; }

    public required CutDecision.Cut Cut { get; init; }

    /// <summary>The active checkpoint, when chaining (§2.5).</summary>
    public CompactionCheckpointMessage? Previous { get; init; }

    public TodoBoardSnapshot? Board { get; init; }

    public IReadOnlyList<AgentRef> Roster { get; init; } = [];

    /// <summary>Ids V5 accepts; defaults to the roster's.</summary>
    public IReadOnlyCollection<string>? KnownAgentIds { get; init; }

    public CompactionTrigger Trigger { get; init; } = CompactionTrigger.Preemptive;

    public string? SummaryModelId { get; init; }

    /// <summary>The agent this thread belongs to (<c>agent-N</c>), or null for the root.</summary>
    public string? FromAgent { get; init; }

    /// <summary>Passed to <see cref="CheckpointSummaryRequest.MaxOutputTokens" />.</summary>
    public int? SummaryMaxOutputTokens { get; init; }

    /// <summary>
    ///     The most the call after a cut-off answer may write; null keeps <see cref="SummaryMaxOutputTokens" />. With a known
    ///     <see cref="SummaryWindowTokens" /> it gets no more than the cut-off call's own input left free.
    /// </summary>
    public int? SummaryRetryOutputTokens { get; init; }

    /// <summary>The summary model's window; null when unknown.</summary>
    public long? SummaryWindowTokens { get; init; }

    /// <summary>
    ///     Told what each summary call used, as soon as it is over: a call that failed, or whose checkpoint is rejected
    ///     or never written, was paid for too.
    /// </summary>
    public Action<UsageMessage>? RecordUsage { get; init; }

    /// <summary>Passed to <see cref="CheckpointSummaryRequest.RowCharCap" />.</summary>
    public int? SummaryRowCharCap { get; init; }

    /// <summary>Passed to <see cref="CheckpointSummaryRequest.PromptCharBudget" />.</summary>
    public int? SummaryPromptCharBudget { get; init; }

    /// <summary>A manual request's focus: passed to the summarizer and stored on the checkpoint.</summary>
    public string? Focus { get; init; }

    /// <summary>
    ///     The request estimate the compaction decision measured, stored as <see cref="CheckpointStats.EstimatedTokensBefore" />;
    ///     null counts the covered rows instead.
    /// </summary>
    public long? RequestTokensBefore { get; init; }

    /// <summary>Tokens every request carries whatever the cut (system prompt, tool definitions); part of the after-estimate.</summary>
    public long? ViewFixedTokens { get; init; }

    /// <summary>How the view sizes a tail row (cleared and trimmed results); null uses the pipeline's estimator.</summary>
    public Func<IMessage, long>? ViewEstimator { get; init; }

    /// <summary>The usable window the view must fit; null when unknown. With the prefix and tail it limits the envelope.</summary>
    public long? ViewUsableTokens { get; init; }

    /// <summary>
    ///     When the summary fails (no answer, a timeout, or a checkpoint that fails validation), build the checkpoint
    ///     without it: the deterministic sections, no model sections, and <see cref="CheckpointPipeline.FallbackNarrative" />
    ///     (§3.4). Only the fit check's escalation re-cut sets this; every other attempt fails honestly.
    /// </summary>
    public bool SummaryFallback { get; init; }

    /// <summary>
    ///     A summary failure this pass already saw. With <see cref="SummaryFallback" /> the model is not called again:
    ///     the fallback is built at once and records this reason.
    /// </summary>
    public string? KnownSummaryFailure { get; init; }
}

/// <summary>What <see cref="CheckpointPipeline.BuildAsync" /> produced before anything touched the store.</summary>
internal sealed record CheckpointBuildResult
{
    /// <summary>The checkpoint, whether or not it validated; null when the summary call failed.</summary>
    public CompactionCheckpointMessage? Checkpoint { get; init; }

    public CheckpointValidationResult? Validation { get; init; }

    /// <summary>The summary pass's usage, stamped with the thread, run and a generation id.</summary>
    public UsageMessage? Usage { get; init; }

    public long LatencyMs { get; init; }

    /// <summary>Null when the checkpoint validated; else <c>summary_call_failed</c> or <c>validation_failed:Vn</c>.</summary>
    public string? Reason { get; init; }

    public bool IsValid => Checkpoint is not null && Validation is { IsValid: true };
}

internal enum CheckpointOutcome
{
    /// <summary>The row is appended and the checkpoint is the active one.</summary>
    Activated,

    /// <summary>Nothing was prepared; the reason says why.</summary>
    Skipped,

    /// <summary>Prepared, then rejected; the reason is recorded in <c>compaction.state</c>.</summary>
    Rejected,
}

/// <summary>What <see cref="CheckpointPipeline.RunAsync" /> did (spec 679 §3.5).</summary>
internal sealed record CheckpointRunResult
{
    public required CheckpointOutcome Outcome { get; init; }

    /// <summary>The typed reason for a skip or a rejection; null when activated.</summary>
    public string? Reason { get; init; }

    public CompactionCheckpointMessage? Checkpoint { get; init; }

    /// <summary>The seq the checkpoint row got, once appended.</summary>
    public long? RowSeq { get; init; }

    public UsageMessage? Usage { get; init; }

    public long LatencyMs { get; init; }

    public CheckpointValidationResult? Validation { get; init; }
}

/// <summary>The knobs the pipeline hands to the assembler, validator and estimator.</summary>
internal sealed record CheckpointPipelineOptions
{
    public CheckpointValidationOptions Validation { get; init; } = new();

    public ManifestAssemblerOptions Assembler { get; init; } = new();

    /// <summary>The open tasks, live agents and artifacts each section keeps before the narrative pays (spec 679 §3.4).</summary>
    public int EnvelopeListFloor { get; init; } = CompactionOptions.DefaultCheckpointListFloor;

    public Func<IMessage, long> Estimator { get; init; } = CompactionTokenEstimate.Default;

    /// <summary>How the envelope is rendered for the size estimate; must match what the projection dispatches.</summary>
    public CheckpointRenderOptions Render { get; init; } = CheckpointRenderOptions.Default;

    /// <summary>
    ///     How long one summary call may take; null waits as long as the caller's token allows. A retry with a larger
    ///     output limit gets proportionally longer.
    /// </summary>
    public TimeSpan? SummaryTimeout { get; init; }

    /// <summary>Summary calls per build: a call that throws, times out or returns nothing is retried until this many were made.</summary>
    public int SummaryAttempts { get; init; } = 1;

    public ILogger Logger { get; init; } = NullLogger.Instance;
}

/// <summary>
///     Builds, validates and commits one checkpoint (spec 679 §3.2–§3.5). <see cref="BuildAsync" /> is
///     the store-free half — summarize, assemble, validate — so a shadow run can measure what a
///     checkpoint would be without writing one. <see cref="RunAsync" /> wraps it in the #680 state
///     machine: watermark drift skips before anything is prepared; a failed summary or validation is
///     rejected with its typed reason and the view the model sees is unchanged; a row appended by
///     someone else between prepare and commit rejects with <c>stale_watermark</c>; only a checkpoint
///     whose row landed at watermark + 1 activates.
/// </summary>
internal sealed class CheckpointPipeline(
    ICheckpointSummarizer summarizer,
    CheckpointPipelineOptions? options = null,
    TimeProvider? clock = null
)
{
    /// <summary>The whole narrative of a checkpoint built without its summary (§3.4).</summary>
    public const string FallbackNarrative =
        "The turns this checkpoint covers were not summarised: the summary call failed. Call "
        + RecallConversationToolProvider.ToolName
        + " with a seq or tool_call_id from the index to read any of them verbatim.";

    private readonly CheckpointPipelineOptions _options = options ?? new CheckpointPipelineOptions();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>
    ///     Summarize, assemble and validate; nothing is written. With <see cref="CheckpointBuildRequest.SummaryFallback" />
    ///     a failed summary yields the fallback checkpoint instead of a failure.
    /// </summary>
    public async Task<CheckpointBuildResult> BuildAsync(CheckpointBuildRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var rows = request.Rows;
        var cut = request.Cut;
        var previousBoundary = request.Previous?.Boundary.Seq ?? 0;
        var covered = rows.Where(r => r.Seq > previousBoundary && r.Seq <= cut.Seq).ToList();
        var runIds = covered.Select(r => r.EffectiveRunId).OfType<string>().Distinct(StringComparer.Ordinal).ToList();

        var summaryRequest = new CheckpointSummaryRequest
        {
            ThreadId = request.ThreadId,
            PreviousManifest = request.Previous?.Manifest,
            PreviousNarrative = request.Previous?.Narrative,
            Rows = covered,
            CurrentInstruction = cut.CurrentInstruction,
            Board = request.Board,
            Roster = request.Roster,
            RunIds = runIds,
            NarrativeTokenCap = _options.Validation.NarrativeTokenCap,
            ModelId = request.SummaryModelId,
            MaxOutputTokens = request.SummaryMaxOutputTokens,
            RowCharCap = request.SummaryRowCharCap,
            PromptCharBudget = request.SummaryPromptCharBudget,
            Focus = request.Focus,
        };

        var stopwatch = Stopwatch.StartNew();
        var response = request is { SummaryFallback: true, KnownSummaryFailure: not null }
            ? null
            : await SummarizeAsync(summaryRequest, request, ct).ConfigureAwait(false);
        stopwatch.Stop();
        if (response?.Summary is null)
        {
            return request.SummaryFallback
                ? Fallback(
                    request,
                    request.KnownSummaryFailure ?? CompactionReasons.SummaryCallFailed,
                    stopwatch.ElapsedMilliseconds
                )
                : new CheckpointBuildResult
                {
                    LatencyMs = stopwatch.ElapsedMilliseconds,
                    Reason = CompactionReasons.SummaryCallFailed,
                };
        }

        var build = Assemble(
            request,
            response.Summary,
            response.Usage,
            stopwatch.ElapsedMilliseconds,
            summaryFallback: null
        );
        return !build.IsValid && request.SummaryFallback
            ? Fallback(request, build.Reason ?? CompactionReasons.SummaryCallFailed, stopwatch.ElapsedMilliseconds)
            : build;
    }

    /// <summary>
    ///     The checkpoint without its summary (§3.4): the same assembly with every model section empty and
    ///     <see cref="FallbackNarrative" />, validated by the same rules.
    /// </summary>
    private CheckpointBuildResult Fallback(CheckpointBuildRequest request, string failure, long latencyMs)
    {
        _options.Logger.LogWarning(
            "Checkpoint {CheckpointId} for thread {ThreadId} run {RunId} is built without its summary after {SummaryFailure}",
            request.CheckpointId,
            request.ThreadId,
            request.RunId,
            failure
        );
        return Assemble(
            request,
            new CheckpointSummary
            {
                Narrative = FallbackNarrativeAfter(
                    request.Previous?.Narrative,
                    _options.Validation.NarrativeTokenCap,
                    _options.Validation.TextEstimator
                ),
            },
            usage: null,
            latencyMs,
            summaryFallback: failure
        );
    }

    /// <summary>
    ///     The previous checkpoint's narrative, the only summary of what it covered, followed by
    ///     <see cref="FallbackNarrative" />. When both break <paramref name="cap" /> the previous narrative loses its
    ///     oldest part first; the fallback line is always whole.
    /// </summary>
    internal static string FallbackNarrativeAfter(string? previous, long cap, Func<string?, long> estimate)
    {
        // A fallback on a fallback says so once.
        if (previous?.EndsWith(FallbackNarrative, StringComparison.Ordinal) == true)
        {
            previous = previous[..^FallbackNarrative.Length].TrimEnd();
        }

        if (string.IsNullOrWhiteSpace(previous))
        {
            return FallbackNarrative;
        }

        // The longest end of the previous narrative that still fits.
        return EnvelopeBudget.KeepEnd(previous + FallbackSuffix, FallbackSuffix, text => estimate(text) <= cap);
    }

    private const string FallbackSuffix = "\n\n" + FallbackNarrative;

    /// <summary>Assembles the manifest around <paramref name="summary" />, sizes the checkpoint and validates it.</summary>
    private CheckpointBuildResult Assemble(
        CheckpointBuildRequest request,
        CheckpointSummary summary,
        UsageMessage? usage,
        long latencyMs,
        string? summaryFallback
    )
    {
        var rows = request.Rows;
        var cut = request.Cut;
        var previousBoundary = request.Previous?.Boundary.Seq ?? 0;
        var manifest = ManifestAssembler.Assemble(
            rows,
            cut,
            request.Previous?.Manifest,
            previousBoundary,
            summary,
            request.Board,
            request.Roster,
            _options.Assembler,
            dropped =>
                _options.Logger.LogInformation(
                    "Checkpoint {CheckpointId} for thread {ThreadId} run {RunId} dropped {DroppedQuotes} model quotes that are not verbatim or repeat a trimmed current instruction, at seqs {DroppedSeqs}",
                    request.CheckpointId,
                    request.ThreadId,
                    request.RunId,
                    dropped.Count,
                    string.Join(", ", dropped.Select(q => q.Seq).Distinct().Order())
                ),
            _options.Validation
        );

        var boundaryRow = rows.FirstOrDefault(r => r.Seq == cut.Seq);
        var before =
            request.RequestTokensBefore
            ?? rows.Where(r => r.Seq <= cut.Seq && !r.IsCheckpointRow).Sum(r => _options.Estimator(r.Message));
        var tailEstimator = request.ViewEstimator ?? _options.Estimator;
        var tail = rows.Where(r => r.Seq > cut.Seq && !r.IsCheckpointRow).Sum(r => tailEstimator(r.Message));
        var checkpoint = new CompactionCheckpointMessage
        {
            CheckpointId = request.CheckpointId,
            Boundary = new CheckpointBoundary { Seq = cut.Seq, MessageId = boundaryRow?.MessageId ?? string.Empty },
            SupersedesCheckpointId = request.Previous?.CheckpointId,
            Trigger = request.Trigger,
            Manifest = manifest,
            Narrative = summary.Narrative,
            Focus = request.Focus,
            CreatedAtUtc = _clock.GetUtcNow(),
            ThreadId = request.ThreadId,
            RunId = request.RunId,
            FromAgent = request.FromAgent,
            GenerationId = usage?.GenerationId,
            Stats = new CheckpointStats
            {
                RowsCovered = cut.Seq,
                EstimatedTokensBefore = before,
                SummaryUsageAttemptId = usage is null ? null : $"{request.ThreadId}:{usage.GenerationId}",
                SummaryLatencyMs = latencyMs,
                SummaryFallback = summaryFallback,
            },
        };
        checkpoint = FitEnvelope(checkpoint, request, summary, summaryFallback is not null, tail);

        // After is the request the new view sends: the fixed prefix, the envelope and the kept tail. Before and after
        // are then the same kind of number, which is what a "before -> after" display implies.
        checkpoint = checkpoint with
        {
            Stats = checkpoint.Stats with
            {
                EstimatedTokensAfter =
                    (request.ViewFixedTokens ?? 0)
                    + CompactionTokenEstimate.PerMessageOverhead
                    + CompactionTokenEstimate.EstimateText(checkpoint.RenderEnvelope(_options.Render))
                    + tail,
            },
        };

        var validation = CheckpointValidator.Validate(
            checkpoint,
            new CheckpointValidationContext(
                rows,
                request.Board,
                request.KnownAgentIds ?? [.. request.Roster.Select(a => a.AgentId)]
            ),
            _options.Validation with
            {
                Render = _options.Render,
            }
        );
        if (!validation.IsValid)
        {
            // The detail names seqs, ids and sizes, never row text.
            _options.Logger.LogWarning(
                "Checkpoint {CheckpointId} for thread {ThreadId} run {RunId} failed validation {ValidationRule}: {ValidationDetail}",
                request.CheckpointId,
                request.ThreadId,
                request.RunId,
                validation.Rule,
                validation.Detail
            );
        }

        return new CheckpointBuildResult
        {
            Checkpoint = checkpoint,
            Validation = validation,
            Usage = usage,
            LatencyMs = latencyMs,
            Reason = validation.Reason,
        };
    }

    /// <summary>
    ///     Shrinks what the chain carries toward the envelope target, and past it toward the V9 hard cap or the room left
    ///     in the window, whichever is less and never below the target (<see cref="EnvelopeBudget" />), for the summarised
    ///     build and the fallback alike. An envelope within the hard cap is still refused if the view around it does not
    ///     fit, so the room counts. Best effort: what the budget may not shrink can still be over the limit, and over the
    ///     hard cap V9 then rejects it. Logs what shrank as counts, never text.
    /// </summary>
    private CompactionCheckpointMessage FitEnvelope(
        CompactionCheckpointMessage checkpoint,
        CheckpointBuildRequest request,
        CheckpointSummary summary,
        bool isFallback,
        long tailTokens
    )
    {
        var validation = _options.Validation;
        var limit = validation.EffectiveHardCap;
        if (request.ViewUsableTokens is { } usable)
        {
            var room =
                usable - (request.ViewFixedTokens ?? 0) - CompactionTokenEstimate.PerMessageOverhead - tailTokens;
            limit = Math.Max(validation.CheckpointTokenCap, Math.Min(limit, room));
        }

        // V7 is checked before V9 and says the summary model misbehaved: shrinking its narrative would hide that.
        if (validation.TextEstimator(checkpoint.Narrative) > validation.NarrativeTokenCap)
        {
            return checkpoint;
        }

        var bySeq = request.Rows.ToDictionary(r => r.Seq);
        long Measure(ContextManifest m, string n) =>
            validation.TextEstimator((checkpoint with { Manifest = m, Narrative = n }).RenderEnvelope(_options.Render));
        var (manifest, narrative, fit) = EnvelopeBudget.Fit(
            checkpoint.Manifest,
            checkpoint.Narrative,
            request.Previous?.Manifest,
            Measure,
            validation.CheckpointTokenCap,
            seq =>
                bySeq.GetValueOrDefault(seq) switch
                {
                    { IsHumanRow: true, Message: AgentMessage } => InstructionRank.Directive,
                    { IsHumanRow: true } => InstructionRank.User,
                    _ => InstructionRank.Other,
                },
            isFallback ? FallbackNarrative : null,
            seq => bySeq.GetValueOrDefault(seq)?.Text,
            keep => ManifestAssembler.BoundAgents(request.Rows, request.Cut.Seq, request.Roster, summary, keep),
            limit,
            _options.EnvelopeListFloor
        );
        if (fit.Shrunk)
        {
            _options.Logger.LogInformation(
                "Checkpoint {CheckpointId} for thread {ThreadId} run {RunId} shrank its envelope toward the {CheckpointTokenCap}-token target within the {CheckpointTokenHardCap}-token hard cap: {IndexEntriesCoalesced} index merges, {DecisionsDropped} decisions, {GoalsDropped} goals and {ArtifactsDropped} artifacts dropped, {AgentsTrimmed} agents trimmed, {CompletedTasksDropped} completed tasks and {FinishedAgentsDropped} finished agents dropped, {NarrativeCharsTrimmed} narrative chars and {InstructionsTrimmed} instructions trimmed, {InstructionsDropped} instructions dropped, {TasksOmitted} open tasks, {AgentsOmitted} live agents and {ArtifactsOmitted} artifacts counted only; meets target {EnvelopeMeetsTarget}, fits {EnvelopeFits}",
                request.CheckpointId,
                request.ThreadId,
                request.RunId,
                validation.CheckpointTokenCap,
                limit,
                fit.IndexEntriesCoalesced,
                fit.DecisionsDropped,
                fit.GoalsDropped,
                fit.ArtifactsDropped,
                fit.AgentsTrimmed,
                fit.CompletedTasksDropped,
                fit.FinishedAgentsDropped,
                fit.NarrativeCharsTrimmed,
                fit.InstructionsTrimmed,
                fit.InstructionsDropped,
                fit.Omitted?.Tasks ?? 0,
                fit.Omitted?.Agents ?? 0,
                fit.Omitted?.Artifacts ?? 0,
                fit.MeetsTarget,
                fit.Fits
            );
        }

        if (fit.InstructionsDropped > 0)
        {
            IReadOnlyList<long> Dropped(InstructionRank rank) => fit.DroppedInstructionSeqs.GetValueOrDefault(rank, []);
            _options.Logger.LogWarning(
                "Checkpoint {CheckpointId} for thread {ThreadId} run {RunId} dropped {InstructionsDropped} standing instructions to fit its {CheckpointTokenHardCap}-token envelope hard cap, recallable by seq: {DroppedOtherCount} other quotes at seqs {DroppedOtherSeqs}, {DroppedDirectiveCount} agent directives at seqs {DroppedDirectiveSeqs}, {DroppedUserCount} user instructions at seqs {DroppedUserSeqs}",
                request.CheckpointId,
                request.ThreadId,
                request.RunId,
                fit.InstructionsDropped,
                limit,
                Dropped(InstructionRank.Other).Count,
                Dropped(InstructionRank.Other),
                Dropped(InstructionRank.Directive).Count,
                Dropped(InstructionRank.Directive),
                Dropped(InstructionRank.User).Count,
                Dropped(InstructionRank.User)
            );
        }

        if (!fit.Fits)
        {
            // Only what the budget may not shrink is left: the current instruction, the newest user instruction, what
            // the model wrote this build, open exchanges, count lines and a one-entry index. Over the hard cap, V9 rejects
            // the checkpoint next; within it, only the room in the window was missed. A fallback has no model sections, so it gets here only when the current instruction renders past its
            // bound (many short rows: the bound sizes quote bodies, not their framing) or open exchanges are large.
            _options.Logger.LogWarning(
                "Checkpoint {CheckpointId} for thread {ThreadId} run {RunId} is over its {CheckpointTokenHardCap}-token envelope hard cap with every carried section shrunk; tokens by section: {SectionTokens}",
                request.CheckpointId,
                request.ThreadId,
                request.RunId,
                limit,
                EnvelopeBudget.SectionTokens(manifest, narrative, Measure)
            );
        }

        return checkpoint with
        {
            Manifest = manifest,
            Narrative = narrative,
        };
    }

    /// <summary>The whole §3.5 sequence against <paramref name="store" />.</summary>
    public async Task<CheckpointRunResult> RunAsync(
        IConversationStore store,
        CheckpointBuildRequest request,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(request);
        var threadId = request.ThreadId;
        var checkpointId = request.CheckpointId;

        var watermark = await store.GetMessageWatermarkAsync(threadId, ct).ConfigureAwait(false);
        var lastSeq = request.Rows.Count == 0 ? 0 : request.Rows[^1].Seq;
        if (watermark != lastSeq)
        {
            return new CheckpointRunResult
            {
                Outcome = CheckpointOutcome.Skipped,
                Reason = CompactionReasons.WatermarkDrift,
            };
        }

        CheckpointBuildResult? build = null;
        CompactionState? committed = null;
        try
        {
            _ = await CompactionStateProjection
                .PrepareAsync(
                    store,
                    threadId,
                    checkpointId,
                    request.Cut.Seq,
                    watermark,
                    request.Trigger,
                    _clock.GetUtcNow(),
                    ct
                )
                .ConfigureAwait(false);
            build = await BuildAsync(request, ct).ConfigureAwait(false);
            // A host told what a call used can stop the run there, after the last wait that would have noticed.
            ct.ThrowIfCancellationRequested();
            if (build.IsValid)
            {
                _ = await CompactionStateProjection
                    .MarkValidatedAsync(
                        store,
                        threadId,
                        checkpointId,
                        _clock.GetUtcNow(),
                        build.Checkpoint!.Stats.SummaryFallback,
                        ct
                    )
                    .ConfigureAwait(false);
                committed = await CompactionStateProjection
                    .TryCommitAsync(store, threadId, checkpointId, _clock.GetUtcNow(), ct)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The store can save the commit and then report the cancel. A saved commit is finished; anything before it is
            // given up.
            committed = await GiveUpUnlessCommittedAsync(store, threadId, checkpointId).ConfigureAwait(false);
            if (committed is null || build is null)
            {
                throw;
            }
        }

        if (!build.IsValid)
        {
            var reason = build.Reason ?? CompactionReasons.SummaryCallFailed;
            _ = await CompactionStateProjection
                .RejectAsync(store, threadId, checkpointId, reason, _clock.GetUtcNow(), CancellationToken.None)
                .ConfigureAwait(false);
            return Rejected(build, reason);
        }

        var checkpoint = build.Checkpoint!;
        var entry = committed?.Find(checkpointId);
        if (entry?.Status != CheckpointStatus.Committed)
        {
            return Rejected(build, entry?.Reason ?? CheckpointReasons.StaleWatermark);
        }

        // The rest is a few short writes. A cancel between them would leave the entry looking in flight, so they are finished.
        var finish = CancellationToken.None;
        var persisted = MessagePersistenceConverter.ToPersistedMessage(checkpoint, threadId, request.RunId);
        try
        {
            await store.AppendMessagesAsync(threadId, [persisted], finish).ConfigureAwait(false);
        }
        catch (Exception)
        {
            _ = await CompactionStateProjection
                .RejectAsync(store, threadId, checkpointId, CompactionReasons.PersistFailed, _clock.GetUtcNow(), finish)
                .ConfigureAwait(false);
            return Rejected(build, CompactionReasons.PersistFailed);
        }

        var appended = await store
            .LoadMessageRangeAsync(threadId, watermark + 1, long.MaxValue, limit: 1_000, finish)
            .ConfigureAwait(false);
        var rowSeq = appended.FirstOrDefault(r => string.Equals(r.Id, persisted.Id, StringComparison.Ordinal))?.Seq;
        if (rowSeq is null)
        {
            _ = await CompactionStateProjection
                .RejectAsync(store, threadId, checkpointId, CheckpointReasons.RowMissing, _clock.GetUtcNow(), finish)
                .ConfigureAwait(false);
            return Rejected(build, CheckpointReasons.RowMissing);
        }

        var activated = await CompactionStateProjection
            .ActivateAsync(store, threadId, checkpointId, rowSeq.Value, _clock.GetUtcNow(), finish)
            .ConfigureAwait(false);
        var final = activated?.Find(checkpointId);
        if (final?.Status != CheckpointStatus.Active)
        {
            return Rejected(build, final?.Reason ?? CheckpointReasons.StaleWatermark) with { RowSeq = rowSeq };
        }

        return new CheckpointRunResult
        {
            Outcome = CheckpointOutcome.Activated,
            Checkpoint = checkpoint,
            RowSeq = rowSeq,
            Usage = build.Usage,
            LatencyMs = build.LatencyMs,
            Validation = build.Validation,
        };
    }

    // A store that fails for a moment must not leave the entry looking in flight: it would refuse the next manual pass.
    private const int GiveUpAttempts = 3;
    private static readonly TimeSpan GiveUpPause = TimeSpan.FromMilliseconds(100);

    /// <summary>
    ///     After a cancel: the saved state when it holds the checkpoint as committed. Otherwise null, and the entry no
    ///     longer looks in flight to the next pass.
    /// </summary>
    private async Task<CompactionState?> GiveUpUnlessCommittedAsync(
        IConversationStore store,
        string threadId,
        string checkpointId
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // One update decides on what is saved now, so nothing needs to be read first.
                var state = await CompactionStateProjection
                    .AbandonUnlessCommittedAsync(
                        store,
                        threadId,
                        checkpointId,
                        _clock.GetUtcNow(),
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);
                return state?.Find(checkpointId)?.Status == CheckpointStatus.Committed ? state : null;
            }
            catch (Exception ex)
            {
                if (attempt < GiveUpAttempts)
                {
                    await Task.Delay(GiveUpPause, CancellationToken.None).ConfigureAwait(false);
                    continue;
                }

                // The caller must still see its own cancel: a manual compaction is queued again only then.
                _options.Logger.LogWarning(
                    "The cancelled checkpoint {CheckpointId} of thread {ThreadId} could not be abandoned: {ExceptionType}",
                    checkpointId,
                    threadId,
                    ex.GetType().Name
                );
                return null;
            }
        }
    }

    /// <summary>
    ///     The summary call with its timeout and retries: the first response carrying a summary, its usage stamped, or
    ///     null when every attempt threw, timed out or came back empty. After an answer that was cut off, the next attempt, if
    ///     one is left, has more room and time and a note to be brief; a second cut-off ends the pass, since nothing is
    ///     left to change, and so does a window without room for that attempt. A provider that refuses the larger limit
    ///     gets the first one again. Only the caller's own cancellation propagates.
    /// </summary>
    private async Task<CheckpointSummaryResponse?> SummarizeAsync(
        CheckpointSummaryRequest summaryRequest,
        CheckpointBuildRequest request,
        CancellationToken ct
    )
    {
        var attempts = Math.Max(1, _options.SummaryAttempts);
        var timeout = _options.SummaryTimeout;
        int? accepted = null; // The first limit, while a call asks for a larger one the model may not allow.
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            // A provider's refusal can arrive after the caller cancelled: no further call then.
            ct.ThrowIfCancellationRequested();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (timeout is { } limit)
            {
                linked.CancelAfter(limit);
            }

            UsageMessage? paid = null;
            var cutOff = false;
            try
            {
                var call = summarizer.SummarizeAsync(summaryRequest, linked.Token);
                // WaitAsync bounds a summarizer that ignores its token, too. The wait ends only through the linked
                // token, so the summarizer always sees the cancel: a separate timer or caller registration could end
                // it first and dispose the source before it cancels.
                var response = await (timeout is not null ? call.WaitAsync(linked.Token) : call).ConfigureAwait(false);
                paid = Stamp(response?.Usage, request, attempt);
                if (response?.Summary is not null)
                {
                    if (response.DroppedFields.Count > 0)
                    {
                        _options.Logger.LogInformation(
                            "Checkpoint summary for thread {ThreadId} checkpoint {CheckpointId} was used without the malformed parts of {DroppedFields}",
                            request.ThreadId,
                            request.CheckpointId,
                            string.Join(", ", response.DroppedFields.Select(LoggableField).Distinct())
                        );
                    }

                    return response with
                    {
                        Usage = paid,
                    };
                }

                _options.Logger.LogWarning(
                    "Checkpoint summary attempt {Attempt} of {Attempts} for thread {ThreadId} checkpoint {CheckpointId} returned no summary",
                    attempt,
                    attempts,
                    request.ThreadId,
                    request.CheckpointId
                );
            }
            catch (Exception ex)
                when (ex is TimeoutException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                _options.Logger.LogWarning(
                    "Checkpoint summary attempt {Attempt} of {Attempts} for thread {ThreadId} checkpoint {CheckpointId} timed out after {SummaryTimeoutMs} ms",
                    attempt,
                    attempts,
                    request.ThreadId,
                    request.CheckpointId,
                    timeout?.TotalMilliseconds
                );
            }
            catch (CheckpointSummaryException ex)
            {
                paid = Stamp(ex.Usage, request, attempt);
                cutOff = ex.Failure == CheckpointSummaryFailures.CutOff;
                // Sizes only: the reply quotes the rows being summarised.
                _options.Logger.LogWarning(
                    "Checkpoint summary attempt {Attempt} of {Attempts} for thread {ThreadId} checkpoint {CheckpointId} was unusable: {SummaryFailure} ({OutputTokens} output tokens of at most {MaxOutputTokens}; {ReplyChars} chars of answer, {ThinkingChars} of thinking)",
                    attempt,
                    attempts,
                    request.ThreadId,
                    request.CheckpointId,
                    LoggableFailure(ex.Failure),
                    ex.Usage?.Usage.CompletionTokens,
                    summaryRequest.MaxOutputTokens,
                    ex.ReplyChars,
                    ex.ThinkingChars
                );
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The type and status only: a provider's exception message can carry its response body, which
                // quotes the rows being summarised.
                if (ex is ProviderResponseFailedException { Usage: { } charged })
                {
                    paid = Stamp(new UsageMessage { Usage = charged }, request, attempt);
                }

                _options.Logger.LogWarning(
                    "Checkpoint summary attempt {Attempt} of {Attempts} for thread {ThreadId} checkpoint {CheckpointId} failed: {ExceptionType} (HTTP {HttpStatus})",
                    attempt,
                    attempts,
                    request.ThreadId,
                    request.CheckpointId,
                    ex.GetType().Name,
                    ProviderErrorClassifier.HttpStatusOf(ex)
                );

                // The larger limit can be over the model's own, which is not known here. A provider refuses that before
                // the model runs, so the call with the first limit takes its place and is not counted as an attempt.
                if (accepted is not null && paid is null && ProviderErrorClassifier.HttpStatusOf(ex) is 400 or 422)
                {
                    summaryRequest = summaryRequest with { MaxOutputTokens = accepted };
                    timeout = _options.SummaryTimeout;
                    accepted = null;
                    attempts++;
                }
            }
            finally
            {
                RecordUsage(paid, request);
            }

            if (!cutOff)
            {
                continue;
            }

            if (summaryRequest.RetryAfterCutOff)
            {
                return null;
            }

            var room = summaryRequest.MaxOutputTokens;
            if (!TryGetRetryOutputTokens(request, room, paid, out var retryRoom))
            {
                return null;
            }

            summaryRequest = summaryRequest with { RetryAfterCutOff = true, MaxOutputTokens = retryRoom };
            if (room > 0 && summaryRequest.MaxOutputTokens > room)
            {
                accepted = room;
                timeout *= (double)summaryRequest.MaxOutputTokens.Value / room.Value;
            }
        }

        return null;
    }

    /// <summary>
    ///     The output limit of the call after a cut-off one: the configured larger one, as far as the window has room next
    ///     to that call's input, which the retry sends again. The provider's count of it is exact where an estimate of a
    ///     cached prefix is not. Without that count the limit stays what the provider just accepted. False when the
    ///     window has no room for even that limit next to the longer prompt.
    /// </summary>
    private static bool TryGetRetryOutputTokens(
        CheckpointBuildRequest request,
        int? first,
        UsageMessage? cutOff,
        out int? tokens
    )
    {
        tokens = request.SummaryRetryOutputTokens ?? first;
        if (tokens is not { } larger || first is not { } limit || request.SummaryWindowTokens is not { } window)
        {
            return true;
        }

        var input = cutOff is null ? 0 : MultiTurnAgentLoop.MeasuredInputTokens(cutOff.Usage);
        if (input <= 0)
        {
            tokens = limit;
            return true;
        }

        var free = window - input - RetryPromptMargin;
        tokens = (int)Math.Clamp(free, limit, Math.Max(limit, larger));
        return free >= limit;
    }

    /// <summary>Tokens kept free for what the retry's prompt adds: <see cref="ProviderCheckpointSummarizer.CutOffNote" />.</summary>
    private const int RetryPromptMargin = 500;

    private static readonly HashSet<string> KnownFailures =
    [
        CheckpointSummaryFailures.CutOff,
        CheckpointSummaryFailures.NoText,
        CheckpointSummaryFailures.NoJson,
        CheckpointSummaryFailures.InvalidJson,
        CheckpointSummaryFailures.NoNarrative,
        CheckpointSummaryFailures.ToolCalled,
    ];

    // A host's own summarizer names its failures and fields itself, and could put reply text there.
    private static string LoggableFailure(string failure) => KnownFailures.Contains(failure) ? failure : "other";

    private static string LoggableField(string field) =>
        CheckpointSummaryReply.FieldNames.Contains(field) ? field : "other";

    /// <summary>Hands a call's usage to the host. A host that throws here loses the figure, never the summary.</summary>
    private void RecordUsage(UsageMessage? paid, CheckpointBuildRequest request)
    {
        if (paid is null)
        {
            return;
        }

        try
        {
            request.RecordUsage?.Invoke(paid);
        }
        catch (Exception ex)
        {
            _options.Logger.LogError(
                "The usage of a checkpoint summary call for thread {ThreadId} checkpoint {CheckpointId} was not recorded: {ExceptionType}",
                request.ThreadId,
                request.CheckpointId,
                ex.GetType().Name
            );
        }
    }

    private static CheckpointRunResult Rejected(CheckpointBuildResult build, string reason) =>
        new()
        {
            Outcome = CheckpointOutcome.Rejected,
            Reason = reason,
            Checkpoint = build.Checkpoint,
            Usage = build.Usage,
            LatencyMs = build.LatencyMs,
            Validation = build.Validation,
        };

    /// <summary>
    ///     Gives a summary call's usage the ids the usage projection keys on: the thread, the run, and the generation id
    ///     <c>{checkpointId}:summary</c>, with the attempt's number from the second one on, so the attempt id
    ///     <c>{threadId}:{generationId}</c> is what <c>UsageRecordMapper</c> derives for the same message. The provider's
    ///     own id is not used: one that repeats across calls would merge two paid calls into one record. Nor is it logged:
    ///     a host's own summarizer could put reply text there.
    /// </summary>
    private static UsageMessage? Stamp(UsageMessage? usage, CheckpointBuildRequest request, int attempt) =>
        usage is null
            ? null
            : usage with
            {
                ThreadId = usage.ThreadId ?? request.ThreadId,
                RunId = usage.RunId ?? request.RunId,
                GenerationId = request.CheckpointId + ":summary" + (attempt == 1 ? "" : $":{attempt}"),
                FromAgent = usage.FromAgent ?? request.FromAgent,
            };
}

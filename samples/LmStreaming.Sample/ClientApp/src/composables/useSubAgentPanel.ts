import { ref, watch, onScopeDispose, computed } from 'vue';
import type {
  Message,
  DisplayItem,
  TextMessage,
  ToolCallResultMessage,
  ToolCallMessage,
  ToolsCallMessage,
  RunAssignmentMessage,
} from '@/types';
import {
  MessageType,
  isRunAssignmentMessage,
  isRunCompletedMessage,
  isUsageMessage,
  isToolCallResultMessage,
  isToolCallMessage,
  isToolsCallMessage,
  isTextMessage,
  isTextUpdateMessage,
  isReasoningMessage,
  isReasoningUpdateMessage,
  isToolsCallUpdateMessage,
  isToolCallUpdateMessage,
  isNotifyMessage,
  isAgentMessage,
  isServerToolUseMessage,
  isServerToolResultMessage,
  isTextWithCitationsMessage,
  isTranscriptSettledMessage,
} from '@/types';
import { loadConversationMessages, type PersistedMessage } from '@/api/conversationsApi';
import { listSubAgents, type SubAgentSummary } from '@/api/subAgentsApi';
import { connectSubAgent } from '@/api/subAgentWsClient';
import {
  sendWebSocketMessage,
  closeWebSocketConnection,
  sendClientToolResult,
  type WebSocketConnection,
} from '@/api/wsClient';
import type { ClientToolSubmitOutcome } from './useClientToolSubmit';
import { useMessageMerger } from './useMessageMerger';
import { getMergeKey } from './messageMergeKey';
import {
  serverToolUseToToolsCall,
  serverToolResultToToolCallResult,
  textWithCitationsToText,
} from './messageConversions';
import { buildDisplayItems, type DisplayableMessage } from './messageDisplay';
import { collectAnsweredQuestionIds, isEarlySettledQuestionResult } from '@/utils/pendingQuestions';
import { logger } from '@/utils';

const log = logger.forComponent('useSubAgentPanel');

const POLL_INTERVAL_MS = 3000;

/**
 * Key prefix for the optimistic copy of a reply the user just sent to a child (BUG 7). Chosen to sit
 * outside the merge-key space: `getMergeKey` always leads with a merge-KIND name, never 'local'.
 * Exported as an internal seam so the test that pins that guarantee cannot drift from the value.
 */
export const OPTIMISTIC_SEND_KEY_PREFIX = 'local-user-';

/**
 * Upper bound on the subscribe-first live buffer. While a focus loads persisted history it BUFFERS
 * live frames to close the snapshot→subscribe gap. History loading is not abortable, so a
 * pathological child (or a slow history fetch) could grow this buffer without bound. When the buffer
 * reaches this many entries the composable ABANDONS the buffered-merge and instead reloads history
 * once the connection is established (see focusChild), reconciling anything persisted during the
 * overflow window. Documented tradeoff: frames that arrive after the reconcile snapshot but before
 * live handling resumes are recovered on the next refocus rather than mid-stream — the priority is a
 * bounded buffer with no silent, unbounded growth. Exported as an internal seam for testing.
 */
export const LIVE_BUFFER_MAX = 1000;

/**
 * Upper bound on overflow→reconcile cycles for a single focus. When the subscribe-first live buffer
 * overflows we abandon it, reload persisted history to reconcile, and drain a FRESH bounded buffer of
 * frames that arrived during the reload. A pathologically fast child could overflow that fresh buffer
 * again during each reload; we retry the reconcile at most this many times, then fall back to draining
 * whatever is currently buffered (bounded) rather than looping forever — a subsequent refocus fully
 * reconciles. Exported as an internal seam for testing.
 */
export const MAX_OVERFLOW_RECONCILES = 3;

/**
 * True for a streaming DELTA frame, as opposed to a finalized message. Shared by the live-handling
 * path and the abandoned-generation prune so both agree on exactly what "still streaming" means.
 */
function isStreamingUpdate(m: Message): boolean {
  return (
    isTextUpdateMessage(m) ||
    isReasoningUpdateMessage(m) ||
    isToolsCallUpdateMessage(m) ||
    isToolCallUpdateMessage(m)
  );
}

/**
 * Presentation-only sub-agent panel: list a conversation's sub-agents, focus one to view its
 * transcript (persisted history + live stream), and send input to the focused child. Deliberately
 * decoupled from `useChat` — it maintains its OWN per-agent message index, merger, tool-result map
 * and connection so focusing a child never perturbs the parent chat's state.
 *
 * @param getParentThreadId resolves the parent conversation's thread id (or null when none is active).
 */
export function useSubAgentPanel(getParentThreadId: () => string | null) {
  // Public reactive surface.
  const children = ref<SubAgentSummary[]>([]);
  const focusedAgentId = ref<string | null>(null);
  const focusedDisplayItems = ref<DisplayItem[]>([]);
  const isFocusedStreaming = ref(false);
  // Last HTTP/connect failure surfaced to the view; cleared on the next successful refresh/focus.
  const error = ref<string | null>(null);
  // Set while `error` reports what became of the user's own message: a send that failed, or one the
  // server refused as read-only (#868). Such an error outlives list refreshes and later socket
  // errors - a failed socket's own close lands just after the send gives up - and is cleared only by
  // the user's next action on the tab: a send or a user focus.
  let stickyError = false;
  // The text of the last reply the server refused as read-only or failed to relay, for the caller to
  // put back in the composer; null once taken.
  const refusedText = ref<string | null>(null);

  // Per-focus state (rebuilt on every focusChild; never shared with useChat).
  let focusedIndex = new Map<string, DisplayableMessage>();
  let focusedOrder: string[] = [];
  // Keys of the optimistic copies of the user's own replies (BUG 7; see `recordOptimisticSend`).
  const optimisticSendKeys = new Set<string>();
  // Replies a saved row with the same text retired, by key, with their text (see `mergeReloadedHistory`).
  const textMatchedSends = new Map<string, string>();
  let optimisticSendSeq = 0;
  const toolResults = ref<Map<string, ToolCallResultMessage>>(new Map());
  // Same contract as useChat: a question the server settled early stays open until its answer has
  // been delivered — by the `<user-answer …>` message in this child's transcript, or by this
  // client's own acked submission over the child's socket.
  const locallyAnsweredQuestionIds = ref(new Set<string>());
  const answeredQuestionIds = computed(() => collectAnsweredQuestionIds(focusedDisplayItems.value));
  function isQuestionAnswered(toolCallId: string): boolean {
    return answeredQuestionIds.value.has(toolCallId) || locallyAnsweredQuestionIds.value.has(toolCallId);
  }
  let childCurrentRunId: string | null = null;
  let focusedConnection: WebSocketConnection | null = null;
  // Pending `submitToFocusedChild` submissions keyed by toolCallId (#246 defect 1/2). Settled by a
  // matching `client_tool_result_ack` / `client_tool_result_error` frame on the CHILD connection, or
  // — so a resolver never leaks and a QuestionRich `finally` always runs — by that connection's
  // `onError`/`onClose` firing before any ack arrives. Module-function scoped (not per-focus) so a
  // submission started just before a focus is superseded still gets a definitive settle rather than
  // being silently abandoned.
  const pendingSubmissions = new Map<string, (outcome: ClientToolSubmitOutcome) => void>();

  /** Settle (and clear) every in-flight `submitToFocusedChild` promise with the same outcome. */
  function settlePendingSubmissions(outcome: ClientToolSubmitOutcome): void {
    if (pendingSubmissions.size === 0) return;
    for (const resolve of pendingSubmissions.values()) {
      resolve(outcome);
    }
    pendingSubmissions.clear();
  }

  let merger = useMessageMerger();
  // Monotonic supersession token. Each focusChild invocation claims the next value; a call whose
  // token is no longer the latest has been superseded (even by a concurrent re-focus of the SAME
  // agent) and must abandon its rebuild / close its late connection. Keyed on the token, not the
  // agentId, so two overlapping focusChild(sameAgent) calls can't both pass the guard.
  let focusSeq = 0;
  // Suppresses the onClose auto-resume when WE close the socket (unfocus / refocus), so only an
  // UNEXPECTED server/drop close triggers a resume.
  let intentionalClose = false;
  // One-shot auto-resume budget per user-initiated focus: the server closes the socket after a
  // backpressure drop expecting a reconnect+replay. We resume once; a second unexpected close ends
  // in a terminal (non-streaming) state rather than looping.
  let autoResumeUsed = false;

  // Lifecycle-generation model. TWO monotonically-increasing tokens supersede stale async work so a
  // parent switch, an unfocus (Back/unmount) or scope disposal can never let an in-flight
  // focus/refresh/reconnect adopt a socket or publish state after teardown:
  //   * `focusSeq` — focus-lifecycle epoch. Claimed by focusChild (AFTER its own teardown) and bumped
  //     by unfocusChild (hence also by refocus, parent-change invalidation and scope disposal, which
  //     all unfocus). Every await in focusChild re-checks it and, if superseded, closes any socket it
  //     just opened instead of adopting it.
  //   * `parentGen` — parent-list epoch. Bumped only when the observed parent changes (invalidation)
  //     or on disposal. Guards the `children.value` assignment so a late list response for a
  //     superseded parent is discarded and cannot overwrite the new parent's list.
  let parentGen = 0;
  // Per-request sequence for refreshChildren, independent of parentGen. Two overlapping refreshes for
  // the SAME parent share one parentGen, so parentGen alone cannot tell them apart: an older request
  // finishing last could overwrite a newer list or surface a stale error after a newer success. Each
  // refresh captures the next value and applies its result (or error) only if it is still the latest
  // issued, so out-of-order completions from the same parent resolve to the newest response.
  let refreshSeq = 0;
  // The parent thread id whose children/focus are currently applied. A refresh that observes a
  // different parent first invalidates (advance parentGen, unfocus, clear children) before loading.
  let lastAppliedParent: string | null = getParentThreadId();

  let pollTimer: ReturnType<typeof setInterval> | null = null;

  function errorMessage(e: unknown): string {
    return e instanceof Error ? e.message : String(e);
  }

  /**
   * Invalidate everything tied to the previous parent conversation before switching to `newParent`:
   * advance the parent epoch (so a late list response for the old parent is dropped), tear down any
   * focused child (close its socket, clear the transcript — this also bumps `focusSeq`, superseding a
   * pending focus), and clear the stale child list.
   */
  async function invalidateForParentChange(newParent: string | null): Promise<void> {
    parentGen++;
    lastAppliedParent = newParent;
    await unfocusChild();
    children.value = [];
    // A send error belongs to the old conversation's tab.
    stickyError = false;
    refusedText.value = null;
  }

  /** Report what became of the user's own message; see {@link stickyError}. */
  function setStickyError(message: string): void {
    error.value = message;
    stickyError = true;
  }

  /**
   * Refresh the sub-agent list for the active parent conversation. If the observed parent differs
   * from the last-applied one (the user switched the main conversation), first INVALIDATE so the
   * transcript/socket/input never stay attached to the old parent's child. No-op when there is no
   * parent (nothing to enumerate yet). Failures surface via {@link error} instead of rejecting, and a
   * response that returns after the parent changed again is discarded.
   */
  async function refreshChildren(): Promise<void> {
    const parent = getParentThreadId();
    if (parent !== lastAppliedParent) {
      await invalidateForParentChange(parent);
    }
    if (!parent) return;

    // Capture a per-request sequence so overlapping same-parent refreshes stay ordered: the latest
    // issued request always wins, regardless of which one's list/error settles last.
    const requestGen = parentGen;
    const requestSeq = ++refreshSeq;
    let list: SubAgentSummary[];
    try {
      list = await listSubAgents(parent);
    } catch (e) {
      // Only surface the failure if this is still the latest request for the current parent/epoch, so
      // a stale error cannot overwrite a newer success (or a newer error).
      if (parentGen === requestGen && requestSeq === refreshSeq && getParentThreadId() === parent) {
        log.error('Failed to list sub-agents', { parent, error: e });
        if (!stickyError) error.value = `Failed to list sub-agents: ${errorMessage(e)}`;
      }
      return;
    }
    // Discard a late response for a superseded parent/epoch or a superseded (older) same-parent
    // request so it can't overwrite the newest list.
    if (parentGen !== requestGen || requestSeq !== refreshSeq || getParentThreadId() !== parent) return;
    if (!stickyError) error.value = null;
    children.value = list;
  }

  /** Begin polling the sub-agent list every 3s (fires an immediate refresh on start). */
  function startPolling(): void {
    if (pollTimer !== null) return;
    void refreshChildren();
    pollTimer = setInterval(() => {
      void refreshChildren();
    }, POLL_INTERVAL_MS);
  }

  /** Stop polling the sub-agent list. */
  function stopPolling(): void {
    if (pollTimer !== null) {
      clearInterval(pollTimer);
      pollTimer = null;
    }
  }

  /**
   * Rebuild the focused transcript's display items from the per-agent index in arrival order,
   * skipping pending entries. A child has none: it has no queue, because a reply can only be typed
   * while its connection is open and so is sent, not queued — the optimistic copy of one is inserted
   * `completed` (see {@link recordOptimisticSend}). Reuses the SAME pill-grouping used by the parent
   * chat via the shared {@link buildDisplayItems}.
   */
  function rebuildFocusedDisplayItems(): void {
    const ordered: DisplayableMessage[] = [];
    for (const key of focusedOrder) {
      const m = focusedIndex.get(key);
      if (m && m.status !== 'pending') {
        ordered.push(m);
      }
    }
    focusedDisplayItems.value = buildDisplayItems(ordered);
  }

  /** Clear the per-focus message state and its merger/tool-results (used on focus + unfocus). */
  function resetFocusState(): void {
    focusedIndex = new Map();
    focusedOrder = [];
    optimisticSendKeys.clear();
    textMatchedSends.clear();
    toolResults.value = new Map();
    locallyAnsweredQuestionIds.value = new Set();
    childCurrentRunId = null;
    focusedDisplayItems.value = [];
    merger.reset();
  }

  /**
   * Insert or update a message in the per-agent index by its shared merge key, then rebuild the
   * transcript. Mirrors useChat's upsert so a live delta merges in place with its rehydrated twin.
   */
  function upsertFocusedMessage(mergeKey: string, content: Message, source: Message, isComplete: boolean): void {
    const existing = focusedIndex.get(mergeKey);
    if (!existing) {
      focusedIndex.set(mergeKey, {
        id: mergeKey,
        role: 'assistant',
        status: isComplete ? 'completed' : 'active',
        content,
        runId: source.runId,
        parentRunId: source.parentRunId,
        messageOrderIdx: source.messageOrderIdx,
        timestamp: Date.now(),
      });
      focusedOrder.push(mergeKey);
    } else {
      existing.content = content;
      existing.messageOrderIdx = source.messageOrderIdx ?? existing.messageOrderIdx;
      if (isComplete) {
        existing.status = 'completed';
      }
    }
    rebuildFocusedDisplayItems();
  }

  /**
   * Retire an abandoned generation from the focused child's transcript. The child's provider stream
   * was cut mid-reply, the loop threw that generation away, and the SAME turn is being retried under a
   * fresh generation id on this still-open socket. Without this the abandoned generation's half-written
   * block stays in the child transcript forever and the retry renders as a SECOND block beside it —
   * the focused panel's copy of what `useChat.handleGenerationAbandoned` fixes for the parent chat.
   *
   * Removes exactly the still-streaming (`status === 'active'`) entries of that generation. An entry
   * that already finalized under it is canonical — the server delivered it whole before the cut — so it
   * is preserved, as is any rehydrated persisted twin (always inserted 'completed').
   *
   * Matching is on the `content.generationId` FIELD, never by parsing the merge-key string: a
   * generationId may itself contain `-` and the key's trailing segments vary by message kind (tool
   * calls append a tool_call_id), so substring matching would both over- and under-match.
   *
   * A no-op when nothing matches, which is what makes a replayed/duplicated frame idempotent.
   * Deliberately NOT a `resetFocusState()`: the socket is alive and the run continues.
   */
  function dropAbandonedGeneration(abandonedGenerationId: string, runId?: string): void {
    const dropped = new Set<string>();
    for (const [mergeKey, entry] of focusedIndex) {
      if (entry.content.generationId === abandonedGenerationId && entry.status === 'active') {
        dropped.add(mergeKey);
      }
    }

    if (dropped.size > 0) {
      for (const mergeKey of dropped) {
        focusedIndex.delete(mergeKey);
      }
      // focusedOrder must drop the same keys: rebuildFocusedDisplayItems walks it, so a dangling key
      // would keep the removed block's slot (and resurrect it on any later upsert under that key).
      focusedOrder = focusedOrder.filter((key) => !dropped.has(key));
      rebuildFocusedDisplayItems();
    }

    // Clear the merger accumulators for this generation (`genId` plus every `genId::t*` turn-scoped
    // key) so the retry's deltas start from empty instead of concatenating onto the abandoned partial.
    // Safe unconditionally — clearing an already-cleared generation is itself a no-op, which is the
    // other half of what keeps a replayed frame idempotent.
    merger.finalize(abandonedGenerationId);

    log.info('Focused child generation abandoned; dropped its unfinalized blocks', {
      generationId: abandonedGenerationId,
      runId,
      droppedCount: dropped.size,
    });
  }

  /** Record a tool result and attach it to any matching tool call already in the index. */
  function captureToolResult(result: ToolCallResultMessage): void {
    if (!result.tool_call_id) return;
    toolResults.value.set(result.tool_call_id, result);
    for (const chatMsg of focusedIndex.values()) {
      if (isToolCallMessage(chatMsg.content)) {
        const toolCall = chatMsg.content as ToolCallMessage;
        if (toolCall.tool_call_id === result.tool_call_id) {
          toolCall.result = result.result;
          break;
        }
      } else if (isToolsCallMessage(chatMsg.content)) {
        const toolsCall = chatMsg.content as ToolsCallMessage;
        const match = toolsCall.tool_calls?.find((tc) => tc.tool_call_id === result.tool_call_id);
        if (match) {
          match.result = result.result;
          break;
        }
      }
    }
  }

  /**
   * Attach every captured tool result to its matching tool call already in the index. Used after a
   * (re)hydrate pass so a result persisted before its call is rendered still resolves the pill.
   */
  function attachPersistedToolResults(): void {
    for (const [id, result] of toolResults.value.entries()) {
      for (const chatMsg of focusedIndex.values()) {
        if (isToolCallMessage(chatMsg.content) && (chatMsg.content as ToolCallMessage).tool_call_id === id) {
          (chatMsg.content as ToolCallMessage).result = result.result;
          break;
        } else if (isToolsCallMessage(chatMsg.content)) {
          const match = (chatMsg.content as ToolsCallMessage).tool_calls?.find((tc) => tc.tool_call_id === id);
          if (match) {
            match.result = result.result;
            break;
          }
        }
      }
    }
  }

  /**
   * Handle a live message from the focused child's stream. Mirrors the essentials of
   * useChat.handleMessage: track the run id from run_assignment, capture tool results, and merge
   * content deltas by the shared merge key.
   *
   * NOTE: sub-agents are streamed with a per-turn generationId (server-minted) and have NO
   * transcripts persisted before that fix, so the legacy contentTurnEpoch defense is intentionally
   * OMITTED here — turnSeq is always 0. The runId-stamping (below) and the tool_call_id
   * disambiguation baked into getMergeKey are still REQUIRED and preserved.
   */
  function handleChildMessage(msg: Message): void {
    if (isRunAssignmentMessage(msg)) {
      childCurrentRunId = (msg as RunAssignmentMessage).Assignment?.runId ?? childCurrentRunId;
      return;
    }
    if (isRunCompletedMessage(msg) || isUsageMessage(msg)) {
      // Lifecycle/usage frames do not render in the child transcript; onDone/onError drive streaming.
      return;
    }
    if (isToolCallResultMessage(msg)) {
      captureToolResult(msg);
      return;
    }

    // Provider-side frames (server-tool use/result, citation text) are not renderable by
    // buildDisplayItems in their raw shape — the pill/text grouping only understands the canonical
    // ToolsCall / ToolCallResult / Text shapes. Normalize them to those shapes here (via the shared
    // converters) so a focused child transcript renders and merges them identically to the parent
    // chat. A server_tool_result is a result frame: capture it like a plain tool result (it attaches
    // to its tool-use pill and resolves via getResultForToolCall). A server_tool_use / citation text
    // is content: normalize it, then fall through to the same stamp/merge path as any other frame.
    if (isServerToolResultMessage(msg)) {
      captureToolResult(serverToolResultToToolCallResult(msg));
      return;
    }
    let normalized: Message = msg;
    if (isServerToolUseMessage(msg)) {
      normalized = serverToolUseToToolsCall(msg);
    } else if (isTextWithCitationsMessage(msg)) {
      normalized = textWithCitationsToText(msg);
    }

    // Stamp the active run's id onto runId-less live content BEFORE keying. On the wire only
    // run_assignment carries a runId; finalized tool_call / tool_call_result / text arrive
    // runId-less. The rehydrated persisted twin carries the real run id, so without this stamp the
    // live copy keys to 'default' and duplicates instead of merging (the frozen-pill bug).
    let stamped = normalized;
    if (!stamped.runId && childCurrentRunId) {
      stamped = { ...stamped, runId: childCurrentRunId };
    }

    const isUpdate = isStreamingUpdate(stamped);
    const isComplete =
      isTextMessage(stamped) || isReasoningMessage(stamped) || isToolsCallMessage(stamped) ||
      isToolCallMessage(stamped) || isNotifyMessage(stamped) || isAgentMessage(stamped);

    if (!isUpdate && !isComplete) {
      log.debug('Skipping unknown child message type', { type: stamped.$type });
      return;
    }

    const merged = isUpdate ? merger.processUpdate(stamped, 0) : stamped;
    const mergeKey = getMergeKey(stamped, 0);
    upsertFocusedMessage(mergeKey, merged, stamped, isComplete);
  }

  /**
   * Convert a persisted child message into the index, mirroring useChat.loadMessagesFromBackend.
   * Returns the merge key it was indexed under, or null for a row that gets no line of its own: one that
   * does not parse, a run or usage marker, or a tool result (kept for the call it answers).
   */
  function rehydratePersisted(pm: PersistedMessage): string | null {
    let parsed: Message;
    try {
      parsed = JSON.parse(pm.messageJson) as Message;
    } catch (e) {
      log.warn('Failed to parse persisted child message', { messageId: pm.id, error: e });
      return null;
    }

    if (isRunAssignmentMessage(parsed) || isRunCompletedMessage(parsed) || isUsageMessage(parsed)) {
      return null;
    }
    if (isToolCallResultMessage(parsed)) {
      if (parsed.tool_call_id) {
        toolResults.value.set(parsed.tool_call_id, parsed);
      }
      return null;
    }

    // Provider-side frames persisted from history need the same normalization the live path applies,
    // so a rehydrated server_tool_use/result/citation renders (and merges with its live twin) exactly
    // like the parent chat. A persisted server_tool_result is captured like a plain tool result;
    // server_tool_use / citation text is converted in place and continues through identity stamping.
    if (isServerToolResultMessage(parsed)) {
      const converted = serverToolResultToToolCallResult(parsed);
      if (converted.tool_call_id) {
        toolResults.value.set(converted.tool_call_id, converted);
      }
      return null;
    }
    if (isServerToolUseMessage(parsed)) {
      parsed = serverToolUseToToolsCall(parsed);
    } else if (isTextWithCitationsMessage(parsed)) {
      parsed = textWithCitationsToText(parsed);
    }

    // Stamp persisted identity so the merge key matches what live streaming computes.
    parsed.runId = parsed.runId ?? pm.runId;
    parsed.parentRunId = parsed.parentRunId ?? pm.parentRunId ?? undefined;
    parsed.generationId = parsed.generationId ?? pm.generationId ?? undefined;
    parsed.messageOrderIdx = parsed.messageOrderIdx ?? pm.messageOrderIdx ?? undefined;

    const role: 'user' | 'assistant' = parsed.role === 'user' ? 'user' : 'assistant';
    const mergeKey = getMergeKey(parsed, 0);
    const isFirstInsert = !focusedIndex.has(mergeKey);
    focusedIndex.set(mergeKey, {
      id: mergeKey,
      role,
      status: 'completed',
      content: parsed,
      runId: pm.runId,
      parentRunId: pm.parentRunId,
      messageOrderIdx: pm.messageOrderIdx,
      timestamp: pm.timestamp,
    });
    if (isFirstInsert) {
      focusedOrder.push(mergeKey);
    }
    return mergeKey;
  }

  /**
   * Merge a fresh read of the focused child's stored transcript into what one focus already shows: the
   * overflow reconcile and the reload after a late save (#1033). Both run while the socket is live, so
   * the user can send a reply and the child can stream a newer turn while the read is in flight.
   *
   * The read is authoritative for the rows it holds, so they come first, in saved order: a row saved
   * late lands before the newer turns rather than below the live tail. Everything shown that the read
   * does not hold yet follows, in the order it was shown.
   *
   * An optimistic reply (see {@link recordOptimisticSend}) leaves only once its saved copy is in: a
   * user row with the same text that this read brings in, paired oldest first. One whose copy is not
   * saved yet, such as a reply sent while the read was in flight, stays, so the reply stays visible
   * and a later refusal of it can still take it back.
   *
   * The pairing is by text alone: a saved row carries no client message id (the server does not pass
   * the id to the child), so it cannot tell this tab's reply from another writer's with the same text.
   * A retired reply is therefore remembered, and a later refusal of it still finds it
   * ({@link takeOptimisticSend}).
   */
  function mergeReloadedHistory(reloaded: PersistedMessage[]): void {
    const shownBefore = new Set(focusedIndex.keys());
    // A Set keeps the first insertion's place, so it holds the read's keys in saved order.
    const saved = new Set<string>();
    for (const pm of reloaded) {
      const key = rehydratePersisted(pm);
      if (key !== null) saved.add(key);
    }

    const userText = (key: string): string | null => {
      const entry = focusedIndex.get(key);
      return entry?.role === 'user' && isTextMessage(entry.content) ? entry.content.text : null;
    };
    const newlySavedUserRows = [...saved].filter((key) => !shownBefore.has(key) && userText(key) !== null);
    for (const key of [...optimisticSendKeys]) {
      const text = userText(key);
      const copy = newlySavedUserRows.findIndex((savedKey) => userText(savedKey) === text);
      if (copy < 0 || text === null) continue;
      newlySavedUserRows.splice(copy, 1);
      optimisticSendKeys.delete(key);
      focusedIndex.delete(key);
      textMatchedSends.set(key, text);
    }

    focusedOrder = [...saved, ...focusedOrder.filter((key) => !saved.has(key) && focusedIndex.has(key))];
    attachPersistedToolResults();
    rebuildFocusedDisplayItems();
  }

  /**
   * Read the focused child's transcript again because a `transcript_settled` frame said a row save its
   * run's completion stopped waiting for has finished (#1033). A focus opened in between loaded the
   * transcript without that row, and no live frame carries it again, so without this the answer is
   * missing until the next refocus. Merged like the overflow reconcile (see {@link mergeReloadedHistory}).
   * A failed read leaves the view as it was and is only logged; it changes nothing the user did.
   */
  async function reloadAfterLateSave(token: number, agentId: string, childThreadId: string): Promise<void> {
    try {
      const reloaded = await loadConversationMessages(childThreadId);
      if (focusSeq !== token) return;
      mergeReloadedHistory(reloaded);
    } catch (e) {
      log.warn('Reloading the sub-agent transcript after a late save failed', { agentId, error: errorMessage(e) });
    }
  }

  /**
   * Render a dead connection's persisted snapshot read-only. Used whenever a focus's socket is
   * confirmed dead — during the initial history load OR a later overflow-reconcile reload — but the
   * load still returned a snapshot worth showing instead of leaving the tab blank. Deliberately does
   * NOT touch {@link error}: a terminal application error (e.g. "not available") that is already
   * surfaced must stay visible alongside the rendered transcript, not be cleared by it.
   */
  function renderDeadConnectionSnapshot(persisted: PersistedMessage[]): void {
    // Authoritative history replaces the optimistic copy of any reply it already contains (BUG 7).
    dropOptimisticSends();
    for (const pm of persisted) {
      rehydratePersisted(pm);
    }
    attachPersistedToolResults();
    rebuildFocusedDisplayItems();
  }

  /**
   * Focus a sub-agent: tear down any prior focus, open the live stream (buffering), load the child's
   * persisted transcript, then drain the buffered live messages on top. Opening the socket BEFORE the
   * history fetch closes the snapshot→subscribe gap; history merges with the live stream by the shared
   * merge key (runId-stamped), so a still-running child resumes without duplicating pills. Any await
   * re-checks the focus token: a supersession (refocus / unfocus / parent switch / disposal) closes a
   * just-opened socket instead of adopting it, and a connect/history failure clears the focus state
   * and surfaces {@link error}.
   *
   * @param agentId the child to focus.
   * @param isAutoResume internal: true when invoked by the onClose auto-resume (a backpressure-drop
   *   reconnect), so it does NOT reset the one-shot resume budget. User-initiated focus omits it.
   */
  async function focusChild(agentId: string, isAutoResume = false): Promise<void> {
    if (!isAutoResume) {
      autoResumeUsed = false;
      stickyError = false;
    }
    // Tear down any prior focus FIRST; unfocusChild bumps focusSeq, so claim our token AFTER it so we
    // don't immediately supersede ourselves.
    await unfocusChild();
    const token = ++focusSeq;
    // unfocusChild set intentionalClose to close the prior socket; clear it so the NEW connection's
    // close is treated as unexpected (and can auto-resume) rather than suppressed.
    intentionalClose = false;

    const summary = children.value.find((c) => c.agentId === agentId);
    if (!summary) {
      log.warn('focusChild: no summary for agent', { agentId });
      return;
    }

    const parent = getParentThreadId();
    if (!parent) {
      log.warn('focusChild: no parent thread id', { agentId });
      return;
    }

    focusedAgentId.value = agentId;
    merger = useMessageMerger();
    resetFocusState();
    if (!stickyError) error.value = null;

    // Live/history handoff: open the subscription FIRST and BUFFER incoming live messages, THEN
    // load persisted history, then drain the buffer on top (merge/dedup by the shared key). This
    // closes the REST-snapshot→subscribe gap — a child message emitted after the history snapshot but
    // before the subscription is buffered here rather than lost until a refocus.
    let liveBuffer: Message[] = [];
    let bufferingLive = true;
    // Set when the live buffer overflows while history is still loading. Rather than
    // permanently DROPPING later frames (which lost transcript + could discard run_assignment), we
    // abandon the current buffer to a FRESH bounded one and reconcile via a post-connect history
    // reload; this flag signals that reload is needed and is re-set if the fresh buffer overflows too.
    let liveBufferOverflowed = false;
    // Set by THIS focus's onClose when its socket closes unexpectedly. After the
    // history-load await we must not adopt a connection that already closed — even when the one-shot
    // auto-resume budget is spent, in which case onClose does NOT advance focusSeq to supersede us.
    let socketClosedDuringFocus = false;
    // Set when THIS focus sees a structured application error (onError with a `code`, e.g.
    // subagent_unavailable / subagent_stream_failed / relay_failed). Such errors are terminal for
    // auto-resume purposes — a subsequent close must NOT silently retry the child and clear the error.
    let terminalErrorSeen = false;
    // Set once the freshly-connected socket is registered as focusedConnection (provisional
    // ownership, BEFORE the non-abortable history load). Distinguishes "teardown already closed our
    // socket" (skip a redundant close) from "superseded before we owned it" (we must close it).
    let provisionalOwned = false;
    let openedConnection: WebSocketConnection | null = null;
    // Set when THIS focus receives the done sentinel BEFORE adoption. A completed child (live shared
    // provider still up, OR the server's read-only persisted-replay path) emits `done` during history
    // buffering; without this guard the post-buffer adoption below would (re)start the spinner with no
    // later frame to stop it. Adoption consults this so a finished child settles instead of spinning.
    let doneSeenDuringFocus = false;

    try {
      const connection = await connectSubAgent(parent, agentId, summary.threadId, {
        onMessage: (m: Message) => {
          // Ignore late frames for a superseded focus.
          if (focusSeq !== token) return;
          // Not content: a notice that the stored transcript gained a row after the run completed (#1033).
          // Read it again whether or not history is still loading; the reload merges by key, so it is safe
          // in either order with the initial load.
          if (isTranscriptSettledMessage(m)) {
            void reloadAfterLateSave(token, agentId, summary.threadId);
            return;
          }
          // Preserve the active run identity INDEPENDENTLY of the content buffer. Only
          // run_assignment carries a runId on the wire; if it were lost in an overflow buffer clear,
          // later runId-less content would key under 'default' and diverge from its persisted twin.
          // Track it here so it survives any buffer reset below.
          if (isRunAssignmentMessage(m)) {
            childCurrentRunId = (m as RunAssignmentMessage).Assignment?.runId ?? childCurrentRunId;
          }
          if (!bufferingLive) {
            handleChildMessage(m);
            return;
          }
          liveBuffer.push(m);
          if (liveBuffer.length > LIVE_BUFFER_MAX) {
            // Overflow — abandon the current bounded buffer (its frames are captured by the
            // post-connect reconciliation history reload) and START A FRESH bounded buffer so frames
            // arriving during reconciliation are NOT dropped into a gap. Repeated overflow re-sets the
            // flag and triggers another reconcile pass (bounded by MAX_OVERFLOW_RECONCILES).
            liveBufferOverflowed = true;
            liveBuffer = [];
            log.warn('Sub-agent live buffer overflow; reconciling via history reload after connect', {
              agentId,
              max: LIVE_BUFFER_MAX,
            });
          }
        },
        onDone: () => {
          if (focusSeq !== token) return;
          // Record that this focus's stream already finished, so adoption (below) does not restart the
          // spinner for an already-complete child (shared-provider live-completed, or persisted replay).
          doneSeenDuringFocus = true;
          isFocusedStreaming.value = false;
        },
        onError: (err: string, code?: string, clientMessageId?: string) => {
          // The child's transcript store is behind, so it refuses new input for now (#1038). The socket
          // stays open and the child's own run goes on, so this is not terminal: the refused reply leaves
          // the transcript and goes back to the caller to send again later. Only the reply the refusal
          // names is taken back; without a known id nothing is guessed. Handled before the settle below:
          // the refusal is about one text reply, and a tool answer in flight on the open socket still
          // gets its own ack.
          if (code === 'transcript_store_unresponsive') {
            if (focusSeq !== token) return;
            log.warn('Sub-agent refused a message while its transcript store is behind', { agentId });
            const refused = clientMessageId === undefined ? null : takeOptimisticSend(clientMessageId);
            if (refused !== null) refusedText.value = refused;
            setStickyError(err || 'The sub-agent is not saving its transcript right now; the message was not sent.');
            return;
          }
          // Settle any pending submitToFocusedChild promise unconditionally (even for a superseded
          // focus) so a resolver never leaks — see settlePendingSubmissions doc comment.
          settlePendingSubmissions({
            status: 'error',
            code: 'not_connected',
            message: err || 'Sub-agent stream error.',
          });
          if (focusSeq !== token) return;
          // The server refused one inbound frame on a tab that cannot relay (#868). The stream goes on;
          // the refused reply leaves the transcript, so it does not look delivered, and goes back to
          // the caller. A server that names the refused reply gets exactly that one; an older one that
          // does not gets the oldest.
          if (code === 'read_only') {
            log.warn('Sub-agent refused a message as read-only', { agentId });
            const refused =
              clientMessageId === undefined ? takeOldestOptimisticSend() : takeOptimisticSend(clientMessageId);
            if (refused !== null) refusedText.value = refused;
            setStickyError(err || 'This sub-agent is read-only here; the message was not sent.');
            return;
          }
          // The server could not relay one reply, and named it. The socket stays open, so this is not
          // terminal: that reply leaves the transcript and goes back to the caller, and the user can
          // send it again. Without a known id (an older server, or the copy is gone) nothing is
          // guessed, and the error is handled as before.
          if (code === 'relay_failed' && clientMessageId !== undefined) {
            const unsent = takeOptimisticSend(clientMessageId);
            if (unsent !== null) {
              log.warn('Sub-agent relay failed; the reply goes back to the composer', { agentId });
              refusedText.value = unsent;
              setStickyError(`Message not sent. ${err || 'Failed to relay the message to the sub-agent.'}`);
              return;
            }
          }
          log.error('Sub-agent stream error', { agentId, code });
          isFocusedStreaming.value = false;
          // A structured error code marks a terminal application failure — record it so a
          // following close does not auto-resume (which would retry an unavailable child + clear
          // this error). Parse/socket errors arrive without a code and stay auto-resume-eligible.
          if (code) {
            terminalErrorSeen = true;
          }
          // Copy the failure into the public error ref so the panel's error banner shows
          // feedback (a relay_failed / subagent_unavailable / parse / socket error). The focus-token
          // guard above already prevents a stale focus from clobbering a newer focus's error.
          if (!stickyError) error.value = err || 'Sub-agent stream error.';
        },
        onClose: (info) => {
          // Settle any pending submitToFocusedChild promise unconditionally (even for a superseded
          // focus or a close WE initiated) so a resolver never leaks — see settlePendingSubmissions.
          settlePendingSubmissions({
            status: 'error',
            code: 'not_connected',
            message: 'Sub-agent connection closed.',
          });
          // Ignore closes for a superseded focus, or a close WE initiated (unfocus/refocus).
          if (focusSeq !== token || intentionalClose) {
            return;
          }
          // Record the close so a pending history-load await does not adopt this now-dead socket
          // even if the auto-resume budget below is already spent.
          socketClosedDuringFocus = true;
          // Drop the dead socket and stop the spinner so the view can't hang and sendToFocusedChild
          // can't post to a dead socket.
          focusedConnection = null;
          isFocusedStreaming.value = false;
          // Auto-resume ONLY for a recoverable backpressure drop — a CLEAN close with NO terminal
          // application error seen this focus. A terminal error or an abnormal (!wasClean) close is
          // non-recoverable: leave the error surfaced, spinner off, connection nulled, and do NOT loop.
          if (terminalErrorSeen || !info.wasClean) {
            log.info('Sub-agent focus socket closed terminally; not auto-resuming', {
              agentId,
              wasClean: info.wasClean,
              terminalErrorSeen,
            });
            return;
          }
          // The server closes after a backpressure drop expecting a reconnect+replay, so resume ONCE;
          // a second close is terminal (budget spent).
          if (!autoResumeUsed) {
            autoResumeUsed = true;
            log.info('Sub-agent focus socket closed unexpectedly; resuming once', { agentId });
            void focusChild(agentId, true).catch((e) => {
              log.error('Sub-agent auto-resume failed', { agentId, error: e });
            });
          }
        },
        onClientToolResultAck: (toolCallId: string, duplicate: boolean) => {
          const resolve = pendingSubmissions.get(toolCallId);
          if (resolve) {
            pendingSubmissions.delete(toolCallId);
            resolve({ status: 'acked', duplicate });
          } else {
            log.debug('Received client_tool_result_ack for an untracked toolCallId', {
              agentId,
              toolCallId,
              duplicate,
            });
          }
        },
        onClientToolResultError: (toolCallId: string | undefined, code: string, message: string) => {
          const id = toolCallId ?? (pendingSubmissions.size === 1 ? [...pendingSubmissions.keys()][0] : undefined);
          const resolve = id ? pendingSubmissions.get(id) : undefined;
          if (resolve && id) {
            pendingSubmissions.delete(id);
            resolve({ status: 'error', code, message });
          } else {
            log.warn('Received client_tool_result_error that could not be correlated to a pending submission', {
              agentId,
              toolCallId,
              code,
              message,
            });
          }
        },
        onGenerationAbandoned: (info) => {
          // Ignore late frames for a superseded focus.
          if (focusSeq !== token) return;
          const abandoned = info.generationId;
          if (!abandoned) {
            log.warn('generation_abandoned frame without a generationId; ignoring', {
              agentId,
              runId: info.runId,
            });
            return;
          }
          // Frames still waiting in the live buffer were never applied to the index, so dropping index
          // entries alone would let the post-history drain RE-CREATE the retired partial. Drop this
          // generation's unapplied DELTAS here too; its finalized frames stay, matching the
          // preserve-what-finalized rule dropAbandonedGeneration applies to the index.
          if (bufferingLive) {
            liveBuffer = liveBuffer.filter(
              (m) => m.generationId !== abandoned || !isStreamingUpdate(m)
            );
          }
          dropAbandonedGeneration(abandoned, info.runId);
        },
      });
      openedConnection = connection;

      // Lifecycle guard: a newer focus, an unfocus, a parent switch or disposal superseded us while
      // the socket was opening. We do NOT yet own it (provisional assignment is below), so the
      // superseding teardown could not have closed it — close it ourselves and bail.
      if (focusSeq !== token) {
        log.debug('focusChild superseded during connect; closing stale connection', { agentId });
        closeWebSocketConnection(connection);
        return;
      }

      // Register PROVISIONAL ownership IMMEDIATELY — before the non-abortable history load — so an
      // unfocus / parent-switch / scope-dispose can close this socket instead of leaking it while the
      // history request is in flight. From here on the superseding teardown owns the close, so the
      // post-await guards below must NOT close the socket again (double-close).
      focusedConnection = connection;
      provisionalOwned = true;

      // Load persisted history (live messages arriving now are buffered above).
      const persisted = await loadConversationMessages(summary.threadId);
      if (focusSeq !== token) {
        // We registered provisional ownership before this await, so the superseding teardown
        // (unfocus / parent-switch / dispose) already closed the socket and nulled focusedConnection.
        // Do NOT close again (double-close) — just abandon this stale focus.
        log.debug('focusChild superseded during history load; teardown owns the socket', { agentId });
        return;
      }
      // The socket may have closed terminally DURING the history-load await. Do NOT adopt
      // the dead connection nor drain the buffer onto it — the onClose handler already stopped the
      // spinner and (when budget remained) started the one-shot auto-resume, so just bail without
      // double-resuming.
      if (socketClosedDuringFocus || connection.socket.readyState !== WebSocket.OPEN) {
        // Exception: a dead connection — whether from a terminal application error (e.g. a workflow
        // delegate whose controller loop was released, so the live stream reports
        // subagent_unavailable) or a resume whose one-shot auto-resume budget is already spent — still
        // has no socket to adopt, but its persisted transcript is worth showing instead of leaving the
        // tab blank. Any terminal error already surfaced (see renderDeadConnectionSnapshot) is left in
        // place: the transcript renders underneath the error banner, not instead of it.
        if (persisted.length > 0) {
          renderDeadConnectionSnapshot(persisted);
          log.debug('focusChild: rendered persisted snapshot for a dead connection (history load)', {
            agentId,
            count: persisted.length,
          });
          return;
        }
        log.debug('focusChild: socket closed during history load; not adopting dead connection', { agentId });
        return;
      }
      for (const pm of persisted) {
        rehydratePersisted(pm);
      }
      // Attach any persisted tool results to their tool calls.
      attachPersistedToolResults();
      rebuildFocusedDisplayItems();

      // If the live buffer overflowed while history was loading, the buffered-merge was
      // abandoned to a FRESH bounded buffer. Reconcile by reloading history (the shared merge key
      // dedups it against what we rehydrated) then drain the fresh buffer on top. A fast child can
      // overflow the fresh buffer again during the reload, so retry the reconcile up to
      // MAX_OVERFLOW_RECONCILES times; each pass re-checks the flag, which onMessage re-sets on a new
      // overflow. This closes the loss window (frames during reconciliation are buffered, not dropped).
      let reconcileAttempts = 0;
      while (liveBufferOverflowed && reconcileAttempts < MAX_OVERFLOW_RECONCILES) {
        liveBufferOverflowed = false; // a fresh overflow DURING this reload will re-set it
        reconcileAttempts += 1;
        const reloaded = await loadConversationMessages(summary.threadId);
        if (focusSeq !== token) {
          // Superseded — the teardown owns the provisionally-registered socket; do not double-close.
          log.debug('focusChild superseded during reconcile reload; teardown owns the socket', { agentId });
          return;
        }
        if (socketClosedDuringFocus || connection.socket.readyState !== WebSocket.OPEN) {
          // The connection died while THIS reload was in flight. It is a strictly newer snapshot than
          // whatever is on screen (the prior pass's rehydrate), so render it read-only rather than
          // discarding it — same rationale as the initial-load dead-connection case above.
          if (reloaded.length > 0) {
            renderDeadConnectionSnapshot(reloaded);
            log.debug('focusChild: rendered persisted snapshot for a dead connection (reconcile reload)', {
              agentId,
              count: reloaded.length,
            });
            return;
          }
          log.debug('focusChild: socket closed during reconcile reload; not adopting dead connection', { agentId });
          return;
        }
        // This reload is a strictly newer snapshot of the child's own history, rehydrated into the index
        // this focus already built. A reply sent since the focus began may be in it, so its optimistic
        // copy leaves once its saved copy is in, or it renders twice.
        mergeReloadedHistory(reloaded);
      }
      if (liveBufferOverflowed) {
        // Fallback: the fresh buffer kept overflowing past the reconcile budget. Do NOT silently drop
        // — keep the last reconciled snapshot and drain whatever is currently buffered (bounded) on
        // top below; a subsequent refocus fully reconciles. Documented tradeoff (see MAX_OVERFLOW_RECONCILES).
        log.warn('Sub-agent live buffer still overflowing after reconcile budget; draining current buffer', {
          agentId,
          attempts: reconcileAttempts,
        });
        liveBufferOverflowed = false;
      }

      // Drain buffered live messages on top of history; the shared merge key dedups a buffered delta
      // against its rehydrated twin (no duplicate pills). Flip buffering off first (synchronously) so
      // a message delivered during the drain is handled directly rather than re-buffered.
      bufferingLive = false;
      const buffered = liveBuffer.splice(0, liveBuffer.length);
      for (const m of buffered) {
        handleChildMessage(m);
      }
      rebuildFocusedDisplayItems();

      // Adopt the connection now that history + gap messages are in place (already provisionally
      // owned since connect; reaffirm). Start the spinner only if the stream hasn't already finished —
      // a completed child (shared-provider live-completed, or the server's read-only persisted replay)
      // delivers `done` during buffering, so restarting the spinner here would leave it stuck.
      focusedConnection = connection;
      isFocusedStreaming.value = !doneSeenDuringFocus;
    } catch (e) {
      // A superseding focus/unfocus/parent-switch already owns the visible state — don't clobber it.
      if (focusSeq !== token) {
        // Only close the socket ourselves if we never registered provisional ownership (superseded
        // before the history await). Once provisionally owned, the superseding teardown already closed
        // it — closing again would be a double-close.
        if (openedConnection && !provisionalOwned) closeWebSocketConnection(openedConnection);
        return;
      }
      // Failure for the CURRENT focus (connect/history rejected): clear the half-focused state, stop
      // the spinner, close any opened socket, and surface the error.
      log.error('focusChild failed', { agentId, error: e });
      if (openedConnection) {
        intentionalClose = true;
        closeWebSocketConnection(openedConnection);
      }
      focusedConnection = null;
      focusedAgentId.value = null;
      isFocusedStreaming.value = false;
      resetFocusState();
      if (!stickyError) error.value = `Failed to focus sub-agent: ${errorMessage(e)}`;
    }
  }

  /**
   * Close the focused child's stream and clear all per-focus state. Advances `focusSeq` so any focus
   * still in flight (history-load / socket-open) is superseded and closes its late socket instead of
   * adopting it after this teardown.
   */
  async function unfocusChild(): Promise<void> {
    focusSeq++;
    if (focusedConnection) {
      // Mark the close intentional so its onClose does not trigger an auto-resume.
      intentionalClose = true;
      closeWebSocketConnection(focusedConnection);
      focusedConnection = null;
    }
    focusedAgentId.value = null;
    isFocusedStreaming.value = false;
    resetFocusState();
  }

  /**
   * Put the user's own reply into the transcript the moment it goes out (BUG 7).
   *
   * The parent chat gets this for free: `useChat` holds the prompt in `pendingMessages` and promotes
   * it when `run_assignment` names it in `inputIds`. A child stream carries no such activation, so
   * without this the reply was invisible until a refocus reloaded the child's persisted history —
   * the user saw nothing at all and assumed the send had failed.
   *
   * The key is NOT a merge key. {@link getMergeKey} always leads with one of its eight merge-kind
   * names (`text`/`reasoning`/`tools`/`tool`/`notify`/`agent`/`checkpoint`/`other`), so a key led by
   * {@link OPTIMISTIC_SEND_KEY_PREFIX} is outside everything it can mint whatever the message's
   * runId/generationId/tool_call_id happen to be — pinned by a test, because a merge-key collision
   * here would silently fuse this copy with an unrelated message. That also means the persisted twin
   * never merges with this copy, so every path that brings history in must deal with it:
   * `resetFocusState` covers focus, refocus, auto-resume and unfocus (all of them run through
   * `focusChild`/`unfocusChild`), and the two reloads inside a single focus, the overflow reconcile and
   * the reload after a late save, retire it once its saved copy is in ({@link mergeReloadedHistory}).
   */
  function recordOptimisticSend(text: string, key: string): void {
    optimisticSendKeys.add(key);
    focusedIndex.set(key, {
      id: key,
      role: 'user',
      status: 'completed',
      content: { $type: MessageType.Text, role: 'user', text } as TextMessage,
      timestamp: Date.now(),
    });
    focusedOrder.push(key);
    rebuildFocusedDisplayItems();
  }

  /** Remove the oldest optimistic reply from the transcript and return its text, or null with none. */
  function takeOldestOptimisticSend(): string | null {
    const key = optimisticSendKeys.values().next().value;
    return key === undefined ? null : takeOptimisticSend(key);
  }

  /** Remove the optimistic reply with this key from the transcript and return its text, or null with none. */
  function takeOptimisticSend(key: string): string | null {
    const matchedText = textMatchedSends.get(key);
    if (matchedText !== undefined) {
      // A saved row with this reply's text retired it, but the server now says the reply was not taken,
      // so that row was another send's. If another of this tab's replies with the text is still shown,
      // the row was that one's: it leaves in this one's place. Otherwise another writer sent it, and it
      // stays. Either way this reply's text goes back to the caller.
      textMatchedSends.delete(key);
      const owner = [...optimisticSendKeys].find(
        (held) => (focusedIndex.get(held)?.content as TextMessage | undefined)?.text === matchedText,
      );
      if (owner !== undefined) {
        takeOptimisticSend(owner);
        textMatchedSends.set(owner, matchedText);
      }
      return matchedText;
    }
    if (!optimisticSendKeys.has(key)) return null;
    const content = focusedIndex.get(key)?.content as TextMessage | undefined;
    optimisticSendKeys.delete(key);
    focusedIndex.delete(key);
    focusedOrder = focusedOrder.filter((k) => k !== key);
    rebuildFocusedDisplayItems();
    return content?.text ?? null;
  }

  /** Drop the optimistic replies before authoritative history lands on top of them. */
  function dropOptimisticSends(): void {
    textMatchedSends.clear();
    if (optimisticSendKeys.size === 0) return;
    for (const key of optimisticSendKeys) focusedIndex.delete(key);
    focusedOrder = focusedOrder.filter((key) => !optimisticSendKeys.has(key));
    optimisticSendKeys.clear();
  }

  /**
   * Send text input to the focused child over its live stream. Resolves true once sent.
   *
   * A tab whose socket died (an idle unload closes it abnormally, and onClose does not auto-resume
   * that) reconnects here, on the user's send, never on the close itself: an eager reconnect would
   * rebuild the unloaded root right away and defeat the unload (#868). One refocus, then the send.
   * On failure it resolves false and {@link error} says the message was not sent and why, so the
   * caller can keep the text. If the user moved to another child or another conversation meanwhile,
   * the text is not sent at all, and that child's tab gets neither the error nor the text.
   */
  async function sendToFocusedChild(text: string): Promise<boolean> {
    // A send is the user's next action: the previous send's error has been read.
    if (stickyError) {
      stickyError = false;
      error.value = null;
    }
    if (!focusedConnection || focusedConnection.socket.readyState !== WebSocket.OPEN) {
      const agentId = focusedAgentId.value;
      if (!agentId) {
        log.warn('sendToFocusedChild: no focused child');
        setStickyError('Message not sent. No sub-agent is selected.');
        return false;
      }
      log.info('sendToFocusedChild: focused child has no open connection; reconnecting once', { agentId });
      // focusChild's teardown and its own focus each advance focusSeq once; any further step means the
      // user moved on (another tab, an unfocus, a parent switch) while it ran.
      const reconnectToken = focusSeq + 2;
      const parentAtSend = getParentThreadId();
      await focusChild(agentId);
      // An agent id is unique only within its parent: another conversation can have a child with the
      // same id, so a matching focusedAgentId alone does not prove this is still the same child.
      const sameParent = getParentThreadId() === parentAtSend;
      if (
        !sameParent ||
        focusSeq !== reconnectToken ||
        !focusedConnection ||
        focusedConnection.socket.readyState !== WebSocket.OPEN ||
        focusedAgentId.value !== agentId
      ) {
        log.warn('sendToFocusedChild: reconnect failed; message not sent', { agentId, error: error.value });
        // A failed focus clears the focus, which disables this tab's composer, and re-selecting the
        // tab remounts it and loses the kept text. Stay on the child instead, still without a
        // connection, so the next send makes its own single attempt.
        if (sameParent && focusSeq === reconnectToken && focusedAgentId.value === null) {
          focusedAgentId.value = agentId;
        }
        // The error belongs to this child's tab: not to another child the user moved to meanwhile.
        if (sameParent && focusedAgentId.value === agentId) {
          setStickyError(`Message not sent. ${error.value ?? 'Could not reconnect to the sub-agent.'}`);
        }
        return false;
      }
    }
    // The optimistic copy's key doubles as the message's client id, which the server echoes on an error
    // about this message, so that error can find this exact copy.
    const key = `${OPTIMISTIC_SEND_KEY_PREFIX}${++optimisticSendSeq}`;
    try {
      sendWebSocketMessage(focusedConnection, text, key);
    } catch (e) {
      log.error('sendToFocusedChild: send failed', { error: e });
      setStickyError(`Message not sent. ${errorMessage(e)}`);
      return false;
    }
    recordOptimisticSend(text, key);
    return true;
  }

  /**
   * Submit a deferred client-tool result (e.g. a descendant's `AskUserQuestion` answer) over the
   * FOCUSED child's own `/ws/subagent` connection (#246 defect 1) — NOT the root socket, which does
   * not know this toolCallId and would reply `not_found`. Resolves once that SAME connection's
   * `client_tool_result_ack` / `client_tool_result_error` frame arrives, or — if the connection
   * errors/closes first — with a retryable `not_connected` error so a caller's `finally` still runs
   * (#246 defect 2; see `settlePendingSubmissions`).
   */
  async function submitToFocusedChild(
    toolCallId: string,
    result: string,
    isError?: boolean
  ): Promise<ClientToolSubmitOutcome> {
    if (!focusedConnection || focusedConnection.socket.readyState !== WebSocket.OPEN) {
      return { status: 'error', code: 'not_connected', message: 'No active sub-agent connection' };
    }
    const connection = focusedConnection;
    const outcome = await new Promise<ClientToolSubmitOutcome>((resolve) => {
      pendingSubmissions.set(toolCallId, resolve);
      try {
        sendClientToolResult(connection, toolCallId, result, isError);
      } catch (err) {
        pendingSubmissions.delete(toolCallId);
        resolve({
          status: 'error',
          code: 'not_connected',
          message: err instanceof Error ? err.message : 'Failed to send client tool result',
        });
      }
    });
    if (outcome.status === 'acked' && isEarlySettledQuestionResult(toolResults.value.get(toolCallId)?.result)) {
      const next = new Set(locallyAnsweredQuestionIds.value);
      next.add(toolCallId);
      locallyAnsweredQuestionIds.value = next;
    }
    return outcome;
  }

  /** Look up a captured tool result by tool_call_id (for resolving a focused pill). */
  function getResultForToolCall(toolCallId: string | null | undefined): ToolCallResultMessage | null {
    if (!toolCallId) return null;
    return toolResults.value.get(toolCallId) || null;
  }

  // Immediate parent-change invalidation for reactive callers (the panel passes `() => props
  // .parentThreadId`): when the observed parent id changes, refresh (which detects the change and
  // invalidates) without waiting for the next 3s poll. Constant/non-reactive getters (unit tests)
  // never trigger this. `refreshChildren` swallows its own failures, so this is safe fire-and-forget.
  const stopParentWatch = watch(
    () => getParentThreadId(),
    () => {
      void refreshChildren();
    }
  );

  // Auto-cleanup: when the host component/effect-scope unmounts, tear down the poll interval and the
  // focused child's WebSocket so no timers or sockets leak, and advance the epochs so any in-flight
  // focus/refresh becomes a no-op that closes (not adopts) its socket. `failSilently` avoids a dev
  // warning when the composable is invoked outside an active scope (e.g. unit tests calling it
  // directly).
  onScopeDispose(() => {
    stopParentWatch();
    parentGen++;
    stopPolling();
    void unfocusChild();
  }, true);

  return {
    children,
    focusedAgentId,
    focusedDisplayItems,
    isFocusedStreaming,
    error,
    refusedText,
    startPolling,
    stopPolling,
    refreshChildren,
    focusChild,
    unfocusChild,
    sendToFocusedChild,
    submitToFocusedChild,
    getResultForToolCall,
    isQuestionAnswered,
  };
}

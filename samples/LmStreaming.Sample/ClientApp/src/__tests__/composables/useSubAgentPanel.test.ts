import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { effectScope } from 'vue';
import { useSubAgentPanel } from '@/composables/useSubAgentPanel';
import { LIVE_BUFFER_MAX, OPTIMISTIC_SEND_KEY_PREFIX } from '@/composables/useSubAgentPanel';
import { getMergeKey } from '@/composables/messageMergeKey';
// Import the composable's own source text to assert it never couples to useChat.
import panelSource from '@/composables/useSubAgentPanel.ts?raw';
import { MessageType } from '@/types';
import type { SubAgentSummary } from '@/api/subAgentsApi';

// The sub-agent panel is a presentation-only surface: list a conversation's children, focus one to
// view its transcript (persisted history + live stream), send input to it. These tests pin that it
// reuses the shared merge-key/display logic (no duplication) and never couples to useChat.

const subAgentsMocks = vi.hoisted(() => ({
  listSubAgents: vi.fn(),
}));
vi.mock('@/api/subAgentsApi', () => ({
  listSubAgents: subAgentsMocks.listSubAgents,
}));

const wsSubMocks = vi.hoisted(() => ({
  connectSubAgent: vi.fn(),
}));
vi.mock('@/api/subAgentWsClient', () => ({
  connectSubAgent: wsSubMocks.connectSubAgent,
}));

const wsMocks = vi.hoisted(() => ({
  sendWebSocketMessage: vi.fn(),
  closeWebSocketConnection: vi.fn(),
  sendClientToolResult: vi.fn(),
}));
vi.mock('@/api/wsClient', () => ({
  sendWebSocketMessage: wsMocks.sendWebSocketMessage,
  closeWebSocketConnection: wsMocks.closeWebSocketConnection,
  sendClientToolResult: wsMocks.sendClientToolResult,
}));

const convMocks = vi.hoisted(() => ({
  loadConversationMessages: vi.fn(),
}));
vi.mock('@/api/conversationsApi', () => ({
  loadConversationMessages: convMocks.loadConversationMessages,
}));

// Captured connectSubAgent invocations (parent/agent + live callbacks), mirroring useChatResume.
interface Captured {
  parentThreadId: string;
  agentId: string;
  callbacks: {
    onMessage: (m: any) => void;
    onDone: () => void;
    onError: (e: string, code?: string, clientMessageId?: string) => void;
    onClose?: (info: { wasClean: boolean; code: number; reason: string }) => void;
    onClientToolResultAck?: (toolCallId: string, duplicate: boolean) => void;
    onClientToolResultError?: (toolCallId: string | undefined, code: string, message: string) => void;
    onGenerationAbandoned?: (info: { threadId?: string; runId?: string; generationId?: string }) => void;
  };
  connection: { socket: { readyState: number }; connectionId: string; threadId: string; isConnected: boolean };
}

let captured: Captured[];

function summary(agentId: string, overrides: Partial<SubAgentSummary> = {}): SubAgentSummary {
  return {
    agentId,
    name: `Agent ${agentId}`,
    template: 'research',
    task: 'do work',
    status: 'running',
    threadId: `subagent-${agentId}`,
    lastActivityUtc: null,
    ...overrides,
  };
}

beforeEach(() => {
  captured = [];
  subAgentsMocks.listSubAgents.mockReset();
  wsSubMocks.connectSubAgent.mockReset();
  wsMocks.sendWebSocketMessage.mockReset();
  wsMocks.closeWebSocketConnection.mockReset();
  wsMocks.sendClientToolResult.mockReset();
  convMocks.loadConversationMessages.mockReset();

  convMocks.loadConversationMessages.mockResolvedValue([]);
  wsSubMocks.connectSubAgent.mockImplementation(async (parentThreadId: string, agentId: string, _childThreadId: string, callbacks: any) => {
    const connection = {
      socket: { readyState: WebSocket.OPEN },
      connectionId: `sa-${captured.length + 1}`,
      threadId: `subagent-${agentId}`,
      isConnected: true,
    };
    captured.push({ parentThreadId, agentId, callbacks, connection });
    return connection;
  });
});

afterEach(() => {
  vi.useRealTimers();
});

describe('useSubAgentPanel — listing & polling', () => {
  it('refreshChildren populates children from listSubAgents', async () => {
    const kids = [summary('a1'), summary('a2')];
    subAgentsMocks.listSubAgents.mockResolvedValue(kids);

    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();

    expect(subAgentsMocks.listSubAgents).toHaveBeenCalledWith('parent-1');
    expect(panel.children.value).toEqual(kids);
  });

  it('refreshChildren is a no-op when there is no parent thread', async () => {
    const panel = useSubAgentPanel(() => null);
    await panel.refreshChildren();
    expect(subAgentsMocks.listSubAgents).not.toHaveBeenCalled();
  });

  it('startPolling refreshes immediately and every 3s; stopPolling stops it', async () => {
    vi.useFakeTimers();
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);

    const panel = useSubAgentPanel(() => 'parent-1');
    panel.startPolling();

    // Immediate poll on start.
    expect(subAgentsMocks.listSubAgents).toHaveBeenCalledTimes(1);

    vi.advanceTimersByTime(3000);
    expect(subAgentsMocks.listSubAgents).toHaveBeenCalledTimes(2);

    vi.advanceTimersByTime(3000);
    expect(subAgentsMocks.listSubAgents).toHaveBeenCalledTimes(3);

    panel.stopPolling();
    vi.advanceTimersByTime(9000);
    expect(subAgentsMocks.listSubAgents).toHaveBeenCalledTimes(3);
  });
});

// Wire-shape builders (camelCase, as delivered by wsClient.normalizeKeys). Live tool_call /
// tool_call_result / text arrive WITHOUT a runId; only run_assignment carries it.
const GEN = 'gen-child-1';
const RUN = 'run-child-1';

function runAssignment() {
  return { $type: MessageType.RunAssignment, Assignment: { runId: RUN, generationId: GEN, inputIds: [] } };
}
function runCompleted() {
  return { $type: MessageType.RunCompleted, completedRunId: RUN, hasPendingMessages: false };
}
function textUpdate(text: string) {
  return { $type: MessageType.TextUpdate, text, role: 'assistant', generationId: GEN, messageOrderIdx: 0 };
}
function reasoning(text: string) {
  return { $type: MessageType.Reasoning, reasoning: text, visibility: 'Plain', role: 'assistant', generationId: GEN, messageOrderIdx: 1 };
}
function toolCall(id: string) {
  return { $type: MessageType.ToolCall, role: 'assistant', tool_call_id: id, function_name: 'Read', function_args: '{"path":"x"}', generationId: GEN, messageOrderIdx: 2 };
}
function toolResult(id: string, result: string) {
  return { $type: MessageType.ToolCallResult, role: 'tool', tool_call_id: id, result, generationId: GEN, messageOrderIdx: 3 };
}

function assistantText(items: ReturnType<typeof useSubAgentPanel>['focusedDisplayItems']['value']) {
  return items
    .filter((i) => i.type === 'assistant-message')
    .map((i) => (i as { content?: { text?: string } }).content?.text);
}
function toolPills(items: ReturnType<typeof useSubAgentPanel>['focusedDisplayItems']['value'], id: string) {
  return items
    .filter((i) => i.type === 'pill')
    .flatMap((i) => (i as { items: Array<{ tool_calls?: Array<{ tool_call_id?: string }> }> }).items)
    .filter((m) => m.tool_calls?.some((tc) => tc.tool_call_id === id));
}

describe('useSubAgentPanel — focus & transcript', () => {
  async function focusFirst(panel: ReturnType<typeof useSubAgentPanel>, agentId = 'a1') {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary(agentId)]);
    await panel.refreshChildren();
    await panel.focusChild(agentId);
  }

  it('loads persisted history then opens a sub-agent stream; focusedDisplayItems reflects history', async () => {
    convMocks.loadConversationMessages.mockResolvedValue([
      {
        id: 'p-user', threadId: 'subagent-a1', runId: RUN, generationId: GEN, messageOrderIdx: 0,
        timestamp: 1000, messageType: 'text', role: 'user',
        messageJson: JSON.stringify({ $type: MessageType.Text, role: 'user', text: 'go' }),
      },
      {
        id: 'p-asst', threadId: 'subagent-a1', runId: RUN, generationId: GEN, messageOrderIdx: 1,
        timestamp: 1001, messageType: 'text', role: 'assistant',
        messageJson: JSON.stringify({ $type: MessageType.Text, role: 'assistant', text: 'done!' }),
      },
    ]);

    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    expect(convMocks.loadConversationMessages).toHaveBeenCalledWith('subagent-a1');
    expect(wsSubMocks.connectSubAgent).toHaveBeenCalledWith('parent-1', 'a1', 'subagent-a1', expect.any(Object));
    expect(panel.focusedAgentId.value).toBe('a1');
    expect(panel.isFocusedStreaming.value).toBe(true);

    const items = panel.focusedDisplayItems.value;
    expect(items.find((i) => i.type === 'user-message')).toBeTruthy();
    expect(assistantText(items)).toContain('done!');
  });

  it('focusing a second child closes the previous connection first', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1'), summary('a2')]);
    await panel.refreshChildren();

    await panel.focusChild('a1');
    expect(wsSubMocks.connectSubAgent).toHaveBeenCalledTimes(1);
    expect(wsMocks.closeWebSocketConnection).not.toHaveBeenCalled();

    await panel.focusChild('a2');
    // The first connection must be closed before the second opens.
    expect(wsMocks.closeWebSocketConnection).toHaveBeenCalledTimes(1);
    expect(wsMocks.closeWebSocketConnection).toHaveBeenCalledWith(captured[0].connection);
    expect(wsSubMocks.connectSubAgent).toHaveBeenCalledTimes(2);
    expect(panel.focusedAgentId.value).toBe('a2');
  });

  it('builds and merges the full modality bar from the live stream', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    const cb = captured[0].callbacks;
    cb.onMessage(runAssignment());
    cb.onMessage(textUpdate('Hel'));
    cb.onMessage(textUpdate('lo'));
    cb.onMessage(reasoning('thinking hard'));
    cb.onMessage(toolCall('call_1'));
    cb.onMessage(toolResult('call_1', 'file contents'));

    const items = panel.focusedDisplayItems.value;
    expect(assistantText(items)).toContain('Hello');
    // Reasoning renders inside a pill.
    const reasoningItems = items
      .filter((i) => i.type === 'pill')
      .flatMap((i) => (i as { items: Array<{ reasoning?: string }> }).items)
      .filter((m) => m.reasoning === 'thinking hard');
    expect(reasoningItems).toHaveLength(1);
    // Exactly one tool pill for call_1, and its result is captured.
    expect(toolPills(items, 'call_1')).toHaveLength(1);
    expect(panel.getResultForToolCall('call_1')?.result).toBe('file contents');
  });

  it('runId-less live tool call merges with its rehydrated twin (switch-back, no duplicate)', async () => {
    // Persisted history has the UNRESOLVED tool call, stamped with the run's real id.
    convMocks.loadConversationMessages.mockResolvedValue([
      {
        id: 'p-call', threadId: 'subagent-a1', runId: RUN, generationId: GEN, messageOrderIdx: 2,
        timestamp: 1001, messageType: 'tool_call', role: 'assistant',
        messageJson: JSON.stringify(toolCall('call_1')),
      },
    ]);

    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    // One pill after rehydrate, not yet resolved.
    expect(toolPills(panel.focusedDisplayItems.value, 'call_1')).toHaveLength(1);
    expect(panel.getResultForToolCall('call_1')).toBeNull();

    // Live stream replays: assignment (carries runId) → the SAME (runId-less) tool call → its result.
    const cb = captured[0].callbacks;
    cb.onMessage(runAssignment());
    cb.onMessage(toolCall('call_1'));
    cb.onMessage(toolResult('call_1', 'resolved'));

    // The replayed runId-less call must MERGE with the rehydrated twin, not duplicate.
    expect(toolPills(panel.focusedDisplayItems.value, 'call_1')).toHaveLength(1);
    expect(panel.getResultForToolCall('call_1')?.result).toBe('resolved');
  });

  it('multi-turn text stays distinct via the server per-turn generationId', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    const cb = captured[0].callbacks;
    cb.onMessage(runAssignment());
    // Turn 1 uses the run's generationId; turn 2 gets a fresh one (server-minted).
    cb.onMessage({ $type: MessageType.TextUpdate, text: 'turn one', role: 'assistant', generationId: GEN, messageOrderIdx: 0 });
    cb.onMessage({ $type: MessageType.ToolCall, role: 'assistant', tool_call_id: 't', function_name: 'Read', function_args: '{}', generationId: GEN, messageOrderIdx: 1 });
    cb.onMessage({ $type: MessageType.TextUpdate, text: 'turn two', role: 'assistant', generationId: 'gen-child-2', messageOrderIdx: 0 });

    const texts = assistantText(panel.focusedDisplayItems.value);
    expect(texts).toContain('turn one');
    expect(texts).toContain('turn two');
  });

  it('isFocusedStreaming goes false when the stream completes', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);
    expect(panel.isFocusedStreaming.value).toBe(true);

    captured[0].callbacks.onMessage(runAssignment());
    captured[0].callbacks.onMessage(runCompleted());
    captured[0].callbacks.onDone();
    expect(panel.isFocusedStreaming.value).toBe(false);
  });

  it('settles the spinner (not stuck) when the stream reports done BEFORE adoption — completed replay', async () => {
    // A COMPLETED child settles via a done sentinel that arrives DURING focus, before the post-history
    // adoption step: the server's read-only persisted-replay path emits `done` immediately (no live
    // frames), and a shared-provider live-completed child behaves the same. The transcript renders from
    // REST history, and the focused spinner must SETTLE — the adoption step must not re-raise it and
    // leave it stuck (there is no later frame to lower it again).
    convMocks.loadConversationMessages.mockResolvedValue([
      {
        id: 'p-asst', threadId: 'subagent-a1', runId: RUN, generationId: GEN, messageOrderIdx: 0,
        timestamp: 1000, messageType: 'text', role: 'assistant',
        messageJson: JSON.stringify({ $type: MessageType.Text, role: 'assistant', text: 'persisted-answer' }),
      },
    ]);
    // The server delivers `done` immediately on connect (completed child: history is via REST, not the socket).
    wsSubMocks.connectSubAgent.mockImplementation(async (parentThreadId: string, agentId: string, _childThreadId: string, callbacks: any) => {
      const connection = {
        socket: { readyState: WebSocket.OPEN },
        connectionId: `sa-${captured.length + 1}`,
        threadId: `subagent-${agentId}`,
        isConnected: true,
      };
      captured.push({ parentThreadId, agentId, callbacks, connection });
      callbacks.onDone();
      return connection;
    });

    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    expect(panel.focusedAgentId.value).toBe('a1');
    // Transcript renders from persisted REST history…
    expect(assistantText(panel.focusedDisplayItems.value)).toContain('persisted-answer');
    // …and the spinner is settled, not stuck on after adoption.
    expect(panel.isFocusedStreaming.value).toBe(false);
  });
});

describe('useSubAgentPanel — send & unfocus', () => {
  async function focusFirst(panel: ReturnType<typeof useSubAgentPanel>, agentId = 'a1') {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary(agentId)]);
    await panel.refreshChildren();
    await panel.focusChild(agentId);
  }

  it('sendToFocusedChild forwards text over the open connection', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    panel.sendToFocusedChild('hello child');
    expect(wsMocks.sendWebSocketMessage).toHaveBeenCalledWith(captured[0].connection, 'hello child', expect.any(String));
  });

  it('sendToFocusedChild is a no-op with no focused child', () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    panel.sendToFocusedChild('nobody home');
    expect(wsMocks.sendWebSocketMessage).not.toHaveBeenCalled();
  });

  it('unfocusChild closes the connection and clears focused state', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);
    captured[0].callbacks.onMessage(runAssignment());
    captured[0].callbacks.onMessage(textUpdate('hi'));
    expect(panel.focusedDisplayItems.value.length).toBeGreaterThan(0);

    await panel.unfocusChild();

    expect(wsMocks.closeWebSocketConnection).toHaveBeenCalledWith(captured[0].connection);
    expect(panel.focusedAgentId.value).toBeNull();
    expect(panel.focusedDisplayItems.value).toEqual([]);
    expect(panel.isFocusedStreaming.value).toBe(false);
    expect(panel.getResultForToolCall('call_1')).toBeNull();
  });
});

describe('useSubAgentPanel — decoupling', () => {
  it('does not import useChat (no coupling to the parent chat state)', () => {
    // The composable references useChat by name in explanatory comments, but must never import it:
    // it keeps its OWN index/merger/tool-results so focusing a child cannot perturb the parent chat.
    expect(panelSource).not.toMatch(/from\s+['"][^'"]*useChat['"]/);
    expect(panelSource).not.toMatch(/import\(['"][^'"]*useChat['"]\)/);
  });
});

describe('useSubAgentPanel — hardening', () => {
  it('focusChild concurrent-guard: a later focus wins; the stale focus closes its late connection without clobbering state', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1'), summary('a2')]);
    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();

    // a1's connection opens LAZILY (deferred) so a2 can supersede a1 while a1 is still awaiting connect.
    const a1Conn = { socket: { readyState: WebSocket.OPEN }, connectionId: 'sa-a1', threadId: 'subagent-a1', isConnected: true };
    const a2Conn = { socket: { readyState: WebSocket.OPEN }, connectionId: 'sa-a2', threadId: 'subagent-a2', isConnected: true };
    let openA1: (() => void) | undefined;
    wsSubMocks.connectSubAgent.mockImplementation((parentThreadId: string, agentId: string, _childThreadId: string, callbacks: any) => {
      if (agentId === 'a1') {
        return new Promise((resolve) => {
          openA1 = () => {
            captured.push({ parentThreadId, agentId, callbacks, connection: a1Conn });
            resolve(a1Conn);
          };
        });
      }
      captured.push({ parentThreadId, agentId, callbacks, connection: a2Conn });
      return Promise.resolve(a2Conn);
    });

    // Start focusing a1 — it parks awaiting connectSubAgent's deferred promise.
    const p1 = panel.focusChild('a1');
    for (let i = 0; i < 5; i++) await Promise.resolve();
    expect(openA1, 'a1 focus should be parked inside connectSubAgent').toBeTypeOf('function');

    // a2 fully focuses and wins while a1 is still parked.
    await panel.focusChild('a2');
    expect(panel.focusedAgentId.value).toBe('a2');

    // a1's socket finally opens; the superseded focus must CLOSE it and not adopt it.
    openA1!();
    await p1;

    expect(panel.focusedAgentId.value).toBe('a2');
    expect(wsMocks.closeWebSocketConnection).toHaveBeenCalledWith(a1Conn);
    // Sending routes to a2's connection, proving a1's late connection never clobbered focusedConnection.
    panel.sendToFocusedChild('to a2');
    expect(wsMocks.sendWebSocketMessage).toHaveBeenCalledWith(a2Conn, 'to a2', expect.any(String));
  });

  it('focusChild same-agent concurrent-guard: a superseding re-focus of the SAME agent closes the stale connection', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();

    // Two connections for the SAME agent; the first opens lazily so the second can supersede it.
    const firstConn = { socket: { readyState: WebSocket.OPEN }, connectionId: 'sa-a1-1', threadId: 'subagent-a1', isConnected: true };
    const secondConn = { socket: { readyState: WebSocket.OPEN }, connectionId: 'sa-a1-2', threadId: 'subagent-a1', isConnected: true };
    let openFirst: (() => void) | undefined;
    let call = 0;
    wsSubMocks.connectSubAgent.mockImplementation((parentThreadId: string, agentId: string, _childThreadId: string, callbacks: any) => {
      call += 1;
      if (call === 1) {
        return new Promise((resolve) => {
          openFirst = () => {
            captured.push({ parentThreadId, agentId, callbacks, connection: firstConn });
            resolve(firstConn);
          };
        });
      }
      captured.push({ parentThreadId, agentId, callbacks, connection: secondConn });
      return Promise.resolve(secondConn);
    });

    // First focus of a1 parks awaiting connect.
    const p1 = panel.focusChild('a1');
    for (let i = 0; i < 5; i++) await Promise.resolve();
    expect(openFirst, 'first a1 focus should be parked inside connectSubAgent').toBeTypeOf('function');

    // A SECOND focus of the SAME agent supersedes the first via the monotonic token.
    await panel.focusChild('a1');
    expect(panel.focusedAgentId.value).toBe('a1');

    // The first (stale) connection finally opens; it must be CLOSED, not adopted.
    openFirst!();
    await p1;

    expect(wsMocks.closeWebSocketConnection).toHaveBeenCalledWith(firstConn);
    // Sending routes to the SECOND connection, proving the stale one never clobbered focusedConnection.
    panel.sendToFocusedChild('hi');
    expect(wsMocks.sendWebSocketMessage).toHaveBeenCalledWith(secondConn, 'hi', expect.any(String));
  });

  it('onClose (unexpected): stops streaming, resumes once, and a second close is terminal (no loop)', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();

    await panel.focusChild('a1');
    expect(captured).toHaveLength(1);
    expect(panel.isFocusedStreaming.value).toBe(true);

    // An UNEXPECTED (clean) server close — the backpressure-drop path fires neither onDone nor onError.
    captured[0].callbacks.onClose!({ wasClean: true, code: 1000, reason: '' });
    // The spinner must stop immediately (view can't hang).
    expect(panel.isFocusedStreaming.value).toBe(false);

    // One automatic resume: a fresh connection is opened for the same agent.
    for (let i = 0; i < 6; i++) await Promise.resolve();
    expect(captured, 'exactly one resume reconnect').toHaveLength(2);
    expect(captured[1].agentId).toBe('a1');

    // Sends route to the resumed connection, not the dead one.
    panel.sendToFocusedChild('after resume');
    expect(wsMocks.sendWebSocketMessage).toHaveBeenCalledWith(captured[1].connection, 'after resume', expect.any(String));

    // A SECOND unexpected close must NOT loop — resume budget is spent, so it ends terminal.
    wsMocks.sendWebSocketMessage.mockClear();
    captured[1].connection.socket.readyState = WebSocket.CLOSED;
    captured[1].callbacks.onClose!({ wasClean: true, code: 1000, reason: '' });
    expect(panel.isFocusedStreaming.value).toBe(false);
    for (let i = 0; i < 6; i++) await Promise.resolve();
    expect(captured, 'no third reconnect after the one-shot budget is spent').toHaveLength(2);

    // The now-dead socket rejects sends instead of throwing on a closed socket.
    panel.sendToFocusedChild('to dead socket');
    expect(wsMocks.sendWebSocketMessage).not.toHaveBeenCalled();
  });

  it('onClose after an intentional unfocus does not auto-resume', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();

    await panel.focusChild('a1');
    expect(captured).toHaveLength(1);

    await panel.unfocusChild();
    // A late onClose from the socket WE closed must be ignored (no resume).
    captured[0].callbacks.onClose!({ wasClean: true, code: 1000, reason: '' });
    for (let i = 0; i < 6; i++) await Promise.resolve();
    expect(captured, 'an intentional unfocus must not trigger a reconnect').toHaveLength(1);
    expect(panel.focusedAgentId.value).toBeNull();
  });

  it('onScopeDispose stops polling and unfocuses the child when the host scope is disposed', async () => {
    vi.useFakeTimers();
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);

    const scope = effectScope();
    let panel!: ReturnType<typeof useSubAgentPanel>;
    scope.run(() => {
      panel = useSubAgentPanel(() => 'parent-1');
    });

    panel.startPolling();
    expect(subAgentsMocks.listSubAgents).toHaveBeenCalledTimes(1);

    await panel.refreshChildren();
    await panel.focusChild('a1');
    expect(panel.focusedAgentId.value).toBe('a1');

    // Disposing the host scope must tear down the interval AND the focused child connection.
    scope.stop();

    expect(wsMocks.closeWebSocketConnection).toHaveBeenCalledWith(captured[0].connection);
    expect(panel.focusedAgentId.value).toBeNull();

    const callsBefore = subAgentsMocks.listSubAgents.mock.calls.length;
    vi.advanceTimersByTime(9000);
    expect(subAgentsMocks.listSubAgents).toHaveBeenCalledTimes(callsBefore);
  });
});

describe('useSubAgentPanel — lifecycle invalidation & handoff (PR #209)', () => {
  // Finding #2 — conversation isolation: switching the parent conversation must invalidate any
  // focused child (close its socket, clear the transcript) before the NEW parent's list is applied,
  // and a late list response for a superseded parent must be dropped.
  it('parent change invalidates the focused child: closes the old socket, clears focus, loads the new list', async () => {
    let parent = 'parent-A';
    subAgentsMocks.listSubAgents.mockImplementation(async (p: string) =>
      p === 'parent-A' ? [summary('a1')] : [summary('b1')]);

    const panel = useSubAgentPanel(() => parent);
    await panel.refreshChildren();
    await panel.focusChild('a1');
    expect(panel.focusedAgentId.value).toBe('a1');
    expect(captured).toHaveLength(1);

    // User switches the main conversation to parent B, then a poll refreshes.
    parent = 'parent-B';
    await panel.refreshChildren();

    expect(wsMocks.closeWebSocketConnection).toHaveBeenCalledWith(captured[0].connection);
    expect(panel.focusedAgentId.value).toBeNull();
    expect(panel.focusedDisplayItems.value).toEqual([]);
    expect(panel.children.value).toEqual([summary('b1')]);
  });

  it('discards a late list response for a superseded parent (#2)', async () => {
    let parent = 'parent-A';
    let resolveA: (() => void) | undefined;
    subAgentsMocks.listSubAgents.mockImplementation((p: string) => {
      if (p === 'parent-A') {
        return new Promise<SubAgentSummary[]>((r) => {
          resolveA = () => r([summary('a-late')]);
        });
      }
      return Promise.resolve([summary('b1')]);
    });

    const panel = useSubAgentPanel(() => parent);
    // Kick off an in-flight refresh for A (parked inside listSubAgents).
    const pA = panel.refreshChildren();
    // Switch to B and refresh: invalidates (advances the parent epoch) and loads B.
    parent = 'parent-B';
    await panel.refreshChildren();
    expect(panel.children.value).toEqual([summary('b1')]);

    // The late A response resolves AFTER B was applied → it must be discarded.
    resolveA!();
    await pA;
    expect(panel.children.value).toEqual([summary('b1')]);
  });

  // Finding #3 — async lifecycle race: an unfocus (Back/unmount) during a pending focus must
  // supersede it so the late socket is closed, never adopted.
  it('a pending focus superseded by unfocus closes its late socket instead of adopting it (#3)', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    let resolveHistory: (() => void) | undefined;
    convMocks.loadConversationMessages.mockImplementation(
      () => new Promise((r) => { resolveHistory = () => r([]); })
    );

    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();

    // Focus parks mid history-load (the socket is already opened by the connect-first handoff).
    const p = panel.focusChild('a1');
    for (let i = 0; i < 5; i++) await Promise.resolve();
    expect(captured).toHaveLength(1);

    // Unfocus (Back/unmount) supersedes the pending focus.
    await panel.unfocusChild();

    // History finally resolves; the superseded focus must CLOSE the socket, not adopt it.
    resolveHistory!();
    await p;

    expect(wsMocks.closeWebSocketConnection).toHaveBeenCalledWith(captured[0].connection);
    expect(panel.focusedAgentId.value).toBeNull();
    panel.sendToFocusedChild('nope');
    expect(wsMocks.sendWebSocketMessage).not.toHaveBeenCalled();
  });

  // Finding #8 — failure handling: HTTP/connect failures must be caught (no unhandled rejection),
  // surface an error, and leave no half-focused child.
  it('surfaces an error and does not throw when listSubAgents rejects; a later poll recovers (#8)', async () => {
    subAgentsMocks.listSubAgents.mockRejectedValueOnce(new Error('boom'));
    const panel = useSubAgentPanel(() => 'parent-1');
    await expect(panel.refreshChildren()).resolves.toBeUndefined();
    expect(panel.error.value).toBeTruthy();

    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    await panel.refreshChildren();
    expect(panel.error.value).toBeNull();
    expect(panel.children.value).toEqual([summary('a1')]);
  });

  it('clears focus state and surfaces an error when history load fails, closing the opened socket (#8)', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    convMocks.loadConversationMessages.mockRejectedValueOnce(new Error('load fail'));
    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();
    await panel.focusChild('a1');

    expect(panel.focusedAgentId.value).toBeNull();
    expect(panel.isFocusedStreaming.value).toBe(false);
    expect(panel.error.value).toBeTruthy();
    expect(wsMocks.closeWebSocketConnection).toHaveBeenCalledWith(captured[0].connection);
  });

  it('clears focus state and surfaces an error when the connect fails (#8)', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    wsSubMocks.connectSubAgent.mockRejectedValueOnce(new Error('connect fail'));
    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();
    await panel.focusChild('a1');

    expect(panel.focusedAgentId.value).toBeNull();
    expect(panel.isFocusedStreaming.value).toBe(false);
    expect(panel.error.value).toBeTruthy();
  });

  // Finding #7 — live/history handoff: open the subscription FIRST, then load history, then merge
  // buffered live messages on top so nothing emitted in the gap is lost or duplicated.
  it('opens the live subscription BEFORE loading history (#7 handoff order)', async () => {
    const order: string[] = [];
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    convMocks.loadConversationMessages.mockImplementation(async () => {
      order.push('history');
      return [];
    });
    wsSubMocks.connectSubAgent.mockImplementation(
      async (parentThreadId: string, agentId: string, _childThreadId: string, callbacks: any) => {
        order.push('connect');
        const connection = {
          socket: { readyState: WebSocket.OPEN },
          connectionId: `sa-${captured.length + 1}`,
          threadId: `subagent-${agentId}`,
          isConnected: true,
        };
        captured.push({ parentThreadId, agentId, callbacks, connection });
        return connection;
      }
    );

    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();
    await panel.focusChild('a1');

    expect(order).toEqual(['connect', 'history']);
    expect(panel.focusedAgentId.value).toBe('a1');
    expect(panel.isFocusedStreaming.value).toBe(true);
  });

  it('buffers a live message that arrives during history load and applies it exactly once (#7)', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    let resolveHistory: (() => void) | undefined;
    convMocks.loadConversationMessages.mockImplementation(
      () =>
        new Promise((r) => {
          resolveHistory = () =>
            r([
              {
                id: 'p-call', threadId: 'subagent-a1', runId: RUN, generationId: GEN, messageOrderIdx: 2,
                timestamp: 1001, messageType: 'tool_call', role: 'assistant',
                messageJson: JSON.stringify(toolCall('call_1')),
              },
            ]);
        })
    );

    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();

    const p = panel.focusChild('a1');
    // Socket is open (connect-first); history is still pending → a live tool call arrives in the gap.
    for (let i = 0; i < 5; i++) await Promise.resolve();
    expect(captured).toHaveLength(1);
    captured[0].callbacks.onMessage(runAssignment());
    captured[0].callbacks.onMessage(toolCall('call_1'));
    captured[0].callbacks.onMessage(toolResult('call_1', 'resolved'));

    // History resolves with the SAME tool call persisted (twin, real runId).
    resolveHistory!();
    await p;

    // The gap message is present exactly once (merged with its rehydrated twin), and resolved.
    expect(toolPills(panel.focusedDisplayItems.value, 'call_1')).toHaveLength(1);
    expect(panel.getResultForToolCall('call_1')?.result).toBe('resolved');
  });
});

describe('useSubAgentPanel — re-review hardening (PR #209 findings A/B/C)', () => {
  function persistedToolCall(id: string) {
    return {
      id: `p-${id}`, threadId: 'subagent-a1', runId: RUN, generationId: GEN, messageOrderIdx: 2,
      timestamp: 1001, messageType: 'tool_call', role: 'assistant',
      messageJson: JSON.stringify(toolCall(id)),
    };
  }

  // FINDING A — a terminal socket close DURING the pending history-load await must not let the focus
  // adopt the now-dead connection. The dangerous case is the SECOND (terminal) close: the one-shot
  // auto-resume budget is already spent, so onClose does NOT bump focusSeq — the plain focus-token
  // guard still matches and (pre-fix) the focus would adopt a CLOSED socket, freezing the spinner.
  it('does not adopt a connection that closed terminally during history load (budget spent) (#A)', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    // First focus loads instantly; the resume focus parks on a deferred history load.
    let resolveResumeHistory: (() => void) | undefined;
    let historyCall = 0;
    convMocks.loadConversationMessages.mockImplementation(() => {
      historyCall += 1;
      if (historyCall === 1) return Promise.resolve([]);
      return new Promise((r) => { resolveResumeHistory = () => r([]); });
    });

    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();
    await panel.focusChild('a1');
    expect(captured).toHaveLength(1);
    expect(panel.isFocusedStreaming.value).toBe(true);

    // First unexpected close: spends the one-shot resume → opens a SECOND connection (captured[1]),
    // which parks on the deferred history load with its socket open.
    captured[0].callbacks.onClose!({ wasClean: true, code: 1000, reason: '' });
    for (let i = 0; i < 8; i++) await Promise.resolve();
    expect(captured).toHaveLength(2);

    // The resume connection now closes TERMINALLY while its history is still loading. Budget is spent,
    // so no third resume fires and focusSeq is NOT advanced.
    captured[1].connection.socket.readyState = WebSocket.CLOSED;
    captured[1].callbacks.onClose!({ wasClean: true, code: 1000, reason: '' });
    expect(panel.isFocusedStreaming.value).toBe(false);

    // History finally resolves for the resume focus. The dead socket must NOT be adopted.
    resolveResumeHistory!();
    for (let i = 0; i < 8; i++) await Promise.resolve();

    // No third reconnect, spinner stays off, and sends never route to the dead socket.
    expect(captured, 'no extra resume after the budget is spent').toHaveLength(2);
    expect(panel.isFocusedStreaming.value).toBe(false);
    wsMocks.sendWebSocketMessage.mockClear();
    panel.sendToFocusedChild('to dead socket');
    expect(wsMocks.sendWebSocketMessage).not.toHaveBeenCalled();
  });

  // FINDING B — the subscribe-first live buffer must be bounded. When it overflows while history is
  // still loading, the composable abandons the buffered-merge and reloads history AFTER the connection
  // is established, so a message that arrived in the gap (and is persisted) is reconciled — appearing
  // exactly once — instead of being lost or growing the buffer without bound.
  it('bounds the live buffer and reloads history on overflow so a gap message appears exactly once (#B)', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    let resolveFirstHistory: (() => void) | undefined;
    let historyCall = 0;
    convMocks.loadConversationMessages.mockImplementation(() => {
      historyCall += 1;
      // First load parks (buffering window); the reconcile reload returns the persisted gap message.
      if (historyCall === 1) return new Promise((r) => { resolveFirstHistory = () => r([]); });
      return Promise.resolve([persistedToolCall('call_1')]);
    });

    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();

    const p = panel.focusChild('a1');
    for (let i = 0; i < 5; i++) await Promise.resolve();
    expect(captured).toHaveLength(1);

    const cb = captured[0].callbacks;
    cb.onMessage(runAssignment());
    // Overflow the bounded buffer while history is still loading.
    for (let i = 0; i < LIVE_BUFFER_MAX + 5; i++) {
      cb.onMessage(textUpdate(`chunk-${i}`));
    }
    // The gap tool call also arrives live; it is dropped by the overflow but is persisted server-side.
    cb.onMessage(toolCall('call_1'));

    resolveFirstHistory!();
    await p;

    // A reconcile reload happened (2 history loads total) and the gap message appears exactly once.
    expect(convMocks.loadConversationMessages).toHaveBeenCalledTimes(2);
    expect(toolPills(panel.focusedDisplayItems.value, 'call_1')).toHaveLength(1);
    expect(panel.isFocusedStreaming.value).toBe(true);
  });

  it('does not reload history when the live buffer stays within bounds (#B)', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    let resolveHistory: (() => void) | undefined;
    convMocks.loadConversationMessages.mockImplementation(
      () => new Promise((r) => { resolveHistory = () => r([]); })
    );

    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();

    const p = panel.focusChild('a1');
    for (let i = 0; i < 5; i++) await Promise.resolve();
    const cb = captured[0].callbacks;
    cb.onMessage(runAssignment());
    // Well under the bound — no reload should be triggered.
    cb.onMessage(textUpdate('just a little'));

    resolveHistory!();
    await p;

    expect(convMocks.loadConversationMessages).toHaveBeenCalledTimes(1);
    expect(assistantText(panel.focusedDisplayItems.value)).toContain('just a little');
  });

  // FINDING C — a stream error (relay_failed / subagent_unavailable / other) must be copied into the
  // public `error` ref so the panel's error banner surfaces feedback, while streaming stops.
  it('surfaces a relay_failed stream error in the public error ref and stops streaming (#C)', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();
    await panel.focusChild('a1');
    expect(panel.isFocusedStreaming.value).toBe(true);
    expect(panel.error.value).toBeNull();

    // wsClient turns a {"$type":"error","code":"relay_failed",...} frame into onError(message).
    captured[0].callbacks.onError("Failed to relay the message to sub-agent 'a1'. Please retry.");

    expect(panel.isFocusedStreaming.value).toBe(false);
    expect(panel.error.value).toBeTruthy();
    expect(panel.error.value).toContain('relay');
  });

  it('surfaces a subagent_unavailable stream error in the public error ref (#C)', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();
    await panel.focusChild('a1');

    captured[0].callbacks.onError("Sub-agent 'a1' is not available.");

    expect(panel.isFocusedStreaming.value).toBe(false);
    expect(panel.error.value).toContain('not available');
  });

  it('a stale focus stream error does not clobber a newer focus (#C generation-guard)', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1'), summary('a2')]);
    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();

    await panel.focusChild('a1');
    const staleCb = captured[0].callbacks;
    await panel.focusChild('a2');
    expect(panel.error.value).toBeNull();

    // A late error from the superseded a1 focus must be ignored.
    staleCb.onError("Failed to relay the message to sub-agent 'a1'. Please retry.");
    expect(panel.error.value).toBeNull();
    expect(panel.isFocusedStreaming.value).toBe(true);
  });
});

describe('useSubAgentPanel — round-3 hardening (PR #209 findings #1/#4/#5)', () => {
  function persistedToolCall(id: string) {
    return {
      id: `p-${id}`, threadId: 'subagent-a1', runId: RUN, generationId: GEN, messageOrderIdx: 2,
      timestamp: 1001, messageType: 'tool_call', role: 'assistant',
      messageJson: JSON.stringify(toolCall(id)),
    };
  }

  // #5 — auto-resume must fire ONLY for a recoverable backpressure drop: a CLEAN close with NO
  // application error seen during this focus. A terminal application error (structured code) or an
  // abnormal close must NOT auto-resume (else an unavailable child is retried and the error cleared).
  it('does not auto-resume after a terminal application error, even on a clean close (#5)', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();
    await panel.focusChild('a1');
    expect(captured).toHaveLength(1);

    // A structured terminal error (wsClient forwards the code) surfaces and stops streaming.
    captured[0].callbacks.onError("Sub-agent 'a1' is not available.", 'subagent_unavailable');
    expect(panel.error.value).toContain('not available');
    expect(panel.isFocusedStreaming.value).toBe(false);

    // The following CLEAN close must NOT auto-resume the unavailable child, and must keep the error.
    captured[0].callbacks.onClose!({ wasClean: true, code: 1000, reason: '' });
    for (let i = 0; i < 8; i++) await Promise.resolve();
    expect(captured, 'no auto-resume after a terminal error').toHaveLength(1);
    expect(panel.error.value).toContain('not available');
    expect(panel.isFocusedStreaming.value).toBe(false);
  });

  it('auto-resumes once on a CLEAN close with no error (backpressure recovery preserved) (#5)', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();
    await panel.focusChild('a1');
    expect(captured).toHaveLength(1);

    captured[0].callbacks.onClose!({ wasClean: true, code: 1000, reason: '' });
    for (let i = 0; i < 8; i++) await Promise.resolve();
    expect(captured, 'a clean close with no error resumes once').toHaveLength(2);
    expect(captured[1].agentId).toBe('a1');
  });

  it('does not auto-resume on an abnormal (unclean) close (#5)', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();
    await panel.focusChild('a1');
    expect(captured).toHaveLength(1);

    // An abnormal close (e.g. 1006) is not a recoverable backpressure drop → no auto-resume.
    captured[0].callbacks.onClose!({ wasClean: false, code: 1006, reason: 'abnormal' });
    expect(panel.isFocusedStreaming.value).toBe(false);
    for (let i = 0; i < 8; i++) await Promise.resolve();
    expect(captured, 'an abnormal close must not resume').toHaveLength(1);
  });

  // #4 — with subscribe-first, the freshly-connected socket must be registered as the focused
  // connection IMMEDIATELY (before the non-abortable history load), so an unfocus/teardown can close
  // it. Otherwise a parked history load leaks the provisional socket.
  it('unfocus closes the provisional socket while history is parked; a late resolve does not adopt it (#4)', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    let resolveHistory: (() => void) | undefined;
    convMocks.loadConversationMessages.mockImplementation(
      () => new Promise((r) => { resolveHistory = () => r([]); })
    );

    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();

    const p = panel.focusChild('a1');
    for (let i = 0; i < 5; i++) await Promise.resolve();
    expect(captured).toHaveLength(1); // connect resolved; socket is provisionally owned, history parked

    // Unfocus MUST close the provisional socket right now (not leak it until history resolves).
    await panel.unfocusChild();
    expect(wsMocks.closeWebSocketConnection).toHaveBeenCalledWith(captured[0].connection);
    const closesAfterUnfocus = wsMocks.closeWebSocketConnection.mock.calls.length;

    // The parked history finally resolves; the superseded focus must not adopt/reopen — and must not
    // double-close the socket the teardown already closed.
    resolveHistory!();
    await p;
    expect(wsMocks.closeWebSocketConnection.mock.calls.length, 'no double-close').toBe(closesAfterUnfocus);
    expect(panel.focusedAgentId.value).toBeNull();
    panel.sendToFocusedChild('nope');
    expect(wsMocks.sendWebSocketMessage).not.toHaveBeenCalled();
  });

  // #1 — the overflow recovery must (a) preserve the active run identity independently of the content
  // buffer (run_assignment kept even when the buffer is cleared) and (b) drain a FRESH bounded buffer
  // of frames that arrived during reconciliation, so nothing is silently dropped into a gap.
  it('overflow reconciliation preserves run identity and drains the fresh buffer without loss (#1)', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    let resolveFirstHistory: (() => void) | undefined;
    let historyCall = 0;
    convMocks.loadConversationMessages.mockImplementation(() => {
      historyCall += 1;
      // First load parks (buffering/overflow window); the reconcile reload returns the persisted twin.
      if (historyCall === 1) return new Promise((r) => { resolveFirstHistory = () => r([]); });
      return Promise.resolve([persistedToolCall('call_1')]);
    });

    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();

    const p = panel.focusChild('a1');
    for (let i = 0; i < 5; i++) await Promise.resolve();
    expect(captured).toHaveLength(1);

    const cb = captured[0].callbacks;
    // run_assignment carries the real runId; it must survive the overflow buffer clear.
    cb.onMessage(runAssignment());
    // Overflow the bounded buffer while history is still loading (the original buffer is abandoned).
    for (let i = 0; i < LIVE_BUFFER_MAX + 5; i++) {
      cb.onMessage(textUpdate(`chunk-${i}`));
    }
    // Two runId-less gap frames arrive AFTER overflow (fresh buffer): call_1 HAS a persisted twin,
    // call_2 has NONE. Both must appear exactly once, keyed to the preserved runId.
    cb.onMessage(toolCall('call_1'));
    cb.onMessage(toolCall('call_2'));

    resolveFirstHistory!();
    await p;

    // A reconcile reload happened (2 loads). call_1 merged with its persisted twin (run identity
    // preserved → keyed to RUN, not 'default'); call_2 (no twin) was drained, not lost.
    expect(convMocks.loadConversationMessages).toHaveBeenCalledTimes(2);
    expect(toolPills(panel.focusedDisplayItems.value, 'call_1')).toHaveLength(1);
    expect(toolPills(panel.focusedDisplayItems.value, 'call_2')).toHaveLength(1);
    expect(panel.isFocusedStreaming.value).toBe(true);
  });
});

describe('useSubAgentPanel — child transcript parity for provider-side frames (#307)', () => {
  // Wire shapes for the provider-side (server-tool / citation) frames. Live copies arrive WITHOUT a
  // runId, exactly like tool_call / text; only run_assignment carries it.
  function serverToolUse(id: string, name = 'web_search') {
    return { $type: MessageType.ServerToolUse, role: 'assistant', tool_use_id: id, tool_name: name, input: { query: 'q' }, generationId: GEN, messageOrderIdx: 2 };
  }
  function serverToolResult(id: string, result: string) {
    return { $type: MessageType.ServerToolResult, role: 'tool', tool_use_id: id, tool_name: 'web_search', result, generationId: GEN, messageOrderIdx: 3 };
  }
  function textWithCitations(text: string) {
    return { $type: MessageType.TextWithCitations, role: 'assistant', text, citations: [{ url: 'https://ex.com', title: 'Example' }], generationId: GEN, messageOrderIdx: 4 };
  }

  async function focusFirst(panel: ReturnType<typeof useSubAgentPanel>, agentId = 'a1') {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary(agentId)]);
    await panel.refreshChildren();
    await panel.focusChild(agentId);
  }

  it('renders LIVE server_tool_use/server_tool_result/text_with_citations at parity (grouped, resolved)', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    const cb = captured[0].callbacks;
    cb.onMessage(runAssignment());
    cb.onMessage(serverToolUse('st_1'));
    cb.onMessage(serverToolResult('st_1', 'search hits'));
    cb.onMessage(textWithCitations('the answer'));

    const items = panel.focusedDisplayItems.value;
    // server_tool_use groups into the tool pill exactly like a local tool call.
    expect(toolPills(items, 'st_1')).toHaveLength(1);
    // server_tool_result resolves against its tool id.
    expect(panel.getResultForToolCall('st_1')?.result).toBe('search hits');
    // text_with_citations renders as the answer bubble with an appended Sources list.
    const texts = assistantText(items).join('\n');
    expect(texts).toContain('the answer');
    expect(texts).toContain('[Example](https://ex.com)');
  });

  it('rehydrates PERSISTED server_tool_use/server_tool_result/text_with_citations at parity (exactly once, resolved)', async () => {
    convMocks.loadConversationMessages.mockResolvedValue([
      {
        id: 'p-stuse', threadId: 'subagent-a1', runId: RUN, generationId: GEN, messageOrderIdx: 2,
        timestamp: 1002, messageType: 'server_tool_use', role: 'assistant',
        messageJson: JSON.stringify(serverToolUse('st_9')),
      },
      {
        id: 'p-stres', threadId: 'subagent-a1', runId: RUN, generationId: GEN, messageOrderIdx: 3,
        timestamp: 1003, messageType: 'server_tool_result', role: 'tool',
        messageJson: JSON.stringify(serverToolResult('st_9', 'persisted hits')),
      },
      {
        id: 'p-cit', threadId: 'subagent-a1', runId: RUN, generationId: GEN, messageOrderIdx: 4,
        timestamp: 1004, messageType: 'text_with_citations', role: 'assistant',
        messageJson: JSON.stringify(textWithCitations('persisted answer')),
      },
    ]);

    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    const items = panel.focusedDisplayItems.value;
    expect(toolPills(items, 'st_9')).toHaveLength(1);
    expect(panel.getResultForToolCall('st_9')?.result).toBe('persisted hits');
    const texts = assistantText(items).join('\n');
    expect(texts).toContain('persisted answer');
    expect(texts).toContain('[Example](https://ex.com)');
  });

  it('a LIVE provider-side frame merges with its REHYDRATED twin without duplicating', async () => {
    // Persisted server_tool_use stamped with the run's real id (unresolved).
    convMocks.loadConversationMessages.mockResolvedValue([
      {
        id: 'p-stuse', threadId: 'subagent-a1', runId: RUN, generationId: GEN, messageOrderIdx: 2,
        timestamp: 1002, messageType: 'server_tool_use', role: 'assistant',
        messageJson: JSON.stringify(serverToolUse('st_1')),
      },
    ]);

    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);
    expect(toolPills(panel.focusedDisplayItems.value, 'st_1')).toHaveLength(1);
    expect(panel.getResultForToolCall('st_1')).toBeNull();

    // Live replay: assignment (runId) → same runId-less server_tool_use → its result.
    const cb = captured[0].callbacks;
    cb.onMessage(runAssignment());
    cb.onMessage(serverToolUse('st_1'));
    cb.onMessage(serverToolResult('st_1', 'resolved'));

    expect(toolPills(panel.focusedDisplayItems.value, 'st_1')).toHaveLength(1);
    expect(panel.getResultForToolCall('st_1')?.result).toBe('resolved');
  });
});

describe('useSubAgentPanel — inbound agent-to-agent messages (#244)', () => {
  // An AgentMessage carries role 'user' on the wire (that is how the receiving LLM reads it), so the
  // panel has to recognise the TYPE before it branches on role — otherwise a peer agent's question
  // renders as though the human had typed it into the child's transcript.
  function agentMessage(messageId: string, body: string, overrides: Record<string, unknown> = {}) {
    return {
      $type: MessageType.Agent,
      role: 'user',
      text: `<agent_message from="Researcher">${body}</agent_message>`,
      message_id: messageId,
      agent_message_type: 'Question',
      from_agent_id: 'agent-7',
      from_name: 'Researcher',
      body,
      generationId: GEN,
      messageOrderIdx: 5,
      ...overrides,
    };
  }

  function notifications(items: ReturnType<typeof useSubAgentPanel>['focusedDisplayItems']['value']) {
    return items
      .filter((i) => i.type === 'notification')
      .map((i) => (i as { notification: { notifyKind: string; label?: string | null; detail?: string | null; agentMessageType?: string | null } }).notification);
  }

  /** The persisted row a live agent message is written to disk as (role 'user', as the backend stores it). */
  function persistedAgentMessage(rowId: string, messageId: string, body: string) {
    return {
      id: rowId, threadId: 'subagent-a1', runId: RUN, generationId: GEN, messageOrderIdx: 5,
      timestamp: 1005, messageType: 'agent', role: 'user',
      messageJson: JSON.stringify(agentMessage(messageId, body)),
    };
  }

  async function focusFirst(panel: ReturnType<typeof useSubAgentPanel>, agentId = 'a1') {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary(agentId)]);
    await panel.refreshChildren();
    await panel.focusChild(agentId);
  }

  it('renders a LIVE inbound agent message as its own pill, never as a user bubble', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    const cb = captured[0].callbacks;
    cb.onMessage(runAssignment());
    cb.onMessage(agentMessage('am-1', 'What did you find?'));

    const items = panel.focusedDisplayItems.value;
    expect(items.filter((i) => i.type === 'user-message')).toHaveLength(0);
    expect(notifications(items)).toEqual([
      expect.objectContaining({
        notifyKind: 'agent-message',
        label: 'Researcher',
        detail: 'What did you find?',
        agentMessageType: 'Question',
      }),
    ]);
  });

  it('a persisted twin of the same agent message dedups; a different message_id does not', async () => {
    // History holds the already-persisted copy of am-1 (stamped with the run's real id).
    convMocks.loadConversationMessages.mockResolvedValue([
      persistedAgentMessage('p-am-1', 'am-1', 'What did you find?'),
    ]);

    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);
    expect(notifications(panel.focusedDisplayItems.value)).toHaveLength(1);

    // The live replay delivers the SAME message (runId-less, as everything but run_assignment is).
    // Its message_id keys it onto the rehydrated twin instead of adding a second pill.
    const cb = captured[0].callbacks;
    cb.onMessage(runAssignment());
    cb.onMessage(agentMessage('am-1', 'What did you find?'));
    expect(notifications(panel.focusedDisplayItems.value)).toHaveLength(1);

    // A distinct message at the SAME run/generation/order — two agents can speak into one turn — is a
    // separate pill, proving the dedup keys on message_id rather than collapsing every agent message.
    cb.onMessage(agentMessage('am-2', 'Anything else?', { from_name: 'Reviewer' }));
    const labels = notifications(panel.focusedDisplayItems.value).map((n) => n.label);
    expect(labels).toEqual(['Researcher', 'Reviewer']);
    expect(panel.focusedDisplayItems.value.filter((i) => i.type === 'user-message')).toHaveLength(0);
  });
});

describe('useSubAgentPanel — ordered polling (#148)', () => {
  it('applies only the LATEST of two overlapping same-parent refreshes (older late response ignored)', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');

    let resolveFirst!: (v: SubAgentSummary[]) => void;
    let resolveSecond!: (v: SubAgentSummary[]) => void;
    const first = new Promise<SubAgentSummary[]>((r) => { resolveFirst = r; });
    const second = new Promise<SubAgentSummary[]>((r) => { resolveSecond = r; });
    subAgentsMocks.listSubAgents.mockReturnValueOnce(first).mockReturnValueOnce(second);

    const p1 = panel.refreshChildren();
    const p2 = panel.refreshChildren();

    // The NEWER (second) request resolves first with the fresh list.
    resolveSecond([summary('fresh')]);
    await p2;
    expect(panel.children.value.map((c) => c.agentId)).toEqual(['fresh']);

    // The OLDER (first) request resolves LATER with a stale list — it must be discarded.
    resolveFirst([summary('stale')]);
    await p1;
    expect(panel.children.value.map((c) => c.agentId)).toEqual(['fresh']);
  });

  it('a stale error from an older overlapping refresh does not overwrite a newer success', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');

    let rejectFirst!: (e: unknown) => void;
    let resolveSecond!: (v: SubAgentSummary[]) => void;
    const first = new Promise<SubAgentSummary[]>((_, rej) => { rejectFirst = rej; });
    const second = new Promise<SubAgentSummary[]>((r) => { resolveSecond = r; });
    subAgentsMocks.listSubAgents.mockReturnValueOnce(first).mockReturnValueOnce(second);

    const p1 = panel.refreshChildren();
    const p2 = panel.refreshChildren();

    resolveSecond([summary('ok')]);
    await p2;
    expect(panel.error.value).toBeNull();
    expect(panel.children.value.map((c) => c.agentId)).toEqual(['ok']);

    // Older request rejects AFTER the newer success — the stale error must not surface.
    rejectFirst(new Error('boom'));
    await p1;
    expect(panel.error.value).toBeNull();
    expect(panel.children.value.map((c) => c.agentId)).toEqual(['ok']);
  });
});

// The deep-link a Revobot review posts on a PR points at a FINISHED conversation: its parent loop is
// long gone from the agent pool, so every child's live stream reports subagent_unavailable and closes.
// The transcript a human judge reads is entirely persisted — losing it with the dead socket makes the
// link useless. These pin that a dead live half never discards the loaded history.
describe('useSubAgentPanel — focusing a child of a FINISHED conversation (deep-link)', () => {
  function persistedText(id: string, role: 'user' | 'assistant', text: string, idx: number) {
    return {
      id, threadId: 'subagent-a1', runId: RUN, generationId: GEN, messageOrderIdx: idx,
      timestamp: 1000 + idx, messageType: 'text', role,
      messageJson: JSON.stringify({ $type: MessageType.Text, role, text }),
    };
  }
  const history = [persistedText('p-user', 'user', 'go', 0), persistedText('p-asst', 'assistant', 'done!', 1)];

  it('renders the persisted transcript when the live stream dies during the history load', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1', { status: 'stopped' })]);
    let resolveHistory: (() => void) | undefined;
    convMocks.loadConversationMessages.mockImplementation(
      () => new Promise((r) => { resolveHistory = () => r(history); })
    );

    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();

    const p = panel.focusChild('a1');
    for (let i = 0; i < 5; i++) await Promise.resolve();
    expect(captured).toHaveLength(1);

    // The parent is gone: the relay reports the child unavailable and closes. Terminal, so no resume.
    captured[0].callbacks.onError('Sub-agent is not available.', 'subagent_unavailable');
    captured[0].connection.socket.readyState = WebSocket.CLOSED;
    captured[0].callbacks.onClose!({ wasClean: true, code: 1000, reason: '' });

    resolveHistory!();
    await p;

    // The dead socket is not adopted — but the transcript IS rendered underneath the error banner.
    expect(captured, 'terminal error must not auto-resume').toHaveLength(1);
    expect(panel.isFocusedStreaming.value).toBe(false);
    expect(panel.error.value).toContain('not available');
    const items = panel.focusedDisplayItems.value;
    expect(items.find((i) => i.type === 'user-message')).toBeTruthy();
    expect(assistantText(items)).toContain('done!');
  });

  it('renders the persisted transcript when the resume socket closes with the budget spent', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1', { status: 'stopped' })]);
    let resolveResumeHistory: (() => void) | undefined;
    let historyCall = 0;
    convMocks.loadConversationMessages.mockImplementation(() => {
      historyCall += 1;
      if (historyCall === 1) return Promise.resolve([]);
      return new Promise((r) => { resolveResumeHistory = () => r(history); });
    });

    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();
    await panel.focusChild('a1');

    // First clean close spends the one-shot resume; the resume parks on its history load.
    captured[0].callbacks.onClose!({ wasClean: true, code: 1000, reason: '' });
    for (let i = 0; i < 8; i++) await Promise.resolve();
    expect(captured).toHaveLength(2);

    // The resume socket dies too — budget spent, so this focus is where the transcript must land.
    captured[1].connection.socket.readyState = WebSocket.CLOSED;
    captured[1].callbacks.onClose!({ wasClean: true, code: 1000, reason: '' });
    resolveResumeHistory!();
    for (let i = 0; i < 8; i++) await Promise.resolve();

    expect(captured, 'no third resume after the budget is spent').toHaveLength(2);
    expect(panel.isFocusedStreaming.value).toBe(false);
    expect(assistantText(panel.focusedDisplayItems.value)).toContain('done!');
  });

  it('renders the reconcile reload when the socket dies during overflow reconciliation', async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1', { status: 'stopped' })]);
    let resolveFirst: (() => void) | undefined;
    let resolveReconcile: (() => void) | undefined;
    let historyCall = 0;
    convMocks.loadConversationMessages.mockImplementation(() => {
      historyCall += 1;
      if (historyCall === 1) return new Promise((r) => { resolveFirst = () => r([]); });
      return new Promise((r) => { resolveReconcile = () => r(history); });
    });

    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();

    const p = panel.focusChild('a1');
    for (let i = 0; i < 5; i++) await Promise.resolve();
    const cb = captured[0].callbacks;
    cb.onMessage(runAssignment());
    // Overflow while history loads so the focus enters the reconcile-reload loop.
    for (let i = 0; i < LIVE_BUFFER_MAX + 5; i++) cb.onMessage(textUpdate(`chunk-${i}`));

    resolveFirst!();
    for (let i = 0; i < 8; i++) await Promise.resolve();
    expect(convMocks.loadConversationMessages).toHaveBeenCalledTimes(2);

    // The socket dies while the reconcile reload is in flight; that reload is a strictly newer
    // snapshot than what is on screen, so it must still be rendered.
    captured[0].connection.socket.readyState = WebSocket.CLOSED;
    cb.onClose!({ wasClean: false, code: 1006, reason: 'parent gone' });
    resolveReconcile!();
    await p;

    expect(panel.isFocusedStreaming.value).toBe(false);
    expect(assistantText(panel.focusedDisplayItems.value)).toContain('done!');
  });
});

// #246 defect 1: a descendant's AskUserQuestion must submit over the FOCUSED child's own connection
// (`/ws/subagent`), not the root socket — the root's SUBMIT_CLIENT_TOOL_RESULT does not know about
// this toolCallId and the server replies `not_found`. `submitToFocusedChild` sends
// `{ $type: 'client_tool_result', ... }` on the CHILD connection and resolves once that SAME
// connection's `client_tool_result_ack` / `client_tool_result_error` frame arrives.
describe('useSubAgentPanel — submitToFocusedChild (#246 defect 1: descendant-scoped submit)', () => {
  async function focusFirst(panel: ReturnType<typeof useSubAgentPanel>, agentId = 'a1') {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary(agentId)]);
    await panel.refreshChildren();
    await panel.focusChild(agentId);
  }

  it('sends the frame on the focused child connection and resolves acked/duplicate:false on a "resolved" ack', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    const outcomePromise = panel.submitToFocusedChild('call-1', '{"answers":[]}', false);
    expect(wsMocks.sendClientToolResult).toHaveBeenCalledWith(captured[0].connection, 'call-1', '{"answers":[]}', false);

    captured[0].callbacks.onClientToolResultAck!('call-1', false);
    const outcome = await outcomePromise;
    expect(outcome).toEqual({ status: 'acked', duplicate: false });
  });

  it('resolves acked/duplicate:true on a "duplicate" ack', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    const outcomePromise = panel.submitToFocusedChild('call-1', '{"answers":[]}');
    captured[0].callbacks.onClientToolResultAck!('call-1', true);

    const outcome = await outcomePromise;
    expect(outcome).toEqual({ status: 'acked', duplicate: true });
  });

  it('resolves an error outcome when the child connection rejects with client_tool_result_error', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    const outcomePromise = panel.submitToFocusedChild('call-1', 'boom', true);
    captured[0].callbacks.onClientToolResultError!('call-1', 'conflict', 'Already answered');

    const outcome = await outcomePromise;
    expect(outcome).toEqual({ status: 'error', code: 'conflict', message: 'Already answered' });
  });

  it('never reaches the root connection — it uses the child socket only', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    const outcomePromise = panel.submitToFocusedChild('call-1', '{"answers":[]}');
    // The ONLY WebSocket send-path exercised for a submit is sendClientToolResult on the child's own
    // connection object — asserting the exact connection instance pins the fix (a root-scoped submit
    // would never call this mock at all, since useSubAgentPanel never imports useChat).
    expect(wsMocks.sendClientToolResult.mock.calls[0][0]).toBe(captured[0].connection);
    captured[0].callbacks.onClientToolResultAck!('call-1', false);
    await outcomePromise;
  });

  it('resolves not_connected immediately when there is no focused child', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    const outcome = await panel.submitToFocusedChild('call-1', '{"answers":[]}');
    expect(outcome).toEqual({ status: 'error', code: 'not_connected', message: expect.any(String) });
    expect(wsMocks.sendClientToolResult).not.toHaveBeenCalled();
  });
});

// #246 defect 2: a pending submitToFocusedChild() promise must settle (retryable) if the child's
// connection errors or closes before an ack arrives — otherwise QuestionRich's `finally` never runs
// and the UI stays locked forever (a resolver leak). Both onError and onClose must settle it.
describe('useSubAgentPanel — submitToFocusedChild settles on ws error/close before ack (#246 defect 2)', () => {
  async function focusFirst(panel: ReturnType<typeof useSubAgentPanel>, agentId = 'a1') {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary(agentId)]);
    await panel.refreshChildren();
    await panel.focusChild(agentId);
  }

  it('settles a pending submission as a retryable error when the connection errors before ack', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    const outcomePromise = panel.submitToFocusedChild('call-1', '{"answers":[]}');
    expect(wsMocks.sendClientToolResult).toHaveBeenCalledTimes(1);

    // The socket errors before any client_tool_result_ack/error frame arrives.
    captured[0].callbacks.onError('WebSocket connection error');

    const outcome = await outcomePromise;
    expect(outcome.status).toBe('error');
    expect((outcome as { code: string }).code).toBe('not_connected');
  });

  it('settles a pending submission as a retryable error when the connection closes before ack', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    const outcomePromise = panel.submitToFocusedChild('call-1', '{"answers":[]}');
    expect(wsMocks.sendClientToolResult).toHaveBeenCalledTimes(1);

    // A clean close (e.g. server-initiated backpressure drop) with no ack ever sent.
    captured[0].callbacks.onClose!({ wasClean: true, code: 1000, reason: '' });

    const outcome = await outcomePromise;
    expect(outcome.status).toBe('error');
    expect((outcome as { code: string }).code).toBe('not_connected');
  });

  it('does not leak a resolver: a settled-then-late ack for the same toolCallId is ignored, not double-resolved', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    const outcomePromise = panel.submitToFocusedChild('call-1', '{"answers":[]}');
    captured[0].callbacks.onClose!({ wasClean: false, code: 1006, reason: 'dropped' });
    const outcome = await outcomePromise;
    expect(outcome).toEqual({ status: 'error', code: 'not_connected', message: expect.any(String) });

    // A late ack for the same id (already settled) must not throw or resolve a second time.
    expect(() => captured[0].callbacks.onClientToolResultAck!('call-1', false)).not.toThrow();
  });

  // A store-behind refusal (#1038) is about one text reply; the socket stays open, so a tool answer in
  // flight on it still gets its own ack. Settling it as not_connected would show a false retryable error.
  it('a store-behind refusal of a text reply leaves a pending submission to its own ack', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    const outcomePromise = panel.submitToFocusedChild('call-1', '{"answers":[]}');
    expect(await panel.sendToFocusedChild('hello')).toBe(true);
    captured[0].callbacks.onError(
      'The conversation store is not saving; the message was not sent.',
      'transcript_store_unresponsive',
      wsMocks.sendWebSocketMessage.mock.calls[0][2] as string,
    );
    captured[0].callbacks.onClientToolResultAck!('call-1', false);

    expect(await outcomePromise, 'the first settle wins, so this is only acked if the refusal left it').toEqual({
      status: 'acked',
      duplicate: false,
    });
  });

  it('settling on close/error does not affect a DIFFERENT still-pending toolCallId', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    const p1 = panel.submitToFocusedChild('call-1', 'first');
    captured[0].callbacks.onError('boom');
    const outcome1 = await p1;
    expect(outcome1).toEqual({ status: 'error', code: 'not_connected', message: expect.any(String) });

    // A fresh submission after the connection recovered (a NEW focus/connection) still resolves
    // normally via its own ack — settling never leaves the panel permanently unable to submit.
    await panel.unfocusChild();
    await focusFirst(panel, 'a1');
    const p2 = panel.submitToFocusedChild('call-2', 'second');
    captured[captured.length - 1].callbacks.onClientToolResultAck!('call-2', false);
    const outcome2 = await p2;
    expect(outcome2).toEqual({ status: 'acked', duplicate: false });
  });
});

// `generation_abandoned` on the FOCUSED CHILD's stream: the child's provider stream was cut
// mid-reply, its loop threw that generation away, and it is retrying the SAME turn under a NEW
// generation id on the SAME, still-open socket (this is NOT a disconnect; the child's run never
// stopped). The parent chat handles this (`useChat.handleGenerationAbandoned`); until this was wired
// the focused panel — which keeps its OWN index and merger — silently swallowed the frame, so the
// abandoned generation's half-written block stayed in the child transcript forever and the retry
// rendered as a SECOND block beside it.
//
// The contract is narrow on purpose: drop exactly the abandoned generation's UNFINALIZED blocks.
// Anything already delivered whole is canonical and stays, whichever generation produced it.
describe("useSubAgentPanel — generation_abandoned retires the focused child's abandoned partial", () => {
  const CHILD_RUN = 'run-child-1';

  const textUpdateFor = (gen: string, text: string, moi = 0) => ({
    $type: MessageType.TextUpdate, text, role: 'assistant',
    runId: CHILD_RUN, generationId: gen, messageOrderIdx: moi,
  });
  const finalTextFor = (gen: string, text: string, moi = 0) => ({
    $type: MessageType.Text, text, role: 'assistant',
    runId: CHILD_RUN, generationId: gen, messageOrderIdx: moi,
  });

  const textsOf = (panel: ReturnType<typeof useSubAgentPanel>) =>
    panel.focusedDisplayItems.value
      .filter((i) => i.type === 'assistant-message')
      .map((i) => (i as { content: { text?: string } }).content.text ?? '');

  async function focusOne() {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();
    await panel.focusChild('a1');
    expect(captured).toHaveLength(1);
    return panel;
  }

  // The user-visible symptom in one shot, with NO intermediate assertions to short-circuit it.
  // Unwired, this reports the truncated gen-A partial AND the gen-B retry side by side.
  it('renders the retried answer as ONE assistant block, not two', async () => {
    const panel = await focusOne();
    const cb = captured[0].callbacks;

    cb.onMessage(textUpdateFor('gen-A', 'The retried '));
    cb.onMessage(textUpdateFor('gen-A', 'answer is cut o'));
    cb.onGenerationAbandoned?.({ threadId: 'subagent-a1', runId: CHILD_RUN, generationId: 'gen-A' });
    cb.onMessage(finalTextFor('gen-B', 'The retried answer is cut off no longer.'));

    expect(textsOf(panel), 'the abandoned partial must not survive beside its retry').toEqual([
      'The retried answer is cut off no longer.',
    ]);
  });

  it('removes the abandoned partial, keeps finalized blocks, and stays idempotent on a repeat', async () => {
    const panel = await focusOne();
    const cb = captured[0].callbacks;

    // An EARLIER generation of this same child run already produced a whole, finalized answer.
    cb.onMessage(finalTextFor('gen-EARLIER', 'Earlier finished answer.', 0));

    // Generation A then streams a reply that is about to be cut off mid-sentence.
    cb.onMessage(textUpdateFor('gen-A', 'The retried ', 1));
    cb.onMessage(textUpdateFor('gen-A', 'answer is cut o', 1));
    expect(textsOf(panel), 'the in-flight partial renders while gen-A is alive').toEqual([
      'Earlier finished answer.',
      'The retried answer is cut o',
    ]);

    // Optional-call on purpose: an unwired callback makes this a silent no-op, and the assertions
    // below are what catch it.
    cb.onGenerationAbandoned?.({ threadId: 'subagent-a1', runId: CHILD_RUN, generationId: 'gen-A' });

    expect(textsOf(panel), 'the abandoned partial is gone; the finalized block stays').toEqual([
      'Earlier finished answer.',
    ]);

    cb.onMessage(finalTextFor('gen-B', 'The retried answer is cut off no longer.', 1));
    expect(
      textsOf(panel),
      'exactly ONE block for the retried content, beside the preserved finalized one',
    ).toEqual(['Earlier finished answer.', 'The retried answer is cut off no longer.']);

    // Replay/duplicate delivery of the same control frame must change nothing.
    const before = textsOf(panel);
    cb.onGenerationAbandoned?.({ threadId: 'subagent-a1', runId: CHILD_RUN, generationId: 'gen-A' });
    expect(textsOf(panel), 'a replayed abandon frame is idempotent').toEqual(before);
  });

  // Pins the `status === 'active'` half of the predicate SEPARATELY from the generationId half.
  // Dropping EVERY block of the abandoned generation would delete content the server already
  // delivered whole under that same generation — e.g. text finalized before the cut.
  it('keeps a FINALIZED block of the abandoned generation itself', async () => {
    const panel = await focusOne();
    const cb = captured[0].callbacks;

    cb.onMessage(finalTextFor('gen-A', 'Finalized under gen-A.', 0));
    cb.onMessage(textUpdateFor('gen-A', 'Unfinished under gen-A', 1));
    expect(textsOf(panel)).toEqual(['Finalized under gen-A.', 'Unfinished under gen-A']);

    cb.onGenerationAbandoned?.({ threadId: 'subagent-a1', runId: CHILD_RUN, generationId: 'gen-A' });

    expect(
      textsOf(panel),
      'only the unfinalized block of gen-A is dropped; its finalized block is canonical',
    ).toEqual(['Finalized under gen-A.']);
  });

  // Pins `merger.finalize(generationId)` — the panel's accumulators are keyed `${genId}::t${turnSeq}`,
  // so clearing them requires passing the abandoned id. Omitting the call (or calling the no-arg
  // `finalize()`, which clears only the 'default' key) leaves gen-A's accumulated prefix alive, and a
  // stray in-flight delta that lands after the abandon resurrects the whole truncated answer.
  it('clears the merger accumulator for the abandoned generation', async () => {
    const panel = await focusOne();
    const cb = captured[0].callbacks;

    cb.onMessage(textUpdateFor('gen-A', 'stale prefix that must not come back: '));
    cb.onGenerationAbandoned?.({ threadId: 'subagent-a1', runId: CHILD_RUN, generationId: 'gen-A' });
    expect(textsOf(panel), 'partial dropped').toEqual([]);

    // A delta already in flight when the abandon was published still arrives.
    cb.onMessage(textUpdateFor('gen-A', 'stray'));

    expect(
      textsOf(panel),
      'the stray delta starts a fresh accumulation instead of re-growing the retired prefix',
    ).toEqual(['stray']);
  });

  // Unique to the focused panel (the parent chat has no such window): frames arriving while history
  // is loading are BUFFERED, unapplied. Retiring only the index would let the post-history drain
  // re-create the partial the abandon just threw away.
  it("invalidates the abandoned generation's deltas still waiting in the pre-history live buffer", async () => {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    let resolveHistory: (() => void) | undefined;
    convMocks.loadConversationMessages.mockImplementation(
      () => new Promise((r) => { resolveHistory = () => r([]); })
    );

    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();

    // Focus parks mid history-load; the socket is already open (connect-first handoff), so live
    // frames land in the buffer rather than the index.
    const p = panel.focusChild('a1');
    for (let i = 0; i < 5; i++) await Promise.resolve();
    expect(captured).toHaveLength(1);
    const cb = captured[0].callbacks;

    cb.onMessage(textUpdateFor('gen-A', 'buffered partial that was thrown away'));
    cb.onGenerationAbandoned?.({ threadId: 'subagent-a1', runId: CHILD_RUN, generationId: 'gen-A' });
    cb.onMessage(finalTextFor('gen-B', 'The retried answer.'));

    resolveHistory!();
    await p;

    expect(textsOf(panel), 'the buffer drain must not resurrect the retired partial').toEqual([
      'The retried answer.',
    ]);
  });
});

/**
 * BUG 7 (first half): a reply typed into a sub-agent tab used to vanish. `sendToFocusedChild` wrote
 * it to the socket and recorded nothing, and unlike the parent chat there is no pending queue and no
 * `run_assignment` activation to bring it back — so the user saw their own message only after a
 * refocus reloaded the child's persisted history.
 */
describe('useSubAgentPanel — the user own reply to a child (BUG 7)', () => {
  async function focusFirst(panel: ReturnType<typeof useSubAgentPanel>, agentId = 'a1') {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary(agentId)]);
    await panel.refreshChildren();
    await panel.focusChild(agentId);
  }

  const userBubbles = (panel: ReturnType<typeof useSubAgentPanel>) =>
    panel.focusedDisplayItems.value
      .filter((i) => i.type === 'user-message')
      .map((i) => (i as { content?: { text?: string } }).content?.text);

  const persistedReply = (text: string) => ({
    id: 'p-reply', threadId: 'subagent-a1', runId: 'run-child-2', generationId: 'gen-child-2',
    messageOrderIdx: 0, timestamp: 2000, messageType: 'text', role: 'user',
    messageJson: JSON.stringify({ $type: MessageType.Text, role: 'user', text }),
  });

  it('shows the reply in the child transcript as soon as it goes out', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    panel.sendToFocusedChild('please use the other file');

    expect(wsMocks.sendWebSocketMessage).toHaveBeenCalledWith(captured[0].connection, 'please use the other file', expect.any(String));
    expect(userBubbles(panel)).toEqual(['please use the other file']);
  });

  it('records nothing when there is no open connection to send on', () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    panel.sendToFocusedChild('nobody home');
    expect(panel.focusedDisplayItems.value).toEqual([]);
  });

  it('keeps the reply after the child answers it', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);

    panel.sendToFocusedChild('please use the other file');
    captured[0].callbacks.onMessage(runAssignment());
    captured[0].callbacks.onMessage(textUpdate('on it'));

    expect(userBubbles(panel)).toEqual(['please use the other file']);
    expect(assistantText(panel.focusedDisplayItems.value)).toContain('on it');
  });

  it('does not duplicate the reply when the AUTO-RESUME refocus reloads it from history', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);
    panel.sendToFocusedChild('please use the other file');
    expect(userBubbles(panel)).toEqual(['please use the other file']);

    // A clean close is the backpressure-drop case: the panel refocuses ITSELF once, and by then the
    // child has persisted the reply. The optimistic copy and its twin must not both render.
    convMocks.loadConversationMessages.mockResolvedValue([persistedReply('please use the other file')]);
    captured[0].callbacks.onClose!({ wasClean: true, code: 1000, reason: '' });
    await vi.waitFor(() => expect(captured.length).toBe(2));
    await vi.waitFor(() => expect(userBubbles(panel).length).toBe(1));

    expect(userBubbles(panel)).toEqual(['please use the other file']);
  });

  it('does not duplicate the reply when a user-initiated refocus reloads it from history', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusFirst(panel);
    panel.sendToFocusedChild('please use the other file');

    convMocks.loadConversationMessages.mockResolvedValue([persistedReply('please use the other file')]);
    await panel.focusChild('a1');

    expect(userBubbles(panel)).toEqual(['please use the other file']);
  });

  it('does not duplicate the reply when an overflow reconcile reloads it from history', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    await panel.refreshChildren();

    // Park the history load so the send lands mid-focus, then overflow the live buffer so the focus
    // reconciles by RELOADING history — the one path that rehydrates without a `resetFocusState`.
    let releaseHistory: (rows: unknown[]) => void = () => {};
    convMocks.loadConversationMessages.mockImplementationOnce(
      () => new Promise((resolve) => { releaseHistory = resolve as (rows: unknown[]) => void; })
    );
    convMocks.loadConversationMessages.mockResolvedValue([persistedReply('please use the other file')]);

    const focusing = panel.focusChild('a1');
    await vi.waitFor(() => expect(captured.length).toBe(1));
    panel.sendToFocusedChild('please use the other file');
    for (let i = 0; i <= LIVE_BUFFER_MAX; i++) captured[0].callbacks.onMessage(textUpdate(`delta ${i}`));
    releaseHistory([]);
    await focusing;

    expect(userBubbles(panel)).toEqual(['please use the other file']);
  });

  it('keys the optimistic reply outside everything getMergeKey can mint', () => {
    const everyKind = [
      { $type: MessageType.Text, role: 'user', text: 'x' },
      { $type: MessageType.TextUpdate, role: 'assistant', text: 'x' },
      { $type: MessageType.Reasoning, role: 'assistant', reasoning: 'x' },
      { $type: MessageType.ReasoningUpdate, role: 'assistant', reasoning: 'x' },
      { $type: MessageType.ToolsCall, role: 'assistant', tool_calls: [{ tool_call_id: OPTIMISTIC_SEND_KEY_PREFIX }] },
      { $type: MessageType.ToolsCallUpdate, role: 'assistant', tool_calls: [] },
      { $type: MessageType.ToolCall, role: 'assistant', tool_call_id: OPTIMISTIC_SEND_KEY_PREFIX },
      { $type: MessageType.ToolCallUpdate, role: 'assistant', tool_call_id: OPTIMISTIC_SEND_KEY_PREFIX },
      { $type: MessageType.Notify, role: 'assistant', notify_kind: 'x' },
      { $type: MessageType.Agent, role: 'assistant', message_id: OPTIMISTIC_SEND_KEY_PREFIX },
      { $type: MessageType.CompactionCheckpoint, role: 'assistant', checkpoint_id: OPTIMISTIC_SEND_KEY_PREFIX },
      { $type: 'something_unmapped', role: 'assistant' },
    ];

    for (const msg of everyKind) {
      // Hostile identity: every field the key is built from is set to the optimistic prefix, so what
      // is under test is the LEADING merge-kind segment, not the absence of a collision by luck.
      // `getMergeKey` always leads with one of its eight kind names, and none of them is 'local'.
      const hostile = {
        ...msg,
        runId: OPTIMISTIC_SEND_KEY_PREFIX,
        generationId: OPTIMISTIC_SEND_KEY_PREFIX,
        messageOrderIdx: 1,
      } as never;
      expect(getMergeKey(hostile, 1).startsWith(OPTIMISTIC_SEND_KEY_PREFIX)).toBe(false);
    }
  });
});

/**
 * #868: an open tab's socket dies when its parent conversation idle-unloads (abnormal close, no
 * auto-resume). The next follow-up used to vanish. A send now re-focuses the child once - which
 * reconnects and rebuilds the parent - and sends; nothing reconnects before the user sends, or idle
 * unload would be undone at once.
 */
describe('useSubAgentPanel — a send after the tab socket died (#868)', () => {
  async function focusThenDrop(panel: ReturnType<typeof useSubAgentPanel>) {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1', { status: 'completed' })]);
    await panel.refreshChildren();
    await panel.focusChild('a1');
    captured[0].callbacks.onError('WebSocket closed unexpectedly: Unknown reason');
    captured[0].callbacks.onClose!({ wasClean: false, code: 1006, reason: '' });
    for (let i = 0; i < 8; i++) await Promise.resolve();
  }

  /**
   * Makes the next connect fail the way a browser socket does: `onerror` (an error callback, then the
   * rejection), and in a LATER task the `onclose` of the socket that never opened, which reports an
   * abnormal close. Resolves once that trailing close has been delivered.
   */
  function failNextConnectLikeABrowser(): Promise<void> {
    let closed!: () => void;
    const trailingClose = new Promise<void>((resolve) => (closed = resolve));
    wsSubMocks.connectSubAgent.mockImplementationOnce(
      async (_parent: string, _agent: string, _thread: string, callbacks: Captured['callbacks']) => {
        callbacks.onError('WebSocket connection error');
        setTimeout(() => {
          callbacks.onError('WebSocket closed unexpectedly: Unknown reason');
          callbacks.onClose!({ wasClean: false, code: 1006, reason: '' });
          closed();
        }, 0);
        throw new Error('WebSocket connection error');
      }
    );
    return trailingClose;
  }

  const userBubbles = (panel: ReturnType<typeof useSubAgentPanel>) =>
    panel.focusedDisplayItems.value
      .filter((i) => i.type === 'user-message')
      .map((i) => (i as { content?: { text?: string } }).content?.text);

  it('reconnects the focused child on the next send, sends on the new socket, and clears the stale error', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusThenDrop(panel);
    expect(captured, 'nothing reconnects until the user sends').toHaveLength(1);
    expect(panel.error.value).toContain('closed unexpectedly');

    const sent = await panel.sendToFocusedChild('follow-up');

    expect(captured).toHaveLength(2);
    expect(captured[1].agentId).toBe('a1');
    expect(wsMocks.sendWebSocketMessage).toHaveBeenCalledTimes(1);
    expect(wsMocks.sendWebSocketMessage).toHaveBeenCalledWith(captured[1].connection, 'follow-up', expect.any(String));
    expect(panel.error.value).toBeNull();
    expect(sent).toBe(true);
  });

  it('reports the message as not sent, with the reason, when the reconnect fails', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusThenDrop(panel);
    const trailingClose = failNextConnectLikeABrowser();

    const sent = await panel.sendToFocusedChild('follow-up');
    await trailingClose;

    expect(wsMocks.sendWebSocketMessage).not.toHaveBeenCalled();
    expect(panel.error.value, 'the failed socket closing afterwards must not replace it').toContain('not sent');
    expect(panel.error.value).toContain('WebSocket connection error');
    expect(sent).toBe(false);
  });

  it('keeps the child focused after a failed send, so the next send tries once more and delivers', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusThenDrop(panel);
    const trailingClose = failNextConnectLikeABrowser();
    expect(await panel.sendToFocusedChild('follow-up')).toBe(false);
    await trailingClose;
    expect(panel.focusedAgentId.value, 'the composer stays usable for a retry').toBe('a1');
    expect(captured, 'no reconnect of its own after the failure').toHaveLength(1);

    expect(await panel.sendToFocusedChild('follow-up')).toBe(true);

    expect(captured).toHaveLength(2);
    expect(wsMocks.sendWebSocketMessage).toHaveBeenCalledWith(captured[1].connection, 'follow-up', expect.any(String));
    expect(panel.error.value).toBeNull();
  });

  it('does not bring the child back into focus when the user left it during the failed attempt', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusThenDrop(panel);
    wsSubMocks.connectSubAgent.mockImplementationOnce(async () => {
      await panel.unfocusChild();
      throw new Error('WebSocket connection error');
    });

    expect(await panel.sendToFocusedChild('follow-up')).toBe(false);

    expect(panel.focusedAgentId.value).toBeNull();
  });

  it('leaves the not-sent error off another child the user moved to during the failed attempt', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusThenDrop(panel);
    subAgentsMocks.listSubAgents.mockResolvedValue([
      summary('a1', { status: 'completed' }),
      summary('a2', { status: 'completed' }),
    ]);
    await panel.refreshChildren();
    wsSubMocks.connectSubAgent.mockImplementationOnce(async () => {
      await panel.focusChild('a2');
      throw new Error('WebSocket connection error');
    });

    expect(await panel.sendToFocusedChild('follow-up')).toBe(false);

    expect(panel.focusedAgentId.value).toBe('a2');
    expect(panel.error.value, "a1's failed send is not a2's error").toBeNull();
  });

  it("does not send on another conversation's child with the same id when the user switched during the reconnect", async () => {
    let parent = 'parent-A';
    const panel = useSubAgentPanel(() => parent);
    await focusThenDrop(panel);
    let finishHistory!: (messages: unknown[]) => void;
    convMocks.loadConversationMessages.mockImplementationOnce(
      () => new Promise((resolve) => (finishHistory = resolve))
    );

    const sending = panel.sendToFocusedChild('meant for A');
    for (let i = 0; i < 8; i++) await Promise.resolve();
    expect(captured, "A's reconnect is waiting on its history").toHaveLength(2);

    // Conversation B also has a child called a1, and it takes focus with an open socket.
    parent = 'parent-B';
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1', { status: 'completed' })]);
    await panel.refreshChildren();
    await panel.focusChild('a1');
    expect(captured[2].parentThreadId).toBe('parent-B');
    finishHistory([]);

    expect(await sending).toBe(false);
    expect(wsMocks.sendWebSocketMessage, "A's text must not reach B's child").not.toHaveBeenCalled();
    expect(panel.focusedAgentId.value).toBe('a1');
    expect(panel.error.value, "A's failed send is not B's error").toBeNull();
  });

  it('keeps the not-sent error through a sub-agent list refresh', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusThenDrop(panel);
    const trailingClose = failNextConnectLikeABrowser();
    expect(await panel.sendToFocusedChild('follow-up')).toBe(false);
    await trailingClose;

    await panel.refreshChildren();

    expect(panel.error.value).toContain('not sent');
  });

  it('shows a read_only refusal until the next user action, and hands back the refused text', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1', { status: 'completed' })]);
    await panel.refreshChildren();
    await panel.focusChild('a1');
    expect(await panel.sendToFocusedChild('hello')).toBe(true);
    expect(userBubbles(panel)).toEqual(['hello']);

    captured[0].callbacks.onError("Sub-agent 'a1' is read-only here; the message was not sent.", 'read_only');

    expect(panel.error.value).toContain('read-only');
    expect(userBubbles(panel), 'the refused reply must not look delivered').toEqual([]);
    expect(panel.refusedText.value).toBe('hello');

    await panel.refreshChildren();
    expect(panel.error.value, 'a list refresh does not clear it').toContain('read-only');

    await panel.focusChild('a1');
    expect(panel.error.value, 'selecting the tab again clears it').toBeNull();
  });
});

describe('useSubAgentPanel — an error that names the reply it is about', () => {
  const relayFailed = "Failed to relay the message to sub-agent 'a1'. Please retry.";

  async function focusRunningChild(panel: ReturnType<typeof useSubAgentPanel>) {
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1')]);
    await panel.refreshChildren();
    await panel.focusChild('a1');
  }

  /** The client message id each send carried, in send order. */
  const sentIds = () => wsMocks.sendWebSocketMessage.mock.calls.map((call: unknown[]) => call[2] as string);

  const userBubbles = (panel: ReturnType<typeof useSubAgentPanel>) =>
    panel.focusedDisplayItems.value
      .filter((i) => i.type === 'user-message')
      .map((i) => (i as { content?: { text?: string } }).content?.text);

  it('a relay_failed naming the second of two replies takes back that reply only', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusRunningChild(panel);
    expect(await panel.sendToFocusedChild('first')).toBe(true);
    expect(await panel.sendToFocusedChild('second')).toBe(true);
    const [firstId, secondId] = sentIds();
    expect(firstId, 'each reply carries its own id').not.toBe(secondId);

    captured[0].callbacks.onError(relayFailed, 'relay_failed', secondId);

    expect(userBubbles(panel), 'the delivered first reply stays').toEqual(['first']);
    expect(panel.refusedText.value, 'the failed reply goes back to the composer').toBe('second');
    expect(panel.error.value).toContain('not sent');
    await panel.refreshChildren();
    expect(panel.error.value, 'a list refresh does not clear it').toContain('not sent');
  });

  it.each([
    ['no id (an older server)', undefined],
    ['an id this tab does not hold', 'local-user-999'],
  ])('a relay_failed with %s takes nothing back', async (_label, clientMessageId) => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusRunningChild(panel);
    expect(await panel.sendToFocusedChild('hello')).toBe(true);

    captured[0].callbacks.onError(relayFailed, 'relay_failed', clientMessageId);

    expect(userBubbles(panel), 'no reply is guessed at').toEqual(['hello']);
    expect(panel.refusedText.value).toBeNull();
    expect(panel.error.value).toContain('relay');
    expect(panel.isFocusedStreaming.value, 'handled as before').toBe(false);
  });

  it('after a relay_failed the tab stays live: a resend goes out on the same socket and a clean close resumes', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusRunningChild(panel);
    expect(await panel.sendToFocusedChild('hello')).toBe(true);

    captured[0].callbacks.onError(relayFailed, 'relay_failed', sentIds()[0]);
    expect(panel.isFocusedStreaming.value, "the child's own stream goes on").toBe(true);

    expect(await panel.sendToFocusedChild('hello')).toBe(true);
    expect(wsMocks.sendWebSocketMessage.mock.calls[1][0], 'the resend uses the same socket').toBe(captured[0].connection);
    expect(userBubbles(panel)).toEqual(['hello']);
    expect(panel.error.value, 'the resend clears the error').toBeNull();

    // A relay_failed is not a terminal error, so a later backpressure (clean) close still resumes.
    captured[0].callbacks.onClose!({ wasClean: true, code: 1000, reason: '' });
    for (let i = 0; i < 8; i++) await Promise.resolve();
    expect(captured, 'the tab reconnected once').toHaveLength(2);
  });

  it('a store-behind refusal takes back only the reply it names and leaves the tab streaming (#1038)', async () => {
    const storeBehind = "The conversation store is not saving; the message was not sent.";
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusRunningChild(panel);
    expect(await panel.sendToFocusedChild('first')).toBe(true);
    expect(await panel.sendToFocusedChild('second')).toBe(true);

    captured[0].callbacks.onError(storeBehind, 'transcript_store_unresponsive', sentIds()[0]);

    expect(userBubbles(panel), 'the refused reply leaves; the other stays').toEqual(['second']);
    expect(panel.refusedText.value, 'the refused reply goes back to the composer').toBe('first');
    expect(panel.error.value).toBe(storeBehind);
    expect(panel.isFocusedStreaming.value, "the child's own run goes on").toBe(true);

    // Not terminal: a later backpressure (clean) close still resumes the tab.
    captured[0].callbacks.onClose!({ wasClean: true, code: 1000, reason: '' });
    for (let i = 0; i < 8; i++) await Promise.resolve();
    expect(captured, 'the tab reconnected once').toHaveLength(2);
  });

  it('a store-behind refusal that names no held reply takes nothing back', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusRunningChild(panel);
    expect(await panel.sendToFocusedChild('hello')).toBe(true);

    captured[0].callbacks.onError('The conversation store is not saving.', 'transcript_store_unresponsive', undefined);

    expect(userBubbles(panel), 'no reply is guessed at').toEqual(['hello']);
    expect(panel.refusedText.value).toBeNull();
    expect(panel.error.value).toContain('not saving');
    expect(panel.isFocusedStreaming.value).toBe(true);
  });

  it('a read_only naming the second of two replies takes back that reply, not the oldest', async () => {
    const panel = useSubAgentPanel(() => 'parent-1');
    await focusRunningChild(panel);
    expect(await panel.sendToFocusedChild('first')).toBe(true);
    expect(await panel.sendToFocusedChild('second')).toBe(true);

    captured[0].callbacks.onError("Sub-agent 'a1' is read-only here; the message was not sent.", 'read_only', sentIds()[1]);

    expect(userBubbles(panel)).toEqual(['first']);
    expect(panel.refusedText.value).toBe('second');
    expect(panel.error.value).toContain('read-only');
  });
});

describe('useSubAgentPanel — transcript_settled reloads a focus loaded before its last row landed (#1033)', () => {
  // A child's run was reported complete while a row it issued was still on its way to the store. A focus
  // opened in between loaded the transcript without that row, and no live frame carries it again, so the
  // notice that the row landed is the panel's cue to read the transcript back.
  function row(id: string, idx: number, role: 'user' | 'assistant', text: string) {
    return {
      id, threadId: 'subagent-a1', runId: RUN, generationId: GEN, messageOrderIdx: idx,
      timestamp: 1000 + idx, messageType: 'text', role,
      messageJson: JSON.stringify({ $type: MessageType.Text, role, text }),
    };
  }

  async function focusWithHistory(...loads: ReturnType<typeof row>[][]) {
    for (const load of loads) convMocks.loadConversationMessages.mockResolvedValueOnce(load);
    subAgentsMocks.listSubAgents.mockResolvedValue([summary('a1', { status: 'completed' })]);
    const panel = useSubAgentPanel(() => 'parent-1');
    await panel.refreshChildren();
    await panel.focusChild('a1');
    return panel;
  }

  /** Lets the reload's fetch resolve and its rows apply. */
  const settle = () => new Promise<void>((resolve) => setTimeout(resolve, 0));

  it('reads the transcript again and shows the row that landed after the run completed', async () => {
    const panel = await focusWithHistory(
      [row('p-user', 0, 'user', 'go')],
      [row('p-user', 0, 'user', 'go'), row('p-asst', 1, 'assistant', 'done!')],
    );
    expect(assistantText(panel.focusedDisplayItems.value), 'the first read came before the answer was stored').toEqual([]);

    captured[0].callbacks.onMessage({ $type: 'transcript_settled', threadId: 'subagent-a1' });
    await settle();

    expect(convMocks.loadConversationMessages).toHaveBeenCalledTimes(2);
    expect(assistantText(panel.focusedDisplayItems.value)).toEqual(['done!']);
    // Merged by key on top of what was shown: the row both reads returned appears once, and the notice
    // itself renders nothing.
    expect(panel.focusedDisplayItems.value.filter((i) => i.type === 'user-message')).toHaveLength(1);
    expect(panel.focusedDisplayItems.value).toHaveLength(2);
  });

  // The reload runs while the socket is live, so the user can reply and the child can stream a newer
  // turn while it reads.

  /** The focused transcript in display order, one `role: text` line per bubble. */
  const lines = (panel: ReturnType<typeof useSubAgentPanel>) =>
    panel.focusedDisplayItems.value
      .filter((i) => i.type === 'user-message' || i.type === 'assistant-message')
      .map((i) => `${i.type === 'user-message' ? 'user' : 'assistant'}: ${(i as { content?: { text?: string } }).content?.text}`);

  /** Parks the next transcript read until the returned function hands it its rows. */
  function parkNextRead(): (rows: ReturnType<typeof row>[]) => void {
    let release: (rows: ReturnType<typeof row>[]) => void = () => {};
    convMocks.loadConversationMessages.mockImplementationOnce(
      () => new Promise((resolve) => { release = resolve; }),
    );
    return (rows) => release(rows);
  }

  const settled = { $type: 'transcript_settled', threadId: 'subagent-a1' };

  it('shows an answer saved late before the newer turn the child is streaming live', async () => {
    const panel = await focusWithHistory(
      [row('p-user', 0, 'user', 'go')],
      [row('p-user', 0, 'user', 'go'), row('p-asst', 1, 'assistant', 'done!')],
    );
    await panel.sendToFocusedChild('next');
    captured[0].callbacks.onMessage({
      $type: MessageType.RunAssignment,
      Assignment: { runId: 'run-child-2', generationId: 'gen-child-2', inputIds: [] },
    });
    captured[0].callbacks.onMessage({
      $type: MessageType.TextUpdate, text: 'second answer', role: 'assistant', generationId: 'gen-child-2', messageOrderIdx: 0,
    });

    captured[0].callbacks.onMessage(settled);
    await settle();

    expect(lines(panel), 'saved rows in saved order, then what the read does not hold yet').toEqual([
      'user: go',
      'assistant: done!',
      'user: next',
      'assistant: second answer',
    ]);
  });

  it('keeps a reply sent while the reload reads, so a refusal of it can still take it back', async () => {
    const panel = await focusWithHistory([row('p-user', 0, 'user', 'go')]);
    const release = parkNextRead();
    captured[0].callbacks.onMessage(settled);

    expect(await panel.sendToFocusedChild('sent mid-read')).toBe(true);
    release([row('p-user', 0, 'user', 'go'), row('p-asst', 1, 'assistant', 'done!')]);
    await settle();

    expect(lines(panel), 'the read could not hold the reply, so it stays').toEqual([
      'user: go',
      'assistant: done!',
      'user: sent mid-read',
    ]);

    const sentId = wsMocks.sendWebSocketMessage.mock.calls[0][2] as string;
    captured[0].callbacks.onError("Failed to relay the message to sub-agent 'a1'. Please retry.", 'relay_failed', sentId);
    expect(panel.refusedText.value, 'the refused reply goes back to the composer').toBe('sent mid-read');
    expect(lines(panel)).toEqual(['user: go', 'assistant: done!']);
  });

  it('retires a reply once a read holds its saved copy, and not for an earlier row with the same text', async () => {
    const panel = await focusWithHistory([row('p-user', 0, 'user', 'go')]);
    const release = parkNextRead();
    captured[0].callbacks.onMessage(settled);
    await panel.sendToFocusedChild('go');
    release([row('p-user', 0, 'user', 'go'), row('p-asst', 1, 'assistant', 'done!')]);
    await settle();

    expect(lines(panel), 'the earlier "go" is not the reply').toEqual(['user: go', 'assistant: done!', 'user: go']);

    convMocks.loadConversationMessages.mockResolvedValueOnce([
      row('p-user', 0, 'user', 'go'),
      row('p-asst', 1, 'assistant', 'done!'),
      { ...row('p-reply', 0, 'user', 'go'), runId: 'run-child-2', generationId: 'gen-child-2' },
    ]);
    captured[0].callbacks.onMessage(settled);
    await settle();

    expect(lines(panel), 'its saved copy replaces it, once').toEqual(['user: go', 'assistant: done!', 'user: go']);
    // A saved row has no client message id, so that copy matched by text alone. A failure naming the reply
    // says the row was another writer's: it stays, and the reply still goes back to the composer.
    captured[0].callbacks.onError("Failed to relay the message to sub-agent 'a1'. Please retry.", 'relay_failed',
      wsMocks.sendWebSocketMessage.mock.calls[0][2] as string);
    expect(panel.refusedText.value, 'the failed reply is still found').toBe('go');
    expect(lines(panel), 'the saved row stays').toEqual(['user: go', 'assistant: done!', 'user: go']);
  });

  // A saved row carries no client message id, so a read retires a reply by text. When another send with
  // the same text is the one that was saved, a refusal of this reply must still find it.
  const storeBehind = 'The conversation store is not saving; the message was not sent.';
  const sentIdAt = (i: number) => wsMocks.sendWebSocketMessage.mock.calls[i][2] as string;
  const savedReply = (id: string, text: string) => ({ ...row(id, 0, 'user', text), runId: 'run-child-2', generationId: `gen-${id}` });

  it('removes the refused one of two same-text replies when a read saved the other', async () => {
    const panel = await focusWithHistory([row('p-user', 0, 'user', 'go')]);
    await panel.sendToFocusedChild('yes');
    await panel.sendToFocusedChild('yes');

    convMocks.loadConversationMessages.mockResolvedValueOnce([row('p-user', 0, 'user', 'go'), savedReply('p-yes', 'yes')]);
    captured[0].callbacks.onMessage(settled);
    await settle();
    expect(lines(panel), 'the saved row stands for one reply').toEqual(['user: go', 'user: yes', 'user: yes']);

    captured[0].callbacks.onError(storeBehind, 'transcript_store_unresponsive', sentIdAt(0));

    expect(lines(panel), 'only the saved reply is left').toEqual(['user: go', 'user: yes']);
    expect(panel.refusedText.value, 'the refused reply goes back to the composer').toBe('yes');
  });

  it("still takes back a refused reply whose text a read matched to another writer's row", async () => {
    const panel = await focusWithHistory([row('p-user', 0, 'user', 'go')]);
    await panel.sendToFocusedChild('yes');

    convMocks.loadConversationMessages.mockResolvedValueOnce([row('p-user', 0, 'user', 'go'), savedReply('p-other', 'yes')]);
    captured[0].callbacks.onMessage(settled);
    await settle();
    captured[0].callbacks.onError(storeBehind, 'transcript_store_unresponsive', sentIdAt(0));

    expect(lines(panel), "the other writer's row stays").toEqual(['user: go', 'user: yes']);
    expect(panel.refusedText.value, 'the refused reply goes back to the composer').toBe('yes');
    expect(panel.error.value).toBe(storeBehind);
  });
});
// Host state, held as signals all the way down to the individual streaming text block.
//
// The point of putting signals inside the transcript model rather than around it: a `turn.text`
// delta calls `block.text.set(...)` and exactly one DOM text node updates. Nothing re-flattens,
// nothing re-diffs, no row is rebuilt, no width is re-measured.

import { computed, signal, type ReadSignal, type Signal } from '../core/signal.js';
import { applyStrings } from '../i18n/t.js';
import {
  type AgentAvailability,
  type AgentInfo,
  type Attachment,
  type BlockSnapshot,
  type ContextItem,
  type ConversationMode,
  type HistoryEntry,
  type HostEvent,
  type HostInfo,
  type McpInfo,
  type UsageReport,
  type NoticeLevel,
  type PendingPermission,
  type PendingQuestion,
  type PlanStep,
  type TokenUsage,
  type ToolCall,
  type TurnImage,
  type TurnSnapshot,
  type TurnStatus,
} from '../protocol/events.js';

export type BlockView =
  | { kind: 'text'; id: string; at: string; text: Signal<string> }
  | { kind: 'tool'; id: string; call: Signal<ToolCall> }
  | { kind: 'image'; id: string; image: TurnImage }
  | { kind: 'notice'; id: string; level: NoticeLevel; text: string };

export interface TurnView {
  id: string;
  prompt: string;
  attachments: readonly Attachment[];
  context: readonly ContextItem[];
  startedAt: string;
  completedAt: Signal<string | undefined>;
  status: Signal<TurnStatus>;
  usage: Signal<TokenUsage | null>;
  blocks: Signal<readonly BlockView[]>;
  plan: Signal<readonly PlanStep[]>;
  undoable: Signal<boolean>;
  error: Signal<string | undefined>;
}

export interface SessionView {
  sessionId: string;
  docTitle: string;
  startedAt: string;
  mode: ConversationMode;
  resumable: boolean;
}

export interface Notice {
  id: string;
  level: NoticeLevel;
  text: string;
  /** Bumped when the same notice fires again, which restarts its on-screen lifetime. */
  repeats: Signal<number>;
}

function blockFrom(snapshot: BlockSnapshot): BlockView {
  switch (snapshot.kind) {
    case 'text':
      return { kind: 'text', id: snapshot.id, at: snapshot.at, text: signal(snapshot.text) };
    case 'tool':
      return { kind: 'tool', id: snapshot.id, call: signal(snapshot.call) };
    case 'image':
      return { kind: 'image', id: snapshot.id, image: snapshot.image };
    case 'notice':
      return { kind: 'notice', id: snapshot.id, level: snapshot.level, text: snapshot.text };
  }
}

function turnFrom(snapshot: TurnSnapshot): TurnView {
  return {
    id: snapshot.id,
    prompt: snapshot.prompt,
    attachments: snapshot.attachments,
    context: snapshot.context,
    startedAt: snapshot.startedAt,
    completedAt: signal(snapshot.completedAt),
    status: signal(snapshot.status),
    usage: signal(snapshot.usage),
    blocks: signal<readonly BlockView[]>(snapshot.blocks.map(blockFrom)),
    plan: signal<readonly PlanStep[]>(snapshot.plan),
    undoable: signal(snapshot.undoable),
    error: signal(snapshot.error),
  };
}

let noticeSeq = 0;

const AVAILABILITY_RANK: Record<AgentAvailability, number> = {
  ready: 0,
  signin: 1,
  missing: 2,
  disabled: 3,
};

export class Store {
  readonly host = signal<HostInfo | null>(null);
  readonly scheme = signal<'light' | 'dark'>('dark');
  readonly agents = signal<readonly AgentInfo[]>([]);
  readonly activeAgentName = signal<string | null>(null);
  /** null until the host answers an `mcps.list`, and again whenever the agent changes under it. */
  readonly mcps = signal<readonly McpInfo[] | null>(null);
  /** null while the host reads the agent's plan usage, which takes a CLI launch. */
  readonly usage = signal<UsageReport | null>(null);
  readonly context = signal<readonly ContextItem[]>([]);
  readonly history = signal<readonly HistoryEntry[]>([]);
  readonly session = signal<SessionView | null>(null);
  readonly turns = signal<readonly TurnView[]>([]);
  readonly questions = signal<readonly PendingQuestion[]>([]);
  readonly permissions = signal<readonly PendingPermission[]>([]);
  readonly notices = signal<readonly Notice[]>([]);
  readonly status = signal<string | null>(null);

  readonly activeAgent: ReadSignal<AgentInfo | null> = computed(() => {
    const name = this.activeAgentName();
    return this.agents().find((agent) => agent.name === name) ?? null;
  });

  readonly agentsByAvailability: ReadSignal<readonly AgentInfo[]> = computed(() =>
    [...this.agents()].sort(
      (a, b) => AVAILABILITY_RANK[a.availability] - AVAILABILITY_RANK[b.availability],
    ),
  );

  readonly hasReadyAgent: ReadSignal<boolean> = computed(() =>
    this.agents().some((agent) => agent.availability === 'ready'),
  );

  readonly currentTurn: ReadSignal<TurnView | null> = computed(() => {
    const list = this.turns();
    return list.length > 0 ? (list[list.length - 1] as TurnView) : null;
  });

  readonly running: ReadSignal<boolean> = computed(() => this.currentTurn()?.status() === 'running');

  /** The agent is not thinking while it is blocked on unanswered questions or permissions. */
  readonly thinking: ReadSignal<boolean> = computed(
    () => this.running() && this.questions().length === 0 && this.permissions().length === 0,
  );

  readonly readOnly: ReadSignal<boolean> = computed(() => (this.session()?.mode ?? 'live') !== 'live');

  apply(event: HostEvent): void {
    switch (event.type) {
      case 'hello':
        this.host.set(event.host);
        applyStrings(event.language, event.strings);
        // Scrollbar styling is Windows-only; see panel.css.
        document.documentElement.dataset['platform'] = event.host.platform;
        return;

      case 'theme':
        this.scheme.set(event.scheme);
        if (event.tokens)
          for (const [name, value] of Object.entries(event.tokens))
            document.documentElement.style.setProperty(`--${name}`, value);
        return;

      case 'agents':
        this.agents.set(event.agents);
        if (this.activeAgentName() !== event.active) {
          this.mcps.set(null);
          this.usage.set(null);
        }
        this.activeAgentName.set(event.active);
        return;

      case 'mcps':
        this.mcps.set(event.mcps);
        return;

      case 'usage':
        this.usage.set(event);
        return;

      case 'context':
        this.context.set(event.items);
        return;

      case 'history':
        this.history.set(event.entries);
        return;

      case 'conversation':
        this.session.set({
          sessionId: event.snapshot.sessionId,
          docTitle: event.snapshot.docTitle,
          startedAt: event.snapshot.startedAt,
          mode: event.snapshot.mode,
          resumable: event.snapshot.resumable,
        });
        this.activeAgentName.set(event.snapshot.agent);
        this.turns.set(event.snapshot.turns.map(turnFrom));
        this.questions.set([]);
        this.permissions.set([]);
        return;

      case 'conversation.mode':
        this.session.set((session) => session && { ...session, mode: event.mode, resumable: event.resumable });
        return;

      // Idempotent on id. A host that re-announces a turn or a call must not be able to put two
      // rows with the same key into the transcript: the keyed list would track one and orphan the
      // other in the DOM, where nothing can ever remove it.
      case 'turn.begin':
        if (this.turns().some((turn) => turn.id === event.turn.id)) return;
        this.turns.set((turns) => [...turns, turnFrom(event.turn)]);
        return;

      case 'turn.text': {
        const turn = this.turn(event.turnId);
        if (!turn) return;
        const existing = turn
          .blocks()
          .find((block): block is Extract<BlockView, { kind: 'text' }> =>
            block.kind === 'text' && block.id === event.blockId,
          );
        if (existing) {
          existing.text.set((text) => text + event.delta);
          return;
        }
        turn.blocks.set((blocks) => [
          ...blocks,
          { kind: 'text', id: event.blockId, at: new Date().toISOString(), text: signal(event.delta) },
        ]);
        return;
      }

      case 'turn.tool': {
        const turn = this.turn(event.turnId);
        if (!turn) return;
        if (turn.blocks().some((block) => block.id === event.call.id)) return;
        turn.blocks.set((blocks) => [
          ...blocks,
          { kind: 'tool', id: event.call.id, call: signal(event.call) },
        ]);
        return;
      }

      case 'turn.tool.patch': {
        const block = this.turn(event.turnId)
          ?.blocks()
          .find((b): b is Extract<BlockView, { kind: 'tool' }> => b.kind === 'tool' && b.id === event.callId);
        block?.call.set((call) => ({ ...call, ...event.patch }));
        return;
      }

      // A replay re-announces every image under the same id, so the second one is the row already drawn.
      case 'turn.image': {
        const turn = this.turn(event.turnId);
        if (!turn) return;
        if (turn.blocks().some((block) => block.id === event.image.id)) return;
        turn.blocks.set((blocks) => [...blocks, { kind: 'image', id: event.image.id, image: event.image }]);
        return;
      }

      case 'turn.notice': {
        const turn = this.turn(event.turnId);
        if (!turn) return;
        if (turn.blocks().some((block) => block.id === event.blockId)) return;
        turn.blocks.set((blocks) => [...blocks, { kind: 'notice', id: event.blockId, level: event.level, text: event.text }]);
        return;
      }

      case 'turn.plan':
        this.turn(event.turnId)?.plan.set(event.steps);
        return;

      case 'turn.usage':
        this.turn(event.turnId)?.usage.set(event.usage);
        return;

      case 'turn.end': {
        const turn = this.turn(event.turnId);
        if (!turn) return;
        turn.status.set(event.status);
        turn.completedAt.set(event.completedAt);
        turn.error.set(event.error);
        return;
      }

      // Appended, not replaced: a second ask_user adds to the stack rather than evicting what is
      // already showing. Idempotent on id for the same reason turn.begin is.
      case 'question':
        this.questions.set((list) =>
          list.some((q) => q.id === event.question.id) ? list : [...list, event.question],
        );
        return;

      case 'question.clear':
        this.questions.set((list) => list.filter((q) => q.id !== event.id));
        return;

      case 'permission':
        this.permissions.set((list) =>
          list.some((p) => p.id === event.permission.id) ? list : [...list, event.permission],
        );
        return;

      case 'permission.clear':
        this.permissions.set((list) => list.filter((p) => p.id !== event.id));
        return;

      // The same remark twice is still one remark: a repeat bumps the toast already showing.
      case 'notice': {
        const showing = this.notices().find((n) => n.level === event.level && n.text === event.text);
        if (showing) {
          showing.repeats.set((count) => count + 1);
          return;
        }
        const notice: Notice = {
          id: `notice-${++noticeSeq}`,
          level: event.level,
          text: event.text,
          repeats: signal(0),
        };
        this.notices.set((list) => [...list, notice]);
        return;
      }

      case 'status':
        this.status.set(event.text);
        return;
    }
  }

  dismissNotice(id: string): void {
    this.notices.set((list) => list.filter((notice) => notice.id !== id));
  }

  /** Flips the switch before the host answers; the host's `mcps` reply then replaces the list with what it actually did. */
  setMcpEnabled(name: string, enabled: boolean): void {
    this.mcps.set((list) =>
      list === null ? null : list.map((mcp) => (mcp.name === name && mcp.canToggle ? { ...mcp, enabled } : mcp)),
    );
  }

  private turn(id: string): TurnView | undefined {
    return this.turns().find((turn) => turn.id === id);
  }
}

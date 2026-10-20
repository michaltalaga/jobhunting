import { useEffect, useRef, useState, useSyncExternalStore, type FormEvent, type KeyboardEvent } from 'react';
import { askAboutJob, type ChatMessage, type JobSummary } from './api';
import { ExternalMarkdown, hostOf } from './ui';

interface Turn {
  role: 'user' | 'assistant';
  text: string;
  /** Web searches and pages read while answering. */
  tools?: { tool: string | null; detail: string | null }[];
  /** Still being written. */
  pending?: boolean;
  thinking?: boolean;
  error?: string;
  costUsd?: number | null;
  durationMs?: number;
}

interface Conversation {
  turns: Turn[];
  /** Set while an answer is streaming; aborting it stops Claude. */
  controller: AbortController | null;
}

// ---- conversations: kept per job for as long as the page is open, never saved ----

const empty: Conversation = { turns: [], controller: null };
const conversations = new Map<string, Conversation>();
const listeners = new Set<() => void>();

const get = (jobId: string) => conversations.get(jobId) ?? empty;

function set(jobId: string, conversation: Conversation) {
  conversations.set(jobId, conversation);
  listeners.forEach((l) => l());
}

/** Changes the answer being written (the last turn). */
function patchLast(jobId: string, change: (t: Turn) => Turn) {
  const c = get(jobId);
  set(jobId, { ...c, turns: [...c.turns.slice(0, -1), change(c.turns[c.turns.length - 1])] });
}

function useConversation(jobId: string) {
  return useSyncExternalStore(
    (listener) => {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    () => get(jobId),
  );
}

async function ask(jobId: string, question: string) {
  const before = get(jobId);
  if (before.controller) return;
  // Earlier answers that failed have nothing to add; the questions stay.
  const messages: ChatMessage[] = [
    ...before.turns.filter((t) => t.role === 'user' || (t.text && !t.pending)).map((t) => ({ role: t.role, text: t.text })),
    { role: 'user', text: question },
  ];
  const controller = new AbortController();
  set(jobId, {
    turns: [...before.turns, { role: 'user', text: question }, { role: 'assistant', text: '', tools: [], pending: true }],
    controller,
  });

  try {
    await askAboutJob(
      jobId,
      messages,
      (e) => {
        switch (e.type) {
          case 'thinking':
            patchLast(jobId, (t) => ({ ...t, thinking: true }));
            break;
          case 'text':
            patchLast(jobId, (t) => ({ ...t, thinking: false, text: t.text + e.text }));
            break;
          case 'tool':
            // Text written before a tool call is usually narration ("Let me look that up"); keep it apart from what follows.
            patchLast(jobId, (t) => ({
              ...t,
              thinking: false,
              text: t.text && !t.text.endsWith('\n') ? `${t.text}\n\n` : t.text,
              tools: [...(t.tools ?? []), { tool: e.tool, detail: e.detail }],
            }));
            break;
          case 'done':
            // The final message alone is the answer; streamed narration between tool calls is dropped.
            patchLast(jobId, (t) => ({ ...t, text: e.text || t.text, pending: false, costUsd: e.costUsd, durationMs: e.durationMs }));
            break;
          case 'error':
            patchLast(jobId, (t) => ({ ...t, pending: false, error: e.message }));
            break;
        }
      },
      controller.signal,
    );
  } catch (err) {
    patchLast(jobId, (t) => ({ ...t, error: controller.signal.aborted ? 'Stopped.' : (err as Error).message }));
  } finally {
    patchLast(jobId, (t) => (t.pending && !t.error ? { ...t, error: 'The answer ended early.' } : t));
    patchLast(jobId, (t) => ({ ...t, pending: false, thinking: false }));
    set(jobId, { ...get(jobId), controller: null });
  }
}

const stop = (jobId: string) => get(jobId).controller?.abort();

const clear = (jobId: string) => {
  if (!get(jobId).controller) set(jobId, empty);
};

// ---- the panel ----

const suggestions = [
  'Should I apply? Give me the honest case for and against.',
  'What will the interviews likely focus on, and how should I prepare?',
  'What should I ask them?',
  'How do I address my biggest gap for this role?',
  'Speculate: why is this role open, and what is the team likely like?',
];

/** Questions about this job. Claude sees what's known about it and about you, and can search the web. Nothing is saved. */
export function AskPanel({ job }: { job: JobSummary }) {
  const { turns, controller } = useConversation(job.id);
  const [text, setText] = useState('');
  const busy = !!controller;
  const end = useRef<HTMLDivElement>(null);

  // Follow the conversation when a question is added, not on every streamed word.
  useEffect(() => {
    end.current?.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
  }, [turns.length]);

  function send(question: string) {
    if (!question.trim() || busy) return;
    void ask(job.id, question.trim());
    setText('');
  }

  function submit(e: FormEvent) {
    e.preventDefault();
    send(text);
  }

  function onKeyDown(e: KeyboardEvent<HTMLTextAreaElement>) {
    if (e.key === 'Enter' && !e.shiftKey && !e.nativeEvent.isComposing) {
      e.preventDefault();
      send(text);
    }
  }

  return (
    <div className="ask">
      <p className="muted small">
        Ask anything about this job. Claude sees the advert, your resume and background, the match, the salary, the company profile
        and your application log, and can search the web. Nothing here is saved: the conversation lasts until you reload the page.
        To keep a salary estimate or company profile, use their buttons.
      </p>

      {turns.length === 0 && (
        <div className="suggestions">
          {suggestions.map((s) => (
            <button key={s} className="chip" onClick={() => send(s)}>
              {s}
            </button>
          ))}
        </div>
      )}

      <div className="chat">
        {turns.map((t, i) =>
          t.role === 'user' ? (
            <div key={i} className="message user">
              {t.text}
            </div>
          ) : (
            <Answer key={i} turn={t} />
          ),
        )}
        <div ref={end} />
      </div>

      <form className="ask-form" onSubmit={submit}>
        <textarea
          rows={3}
          placeholder="Ask about this job… (Enter to send, Shift+Enter for a new line)"
          value={text}
          onChange={(e) => setText(e.target.value)}
          onKeyDown={onKeyDown}
        />
        <div className="row">
          {busy ? (
            <button type="button" className="secondary" onClick={() => stop(job.id)}>
              Stop
            </button>
          ) : (
            <button type="submit" disabled={!text.trim()}>
              Ask
            </button>
          )}
          {turns.length > 0 && !busy && (
            <button type="button" className="secondary" onClick={() => clear(job.id)}>
              Clear conversation
            </button>
          )}
        </div>
      </form>
    </div>
  );
}

function Answer({ turn }: { turn: Turn }) {
  const tools = turn.tools ?? [];
  return (
    <div className="message assistant">
      {tools.length > 0 && (
        <ul className="tool-log">
          {tools.map((t, i) => (
            <li key={i}>{toolLabel(t.tool, t.detail)}</li>
          ))}
        </ul>
      )}
      {turn.text && <ExternalMarkdown>{turn.text}</ExternalMarkdown>}
      {turn.pending && !turn.text && (
        <p className="muted small working">
          <span className="spinner" aria-hidden /> {turn.thinking ? 'Thinking…' : tools.length > 0 ? 'Reading…' : 'Working…'}
        </p>
      )}
      {turn.error && <p className="alert error">{turn.error}</p>}
      {!turn.pending && turn.durationMs != null && (
        <p className="muted small answer-meta">
          {Math.round(turn.durationMs / 1000)} s{turn.costUsd != null && ` · $${turn.costUsd.toFixed(2)}`}
        </p>
      )}
    </div>
  );
}

function toolLabel(tool: string | null, detail: string | null) {
  if (tool === 'WebSearch') return `Searched the web: “${detail ?? ''}”`;
  if (tool === 'WebFetch') return `Read ${detail ? hostOf(detail) : 'a page'}`;
  return `Used ${tool ?? 'a tool'}`;
}

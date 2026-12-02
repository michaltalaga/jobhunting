import { useEffect, useState } from 'react';
import { Link } from 'react-router';
import { api, type AiTaskKind, type JobSummary, type QueueItem } from './api';
import { useJobs } from './jobs';
import { jobTitle } from './ui';

const jobLabel = (job: JobSummary) => [jobTitle(job), job.company].filter(Boolean).join(' · ');

const stepLabels: Record<string, string> = {
  extract: 'Extracting the advert',
  match: 'Scoring the match',
  tailor: 'Tailoring the resume',
  revise: 'Revising the resume',
  review: 'Reviewing the resume',
  salary: 'Estimating the salary',
  company: 'Researching the company',
  recruiterTest: 'Testing with an AI recruiter',
  chat: 'Answering a question',
};

/** What a task is doing (its model call), or what it's waiting to do. */
function taskLabel(item: QueueItem, job: JobSummary | undefined) {
  if (item.step) return stepLabels[item.step] ?? item.step;
  switch (item.kind) {
    case 'salary':
      return 'Salary estimate';
    case 'company':
      return 'Company research';
    case 'recruiterTest':
      return 'AI recruiter test';
    case 'chat':
      return 'Question';
    default:
      if (job?.matchScore == null) return 'Extract & score';
      if (!job.hasResume) return 'Tailor';
      if (job.pendingChanges > 0) return 'Apply changes';
      return 'Process';
  }
}

const stopTitles: Record<AiTaskKind, string> = {
  process: 'Stop the model call and put the job on hold; it keeps everything done so far',
  salary: 'Stop estimating; nothing is saved',
  company: 'Stop the research; nothing is saved',
  recruiterTest: 'Stop the test; nothing is saved',
  chat: 'Stop answering',
};

const removeTitles: Record<AiTaskKind, string> = {
  process: 'Take it out of the queue and put the job on hold; Resume puts it back',
  salary: 'Take it out of the queue',
  company: 'Take it out of the queue',
  recruiterTest: 'Take it out of the queue',
  chat: 'Take it out of the queue',
};

const shortModel = (model: string) => model.replace(/^claude-/, '');

/** Ticks every second: how long the task has been at its current step. */
function Elapsed({ since }: { since: string }) {
  const [now, setNow] = useState(Date.now());
  useEffect(() => {
    const timer = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(timer);
  }, []);
  const seconds = Math.max(0, Math.floor((now - Date.parse(since)) / 1000));
  return (
    <span className="muted small nowrap">
      {Math.floor(seconds / 60)}m {String(seconds % 60).padStart(2, '0')}s
    </span>
  );
}

/** Runs a queue action, and keeps the queue in step with the server's answer. */
function useQueueAction() {
  const { setQueue } = useJobs();
  const [error, setError] = useState<string | null>(null);
  const run = (action: () => ReturnType<typeof api.removeTask>) => {
    setError(null);
    action().then(setQueue, (e: Error) => setError(e.message));
  };
  return { error, run };
}

/** The list page's view of the AI engine: exactly its queue, running tasks first, with every control. */
export function QueueStrip() {
  const { jobs, queue } = useJobs();
  const { error, run } = useQueueAction();
  const running = queue.items.filter((i) => i.state === 'running');
  const waiting = queue.items.filter((i) => i.state === 'waiting');
  const onHold = [...jobs.values()].filter((j) => j.status === 'onHold').length;
  if (queue.items.length === 0 && !queue.paused && onHold === 0) return null;

  const options = Array.from({ length: Math.max(8, queue.maxParallel) }, (_, i) => i + 1);
  return (
    <section className="card queue">
      <div className="queue-head">
        <h2>Queue</h2>
        <span className="muted small">
          {queue.paused ? 'Paused: running tasks finish, nothing new starts except Run now.' : `${running.length} running · ${waiting.length} waiting`}
          {onHold > 0 && (
            <>
              {' · '}
              <Link to="/?filter=hold">{onHold} on hold</Link>
            </>
          )}
        </span>
        <span className="spacer" />
        <label className="small parallel" title="How many queued tasks run at the same time. Run now and questions don't count.">
          At once{' '}
          <select value={queue.maxParallel} onChange={(e) => run(() => api.setMaxParallel(Number(e.target.value)))}>
            {options.map((n) => (
              <option key={n} value={n}>
                {n}
              </option>
            ))}
          </select>
        </label>
        {queue.paused ? (
          <button onClick={() => run(api.resumeQueue)}>Resume queue</button>
        ) : (
          <button className="secondary" onClick={() => run(api.pauseQueue)}>
            Pause queue
          </button>
        )}
      </div>
      {queue.items.length > 0 && (
        <ol className="queue-list">
          {running.map((item) => {
            const job = jobs.get(item.jobId);
            return (
              <li key={item.id} className="running">
                <span className="badge task">
                  <span className="spinner" aria-hidden /> {taskLabel(item, job)}
                </span>
                <Link to={`/jobs/${item.jobId}`}>{job ? jobLabel(job) : item.jobId}</Link>
                {item.forced && item.kind !== 'chat' && (
                  <span className="tag warn" title="Started with Run now: outside the pause and the limit">
                    now
                  </span>
                )}
                <span className="spacer" />
                {item.model && (
                  <span className="muted small nowrap">
                    {shortModel(item.model)} · {item.effort}
                  </span>
                )}
                {(item.stepStartedAt ?? item.startedAt) && <Elapsed since={(item.stepStartedAt ?? item.startedAt)!} />}
                <button className="danger small" title={stopTitles[item.kind]} onClick={() => run(() => api.removeTask(item.id))}>
                  Stop
                </button>
              </li>
            );
          })}
          {waiting.map((item, i) => {
            const job = jobs.get(item.jobId);
            return (
              <li key={item.id}>
                <span className="position">#{i + 1}</span>
                <span className="badge">{taskLabel(item, job)}</span>
                <Link to={`/jobs/${item.jobId}`}>{job ? jobLabel(job) : item.jobId}</Link>
                {item.forced && <span className="tag warn">starts once its earlier run ends</span>}
                <span className="spacer" />
                <button
                  className="secondary small arrow"
                  title="Move up"
                  aria-label="Move up"
                  disabled={i === 0}
                  onClick={() => run(() => api.moveTask(item.id, i - 1))}
                >
                  ↑
                </button>
                <button
                  className="secondary small arrow"
                  title="Move down"
                  aria-label="Move down"
                  disabled={i === waiting.length - 1}
                  onClick={() => run(() => api.moveTask(item.id, i + 1))}
                >
                  ↓
                </button>
                {i > 0 && (
                  <button className="secondary small" title="Move it to the front of the queue" onClick={() => run(() => api.moveTask(item.id, 0))}>
                    Run next
                  </button>
                )}
                {!item.forced && (
                  <button className="small" title="Start it now, whatever the pause and the limit" onClick={() => run(() => api.runTaskNow(item.id))}>
                    Run now
                  </button>
                )}
                <button className="secondary small" title={removeTitles[item.kind]} onClick={() => run(() => api.removeTask(item.id))}>
                  Remove
                </button>
              </li>
            );
          })}
        </ol>
      )}
      {error && <p className="alert error">{error}</p>}
    </section>
  );
}

/**
 * A job's task of one kind, on the job's page: its place in the queue with Run next, Run now and Remove while it
 * waits, and Stop while it runs.
 */
export function TaskControls({ jobId, kind }: { jobId: string; kind: AiTaskKind }) {
  const { queue } = useJobs();
  const { error, run } = useQueueAction();
  const waiting = queue.items.filter((i) => i.state === 'waiting');
  const items = queue.items.filter((i) => i.jobId === jobId && i.kind === kind);

  return (
    <>
      {items.map((item) => {
        if (item.state === 'running')
          return (
            <div key={item.id} className="row task-controls">
              <span className="muted small">
                {item.step ? stepLabels[item.step] ?? item.step : 'Starting'}
                {item.model && ` · ${shortModel(item.model)}`}
              </span>
              {(item.stepStartedAt ?? item.startedAt) && <Elapsed since={(item.stepStartedAt ?? item.startedAt)!} />}
              <button className="danger small" title={stopTitles[kind]} onClick={() => run(() => api.removeTask(item.id))}>
                Stop
              </button>
            </div>
          );
        const position = waiting.indexOf(item);
        return (
          <div key={item.id} className="task-controls">
            <p className="muted small">
              #{position + 1} in the queue
              {item.forced ? ', starting once its earlier run ends' : queue.paused ? ' (the queue is paused)' : ''}.
            </p>
            <div className="row">
              {position > 0 && (
                <button className="secondary small" onClick={() => run(() => api.moveTask(item.id, 0))}>
                  Run next
                </button>
              )}
              {!item.forced && (
                <button className="small" title="Start it now, whatever the pause and the limit" onClick={() => run(() => api.runTaskNow(item.id))}>
                  Run now
                </button>
              )}
              <button className="secondary small" title={removeTitles[kind]} onClick={() => run(() => api.removeTask(item.id))}>
                Remove
              </button>
            </div>
          </div>
        );
      })}
      {error && <p className="alert error">{error}</p>}
    </>
  );
}

/** The job page's processing controls: the queue task, and Resume when the job is on hold. */
export function QueueControls({ job }: { job: JobSummary }) {
  const { upsert } = useJobs();
  const [error, setError] = useState<string | null>(null);

  return (
    <>
      <TaskControls jobId={job.id} kind="process" />
      {job.status === 'onHold' && (
        <>
          <div className="row">
            <button onClick={() => api.resume(job.id).then(upsert, (e: Error) => setError(e.message))}>Resume</button>
          </div>
          <p className="muted small">On hold: it keeps everything done so far. Change requests and settings apply when you resume.</p>
        </>
      )}
      {error && <p className="alert error">{error}</p>}
    </>
  );
}

/** "#3" for a job whose processing waits in the queue, for the job list's Processing column. */
export function useQueuePosition() {
  const { queue } = useJobs();
  const waiting = queue.items.filter((i) => i.state === 'waiting');
  return (id: string) => {
    const i = waiting.findIndex((t) => t.jobId === id && t.kind === 'process');
    return i >= 0 ? i + 1 : null;
  };
}

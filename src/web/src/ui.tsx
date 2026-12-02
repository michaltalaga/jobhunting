import type { ComponentProps } from 'react';
import { Link } from 'react-router';
import Markdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
import type { ApplicationStatus, JobSummary, ProcessingStatus, SalaryRange, SourceLink, TimelineEvent } from './api';
import { useJobs } from './jobs';

export const processingLabels: Record<ProcessingStatus, string> = {
  new: 'New',
  queued: 'In queue',
  extracting: 'Extracting spec',
  scoring: 'Scoring match',
  readyToTailor: 'Ready to tailor',
  tailoring: 'Tailoring resume',
  rendering: 'Rendering PDF',
  reviewing: 'Reviewing',
  processed: 'Processed',
  failed: 'Failed',
  onHold: 'On hold',
};

export const applicationLabels: Record<ApplicationStatus, string> = {
  notApplied: 'Not applied',
  applied: 'Applied',
  interview: 'Interview',
  rejected: 'Rejected',
  offer: 'Offer',
  dropped: 'Dropped',
};

export const applicationOrder: ApplicationStatus[] = ['notApplied', 'applied', 'interview', 'rejected', 'offer', 'dropped'];

export const isWorking = (s: ProcessingStatus) =>
  s === 'extracting' || s === 'scoring' || s === 'tailoring' || s === 'rendering' || s === 'reviewing';

/** Application log event types; `response` = the employer came back to you. Mirrors ApplicationEventTypes on the server. */
export const applicationEventTypes: { type: string; label: string; response: boolean }[] = [
  { type: 'confirmed', label: 'They confirmed', response: true },
  { type: 'contacted', label: 'Recruiter reached out', response: true },
  { type: 'interviewScheduled', label: 'Interview scheduled', response: true },
  { type: 'interviewDone', label: 'Interview done', response: true },
  { type: 'followedUp', label: 'I followed up', response: false },
  { type: 'rejected', label: 'Rejected', response: true },
  { type: 'offer', label: 'Offer', response: true },
  { type: 'note', label: 'Note', response: false },
];

export const eventLabel = (type: string) => applicationEventTypes.find((t) => t.type === type)?.label ?? type;

/** Applied, and the employer hasn't responded since: "no reply · 12d". */
export function NoReplyTag({ job }: { job: JobSummary }) {
  if (!isAwaitingReply(job)) return null;
  const days = Math.floor((Date.now() - Date.parse(job.appliedAt!)) / 86_400_000);
  return (
    <span className={days >= 14 ? 'tag error' : 'tag warn'} title="Applied, and no response logged since">
      no reply · {days}d
    </span>
  );
}

// Timestamps may carry different offsets ("Z" vs "+02:00"), so compare them as dates, not strings.
export const isAwaitingReply = (job: JobSummary) =>
  job.applicationStatus === 'applied' &&
  !!job.appliedAt &&
  !(job.lastResponseAt && Date.parse(job.lastResponseAt) >= Date.parse(job.appliedAt));

/** Match score as a coloured pill: green 80+, amber 60–79, red below 60. */
export function MatchPill({ score }: { score: number | null }) {
  if (score == null) return <span className="muted">—</span>;
  const band = score >= 80 ? 'high' : score >= 60 ? 'mid' : 'low';
  return (
    <span className={`match match-${band}`} title="How well your profile fits this job">
      {score}
    </span>
  );
}

export function ProcessingBadge({ status }: { status: ProcessingStatus }) {
  return (
    <span className={`badge processing-${status}`}>
      {isWorking(status) && <span className="spinner" aria-hidden />}
      {processingLabels[status]}
    </span>
  );
}

export function ApplicationBadge({ status }: { status: ApplicationStatus }) {
  return <span className={`badge application-${status}`}>{applicationLabels[status]}</span>;
}

const dateTime = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' });
const dateOnly = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium' });

export const formatDateTime = (iso: string) => dateTime.format(new Date(iso));
export const formatDate = (iso: string) => dateOnly.format(new Date(iso));

/** A yyyy-MM-dd calendar date, read as local (new Date('2026-10-09') would be UTC midnight). */
const localDay = (day: string) => {
  const [y, m, d] = day.split('-').map(Number);
  return new Date(y, m - 1, d);
};
export const formatDay = (day: string) => dateOnly.format(localDay(day));

/** Whole days from today until a yyyy-MM-dd date (negative once it has passed). */
export const daysUntil = (day: string) => {
  const today = new Date();
  today.setHours(0, 0, 0, 0);
  return Math.round((localDay(day).getTime() - today.getTime()) / 86_400_000);
};

const timelineProcessing: Record<ProcessingStatus, string> = {
  new: 'Captured',
  queued: 'Queued',
  extracting: 'Extraction started',
  scoring: 'Match scoring started',
  readyToTailor: 'Ready to tailor',
  tailoring: 'Tailoring started',
  rendering: 'PDF rendering started',
  reviewing: 'Pre-send review started',
  processed: 'Processing finished',
  failed: 'Processing failed',
  onHold: 'Put on hold',
};

export function timelineLabel(e: TimelineEvent) {
  const [kind, value] = e.event.split('.');
  switch (kind) {
    case 'captured':
      return 'Captured from the browser';
    case 'pasted':
      return 'Pasted as text';
    case 'processing':
      return timelineProcessing[value as ProcessingStatus] ?? e.event;
    case 'application':
      return `Marked “${applicationLabels[value as ApplicationStatus] ?? value}”`;
    case 'change':
      return 'Change requested';
    case 'retried':
      return 'Retried';
    case 'regenerated':
      return 'Regeneration requested';
    case 'reextracted':
      return 'Re-extraction requested';
    case 'theme':
      return 'Theme changed';
    case 'tailoring':
      return 'Tailoring overrides changed';
    case 'rendered':
      return 'PDF made';
    case 'recruiterTest':
      return 'Tested with an AI recruiter';
    case 'reviewed':
      return 'Reviewed by the HR consultant';
    case 'matched':
      return 'Match scored';
    case 'tailor':
      return 'Tailoring requested';
    case 'held':
      return 'Taken out of the queue';
    case 'stopped':
      return 'Stopped while running';
    case 'resumed':
      return 'Resumed';
    case 'recaptured':
      return 'Captured again, replacing an incomplete capture';
    case 'salary':
      return 'Salary estimated';
    case 'company':
      return 'Company profile updated';
    default:
      return e.event;
  }
}

export function ClosingTag({ job }: { job: JobSummary }) {
  if (!job.closingDate || job.applicationStatus !== 'notApplied') return null;
  const days = daysUntil(job.closingDate);
  const text = days < 0 ? 'closed' : days === 0 ? 'closes today' : `closes ${formatDay(job.closingDate)}`;
  return (
    <span className={days <= 3 ? 'tag error' : 'tag'} title={`Application deadline ${job.closingDate}`}>
      {text}
    </span>
  );
}

const wholeNumber = new Intl.NumberFormat(undefined, { maximumFractionDigits: 0 });
const periodLabels: Record<string, [short: string, long: string]> = {
  hour: ['/h', 'per hour'],
  day: ['/day', 'per day'],
  month: ['/mo', 'per month'],
  year: ['/yr', 'per year'],
};

/**
 * One pay bracket as text. Compact for lists ("18–24k PLN/mo", hourly rates as they are), full otherwise
 * ("18,000–24,000 PLN per month"). The contract type is left to the caller.
 */
export function formatPay(r: SalaryRange, compact = false) {
  const inThousands = compact && [r.min, r.max].every((v) => v == null || v >= 1000);
  const n = (v: number) => (inThousands ? `${Math.round(v / 100) / 10}` : wholeNumber.format(v));
  const k = inThousands ? 'k' : '';
  const amount =
    r.min != null && r.max != null && r.min !== r.max
      ? `${n(r.min)}–${n(r.max)}${k}`
      : r.min != null && r.max != null
        ? `${n(r.min)}${k}`
        : r.min != null
          ? `from ${n(r.min)}${k}`
          : `up to ${n(r.max!)}${k}`;
  const period = r.period ? (periodLabels[r.period]?.[compact ? 0 : 1] ?? `per ${r.period}`) : '';
  return [amount, r.currency, compact ? '' : period].filter(Boolean).join(' ') + (compact ? period : '');
}

/** The list's pay cell: the advert's figure, or an estimate marked as one. */
export function PayCell({ job }: { job: JobSummary }) {
  const salary = job.salary;
  if (!salary || salary.ranges.length === 0) return <span className="muted">—</span>;
  const title = salary.ranges.map((r) => `${formatPay(r)}${r.contract ? ` · ${r.contract}` : ''}`).join('\n');
  return (
    <span className={salary.estimated ? 'pay-cell estimated' : 'pay-cell'} title={salary.estimated ? `Estimate, not from the advert:\n${title}` : title}>
      {salary.estimated && '~'}
      {formatPay(salary.ranges[0], true)}
      {salary.estimated && <span className="tag warn">est.</span>}
    </span>
  );
}

/** Markdown from Claude, with links opening in a new tab so nothing on this page is lost by following one. */
export function ExternalMarkdown({ children }: { children: string }) {
  return (
    <Markdown remarkPlugins={[remarkGfm]} components={{ a: ExternalLink }}>
      {children}
    </Markdown>
  );
}

function ExternalLink(props: ComponentProps<'a'>) {
  return <a {...props} target="_blank" rel="noreferrer" />;
}

/** "example.com" from a URL, or the text itself when it isn't one. */
export function hostOf(url: string) {
  try {
    return new URL(url).hostname.replace(/^www\./, '');
  } catch {
    return url;
  }
}

export function SourceList({ sources }: { sources: SourceLink[] }) {
  if (sources.length === 0) return null;
  return (
    <ol className="sources">
      {sources.map((s) => (
        <li key={s.url}>
          <a href={s.url} target="_blank" rel="noreferrer">
            {s.title || hostOf(s.url)}
          </a>
          {s.note && <span className="muted"> · {s.note}</span>}
        </li>
      ))}
    </ol>
  );
}

export const jobTitle = (job: JobSummary) => job.role ?? job.pageTitle ?? (job.status === 'failed' ? 'Unrecognised capture' : 'Extracting…');

export function Header() {
  const { connected } = useJobs();
  return (
    <header className="topbar">
      <Link to="/" className="brand">
        Job Hunting
      </Link>
      <nav className="topnav">
        <Link to="/settings">Settings</Link>
        <span className={`live ${connected ? 'on' : 'off'}`} title={connected ? 'Live updates connected' : 'Server not reachable'}>
          {connected ? 'Live' : 'Offline'}
        </span>
      </nav>
    </header>
  );
}

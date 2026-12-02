export type ProcessingStatus =
  | 'new'
  | 'queued'
  | 'extracting'
  | 'scoring'
  | 'readyToTailor'
  | 'tailoring'
  | 'rendering'
  | 'reviewing'
  | 'processed'
  | 'failed'
  | 'onHold';

export interface ApplicationEvent {
  id: string;
  at: string;
  type: string;
  note: string | null;
}

export interface MatchRequirement {
  requirement: string;
  status: 'met' | 'partial' | 'missing';
  evidence: string | null;
}

export interface JobMatch {
  score: number;
  summary: string | null;
  requirements: MatchRequirement[];
  seniority: string | null;
  domain: string | null;
  location: string | null;
  biggestGap: string | null;
  at: string;
}

/** An advert term, and how often a plain text search finds it. */
export interface KeywordCount {
  term: string;
  must: boolean;
  inAdvert: number;
  inResume: number;
}

/** What an AI recruiter, given only the advert and the PDF's text, made of the resume. */
export interface RecruiterTest {
  decision: 'shortlist' | 'reject';
  summary: string | null;
  /** quote: the resume's own words, checked by the server */
  mustHaves: { requirement: string; status: 'proven' | 'unclear' | 'missing'; quote: string | null }[];
  reasons: string[];
  fixes: string[];
  at: string;
  /** The resume has been rewritten since. */
  outdated: boolean;
}

/** One pay bracket. period: hour, day, month or year. contract: e.g. "B2B, net + VAT". */
export interface SalaryRange {
  min: number | null;
  max: number | null;
  currency: string | null;
  period: string | null;
  contract: string | null;
}

export interface SourceLink {
  title: string | null;
  url: string;
  /** What the source contributed, e.g. the figure it gave. */
  note: string | null;
}

/** Pay as the advert states it. */
export interface AdvertisedSalary {
  ranges: SalaryRange[];
  quote: string | null;
}

/** A guess from market data: never the advert's figure. */
export interface SalaryEstimate {
  ranges: SalaryRange[];
  confidence: 'low' | 'medium' | 'high';
  summary: string | null;
  /** Markdown */
  reasoning: string | null;
  vsAdvertised: string | null;
  candidate: string | null;
  sources: SourceLink[];
  at: string;
}

export interface Salary {
  advertised: AdvertisedSalary | null;
  estimate: SalaryEstimate | null;
}

export interface CompanyProfile {
  name: string;
  website: string | null;
  summary: string | null;
  industry: string | null;
  size: string | null;
  headquarters: string | null;
  founded: string | null;
  ownership: string | null;
  /** Markdown */
  profile: string | null;
  greenFlags: string[];
  redFlags: string[];
  questions: string[];
  confidence: 'low' | 'medium' | 'high';
  caveat: string | null;
  sources: SourceLink[];
  advertName: string;
  researchedAt: string;
}

/** Background research (salary estimate, company profile); null on the job means idle. */
export interface ResearchStatus {
  state: 'queued' | 'running' | 'failed';
  error: string | null;
}

export type RenderState = 'none' | 'queued' | 'rendering' | 'failed';

/** process: a job moving through extract, match, tailor and review. */
export type AiTaskKind = 'process' | 'salary' | 'company' | 'recruiterTest' | 'chat';

/** One task of the AI engine's queue. */
export interface QueueItem {
  id: string;
  jobId: string;
  kind: AiTaskKind;
  state: 'waiting' | 'running';
  /** Run now, or a question: runs whatever the pause and the parallel limit. Waiting and forced: its earlier run is still going. */
  forced: boolean;
  /** The model call under way: extract, match, tailor, revise, review, salary, company, recruiterTest, chat. */
  step: string | null;
  model: string | null;
  effort: string | null;
  queuedAt: string;
  startedAt: string | null;
  stepStartedAt: string | null;
}

/** The engine's queue, exactly as the server holds it: running tasks first, then waiting ones in start order. */
export interface QueueState {
  paused: boolean;
  /** How many queued tasks run at once; Run now and questions don't count. */
  maxParallel: number;
  items: QueueItem[];
}
export type ApplicationStatus = 'notApplied' | 'applied' | 'interview' | 'rejected' | 'offer' | 'dropped';

export interface JobSummary {
  id: string;
  folder: string;
  source: 'extension' | 'paste';
  url: string | null;
  pageTitle: string | null;
  company: string | null;
  role: string | null;
  location: string | null;
  recruiterName: string | null;
  capturedAt: string;
  /** yyyy-MM-dd */
  postedDate: string | null;
  /** yyyy-MM-dd */
  closingDate: string | null;
  status: ProcessingStatus;
  error: string | null;
  /** What the capture is missing, when extraction found the advert only in part; capturing it again replaces it. */
  captureIncomplete: string | null;
  applicationStatus: ApplicationStatus;
  applicationStatusAt: string | null;
  appliedAt: string | null;
  /** Latest logged employer response (confirmation, contact, interview, rejection, offer). */
  lastResponseAt: string | null;
  pendingChanges: number;
  /** null: the default theme */
  theme: string | null;
  matchScore: number | null;
  hasResume: boolean;
  hasPdf: boolean;
  /** The PDF has been read back; false for PDFs made before that was done. */
  hasPdfText: boolean;
  pdfPages: number | null;
  /** The theme the current PDF was rendered with. */
  pdfTheme: string | null;
  /** A PDF asked for with the Render button. The one made after tailoring shows as status "rendering" instead. */
  render: RenderState;
  renderError: string | null;
  duplicateOf: string[];
  /** The advert's pay, or else the estimate's (estimated: true). */
  salary: { ranges: SalaryRange[]; estimated: boolean } | null;
  salaryResearch: ResearchStatus | null;
  companyResearch: ResearchStatus | null;
  recruiterTestStatus: ResearchStatus | null;
  updatedAt: string;
}

export interface ChangeRequest {
  at: string;
  text: string;
  status: 'pending' | 'done' | 'failed';
  error: string | null;
  /** Written by the pre-send review, not by you; hidden in the UI. */
  fromReview: boolean;
}

export interface Recruiter {
  name: string | null;
  title: string | null;
  profileUrl: string | null;
  email: string | null;
  phone: string | null;
}

/** event: "captured" | "pasted" | "processing.<status>" | "application.<status>" | "change.requested" | "retried" | "regenerated" | "reextracted" */
export interface TimelineEvent {
  at: string;
  event: string;
  detail: string | null;
}

export interface ClaudeRun {
  step: string;
  at: string;
  durationMs: number;
  costUsd: number | null;
  model: string;
  effort: string;
}

export interface JobDetail {
  job: JobSummary;
  recruiter: Recruiter | null;
  match: JobMatch | null;
  applicationEvents: ApplicationEvent[];
  /** Only the settings this job overrides. */
  tailoringOverrides: Record<string, SettingValue>;
  spec: string | null;
  notes: string | null;
  resumeJson: string | null;
  changeRequests: ChangeRequest[];
  timeline: TimelineEvent[];
  runs: ClaudeRun[];
  warnings: string[];
  /** null without a resume, or when the job was scored before keywords were collected */
  keywords: KeywordCount[] | null;
  /** The PDF's text as an ATS reads it. */
  pdfText: string | null;
  recruiterTest: RecruiterTest | null;
  salary: Salary | null;
  /** The shared profile of the job's company, once researched. */
  company: CompanyProfile | null;
}

export interface ChatMessage {
  role: 'user' | 'assistant';
  text: string;
}

/** What the server streams while answering a question. */
export type ChatEvent =
  | { type: 'text'; text: string }
  | { type: 'thinking' }
  | { type: 'tool'; tool: string | null; detail: string | null }
  | { type: 'done'; text: string; costUsd: number | null; durationMs: number }
  | { type: 'error'; message: string };

export type SettingValue = string | number;

export interface SettingDef {
  key: string;
  label: string;
  type: 'number' | 'choice' | 'text' | 'textarea';
  default: SettingValue;
  description: string;
  options: string[] | null;
}

export interface TailoringSettings {
  definitions: SettingDef[];
  values: Record<string, SettingValue>;
}

export interface ThemeInfo {
  id: string;
  name: string;
  description: string | null;
  personal: boolean;
}

export interface ThemeList {
  default: string;
  themes: ThemeInfo[];
}

export interface SetupStatus {
  problems: string[];
  masterResumePath: string;
  backgroundFiles: string[];
  claudeVersion: string | null;
}

export class ApiError extends Error {
  constructor(message: string, readonly status: number) {
    super(message);
  }
}

async function request<T>(method: string, path: string, body?: unknown): Promise<T> {
  const response = await fetch(`/api${path}`, {
    method,
    headers: body === undefined ? undefined : { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (!response.ok) throw await errorOf(response);
  const text = await response.text(); // 202/204 replies have no body
  return (text ? JSON.parse(text) : undefined) as T;
}

async function errorOf(response: Response) {
  const text = await response.text();
  let message = text || `${response.status} ${response.statusText}`;
  try {
    const parsed = JSON.parse(text);
    message = typeof parsed === 'string' ? parsed : parsed.title ?? parsed.detail ?? message;
  } catch {
    // plain-text error body
  }
  return new ApiError(message, response.status);
}

/** Asks about a job, with the conversation so far. The answer streams in as events; aborting the signal stops Claude. */
export async function askAboutJob(id: string, messages: ChatMessage[], onEvent: (e: ChatEvent) => void, signal: AbortSignal) {
  const response = await fetch(`/api/jobs/${id}/chat`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ messages }),
    signal,
  });
  if (!response.ok || !response.body) throw await errorOf(response);

  // Server-sent events: "event: <type>\ndata: <json>\n\n"; lines starting with ':' are comments.
  const reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
  let buffer = '';
  for (;;) {
    const { value, done } = await reader.read();
    if (done) return;
    buffer += value;
    let end;
    while ((end = buffer.indexOf('\n\n')) >= 0) {
      const frame = buffer.slice(0, end);
      buffer = buffer.slice(end + 2);
      let type = '';
      let data = '';
      for (const line of frame.split('\n')) {
        if (line.startsWith('event: ')) type = line.slice(7);
        else if (line.startsWith('data: ')) data += line.slice(6);
      }
      if (type && data) onEvent({ ...JSON.parse(data), type } as ChatEvent);
    }
  }
}

export const api = {
  setup: () => request<SetupStatus>('GET', '/setup'),
  queue: () => request<QueueState>('GET', '/queue'),
  pauseQueue: () => request<QueueState>('POST', '/queue/pause'),
  resumeQueue: () => request<QueueState>('POST', '/queue/resume'),
  setMaxParallel: (maxParallel: number) => request<QueueState>('PUT', '/queue/max-parallel', { maxParallel }),
  /** Waiting: out of the queue. Running: stopped. A job either way goes on hold. */
  removeTask: (taskId: string) => request<QueueState>('POST', `/queue/${taskId}/remove`),
  /** index among the waiting tasks; 0 = next. */
  moveTask: (taskId: string, index: number) => request<QueueState>('POST', `/queue/${taskId}/move`, { index }),
  /** Starts it now, whatever the pause and the parallel limit. */
  runTaskNow: (taskId: string) => request<QueueState>('POST', `/queue/${taskId}/now`),
  resume: (id: string) => request<JobSummary>('POST', `/jobs/${id}/resume`),
  tailor: (id: string) => request<JobSummary>('POST', `/jobs/${id}/tailor`),
  addEvent: (id: string, type: string, note: string, at: string) =>
    request<JobSummary>('POST', `/jobs/${id}/events`, { type, note: note || null, at }),
  deleteEvent: (id: string, eventId: string) => request<JobSummary>('DELETE', `/jobs/${id}/events/${eventId}`),
  score: (id: string) => request<JobSummary>('POST', `/jobs/${id}/score`),
  estimateSalary: (id: string) => request<JobSummary>('POST', `/jobs/${id}/salary/estimate`),
  testWithRecruiter: (id: string) => request<JobSummary>('POST', `/jobs/${id}/recruiter-test`),
  /** Sends the latest test's points as a change request. */
  fixRecruiterPoints: (id: string) => request<JobSummary>('POST', `/jobs/${id}/recruiter-test/fix`),
  researchCompany: (id: string) => request<JobSummary>('POST', `/jobs/${id}/company/research`),
  list: () => request<JobSummary[]>('GET', '/jobs'),
  detail: (id: string) => request<JobDetail>('GET', `/jobs/${id}`),
  /** created = false: the URL was already in the list; nothing was added and id is the existing job. */
  /** recaptured: the URL's job had an incomplete capture, and this text replaced it. */
  paste: (text: string, url: string) =>
    request<{ id: string; created: boolean; duplicateOf: string[]; recaptured: boolean }>('POST', '/jobs/paste', { text, url: url || null }),
  requestChanges: (id: string, text: string) => request<JobSummary>('POST', `/jobs/${id}/changes`, { text }),
  retry: (id: string) => request<JobSummary>('POST', `/jobs/${id}/retry`),
  regenerate: (id: string) => request<JobSummary>('POST', `/jobs/${id}/regenerate`),
  reextract: (id: string) => request<JobSummary>('POST', `/jobs/${id}/reextract`),
  themes: () => request<ThemeList>('GET', '/themes'),
  tailoringSettings: () => request<TailoringSettings>('GET', '/settings/tailoring'),
  saveTailoringSettings: (values: Record<string, SettingValue>) =>
    request<TailoringSettings>('PUT', '/settings/tailoring', values),
  setJobTailoring: (id: string, overrides: Record<string, SettingValue>, regenerate: boolean) =>
    request<JobSummary>('PUT', `/jobs/${id}/tailoring`, { overrides, regenerate }),
  setTheme: (id: string, theme: string) => request<JobSummary>('POST', `/jobs/${id}/theme`, { theme }),
  render: (id: string) => request<JobSummary>('POST', `/jobs/${id}/render`),
  setApplicationStatus: (id: string, status: ApplicationStatus) =>
    request<JobSummary>('POST', `/jobs/${id}/application-status`, { status }),
  remove: (id: string) => request<void>('DELETE', `/jobs/${id}`),
};

/** Versioned by updatedAt so an iframe or link never shows a stale cached artifact. */
export const fileUrl = (job: JobSummary, name: string) =>
  `/api/jobs/${job.id}/files/${name}?v=${encodeURIComponent(job.updatedAt)}`;

/** The same page the server prints to resume.pdf. */
export const printUrl = (job: JobSummary, theme: string) =>
  `/print.html?job=${job.id}&theme=${encodeURIComponent(theme)}&v=${encodeURIComponent(job.updatedAt)}`;

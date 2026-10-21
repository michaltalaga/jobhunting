import { Fragment, useState } from 'react';
import { api, type CompanyProfile, type JobDetail, type JobSummary, type ResearchStatus, type SalaryEstimate } from './api';
import { useJobs } from './jobs';
import { TaskControls } from './Queue';
import { ExternalMarkdown, SourceList, formatDate, formatDateTime, formatPay, hostOf } from './ui';

const isRunning = (r: ResearchStatus | null | undefined) => r?.state === 'queued' || r?.state === 'running';

/**
 * The job's pay. What the advert states and what was estimated are shown apart and labelled, so a guess never
 * passes for a given.
 */
export function SalaryCard({ job, detail }: { job: JobSummary; detail: JobDetail }) {
  const { upsert } = useJobs();
  const [error, setError] = useState<string | null>(null);
  const { advertised, estimate } = detail.salary ?? { advertised: null, estimate: null };
  const research = job.salaryResearch;
  const running = isRunning(research);
  const extracted = !!detail.spec;

  function start() {
    setError(null);
    api.estimateSalary(job.id).then(upsert, (e: Error) => setError(e.message));
  }

  return (
    <section className="card">
      <h2>Salary</h2>
      {advertised && (
        <div className="pay given">
          <span className="tag ok">from the advert</span>
          {advertised.ranges.map((r, i) => (
            <div key={i} className="pay-range">
              {formatPay(r)}
              {r.contract && <span className="muted"> · {r.contract}</span>}
            </div>
          ))}
          {advertised.quote && <blockquote>“{advertised.quote}”</blockquote>}
        </div>
      )}
      {estimate && <Estimate estimate={estimate} />}
      {!advertised && !estimate && !running && (
        <p className="muted small">
          {extracted
            ? 'No salary from the advert. Estimate searches job boards and salary reports for this role and market.'
            : 'Score the job first, so its advert is read.'}
        </p>
      )}
      {running && (
        <p className="muted small working">
          <span className="spinner" aria-hidden /> {research?.state === 'queued' ? 'Waiting to estimate…' : 'Estimating: searching job boards and salary reports…'}
        </p>
      )}
      <TaskControls jobId={job.id} kind="salary" />
      {research?.state === 'failed' && <p className="alert error">Estimate failed: {research.error}</p>}
      {extracted && !running && (
        <button className={advertised || estimate ? 'secondary small' : 'small'} onClick={start}>
          {estimate ? 'Estimate again' : advertised ? 'Compare with the market' : 'Estimate salary'}
        </button>
      )}
      {error && <p className="alert error">{error}</p>}
    </section>
  );
}

function Estimate({ estimate }: { estimate: SalaryEstimate }) {
  return (
    <div className="pay guessed">
      <span className="tag warn" title="Not from the advert: a guess from market data">
        estimate · {estimate.confidence} confidence
      </span>
      {estimate.ranges.map((r, i) => (
        <div key={i} className="pay-range">
          ~{formatPay(r)}
          {r.contract && <span className="muted"> · {r.contract}</span>}
        </div>
      ))}
      {estimate.summary && <p className="small">{estimate.summary}</p>}
      {estimate.vsAdvertised && (
        <p className="small">
          <strong>Against the advert:</strong> {estimate.vsAdvertised}
        </p>
      )}
      {estimate.candidate && (
        <p className="small">
          <strong>For you:</strong> {estimate.candidate}
        </p>
      )}
      <details className="disclosure small">
        <summary>
          How it was estimated ·{' '}
          {estimate.sources.length === 0 ? 'no sources, judgement only' : `${estimate.sources.length} source${estimate.sources.length > 1 ? 's' : ''}`}
        </summary>
        {estimate.reasoning && <ExternalMarkdown>{estimate.reasoning}</ExternalMarkdown>}
        <SourceList sources={estimate.sources} />
      </details>
      <p className="muted small">Estimated {formatDate(estimate.at)}</p>
    </div>
  );
}

/** The employer's profile, researched on the web and shared by every job at the company. */
export function CompanyPanel({ job, detail }: { job: JobSummary; detail: JobDetail }) {
  const { upsert } = useJobs();
  const [error, setError] = useState<string | null>(null);
  const profile = detail.company;
  const research = job.companyResearch;
  const running = isRunning(research);

  if (!job.company) return <p className="muted">The advert names no company, so there's nothing to research.</p>;

  function start() {
    setError(null);
    api.researchCompany(job.id).then(upsert, (e: Error) => setError(e.message));
  }

  return (
    <div className="company">
      <div className="resume-toolbar">
        {profile ? (
          <span className="muted small">
            Researched {formatDateTime(profile.researchedAt)} · {profile.confidence} confidence · shared by every job at {job.company}
          </span>
        ) : (
          !running && (
            <span className="muted">
              No profile of {job.company} yet. Research looks it up on the web: what it does, its size and money, recent news, employee
              reviews, red flags and questions to ask. It takes a few minutes, and is kept for every job at this company.
            </span>
          )
        )}
        <span className="spacer" />
        {running ? (
          <span className="muted small working">
            <span className="spinner" aria-hidden /> {research?.state === 'queued' ? 'Waiting to research…' : `Researching ${job.company}…`}
          </span>
        ) : (
          <button className={profile ? 'secondary' : ''} onClick={start}>
            {profile ? 'Research again' : 'Research company'}
          </button>
        )}
      </div>
      <TaskControls jobId={job.id} kind="company" />
      {research?.state === 'failed' && <p className="alert error">Research failed: {research.error}</p>}
      {error && <p className="alert error">{error}</p>}
      {profile && <Profile profile={profile} />}
    </div>
  );
}

function Profile({ profile }: { profile: CompanyProfile }) {
  const facts: [string, string | null][] = [
    ['Industry', profile.industry],
    ['Size', profile.size],
    ['Headquarters', profile.headquarters],
    ['Founded', profile.founded],
    ['Ownership', profile.ownership],
  ];
  return (
    <>
      <h3 className="company-name">
        {profile.name}
        {profile.website && (
          <a href={profile.website} target="_blank" rel="noreferrer">
            {hostOf(profile.website)} ↗
          </a>
        )}
      </h3>
      {profile.caveat && <p className="alert warn">{profile.caveat}</p>}
      {profile.summary && <p>{profile.summary}</p>}
      <dl className="fit">
        {facts
          .filter(([, value]) => value)
          .map(([label, value]) => (
            <Fragment key={label}>
              <dt>{label}</dt>
              <dd>{value}</dd>
            </Fragment>
          ))}
      </dl>
      {(profile.greenFlags.length > 0 || profile.redFlags.length > 0) && (
        <div className="flags">
          <FlagList title="Green flags" items={profile.greenFlags} className="req-met" mark="✓" />
          <FlagList title="Red flags" items={profile.redFlags} className="req-missing" mark="!" />
        </div>
      )}
      {profile.profile && <ExternalMarkdown>{profile.profile}</ExternalMarkdown>}
      {profile.questions.length > 0 && (
        <>
          <h2>Questions to ask</h2>
          <ul>
            {profile.questions.map((q, i) => (
              <li key={i}>{q}</li>
            ))}
          </ul>
        </>
      )}
      {profile.sources.length > 0 && (
        <>
          <h2>Sources</h2>
          <SourceList sources={profile.sources} />
        </>
      )}
    </>
  );
}

function FlagList({ title, items, className, mark }: { title: string; items: string[]; className: string; mark: string }) {
  if (items.length === 0) return null;
  return (
    <div>
      <h2>{title}</h2>
      <ul className="requirements">
        {items.map((item, i) => (
          <li key={i} className={className}>
            <span className="req-mark">{mark}</span>
            <span>{item}</span>
          </li>
        ))}
      </ul>
    </div>
  );
}

import { useState } from 'react';
import { api, type JobDetail, type JobSummary, type KeywordCount, type RecruiterTest } from './api';
import { useJobs } from './jobs';
import { TaskControls } from './Queue';
import { formatDateTime, isWorking } from './ui';

/** Starts every warning of the server's PDF read-back (PdfText.Warning). */
const PDF_WARNING = 'PDF text: ';

/** How the resume does with the software that reads it first: what an ATS gets out of the PDF, and what an AI recruiter makes of it. */
export function FiltersPanel({ job, detail }: { job: JobSummary; detail: JobDetail }) {
  return (
    <div className="ats-check">
      <PdfCheck job={job} detail={detail} />
      <KeywordCheck job={job} detail={detail} />
      <RecruiterTestSection job={job} detail={detail} />
      {detail.pdfText && (
        <section>
          <h3>What an ATS sees</h3>
          <p className="muted small">The text read out of your PDF, in order.</p>
          <pre className="json">{detail.pdfText}</pre>
        </section>
      )}
    </div>
  );
}

function PdfCheck({ job, detail }: { job: JobSummary; detail: JobDetail }) {
  const problems = detail.warnings.filter((w) => w.startsWith(PDF_WARNING)).map((w) => w.slice(PDF_WARNING.length));
  return (
    <section>
      <h3>
        PDF text{' '}
        {problems.length > 0 ? (
          <span className="tag error">
            {problems.length} problem{problems.length > 1 ? 's' : ''}
          </span>
        ) : (
          job.hasPdfText && <span className="tag ok">reads fine</span>
        )}
      </h3>
      {problems.length > 0 && (
        <ul>
          {problems.map((p, i) => (
            <li key={i}>{p[0].toUpperCase() + p.slice(1)}</li>
          ))}
        </ul>
      )}
      {problems.length === 0 && (
        <p className="muted small">
          {job.hasPdfText
            ? 'Nothing is missing, split, run together or out of order.'
            : job.hasPdf
              ? 'This PDF was made before this check existed. Click Render again on the Resume tab.'
              : 'Checked once there is a PDF.'}
        </p>
      )}
    </section>
  );
}

function KeywordCheck({ job, detail }: { job: JobSummary; detail: JobDetail }) {
  const { upsert } = useJobs();
  const [error, setError] = useState<string | null>(null);
  const keywords = detail.keywords;
  const busy = isWorking(job.status) || job.status === 'queued';

  if (!keywords)
    return (
      <section>
        <h3>Keywords</h3>
        <p className="muted small">This job was scored before keywords were collected. Re-scoring finds them, with one AI call.</p>
        {!busy && (
          <button className="secondary small" onClick={() => api.score(job.id).then(upsert, (e: Error) => setError(e.message))}>
            Re-score
          </button>
        )}
        {error && <p className="alert error">{error}</p>}
      </section>
    );

  const found = keywords.filter((k) => k.inResume > 0);
  const missing = keywords.filter((k) => k.inResume === 0);
  const must = keywords.filter((k) => k.must);
  const mustFound = must.filter((k) => k.inResume > 0);
  return (
    <section>
      <h3>
        Keywords{' '}
        {keywords.length > 0 && (
          <span className={mustFound.length === must.length ? 'tag ok' : 'tag warn'}>
            {found.length} of {keywords.length} found
          </span>
        )}
      </h3>
      <p className="muted small">
        {keywords.length === 0
          ? 'The advert has no terms to search for.'
          : `Must-haves: ${mustFound.length} of ${must.length}. Counted in your ${job.hasPdfText ? 'PDF' : 'resume'}, as a plain text search would.`}
      </p>
      {missing.length > 0 && <KeywordTable title="Missing" keywords={missing} />}
      {found.length > 0 && <KeywordTable title="Found" keywords={found} />}
    </section>
  );
}

function KeywordTable({ title, keywords }: { title: string; keywords: KeywordCount[] }) {
  // Must-haves first, then the ones the advert repeats most.
  const sorted = [...keywords].sort((a, b) => Number(b.must) - Number(a.must) || b.inAdvert - a.inAdvert);
  return (
    <table>
      <thead>
        <tr>
          <th>{title}</th>
          <th>In the advert</th>
          <th>In your resume</th>
        </tr>
      </thead>
      <tbody>
        {sorted.map((k) => (
          <tr key={k.term}>
            <td>
              {k.term}
              {k.must && <span className="tag">must-have</span>}
            </td>
            <td>{k.inAdvert}×</td>
            <td className={k.inResume === 0 ? 'error-text' : undefined}>{k.inResume}×</td>
          </tr>
        ))}
      </tbody>
    </table>
  );
}

function RecruiterTestSection({ job, detail }: { job: JobSummary; detail: JobDetail }) {
  const { upsert } = useJobs();
  const [error, setError] = useState<string | null>(null);
  const test = detail.recruiterTest;
  const status = job.recruiterTestStatus;
  const running = status?.state === 'queued' || status?.state === 'running';
  const busy = isWorking(job.status) || job.status === 'queued';
  const run = (action: Promise<JobSummary>) => {
    setError(null);
    action.then(upsert, (e: Error) => setError(e.message));
  };

  return (
    <section>
      <h3>
        AI recruiter test{' '}
        {test && <span className={test.decision === 'shortlist' ? 'tag ok' : 'tag error'}>{test.decision === 'shortlist' ? 'shortlisted' : 'rejected'}</span>}
        {test?.outdated && <span className="tag warn">older version</span>}
      </h3>
      <p className="muted small">Claude reads only the advert and your PDF's text, as an employer's AI filter would. One AI call; it runs only when you click.</p>
      {test && <TestResult test={test} />}
      {status?.state === 'failed' && <p className="alert error">Test failed: {status.error}</p>}
      <TaskControls jobId={job.id} kind="recruiterTest" />
      {!running && job.hasPdfText && !busy && (
        <div className="row">
          <button className={test && !test.outdated ? 'secondary small' : 'small'} onClick={() => run(api.testWithRecruiter(job.id))}>
            {test ? 'Test again' : 'Test my resume'}
          </button>
          {test && !test.outdated && hasFixes(test) && (
            <button
              className="small"
              title="Sends these points as a change request. Only what your own history supports gets added."
              onClick={() => run(api.fixRecruiterPoints(job.id))}
            >
              Fix these
            </button>
          )}
        </div>
      )}
      {!job.hasPdfText && <p className="muted small">{job.hasPdf ? 'Render the PDF again first.' : 'Needs a PDF first.'}</p>}
      {error && <p className="alert error">{error}</p>}
    </section>
  );
}

const hasFixes = (t: RecruiterTest) => t.fixes.length > 0 || t.mustHaves.some((m) => m.status !== 'proven');

const requirementClass = { proven: 'met', unclear: 'partial', missing: 'missing' } as const;
const requirementMark = { proven: '✓', unclear: '~', missing: '✗' } as const;

function TestResult({ test }: { test: RecruiterTest }) {
  return (
    <>
      {test.summary && <p>{test.summary}</p>}
      <ul className="requirements">
        {test.mustHaves.map((m, i) => (
          <li key={i} className={`req-${requirementClass[m.status]}`}>
            <span className="req-mark" title={m.status}>
              {requirementMark[m.status]}
            </span>
            <span>
              {m.requirement}
              {m.quote && <span className="muted"> · “{m.quote}”</span>}
            </span>
          </li>
        ))}
      </ul>
      {test.reasons.length > 0 && (
        <>
          <strong className="small">Why</strong>
          <ul>
            {test.reasons.map((r, i) => (
              <li key={i}>{r}</li>
            ))}
          </ul>
        </>
      )}
      {test.fixes.length > 0 && (
        <>
          <strong className="small">What would help</strong>
          <ul>
            {test.fixes.map((f, i) => (
              <li key={i}>{f}</li>
            ))}
          </ul>
        </>
      )}
      <p className="muted small">Tested {formatDateTime(test.at)}</p>
    </>
  );
}

# jobhunting

Tailors your resume to every job advert you find, and keeps a record of each application.

1. On a job advert in Chrome, click the **Job Hunting Capture** button. The page is captured exactly as rendered (SPAs and embedded iframes included) and queued.
2. A local worker runs the headless Claude CLI:
   - **extract**: pulls the advert out of the page noise, along with company, role, location, recruiter, posted date and closing date;
   - **tailor**: writes a resume for that job from your master resume (plus optional extra career notes), and notes on fit, keyword coverage, gaps and claims to double-check.
3. The resume is printed to PDF with headless Chrome, using a theme you pick per job. The server then reads the PDF back, the way an ATS (the software employers collect and search resumes with) does, and warns about text that gets lost or garbled.
4. A dashboard at <http://localhost:5317> lists every job with its processing and application status. Each job's page shows the spec, the resume exactly as the PDF will look, and a timeline. You can request changes, and track applied → interview → rejected / offer.

Everything runs on your machine. Your data stays in `data/`, which this repo ignores.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download) and [Node.js](https://nodejs.org) 20+
- [Claude Code](https://claude.com/claude-code) CLI, logged in (run `claude` once). The default model is Opus 5.6, which needs CLI 2.1.354 or newer.
- Chrome (or Edge): for the capture button, and to print PDFs

## Setup

1. Clone this repo.
2. Put your resume in [JSON Resume](https://jsonresume.org/schema) format at `data/resume.json`.
3. Optional: put any extra material about your career in `data/background/` as `.md` or `.txt` files: project and achievement notes with numbers, older or longer CVs, a LinkedIn export, performance reviews. Tailoring draws on all of it, but never invents anything beyond it and your resume. The folder is created on first run, with a note explaining it.
4. Start the server:
   ```bash
   dotnet run --project src/Server
   ```
   In PowerShell, `.\run.ps1` does the same from any folder. The first run also installs and builds the web UI. Open <http://localhost:5317>. If anything is missing, the dashboard says what.
5. Install the capture button: open `chrome://extensions`, enable **Developer mode**, choose **Load unpacked**, and select `src/extension`. Pin it to the toolbar. After pulling a new version, click the extension's reload icon there; Chrome doesn't update unpacked extensions by itself.

## Use

- **Capture:** click the button on a job advert. The badge shows ✓ when the job is queued, `dup` when that URL is already in your list (nothing is added; delete the old job first to capture it again), and ✗ when the server isn't running. Expand any "show more" section first, because only text that's on the page gets captured.

  If extraction finds only part of an advert (e.g. the description hadn't loaded yet), the job stops with **Incomplete capture** instead of being scored on half an advert. Open the advert (the job page links it), let it load, and capture it again: the new capture replaces the old one and the job carries on, instead of being refused as `dup`. Pasting the advert's text with the same URL does the same.
- **No web page?** Use **Paste a job advert** on the dashboard.
- **Nothing runs on its own:** a capture lands as **New**. **Score** extracts the advert and gives a **match score** (0–100: how well your profile fits, with must-haves met/partial/missing and the biggest gap), then waits at **Ready to tailor**. Click **Tailor** on the jobs worth it; sort the list by **Match** to pick. (Setting `tailorAutomatically` makes tailoring follow scoring.)
- **Manage the queue:** all AI work goes through one queue: processing jobs, salary estimates, company research, AI recruiter tests and questions. The strip at the top of the job list shows it exactly as the server holds it: what's running (its step, model and time, with **Stop**) and what's waiting, in order. You can:
  - move a waiting task up or down (**↑ ↓**), or to the front (**Run next**);
  - **Run now**: start it straight away, whatever the pause and the limit;
  - **Remove** a waiting task, or **Stop** a running one; a job either way goes on hold, keeping everything done so far, and waits for **Resume** on its page;
  - set **At once**: how many tasks run at the same time (Run now and questions don't count);
  - **Pause queue**: running tasks finish, and nothing new starts except Run now and questions.

  The limit and the pause are kept across restarts, in `data/queue.json`. The same controls appear on a job's page, next to its processing, salary and company research.
- **Adjust the result:** on a job's page, describe what to change; the job goes back into the queue. **Regenerate** tailors from scratch; **Re-extract** re-reads the capture.
- **Get the PDF:** it's made automatically each time a resume is written, before the pre-send review, so the review sees its page count and text. **Download PDF** saves it as `Company_Role_Your_Name_CV.pdf`. If Chrome fails, the job carries on and its page shows the error; **Render PDF** tries again.
- **Pick a look:** the theme picker on a job's page re-renders its PDF in seconds, without calling Claude. Two themes ship in [`themes/`](themes/README.md); add your own in `data/themes/`.
- **Tune the tailoring:** **Settings** sets the defaults for every job: length (target and limit in pages), the **Fit for This Role** block (the advert's top must-haves, each with one line of proof, which with the summary and skills fills page 1 so experience starts on page 2), how many years and roles get full detail, bullets per role, how earlier roles appear, how many projects and awards, and free-text instructions. Each job's **Tailoring** card can override any of them for that job. A job page warns when its PDF exceeds the page limit.
- **Check it against filters:** the job's **ATS & AI** tab shows how software will see the resume:
  - **PDF text:** after each render the server reads the PDF back and compares it with the resume. It warns about text that's missing, split, run together, out of order or unreadable, and shows the plain text an ATS gets. For a PDF made before this check existed, click **Render again**.
  - **Keywords:** scoring lists the terms an ATS may search for. The tab shows which are in the resume and which aren't. The pre-send review adds a missing one only when your own material proves it. A job scored before this check existed needs one AI call: click **Re-score** on the tab.
  - **AI recruiter test:** runs only when you click it. Claude plays a recruiter's screening filter and sees only the advert and the PDF's text. It answers shortlist or reject, with reasons and the must-haves the resume doesn't prove. **Fix these** sends its points to tailoring as a change request. It's one model's opinion: real filters differ.
- **Salary:** extraction reads out any pay the advert states (each contract type separately, e.g. B2B and employment, with the advert's own words). When it states none, **Estimate salary** on the job's page searches job boards, the company's other adverts and salary reports, and gives a range with its confidence, sources, and where you'd likely land in it. The two are kept apart and always labelled: a figure **from the advert** has a solid green frame; an **estimate** has a dashed amber one, a `~`, and its confidence. In the job list, estimates show as `~40–55k PLN/mo est.`. When the advert does state pay, **Compare with the market** estimates it independently and says how the two compare.
- **Company:** the job's **Company** tab has **Research company**: what it does, size and money, ownership, engineering, employee reviews, recent news, green and red flags, questions worth asking, all with sources. The profile belongs to the company, not the job, so every job there shows it (legal-form endings are ignored: "Acme Sp. z o.o." and "Acme" share one).
- **Ask anything:** the job's **Ask** tab is a conversation with Claude about that job: whether to apply, what the interviews will cover, what to ask, how to handle a gap, or "speculate: why is this role open?". It sees the advert, your resume and background, the match, the salary, the company profile and your application log, and can search the web. Nothing is saved: the conversation lasts until you reload the page. Questions start at once, even when the queue is full or paused, and show in the queue while they're answered. Salary estimates and company research wait in the queue like any other task, and take a minute or a few.
- **Track it:** set the application status as things progress, and log what happens in the job's Application card: *They confirmed*, *Recruiter reached out*, *Interview scheduled/done*, *I followed up*, *Rejected*, *Offer*, or a note, each with a date. Applied jobs where the employer hasn't responded since are tagged **no reply · Nd**, and the **No reply** filter lists them.

Up to four AI tasks run at once by default (**At once** on the queue strip). Extraction takes under a minute, and tailoring a few minutes.

## Your data

```
data/                                  ignored by this repo
  resume.json                          master resume (JSON Resume), the authority on titles and dates
  background/                          optional: any .md/.txt files with extra career material
  tailoring.json                       tailoring settings (created on first run; edit here or on the Settings page)
  settings.json                        optional server overrides (see Configuration)
  queue.json                           the queue's At once limit and pause (written by the dashboard)
  applications/
    _inbox/<id>/                       until extraction knows company and role
    2026-10-01-acme-staff-engineer/    afterwards (-2, -3 … if the name is taken)
      job.json      state and timeline: captured, each processing step, application status changes;
                    match score; salary as advertised and as estimated, kept apart
      page.txt      captured visible text (all frames)
      page.html     captured HTML, minus scripts/styles/SVGs
      spec.md       the extracted advert
      resume.json   tailored resume (overwritten by change requests)
      resume.pdf    the resume printed with the job's theme
      resume.txt    that PDF's text, as an ATS reads it
      notes.md      fit, keyword coverage, gaps, things to check
  companies/
    inpost.json                        a company profile with its sources, shared by every job at that company
  themes/                              optional: your own PDF themes
```

The folders are the source of truth. The server rebuilds its index from them on start, and resumes any job that was interrupted.

The server log is written to `data/logs/server-YYYY-MM-DD.log` as well as the console: each step, and each Claude call with its duration and cost.

To keep history of your applications, make `data/` its own **private** git repository:

```bash
cd data
git init
git remote add origin <your private repo URL>
```

## Guard rails

The tailoring prompt forbids inventing employers, titles, dates, metrics or skills. It may select, reorder and rephrase, mirroring the advert's terminology where that's truthful.

The model sees the master resume as Markdown, with every entry tagged by a reference (`[W3]` is the third work entry), and picks entries by that reference. After every run the server:

- copies contact details and each picked entry's facts from the master resume over whatever the model wrote: employers, titles, locations, dates, degrees, project names, certificate and award names. The model only writes the text;
- writes the closing "More projects" line itself, with the real count;
- flags every number in the text that appears nowhere in your master resume, background files, instructions or your own change requests (the AI recruiter test's don't count), and any entry it can't find in the master resume.

The warnings show on the job's page, and the pre-send review must fix each flagged number.

The server also checks the other AI steps: a keyword counts only if it's in the advert word for word, and the AI recruiter test's quotes are dropped unless the resume really says them.

## Configuration

Defaults live in `src/Server/appsettings.json`, under `JobHunting`. To override them, use an optional `data/settings.json` with the same shape:

```json
{
  "JobHunting": {
    "Claude": { "Tailor": { "Effort": "high" } }
  }
}
```

| Setting | Default | |
|---|---|---|
| `MasterResumePath` | `data/resume.json` | paths are relative to the repo root |
| `BackgroundDir` | `data/background` | |
| `ApplicationsDir` | `data/applications` | |
| `CompaniesDir` | `data/companies` | |
| `Claude:Extract`, `Claude:Tailor` | `claude-opus-5-6`, effort `xhigh` | model and effort for each step |
| `Claude:Review`, `Claude:Match` | `claude-opus-5-6`, effort `xhigh` | |
| `Claude:Salary`, `Claude:Company` | `claude-opus-5-6`, effort `xhigh`, tools `WebSearch,WebFetch` | salary estimates and company research |
| `Claude:RecruiterTest` | `claude-opus-5-6`, effort `xhigh` | the AI recruiter test |
| `Claude:Chat` | `claude-opus-5-6`, effort `xhigh`, tools `WebSearch,WebFetch` | the Ask tab; a lower effort makes answers quicker |
| `Claude:<step>:Tools` | none, except salary, company and chat | built-in tools a step may use; `""` turns web access off |
| `Claude:<step>:Provider` | `claude-cli` | which model provider runs the step: an `IModelBackend` registered in `Program.cs` |
| `Claude:TimeoutMinutes` | `20` | per CLI call; a stuck call is killed and the job marked Failed |
| `Workers` | `4` | how many AI tasks run at the same time, until you set **At once** on the dashboard (then `data/queue.json` wins) |
| `Render:Theme` | `classic` | default PDF theme |
| `Render:ChromePath` | found automatically | Chrome or Edge executable |

Environment variables override both files, e.g. `JobHunting__Claude__Tailor__Effort=high`.

## Layout

```
src/Server/      ASP.NET Core 10: API, the AI engine (one queue for all AI work; pluggable model providers, the Claude CLI
                 first), PDF rendering and reading back; serves the web UI
src/web/         React + Vite: the dashboard, and print.html (the resume page the PDF is printed from)
src/extension/   Chrome extension: the capture button
prompts/         the engine's instructions: extract, match, tailor, review; salary, company, recruiter-test, chat
themes/          built-in PDF themes (CSS), and how to write your own
```

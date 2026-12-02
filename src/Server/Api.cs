using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace JobHunting.Server;

public static class Api
{
    /// <summary>Files in a job folder the SPA may fetch.</summary>
    private static readonly Dictionary<string, string> JobFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["resume.pdf"] = "application/pdf",
        [ResumeText.FileName] = "text/plain; charset=utf-8",
        ["resume.json"] = "application/json; charset=utf-8",
        ["notes.md"] = "text/markdown; charset=utf-8",
        ["spec.md"] = "text/markdown; charset=utf-8",
        ["page.txt"] = "text/plain; charset=utf-8",
        ["page.html"] = "text/html; charset=utf-8",
    };

    /// <summary>What tailoring writes; deleted to tailor again from scratch.</summary>
    private static readonly string[] TailoredFiles = ["resume.json", "notes.md", "resume.pdf", ResumeText.FileName];

    public static void MapApi(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/setup", async (Paths paths, ClaudeCli claude, ResumeRenderer renderer) =>
        {
            var problems = new List<string>();
            if (!File.Exists(paths.MasterResume))
                problems.Add($"No master resume at {paths.MasterResume}. Save your resume there in JSON Resume format " +
                             "(https://jsonresume.org/schema), or point JobHunting:MasterResumePath at it in data/settings.json.");
            var version = await claude.VersionAsync();
            if (version is null)
                problems.Add("The Claude CLI ('claude') was not found on PATH. Install Claude Code, run 'claude' once to log in, then restart this server.");
            if (renderer.Chrome is null)
                problems.Add("Chrome (or Edge) was not found, so no PDFs will be rendered. Install Chrome, or set JobHunting:Render:ChromePath in data/settings.json.");
            return new SetupStatus(problems, paths.MasterResume, [.. DataFolder.BackgroundFiles(paths).Select(f => Path.GetRelativePath(paths.Background, f))], version);
        });

        api.MapGet("/jobs", (JobStore store) => store.List());

        api.MapGet("/jobs/{id}", (string id, JobStore store, CompanyStore companies) =>
            store.Detail(id) is { } detail ? Results.Ok(detail with { Company = companies.Find(detail.Job.Company) }) : Results.NotFound());

        api.MapGet("/jobs/{id}/files/{name}", (string id, string name, bool? download, JobStore store, HttpContext http) =>
        {
            if (!JobFiles.TryGetValue(name, out var contentType) || store.Get(id) is not { } job) return Results.NotFound();
            var path = Path.Combine(job.Folder, name);
            if (!File.Exists(path)) return Results.NotFound();
            // The captured page is untrusted markup: never let it run script on this origin.
            if (name.Equals("page.html", StringComparison.OrdinalIgnoreCase))
                http.Response.Headers.ContentSecurityPolicy = "sandbox";
            return Results.File(path, contentType, download == true ? DownloadName(job.State, job.Folder, name) : null);
        });

        api.MapGet("/themes", (ThemeCatalog themes) => themes.List());

        api.MapGet("/settings/tailoring", (TailoringSettings tailoring) =>
            new TailoringSettingsResponse(TailoringSettings.Definitions, tailoring.Global()));

        api.MapPut("/settings/tailoring", (System.Text.Json.Nodes.JsonObject values, TailoringSettings tailoring) =>
        {
            tailoring.SaveGlobal(values);
            return new TailoringSettingsResponse(TailoringSettings.Definitions, tailoring.Global());
        });

        // Overrides apply from the next tailoring run; Regenerate starts that run now.
        api.MapPut("/jobs/{id}/tailoring", (string id, TailoringOverridesBody body, JobStore store, AiEngine engine) =>
        {
            if (store.Get(id) is not { } current) return Results.NotFound();
            if (body.Regenerate && IsBusy(current.State)) return Results.Conflict("The job is being processed.");
            var overrides = TailoringSettings.Clean(body.Overrides ?? [], keepNulls: false);
            var job = store.Update(id, s =>
            {
                s.Tailoring = overrides.Count > 0 ? overrides : null;
                s.Timeline.Add(new TimelineEvent(DateTimeOffset.Now, "tailoring.changed", overrides.ToJsonString()));
            });
            return body.Regenerate ? Redo(id, store, engine, "regenerated", TailoredFiles) : Results.Ok(job);
        });

        // Only records the choice: an existing PDF stays (shown as out of date) until you render again.
        api.MapPost("/jobs/{id}/theme", (string id, ThemeBody body, JobStore store, ThemeCatalog themes) =>
        {
            if (body.Theme is not null && themes.Folder(body.Theme) is null) return Results.BadRequest($"Unknown theme '{body.Theme}'.");
            var job = store.Update(id, s =>
            {
                s.Theme = body.Theme;
                s.Timeline.Add(new TimelineEvent(DateTimeOffset.Now, "theme.changed", body.Theme));
            });
            return job is null ? Results.NotFound() : Results.Ok(job);
        });

        // Render the PDF again (the pipeline makes it whenever it writes a resume), unless the resume is being rewritten right now.
        api.MapPost("/jobs/{id}/render", (string id, JobStore store, RenderQueue renders, ResumeRenderer renderer) =>
        {
            if (store.Get(id) is not { } current) return Results.NotFound();
            if (renderer.Chrome is null) return Results.Conflict("Chrome was not found, so PDFs can't be rendered.");
            if (!File.Exists(Path.Combine(current.Folder, "resume.json"))) return Results.Conflict("There's no tailored resume to render yet.");
            if (IsBusy(current.State)) return Results.Conflict("The resume is being written. Render once it's done.");
            if (current.State.Render is RenderState.Queued or RenderState.Rendering) return Results.Conflict("A PDF is already being rendered.");
            var job = store.Update(id, s =>
            {
                s.Render = RenderState.Queued;
                s.RenderError = null;
            });
            renders.Enqueue(id);
            return Results.Ok(job);
        });

        api.MapPost("/jobs/capture", (CaptureRequest request, JobStore store, AiEngine engine, ILoggerFactory loggers) =>
        {
            var received = DateTimeOffset.Now;
            var log = loggers.CreateLogger("Capture");
            var frames = request.Frames ?? [];
            var top = frames.FirstOrDefault(f => f.IsTop) ?? frames.FirstOrDefault();
            var url = Capture.CleanUrl(request.Url ?? top?.Url);
            log.LogInformation("Capture of {Url} received: {Frames} frame(s), {Html:N0} KB of HTML, {Text:N0} chars of text{Timing}",
                url, frames.Count, frames.Sum(f => f.Html?.Length ?? 0) / 1024, frames.Sum(f => f.Text?.Length ?? 0), Capture.Timing(request.Timing, received));

            var text = Capture.CombineText(frames);
            if (string.IsNullOrWhiteSpace(text))
            {
                log.LogWarning("Capture of {Url} rejected: the page has no text", url);
                return Results.BadRequest("The captured page has no text.");
            }

            var started = DateTimeOffset.Now;
            var html = top?.Html is { } h ? Capture.StripHtml(h) : null;
            var job = store.Create(JobSource.Extension, url, request.Title ?? top?.Title, text, html, out var created);
            var response = created ? Created(job, true) : RecaptureOrDuplicate(job, text, html, store, engine);
            var saved = (DateTimeOffset.Now - started).TotalMilliseconds;
            if (created) log.LogInformation("Capture saved as new job {Id} in {Ms:N0} ms", job.Id, saved);
            else if (response.Recaptured) log.LogInformation("Capture replaced the earlier one of job {Id} in {Ms:N0} ms", job.Id, saved);
            else log.LogInformation("Capture not added: already in the list as job {Id} ({Company} · {Role})", job.Id, job.Company ?? "?", job.Role ?? "?");
            return Results.Ok(response);
        });

        // Pasting text for an advert whose capture came out incomplete replaces that capture, as capturing again does.
        api.MapPost("/jobs/paste", (PasteRequest request, JobStore store, AiEngine engine) =>
        {
            if (string.IsNullOrWhiteSpace(request.Text)) return Results.BadRequest("Paste the job advert text.");
            var url = string.IsNullOrWhiteSpace(request.Url) ? null : Capture.CleanUrl(request.Url);
            var job = store.Create(JobSource.Paste, url, null, request.Text.Trim(), null, out var created);
            return Results.Ok(created ? Created(job, true) : RecaptureOrDuplicate(job, request.Text.Trim(), null, store, engine));
        });

        api.MapPost("/jobs/{id}/changes", (string id, ChangeRequestBody body, JobStore store, AiEngine engine) =>
        {
            if (string.IsNullOrWhiteSpace(body.Text)) return Results.BadRequest("Describe the change you want.");
            return RequestChange(id, new ChangeRequest { At = DateTimeOffset.Now, Text = body.Text.Trim() }, store, engine);
        });

        // ---- the AI recruiter test: it reads the advert and the PDF's text, and you decide what to do about its points ----

        api.MapPost("/jobs/{id}/recruiter-test", (string id, JobStore store, AiEngine engine) =>
        {
            if (store.Get(id) is not { } current) return Results.NotFound();
            if (IsBusy(current.State)) return Results.Conflict("The resume is being written. Test it once it's done.");
            if (!File.Exists(Path.Combine(current.Folder, ResumeText.FileName))) return Results.Conflict("Render the PDF first: the test reads its text.");
            return StartResearch(id, AiTaskKind.RecruiterTest, store, engine);
        });

        api.MapPost("/jobs/{id}/recruiter-test/fix", (string id, JobStore store, AiEngine engine) =>
        {
            if (store.Get(id) is not { } current) return Results.NotFound();
            if (current.State.RecruiterTest is not { } test) return Results.Conflict("The resume hasn't been tested yet.");
            if (test.Outdated) return Results.Conflict("The resume has changed since the test. Test it again first.");
            if (RecruiterTester.FixRequest(test) is not { } text) return Results.Conflict("The test found nothing to fix.");
            if (current.State.ChangeRequests.Any(c => c.FromRecruiterTest && c.Status == ChangeRequestStatus.Pending))
                return Results.Conflict("Those fixes are already in the queue.");
            return RequestChange(id, new ChangeRequest { At = DateTimeOffset.Now, Text = text, FromRecruiterTest = true }, store, engine);
        });

        // ---- research and questions: the salary and the company profile are saved, a conversation is not ----

        api.MapPost("/jobs/{id}/salary/estimate", (string id, JobStore store, AiEngine engine) =>
            StartResearch(id, AiTaskKind.Salary, store, engine));

        api.MapPost("/jobs/{id}/company/research", (string id, JobStore store, AiEngine engine) =>
            StartResearch(id, AiTaskKind.Company, store, engine));

        // Streams the answer as server-sent events: "text" pieces, "thinking", "tool" calls (web searches, pages read),
        // then "done" with the final text and cost, or "error". Closing the request, or removing it from the queue, stops it.
        api.MapPost("/jobs/{id}/chat", async (string id, ChatRequest body, JobStore store, JobChat chat, AiEngine engine, HttpContext http) =>
        {
            if (store.Get(id) is not { } current) return Results.NotFound();
            if (!File.Exists(Path.Combine(current.Folder, "spec.md"))) return Results.Conflict("The advert hasn't been extracted yet. Score the job first.");
            var messages = body.Messages ?? [];
            if (JobChat.Validate(messages) is { } problem) return Results.BadRequest(problem);

            var ct = http.RequestAborted;
            http.Response.Headers.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-cache";
            async Task Send(string type, object data)
            {
                await http.Response.WriteAsync($"event: {type}\ndata: {JsonSerializer.Serialize(data, Json.Compact)}\n\n", ct);
                await http.Response.Body.FlushAsync(ct);
            }

            await http.Response.WriteAsync(": started\n\n", ct);
            await http.Response.Body.FlushAsync(ct);
            try
            {
                var answer = await engine.RunInteractiveAsync(id, AiTaskKind.Chat, task => chat.AnswerAsync(task, messages, e => Send(e.Type, e)), ct);
                await Send("done", new { answer.Text, answer.CostUsd, answer.DurationMs });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // stopped from the page, or the page went away
            }
            catch (OperationCanceledException)
            {
                await Send("error", new { message = "Stopped from the queue." });
            }
            catch (Exception ex)
            {
                await Send("error", new { message = ex.Message });
            }
            return Results.Empty;
        });

        // ---- the AI queue: every task, in order. Each can be removed, moved, or started now ----

        api.MapGet("/queue", (AiEngine engine) => engine.State);

        api.MapPost("/queue/pause", (AiEngine engine) =>
        {
            engine.SetPaused(true);
            return engine.State;
        });

        api.MapPost("/queue/resume", (AiEngine engine) =>
        {
            engine.SetPaused(false);
            return engine.State;
        });

        api.MapPut("/queue/max-parallel", (MaxParallelBody body, AiEngine engine) =>
        {
            engine.SetMaxParallel(body.MaxParallel);
            return engine.State;
        });

        // Waiting: taken out of the queue. Running: stopped. A job either way goes on hold, keeping everything done so far.
        api.MapPost("/queue/{taskId}/remove", (string taskId, AiEngine engine) =>
            engine.Remove(taskId) ? Results.Ok(engine.State) : Results.NotFound("That task is no longer in the queue."));

        // index: the new place among the waiting tasks, 0 = next.
        api.MapPost("/queue/{taskId}/move", (string taskId, MoveBody body, AiEngine engine) =>
            engine.Move(taskId, body.Index) ? Results.Ok(engine.State) : Results.Conflict("That task isn't waiting in the queue."));

        // Starts it now, whatever the pause and the parallel limit.
        api.MapPost("/queue/{taskId}/now", (string taskId, AiEngine engine) =>
            engine.RunNow(taskId) ? Results.Ok(engine.State) : Results.Conflict("That task isn't waiting in the queue."));

        api.MapPost("/jobs/{id}/resume", (string id, JobStore store, AiEngine engine) =>
        {
            if (store.Get(id) is not { } current) return Results.NotFound();
            if (current.State.Status != ProcessingStatus.OnHold) return Results.Conflict("The job isn't on hold.");
            var job = store.Update(id, s =>
            {
                s.Status = ProcessingStatus.Queued;
                s.Timeline.Add(new TimelineEvent(DateTimeOffset.Now, "resumed"));
            });
            engine.Enqueue(id, AiTaskKind.Process);
            return Results.Ok(job);
        });

        // ---- application log ----

        api.MapPost("/jobs/{id}/events", (string id, ApplicationEventBody body, JobStore store) =>
        {
            if (body.Type is null || !ApplicationEventTypes.All.TryGetValue(body.Type, out var type))
                return Results.BadRequest($"Unknown event type. Use one of: {string.Join(", ", ApplicationEventTypes.All.Keys)}.");
            var note = string.IsNullOrWhiteSpace(body.Note) ? null : body.Note.Trim();
            if (body.Type == "note" && note is null) return Results.BadRequest("Write the note.");
            var job = store.Update(id, s =>
            {
                var at = body.At ?? DateTimeOffset.Now;
                s.ApplicationEvents.Add(new ApplicationEvent(System.Security.Cryptography.RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz0123456789", 8), at, body.Type, note));
                // The employer doesn't respond to an application that was never sent.
                if (type.Response && s.ApplicationStatus == ApplicationStatus.NotApplied) s.ApplicationStatus = ApplicationStatus.Applied;
                if (type.Status is { } status) s.ApplicationStatus = status;
            });
            return job is null ? Results.NotFound() : Results.Ok(job);
        });

        api.MapDelete("/jobs/{id}/events/{eventId}", (string id, string eventId, JobStore store) =>
            store.Update(id, s => s.ApplicationEvents.RemoveAll(e => e.Id == eventId)) is { } job ? Results.Ok(job) : Results.NotFound());

        // The go-ahead for a scored job's first tailoring.
        api.MapPost("/jobs/{id}/tailor", (string id, JobStore store, AiEngine engine) =>
        {
            if (store.Get(id) is not { } current) return Results.NotFound();
            if (IsBusy(current.State)) return Results.Conflict("The job is being processed.");
            var job = store.Update(id, s =>
            {
                s.TailorApproved = true;
                s.Status = ProcessingStatus.Queued;
                s.Error = null;
                s.Timeline.Add(new TimelineEvent(DateTimeOffset.Now, "tailor.requested"));
            });
            engine.Enqueue(id, AiTaskKind.Process);
            return Results.Ok(job);
        });

        // (Re)compute the match score, e.g. for jobs captured before scoring existed or after editing your resume.
        api.MapPost("/jobs/{id}/score", (string id, JobStore store, AiEngine engine) =>
        {
            if (store.Get(id) is not { } current) return Results.NotFound();
            if (IsBusy(current.State)) return Results.Conflict("The job is being processed.");
            var hasResume = File.Exists(Path.Combine(current.Folder, "resume.json"));
            var job = store.Update(id, s =>
            {
                s.Match = null;
                if (!hasResume) s.TailorApproved = false; // Score only scores; tailoring waits for Tailor
                if (s.Status is ProcessingStatus.New or ProcessingStatus.OnHold or ProcessingStatus.Processed or ProcessingStatus.ReadyToTailor or ProcessingStatus.Failed)
                    s.Status = ProcessingStatus.Queued;
                s.Error = null;
            });
            engine.Enqueue(id, AiTaskKind.Process);
            return Results.Ok(job);
        });

        api.MapPost("/jobs/{id}/retry", (string id, JobStore store, AiEngine engine) =>
        {
            if (store.Get(id) is not { } current) return Results.NotFound();
            if (current.State.Status != ProcessingStatus.Failed) return Results.Conflict("Only failed jobs can be retried.");
            var job = store.Update(id, s =>
            {
                foreach (var c in s.ChangeRequests.Where(c => c.Status == ChangeRequestStatus.Failed))
                {
                    c.Status = ChangeRequestStatus.Pending;
                    c.Error = null;
                }
                s.Timeline.Add(new TimelineEvent(DateTimeOffset.Now, "retried"));
                s.Status = ProcessingStatus.Queued;
                s.Error = null;
            });
            engine.Enqueue(id, AiTaskKind.Process);
            return Results.Ok(job);
        });

        // Tailor again from scratch: the pipeline sees no resume.json and redoes that step.
        api.MapPost("/jobs/{id}/regenerate", (string id, JobStore store, AiEngine engine) =>
            Redo(id, store, engine, "regenerated", TailoredFiles));

        // Extract again (e.g. to pick up recruiter and dates); the tailored resume is kept.
        api.MapPost("/jobs/{id}/reextract", (string id, JobStore store, AiEngine engine) =>
            Redo(id, store, engine, "reextracted", ["spec.md"]));

        api.MapPost("/jobs/{id}/application-status", (string id, ApplicationStatusBody body, JobStore store, AiEngine engine) =>
        {
            if (store.Get(id) is not { } current) return Results.NotFound();
            if (body.Status != ApplicationStatus.Dropped)
                return Results.Ok(store.Update(id, s => s.ApplicationStatus = body.Status));

            // Dropping: never process it again unless you start it yourself.
            if (IsBusy(current.State)) return Results.Conflict("The job is being processed. Stop it first.");
            engine.Dequeue(id, AiTaskKind.Process);
            var folder = current.Folder;
            var job = store.Update(id, s =>
            {
                s.ApplicationStatus = ApplicationStatus.Dropped;
                if (s.Status is ProcessingStatus.Queued or ProcessingStatus.OnHold)
                    s.Status = File.Exists(Path.Combine(folder, "resume.json")) ? ProcessingStatus.Processed
                        : s.Match is not null ? ProcessingStatus.ReadyToTailor
                        : ProcessingStatus.New;
            });
            return Results.Ok(job);
        });

        api.MapDelete("/jobs/{id}", (string id, JobStore store, AiEngine engine) =>
        {
            if (store.Get(id) is not { } current) return Results.NotFound();
            if (IsBusy(current.State)) return Results.Conflict("The job is being processed. Stop it first.");
            engine.Forget(id);
            store.Delete(id);
            return Results.NoContent();
        });

        api.MapGet("/events", async (HttpContext http, JobEvents events, CancellationToken ct) =>
        {
            http.Response.Headers.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-cache";
            await http.Response.WriteAsync(": connected\n\n", ct);
            await http.Response.Body.FlushAsync(ct);
            try
            {
                await foreach (var e in events.Subscribe(ct))
                {
                    await http.Response.WriteAsync($"event: {e.Type}\ndata: {e.Data}\n\n", ct);
                    await http.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException)
            {
                // browser went away
            }
        });
    }

    /// <summary>A new job is not queued: it waits as New until you click Score or Tailor. A known advert is reported as a duplicate.</summary>
    private static CreatedResponse Created(JobSummary job, bool created) =>
        created ? new CreatedResponse(job.Id, true, job.DuplicateOf) : new CreatedResponse(job.Id, false, [job.Id]);

    /// <summary>
    /// The advert is already in the list. If its capture was incomplete or hasn't been read yet, this one replaces it, and
    /// a job that had failed on it goes back in the queue; otherwise it's a duplicate and nothing changes.
    /// </summary>
    private static CreatedResponse RecaptureOrDuplicate(JobSummary existing, string text, string? html, JobStore store, AiEngine engine)
    {
        if (store.Recapture(existing.Id, text, html) is not { } job) return Created(existing, false);
        if (job.Status == ProcessingStatus.Queued) engine.Enqueue(job.Id, AiTaskKind.Process);
        return new CreatedResponse(job.Id, false, [], Recaptured: true);
    }

    /// <summary>Adds a change request, and queues the job to apply it.</summary>
    private static IResult RequestChange(string id, ChangeRequest change, JobStore store, AiEngine engine)
    {
        var job = store.Update(id, s =>
        {
            s.ChangeRequests.Add(change);
            s.Timeline.Add(new TimelineEvent(change.At, "change.requested", change.Text));
            if (s.Status is ProcessingStatus.Processed or ProcessingStatus.Failed)
            {
                s.Status = ProcessingStatus.Queued;
                s.Error = null;
            }
        });
        if (job is null) return Results.NotFound();
        // Enqueue even when the job is mid-flight: the worker re-checks for pending changes. A held job keeps
        // its change for when it's resumed.
        if (job.Status != ProcessingStatus.OnHold) engine.Enqueue(id, AiTaskKind.Process);
        return Results.Ok(job);
    }

    /// <summary>Queues a salary estimate, company research or a recruiter test. All need the extracted advert; research also needs the company's name.</summary>
    private static IResult StartResearch(string id, AiTaskKind kind, JobStore store, AiEngine engine)
    {
        if (store.Get(id) is not { } current) return Results.NotFound();
        var (state, folder) = current;
        if (!File.Exists(Path.Combine(folder, "spec.md"))) return Results.Conflict("The advert hasn't been extracted yet. Score the job first.");
        if (kind == AiTaskKind.Company && CompanyStore.Key(state.Company) is null) return Results.Conflict("The advert names no company to research.");
        if (!engine.Enqueue(id, kind)) return Results.Conflict("That's already in the queue.");
        return Results.Ok(store.Summary(id));
    }

    /// <summary>Deletes a step's outputs and re-queues the job, which makes the pipeline redo that step.</summary>
    private static IResult Redo(string id, JobStore store, AiEngine engine, string timelineEvent, string[] outputs)
    {
        if (store.Get(id) is not { } current) return Results.NotFound();
        if (IsBusy(current.State)) return Results.Conflict("The job is being processed.");
        foreach (var name in outputs) File.Delete(Path.Combine(current.Folder, name));
        var job = store.Update(id, s =>
        {
            s.Timeline.Add(new TimelineEvent(DateTimeOffset.Now, timelineEvent));
            s.Status = ProcessingStatus.Queued;
            s.Error = null;
            if (outputs.Contains("resume.json"))
            {
                s.Warnings = [];
                s.TailorApproved = true; // Regenerate is itself the go-ahead
            }
        });
        engine.Enqueue(id, AiTaskKind.Process);
        return Results.Ok(job);
    }

    /// <summary>Theme files (CSS, fonts, images), personal themes first. Outside /api so relative url()s in CSS work.</summary>
    public static void MapThemeFiles(this WebApplication app) =>
        app.MapGet("/themes/{id}/{**file}", (string id, string file, HttpContext http, ThemeCatalog themes) =>
        {
            http.Response.Headers.CacheControl = "no-cache"; // an edited theme shows at once
            if (themes.Folder(id) is not { } folder) return Results.NotFound();
            var path = Path.GetFullPath(Path.Combine(folder, file));
            if (!path.StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                return Results.NotFound();
            return ContentTypes.TryGetContentType(path, out var type) ? Results.File(path, type) : Results.NotFound();
        });

    private static readonly Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider ContentTypes = new();

    /// <summary>"Acme_Staff_Engineer_Jane_Doe_CV.pdf" rather than "resume.pdf" when you save it to send.</summary>
    private static string? DownloadName(JobState job, string folder, string file)
    {
        if (!file.Equals("resume.pdf", StringComparison.OrdinalIgnoreCase)) return file;
        try
        {
            var resume = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "resume.json")));
            string[] parts =
            [
                Slug.Make(job.Company?.Replace("(agency)", ""), 40, '_', lowercase: false),
                Slug.Make(job.Role?.Replace("C#", "CSharp").Replace("C++", "Cpp"), 60, '_', lowercase: false),
                Slug.Make(resume?["basics"]?["name"]?.GetValue<string>(), 60, '_', lowercase: false),
                "CV",
            ];
            return string.Join('_', parts.Where(p => p.Length > 0)) + ".pdf";
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return file;
        }
    }

    private static bool IsBusy(JobState s) =>
        s.Status is ProcessingStatus.Extracting or ProcessingStatus.Scoring or ProcessingStatus.Tailoring
            or ProcessingStatus.Rendering or ProcessingStatus.Reviewing;
}

public static partial class Capture
{
    /// <summary>"; snapshot in the browser 3.2 s, upload 0.4 s", from the extension's own measurements (same machine, same clock).</summary>
    public static string Timing(CaptureTiming? timing, DateTimeOffset received)
    {
        if (timing is null) return "";
        var upload = received - DateTimeOffset.FromUnixTimeMilliseconds(timing.ClickedAt + timing.SnapshotMs);
        return $"; snapshot in the browser {timing.SnapshotMs / 1000.0:0.0} s, upload {Math.Max(0, upload.TotalSeconds):0.0} s";
    }

    /// <summary>The top frame's text, plus any substantial embedded frame (ATS widgets often live in iframes).</summary>
    public static string CombineText(IReadOnlyList<CaptureFrame> frames)
    {
        var sb = new StringBuilder();
        foreach (var frame in frames.OrderByDescending(f => f.IsTop))
        {
            var text = frame.Text?.Trim();
            if (string.IsNullOrEmpty(text)) continue;
            if (!frame.IsTop)
            {
                if (text.Length < 200) continue;
                sb.AppendLine().AppendLine($"----- embedded frame: {frame.Url} -----");
            }
            sb.AppendLine(text);
        }
        return sb.ToString();
    }

    private static readonly HashSet<string> TrackingParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "trackingId", "refId", "trk", "trkInfo", "eBP", "alternateChannel", "lipi", "fbclid", "gclid", "msclkid", "mc_cid", "mc_eid",
    };

    /// <summary>
    /// The stable form of an advert URL: tracking parameters removed, and LinkedIn's many job URL shapes
    /// (search pages with currentJobId, view pages with tracking tokens) reduced to /jobs/view/&lt;id&gt;/.
    /// </summary>
    public static string? CleanUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return url;
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);

        if (uri.Host.EndsWith("linkedin.com", StringComparison.OrdinalIgnoreCase))
        {
            var match = LinkedInJobPath().Match(uri.AbsolutePath);
            var jobId = match.Success ? match.Groups[1].Value : query["currentJobId"];
            if (!string.IsNullOrEmpty(jobId)) return $"https://www.linkedin.com/jobs/view/{jobId}/";
        }

        var kept = query.AllKeys
            .Where(k => k is not null && !k.StartsWith("utm_", StringComparison.OrdinalIgnoreCase) && !TrackingParameters.Contains(k))
            .Select(k => $"{Uri.EscapeDataString(k!)}={Uri.EscapeDataString(query[k] ?? "")}");
        return new UriBuilder(uri) { Query = string.Join('&', kept), Fragment = "" }.Uri.ToString();
    }

    [GeneratedRegex(@"/jobs/view/(?:[^/]*?-)?(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex LinkedInJobPath();

    /// <summary>
    /// "text → href" for every person-profile, mailto: and tel: link on the page, so extraction can
    /// attach a profile URL or address to a recruiter it finds in the visible text.
    /// </summary>
    public static string ContactLinks(string html)
    {
        var links = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // href → longest anchor text
        foreach (Match m in Anchors().Matches(html))
        {
            var href = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
            var isProfile = href.Contains("linkedin.com/in/", StringComparison.OrdinalIgnoreCase);
            if (!isProfile && !href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) && !href.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
                continue;
            if (isProfile && href.IndexOf('?') is var q and >= 0) href = href[..q];
            var text = WebUtility.HtmlDecode(Whitespace().Replace(Tags().Replace(m.Groups[2].Value, " "), " ")).Trim();
            if (!links.TryGetValue(href, out var existing) || text.Length > existing.Length) links[href] = text;
        }
        return string.Join('\n', links.Take(150).Select(l => $"{(l.Value.Length > 0 ? l.Value : "(no text)")} → {l.Key}"));
    }

    [GeneratedRegex(@"<a\b[^>]*?\shref\s*=\s*""([^""]*)""[^>]*>(.*?)</a\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Anchors();

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    /// <summary>Drops scripts, styles, SVGs and inline data so the archived page stays small.</summary>
    public static string StripHtml(string html) =>
        DataUris().Replace(Comments().Replace(NoiseElements().Replace(html, ""), ""), "data:");

    [GeneratedRegex(@"<(script|style|noscript|svg|template)\b[^>]*>.*?</\1\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex NoiseElements();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex Comments();

    [GeneratedRegex(@"data:[^""'\s)]{256,}")]
    private static partial Regex DataUris();
}

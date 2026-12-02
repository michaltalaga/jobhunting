using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace JobHunting.Server;

/// <summary>Jobs whose Render button was pressed. Separate from the Claude queue, and worked through one at a time.</summary>
public sealed class RenderQueue
{
    private readonly Channel<string> _channel = Channel.CreateUnbounded<string>();
    private readonly Lock _gate = new();
    private readonly HashSet<string> _queued = [];

    public bool Enqueue(string id)
    {
        lock (_gate)
            if (!_queued.Add(id)) return false;
        _channel.Writer.TryWrite(id);
        return true;
    }

    public async IAsyncEnumerable<string> ReadAllAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var id in _channel.Reader.ReadAllAsync(ct))
        {
            lock (_gate) _queued.Remove(id);
            yield return id;
        }
    }
}

/// <summary>
/// Makes a job's PDF and reads it back: pages over the limit and text an ATS couldn't read become warnings. One at a time,
/// whether the pipeline asks (after it writes a resume) or the Render button does.
/// </summary>
public sealed class PdfMaker(
    JobStore store, ResumeRenderer renderer, TailoringSettings tailoring, IHostApplicationLifetime lifetime, ILogger<PdfMaker> logger)
{
    private const string PageWarning = "The PDF is ";

    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    public bool IsAvailable => renderer.IsAvailable;

    public async Task MakeAsync(string id, CancellationToken ct)
    {
        await ServerStartedAsync(ct);
        await _oneAtATime.WaitAsync(ct);
        try
        {
            if (store.Get(id) is not { } job) return; // deleted meanwhile
            var (state, folder) = job;
            var textFile = Path.Combine(folder, ResumeText.FileName);
            File.Delete(textFile); // the old PDF's
            var (pages, theme) = await renderer.RenderAsync(id, folder, state.Theme, ct);

            List<string> warnings;
            try
            {
                var text = PdfText.Extract(Path.Combine(folder, "resume.pdf"));
                await Files.WriteAtomicAsync(textFile, text + "\n", ct);
                var resume = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "resume.json"), ct)) as JsonObject;
                warnings = resume is null ? [] : PdfText.Check(resume, text);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Job {Id}: the PDF couldn't be read back", id);
                warnings = [$"{PdfText.Warning}it couldn't be read back ({ex.Message})"];
            }

            var max = tailoring.Effective(state.Tailoring)["maxPages"]!.GetValue<int>();
            if (pages > max)
                warnings.Insert(0, $"{PageWarning}{pages} pages; the limit is {max}. Request a change such as \"Cut it to {max} pages\".");
            store.Update(id, s =>
            {
                s.PdfPages = pages;
                s.PdfTheme = theme;
                s.Timeline.Add(new TimelineEvent(DateTimeOffset.Now, "rendered", $"{pages} pages, {theme}"));
                s.Warnings.RemoveAll(w => w.StartsWith(PageWarning, StringComparison.Ordinal) || w.StartsWith(PdfText.Warning, StringComparison.Ordinal));
                s.Warnings.AddRange(warnings);
            });
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    /// <summary>Jobs resumed at startup can get here before the server serves the page that's printed.</summary>
    private async Task ServerStartedAsync(CancellationToken ct)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        await started.Task.WaitAsync(ct);
    }
}

/// <summary>Renders the PDFs asked for with the Render button.</summary>
public sealed class RenderWorker(JobStore store, RenderQueue queue, PdfMaker pdf, ILogger<RenderWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Renders that were requested or running when the server stopped pick up again.
        foreach (var job in store.List().Where(j => j.Render is RenderState.Queued or RenderState.Rendering))
        {
            store.Update(job.Id, s => s.Render = RenderState.Queued);
            queue.Enqueue(job.Id);
        }

        await foreach (var id in queue.ReadAllAsync(ct))
        {
            if (store.Get(id) is not { } job) continue; // deleted while queued
            if (!File.Exists(Path.Combine(job.Folder, "resume.json")))
            {
                store.Update(id, s => { s.Render = RenderState.Failed; s.RenderError = "There's no tailored resume to render."; });
                continue;
            }

            store.Update(id, s => { s.Render = RenderState.Rendering; s.RenderError = null; });
            try
            {
                await pdf.MakeAsync(id, ct);
                store.Update(id, s => s.Render = RenderState.None);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return; // shutting down; the render resumes on next start
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Rendering job {Id} failed", id);
                store.Update(id, s => { s.Render = RenderState.Failed; s.RenderError = ex.Message; });
            }
        }
    }
}

using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace JobHunting.Server;

/// <summary>
/// The AI recruiter test you start from a job's page: would an AI screening step shortlist this resume? It's given only
/// the advert and the PDF's text, as such a step would be. Runs as a task of the <see cref="AiEngine"/>.
/// </summary>
public sealed class RecruiterTester(JobStore store, Paths paths, IOptions<JobHuntingOptions> options)
{
    private const int MaxRequirements = 12;
    private const int MaxItems = 8;

    public async Task RunAsync(AiTaskContext task)
    {
        var id = task.JobId;
        if (store.Get(id) is not { } job) return;
        var spec = Files.ReadIfExists(Path.Combine(job.Folder, "spec.md"))
            ?? throw new InvalidOperationException("The advert hasn't been extracted yet. Score the job first.");
        var textFile = Path.Combine(job.Folder, ResumeText.FileName);
        var resume = Files.ReadIfExists(textFile)
            ?? throw new InvalidOperationException("There's no PDF text to test. Render the PDF first.");

        var input = new StringBuilder()
            .AppendLine("<job_advert>").AppendLine(spec).AppendLine("</job_advert>").AppendLine()
            .AppendLine("<resume_text>").AppendLine(resume).AppendLine("</resume_text>").AppendLine()
            .AppendLine("Screen this resume for this job.");

        var result = await task.CallAsync("recruiterTest", paths.Prompt("recruiter-test.md"), input.ToString(), options.Value.Claude.RecruiterTest);

        var json = TaggedOutput.Get(result.Text, "screening_json")
            ?? throw new InvalidOperationException("Claude's answer had no <screening_json> block.");
        var a = JsonSerializer.Deserialize<Answer>(json, Json.Files)
            ?? throw new InvalidOperationException("Claude's <screening_json> block was empty.");
        var decision = a.Decision?.Trim().ToLowerInvariant();
        if (decision is not ("shortlist" or "reject"))
            throw new InvalidOperationException($"Claude's decision was \"{a.Decision}\", not shortlist or reject.");

        // A quote counts only when the resume really says it.
        var said = PdfText.Normalize(resume);
        string? Quote(string? quote) =>
            !string.IsNullOrWhiteSpace(quote) && said.Contains(PdfText.Normalize(quote), StringComparison.OrdinalIgnoreCase) ? quote.Trim() : null;
        var mustHaves = (a.MustHaves ?? [])
            .OfType<ScreenedRequirement>()
            .Where(m => !string.IsNullOrWhiteSpace(m.Requirement))
            .Select(m => new ScreenedRequirement(
                m.Requirement.Trim(), m.Status?.Trim().ToLowerInvariant() is "proven" or "missing" ? m.Status.Trim().ToLowerInvariant() : "unclear", Quote(m.Quote)))
            .Take(MaxRequirements)
            .ToList();
        var test = new RecruiterTest(decision, a.Summary?.Trim(), mustHaves, Lines(a.Reasons), Lines(a.Fixes), DateTimeOffset.Now);

        store.Update(id, x =>
        {
            // The resume may have been rewritten while the test ran.
            var current = Files.ReadIfExists(textFile) == resume;
            x.RecruiterTest = test with { Outdated = !current };
            x.RecruiterTestStatus = null;
            x.Timeline.Add(new TimelineEvent(DateTimeOffset.Now, "recruiterTest", decision));
        });
    }

    /// <summary>The test's points as a change request; null when there's nothing to fix.</summary>
    public static string? FixRequest(RecruiterTest test)
    {
        var unproven = test.MustHaves.Where(m => m.Status != "proven").ToList();
        if (unproven.Count == 0 && test.Fixes.Count == 0) return null;
        var text = new StringBuilder("An AI recruiter read only the advert and this resume. Fix what your sources support:\n");
        foreach (var m in unproven)
            text.Append($"- Not proven ({m.Status}): {m.Requirement}\n");
        foreach (var fix in test.Fixes)
            text.Append($"- {fix}\n");
        return text.ToString().TrimEnd();
    }

    private static List<string> Lines(List<string?>? items) =>
        (items ?? []).Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i!.Trim()).Take(MaxItems).ToList();

    private sealed record Answer(
        string? Decision, string? Summary, List<ScreenedRequirement?>? MustHaves, List<string?>? Reasons, List<string?>? Fixes);
}

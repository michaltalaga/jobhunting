using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace JobHunting.Server;

/// <summary>
/// Free-form questions about one job. Claude sees everything known about the job and the candidate, and may search
/// the web. Nothing is saved: the browser keeps the conversation and sends all of it with each question.
/// </summary>
public sealed class JobChat(JobStore store, CompanyStore companies, Paths paths, IOptions<JobHuntingOptions> options)
{
    public const int MaxMessages = 80;
    public const int MaxChars = 300_000;

    /// <summary>Null when the conversation is fine to send; otherwise why not.</summary>
    public static string? Validate(IReadOnlyList<ChatMessage> messages)
    {
        if (messages.Count == 0 || messages[^1].Role != "user" || string.IsNullOrWhiteSpace(messages[^1].Text)) return "Ask a question.";
        if (messages.Any(m => m.Role is not ("user" or "assistant"))) return "Each message's role must be user or assistant.";
        if (messages.Count > MaxMessages || messages.Sum(m => m.Text?.Length ?? 0) > MaxChars)
            return "The conversation is too long. Clear it and start a new one.";
        return null;
    }

    /// <summary>Runs as a Chat task of the <see cref="AiEngine"/>: at once, and listed in the queue while it answers.</summary>
    public async Task<ModelResult> AnswerAsync(AiTaskContext task, IReadOnlyList<ChatMessage> messages, Func<ModelEvent, Task> onEvent)
    {
        var ct = task.Token;
        var (s, folder) = store.Get(task.JobId) ?? throw new InvalidOperationException("The job no longer exists.");

        // Stable parts first, so the prompt cache carries over from one question to the next.
        var input = new StringBuilder();
        if (Files.ReadIfExists(paths.MasterResume) is { } master) await PromptInput.AppendCandidateAsync(input, paths, master, ct);
        AppendJob(input, s, folder);
        input.AppendLine($"<today>{DateTime.Now:yyyy-MM-dd}</today>").AppendLine();
        input.AppendLine("<conversation>");
        foreach (var m in messages)
            input.AppendLine($"<message role=\"{m.Role}\">").AppendLine(m.Text?.Trim()).AppendLine("</message>");
        input.AppendLine("</conversation>").AppendLine()
             .AppendLine("Answer the candidate's last message.");

        var step = options.Value.Claude.Chat;
        return await task.CallAsync("chat", paths.Prompt("chat.md"), input.ToString(), step, onEvent);
    }

    /// <summary>Everything known about the job, each part labelled with where it comes from.</summary>
    private void AppendJob(StringBuilder input, JobState s, string folder)
    {
        input.AppendLine("<job>")
             .AppendLine($"<facts company=\"{s.Company}\" role=\"{s.Role}\" location=\"{s.Location}\" url=\"{s.Url}\" " +
                         $"captured=\"{s.CapturedAt:yyyy-MM-dd}\" posted=\"{s.PostedDate}\" closing=\"{s.ClosingDate}\" " +
                         $"application_status=\"{Json.Name(s.ApplicationStatus)}\" />");
        Section(input, "job_advert", Files.ReadIfExists(Path.Combine(folder, "spec.md")));
        if (s.Recruiter is not null) Section(input, "recruiter", JsonSerializer.Serialize(s.Recruiter, Json.Prompt));
        if (s.Match is not null) Section(input, "match", JsonSerializer.Serialize(s.Match, Json.Prompt));
        Section(input, "advertised_salary", s.Salary?.Advertised is { } advertised
            ? "From the advert. " + JsonSerializer.Serialize(advertised, Json.Prompt)
            : "None recorded.");
        Section(input, "salary_estimate", s.Salary?.Estimate is { } estimate
            ? "A guess from market data, NOT the advert's figure. " + JsonSerializer.Serialize(estimate, Json.Prompt)
            : "None yet.");
        if (companies.Find(s.Company) is { } company) Section(input, "company_profile", JsonSerializer.Serialize(company, Json.Prompt));
        if (s.ApplicationEvents.Count > 0)
            Section(input, "application_log", string.Join('\n', s.ApplicationEvents.OrderBy(e => e.At)
                .Select(e => $"{e.At:yyyy-MM-dd} {e.Type}{(e.Note is null ? "" : ": " + e.Note)}")));
        if (Files.ReadIfExists(Path.Combine(folder, "resume.json")) is { } resume) Section(input, "tailored_resume", PromptInput.SingleLine(resume));
        Section(input, "tailoring_notes", Files.ReadIfExists(Path.Combine(folder, "notes.md")));
        input.AppendLine("</job>").AppendLine();
    }

    private static void Section(StringBuilder input, string tag, string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return;
        input.AppendLine($"<{tag}>").AppendLine(content.Trim()).AppendLine($"</{tag}>");
    }
}

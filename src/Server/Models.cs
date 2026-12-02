namespace JobHunting.Server;

/// <summary>New: captured, nothing has run; every step after that is started by you (Score, Tailor).</summary>
public enum ProcessingStatus { New, Queued, Extracting, Scoring, ReadyToTailor, Tailoring, Rendering, Reviewing, Processed, Failed, OnHold }

/// <summary>Dropped: you're not pursuing it. The job is kept, but hidden from the default list and never processed.</summary>
public enum ApplicationStatus { NotApplied, Applied, Interview, Rejected, Offer, Dropped }

public enum JobSource { Extension, Paste }

public enum ChangeRequestStatus { Pending, Done, Failed }

/// <summary>Persisted as job.json in the job's folder.</summary>
public sealed class JobState
{
    public required string Id { get; init; }
    public JobSource Source { get; init; }
    public string? Url { get; init; }
    public string? PageTitle { get; init; }
    public DateTimeOffset CapturedAt { get; init; }

    // Filled in by extraction.
    public string? Company { get; set; }
    public string? Role { get; set; }
    public string? Location { get; set; }
    public Recruiter? Recruiter { get; set; }
    /// <summary>yyyy-MM-dd, when the advert says it was posted (relative dates resolved against the capture date).</summary>
    public string? PostedDate { get; set; }
    /// <summary>yyyy-MM-dd, the application deadline if the advert states one.</summary>
    public string? ClosingDate { get; set; }

    public ProcessingStatus Status { get; set; }
    public string? Error { get; set; }

    /// <summary>
    /// Set by extraction when the page held the advert only in part (the description hadn't loaded, or was cut at
    /// "… more"). Capturing the same advert again then replaces the capture instead of being refused as a duplicate.
    /// </summary>
    public string? CaptureIncomplete { get; set; }

    public ApplicationStatus ApplicationStatus { get; set; }

    /// <summary>Your log of the application process: confirmations, contacts, interviews, follow-ups, notes.</summary>
    public List<ApplicationEvent> ApplicationEvents { get; set; } = [];

    /// <summary>PDF theme picked for this job; null means the configured default.</summary>
    public string? Theme { get; set; }

    /// <summary>Page count of the current resume.pdf.</summary>
    public int? PdfPages { get; set; }

    /// <summary>The theme the current resume.pdf was rendered with; a different theme now means it's out of date.</summary>
    public string? PdfTheme { get; set; }

    /// <summary>A PDF asked for with the Render button. The pipeline's own PDFs show as status Rendering instead.</summary>
    public RenderState Render { get; set; }

    public string? RenderError { get; set; }

    /// <summary>The resume was just written, and its PDF is still to be made.</summary>
    public bool RenderPending { get; set; }

    /// <summary>Set after a first tailoring: the pre-send review (and its one revision) is still to run.</summary>
    public bool ReviewPending { get; set; }

    /// <summary>The latest AI recruiter test of the resume (the Test button).</summary>
    public RecruiterTest? RecruiterTest { get; set; }

    /// <summary>An AI recruiter test waiting or running; null when idle.</summary>
    public ResearchStatus? RecruiterTestStatus { get; set; }

    /// <summary>How well the candidate's profile fits the advert; computed right after extraction.</summary>
    public JobMatch? Match { get; set; }

    /// <summary>Pay as the advert states it (from extraction) and as estimated (the Estimate salary button).</summary>
    public Salary? Salary { get; set; }

    /// <summary>A salary estimate waiting or running in the background; null when idle.</summary>
    public ResearchStatus? SalaryResearch { get; set; }

    /// <summary>Company research started from this job; null when idle. The profile itself is shared: see <see cref="CompanyStore"/>.</summary>
    public ResearchStatus? CompanyResearch { get; set; }

    /// <summary>Tailoring may run. Set by the Tailor button (or the tailorAutomatically setting).</summary>
    public bool TailorApproved { get; set; }

    /// <summary>This job's overrides of the global tailoring settings (data/tailoring.json).</summary>
    public System.Text.Json.Nodes.JsonObject? Tailoring { get; set; }

    public List<ChangeRequest> ChangeRequests { get; set; } = [];
    public List<ClaudeRun> Runs { get; set; } = [];

    /// <summary>Problems found by deterministic checks on the latest tailored resume.</summary>
    public List<string> Warnings { get; set; } = [];

    /// <summary>Append-only record of everything that happened to the job. See <see cref="TimelineEvents"/>.</summary>
    public List<TimelineEvent> Timeline { get; set; } = [];

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Something that happened in the application process, logged by you.</summary>
public sealed record ApplicationEvent(string Id, DateTimeOffset At, string Type, string? Note);

public sealed record ApplicationEventBody(string? Type, string? Note, DateTimeOffset? At);

public static class ApplicationEventTypes
{
    /// <summary>Type → (did the employer respond?, status it moves the application to).</summary>
    public static readonly IReadOnlyDictionary<string, (bool Response, ApplicationStatus? Status)> All =
        new Dictionary<string, (bool, ApplicationStatus?)>
        {
            ["confirmed"] = (true, null),
            ["contacted"] = (true, null),
            ["interviewScheduled"] = (true, ApplicationStatus.Interview),
            ["interviewDone"] = (true, ApplicationStatus.Interview),
            ["followedUp"] = (false, null),
            ["rejected"] = (true, ApplicationStatus.Rejected),
            ["offer"] = (true, ApplicationStatus.Offer),
            ["note"] = (false, null),
        };
}

public sealed record MatchRequirement(string Requirement, string Status, string? Evidence);

/// <summary>The fit of the candidate's profile to one advert. Status values: met, partial, missing.</summary>
public sealed record JobMatch(
    int Score,
    string? Summary,
    IReadOnlyList<MatchRequirement> Requirements,
    string? Seniority,
    string? Domain,
    string? Location,
    string? BiggestGap,
    DateTimeOffset At,
    /// <summary>The advert's terms an ATS may search for; null when scored before keywords were collected.</summary>
    IReadOnlyList<JobKeyword>? Keywords = null);

/// <summary>A must-have as the AI recruiter saw it. Status: proven, unclear, missing. Quote: the resume's own words.</summary>
public sealed record ScreenedRequirement(string Requirement, string Status, string? Quote);

/// <summary>
/// What an AI screening step, given only the advert and the PDF's text, made of the resume. Decision: shortlist or reject.
/// Outdated: the resume has been rewritten since.
/// </summary>
public sealed record RecruiterTest(
    string Decision,
    string? Summary,
    IReadOnlyList<ScreenedRequirement> MustHaves,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<string> Fixes,
    DateTimeOffset At,
    bool Outdated = false);

/// <summary>One pay bracket. Period: hour, day, month or year. Contract: the contract type and net/gross, e.g. "B2B, net + VAT".</summary>
public sealed record SalaryRange(decimal? Min, decimal? Max, string? Currency, string? Period, string? Contract);

/// <summary>Pay as the advert states it: one range per contract type or pay component, and the advert's own words.</summary>
public sealed record AdvertisedSalary(IReadOnlyList<SalaryRange> Ranges, string? Quote);

/// <summary>A guess at the pay from market data and judgement. Confidence: low, medium, high. Never the advert's figure.</summary>
public sealed record SalaryEstimate(
    IReadOnlyList<SalaryRange> Ranges,
    string Confidence,
    string? Summary,
    /// <summary>Markdown: the evidence and how it was combined.</summary>
    string? Reasoning,
    /// <summary>When the advert states pay: how it compares with the market.</summary>
    string? VsAdvertised,
    /// <summary>Where the candidate would likely land in the band.</summary>
    string? Candidate,
    IReadOnlyList<SourceLink> Sources,
    DateTimeOffset At);

/// <summary>
/// The role's pay. What the advert states and what was estimated are kept apart, so a guess is never shown as a given.
/// </summary>
public sealed record Salary(AdvertisedSalary? Advertised, SalaryEstimate? Estimate);

/// <summary>A web page research drew on; Note says what it contributed.</summary>
public sealed record SourceLink(string? Title, string Url, string? Note);

/// <summary>What's known about an employer from web research. One per company, shared by all its jobs.</summary>
public sealed record CompanyProfile(
    string Name,
    string? Website,
    string? Summary,
    string? Industry,
    string? Size,
    string? Headquarters,
    string? Founded,
    string? Ownership,
    /// <summary>Markdown: business, size and money, engineering, culture and reviews, recent news, hiring.</summary>
    string? Profile,
    IReadOnlyList<string> GreenFlags,
    IReadOnlyList<string> RedFlags,
    /// <summary>Questions worth asking in an interview.</summary>
    IReadOnlyList<string> Questions,
    /// <summary>low, medium or high: that this is the right company and the facts are current.</summary>
    string Confidence,
    /// <summary>E.g. several companies share the name, or the advert came from an agency.</summary>
    string? Caveat,
    IReadOnlyList<SourceLink> Sources,
    /// <summary>The name as the advert gave it; the profile's file name is derived from it.</summary>
    string AdvertName,
    DateTimeOffset ResearchedAt);

/// <summary>Background research (salary estimate, company profile): Queued or Running, or Failed with the reason.</summary>
public enum ResearchState { Queued, Running, Failed }

public sealed record ResearchStatus(ResearchState State, string? Error = null);

/// <summary>The person the advert names as poster, hiring team member or contact.</summary>
public sealed record Recruiter(string? Name, string? Title, string? ProfileUrl, string? Email, string? Phone);

public sealed record TimelineEvent(DateTimeOffset At, string Event, string? Detail = null);

/// <summary>
/// Event names: "captured" / "pasted"; "processing.&lt;status&gt;" and "application.&lt;status&gt;" for every
/// status change (recorded automatically by <see cref="JobStore.Update"/>); "change.requested",
/// "retried", "regenerated", "reextracted".
/// </summary>
public static class TimelineEvents
{
    public static string Processing(ProcessingStatus s) => $"processing.{Json.Name(s)}";
    public static string Application(ApplicationStatus s) => $"application.{Json.Name(s)}";
}

public sealed class ChangeRequest
{
    public DateTimeOffset At { get; set; }
    public required string Text { get; set; }
    public ChangeRequestStatus Status { get; set; }
    /// <summary>Written by the pre-send review rather than the candidate; not shown in the UI.</summary>
    public bool FromReview { get; set; }
    /// <summary>The AI recruiter test's points, sent on with its Fix these button: shown in the UI, but not the candidate's words.</summary>
    public bool FromRecruiterTest { get; set; }
    public string? Error { get; set; }
}

public sealed record ClaudeRun(string Step, DateTimeOffset At, long DurationMs, decimal? CostUsd, string Model, string Effort);

// ---- API contracts ----

public sealed record CaptureFrame(string? Url, string? Title, string? Html, string? Text, bool IsTop);

public sealed record CaptureRequest(string? Url, string? Title, List<CaptureFrame>? Frames, CaptureTiming? Timing = null);

/// <summary>As the extension measured it: when the button was clicked (Unix ms) and how long the page snapshot took.</summary>
public sealed record CaptureTiming(long ClickedAt, long SnapshotMs);

public sealed record PasteRequest(string? Text, string? Url);

public sealed record ChangeRequestBody(string? Text);

public sealed record ApplicationStatusBody(ApplicationStatus Status);

public sealed record ThemeBody(string? Theme);

/// <summary>One message of a conversation about a job. Role: user or assistant.</summary>
public sealed record ChatMessage(string? Role, string? Text);

/// <summary>The whole conversation so far, ending with the new question. The server keeps none of it.</summary>
public sealed record ChatRequest(List<ChatMessage>? Messages);

/// <summary>None: idle (a PDF may or may not exist). Queued/Rendering: in the PDF queue. Failed: see RenderError.</summary>
public enum RenderState { None, Queued, Rendering, Failed }

/// <summary>A job's tailoring overrides; a null value removes that override.</summary>
public sealed record TailoringOverridesBody(System.Text.Json.Nodes.JsonObject? Overrides, bool Regenerate);

public sealed record TailoringSettingsResponse(IReadOnlyList<SettingDef> Definitions, System.Text.Json.Nodes.JsonObject Values);

/// <summary>
/// The capture's job. Created = false means the advert's URL was already in the list: nothing was added,
/// and Id is the existing job (DuplicateOf repeats it, which the extension shows as its "dup" badge).
/// Recaptured = true means that job's earlier capture was incomplete or not yet read, and this one replaced it.
/// </summary>
public sealed record CreatedResponse(string Id, bool Created, IReadOnlyList<string> DuplicateOf, bool Recaptured = false);

/// <summary>What the dashboard shows on first run: anything that stops jobs from being processed.</summary>
public sealed record SetupStatus(IReadOnlyList<string> Problems, string MasterResumePath, IReadOnlyList<string> BackgroundFiles, string? ClaudeVersion);

public sealed record JobSummary(
    string Id,
    string Folder,
    JobSource Source,
    string? Url,
    string? PageTitle,
    string? Company,
    string? Role,
    string? Location,
    string? RecruiterName,
    DateTimeOffset CapturedAt,
    string? PostedDate,
    string? ClosingDate,
    ProcessingStatus Status,
    string? Error,
    /// <summary>What the capture is missing, when extraction found the advert only in part.</summary>
    string? CaptureIncomplete,
    ApplicationStatus ApplicationStatus,
    /// <summary>When the application status last changed, i.e. since when it has been what it is.</summary>
    DateTimeOffset? ApplicationStatusAt,
    /// <summary>When the job was first marked anything other than "not applied".</summary>
    DateTimeOffset? AppliedAt,
    /// <summary>The latest logged event in which the employer responded (confirmation, contact, interview, rejection, offer).</summary>
    DateTimeOffset? LastResponseAt,
    int PendingChanges,
    string? Theme,
    int? MatchScore,
    bool HasResume,
    bool HasPdf,
    /// <summary>The PDF has been read back (resume.txt); false for PDFs made before that was done.</summary>
    bool HasPdfText,
    int? PdfPages,
    string? PdfTheme,
    RenderState Render,
    string? RenderError,
    IReadOnlyList<string> DuplicateOf,
    /// <summary>The advert's pay, or else the estimate's (Estimated = true); null when neither is known.</summary>
    SalarySummary? Salary,
    ResearchStatus? SalaryResearch,
    ResearchStatus? CompanyResearch,
    ResearchStatus? RecruiterTestStatus,
    DateTimeOffset UpdatedAt);

public sealed record SalarySummary(IReadOnlyList<SalaryRange> Ranges, bool Estimated);

public sealed record JobDetail(
    JobSummary Job,
    Recruiter? Recruiter,
    JobMatch? Match,
    IReadOnlyList<ApplicationEvent> ApplicationEvents,
    System.Text.Json.Nodes.JsonObject TailoringOverrides,
    string? Spec,
    string? Notes,
    string? ResumeJson,
    IReadOnlyList<ChangeRequest> ChangeRequests,
    IReadOnlyList<TimelineEvent> Timeline,
    IReadOnlyList<ClaudeRun> Runs,
    IReadOnlyList<string> Warnings,
    /// <summary>The advert's keywords counted in the resume; null without a resume, or when scored before keywords were collected.</summary>
    IReadOnlyList<KeywordCount>? Keywords,
    /// <summary>The PDF's text as an ATS reads it.</summary>
    string? PdfText,
    RecruiterTest? RecruiterTest,
    Salary? Salary,
    /// <summary>The shared profile of the job's company, if it has been researched.</summary>
    CompanyProfile? Company);

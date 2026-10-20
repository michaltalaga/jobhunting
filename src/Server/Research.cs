using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace JobHunting.Server;

public enum ResearchKind { Salary, Company }

/// <summary>
/// Research you start from a job's page: a salary estimate, or a profile of the company. Claude searches the web, and
/// the result is saved: the salary on the job, the company profile in data/companies/ for every job at that company.
/// </summary>
public sealed class JobResearch(
    JobStore store, CompanyStore companies, ClaudeRunner claude, Paths paths, IOptions<JobHuntingOptions> options)
{
    public async Task EstimateSalaryAsync(string id, CancellationToken ct)
    {
        if (store.Get(id) is not { } job) return;
        var (s, folder) = job;
        var spec = Files.ReadIfExists(Path.Combine(folder, "spec.md"))
            ?? throw new InvalidOperationException("The advert hasn't been extracted yet. Score the job first.");
        var master = Files.ReadIfExists(paths.MasterResume);

        var input = new StringBuilder()
            .AppendLine("<candidate>").Append(master is null ? "(no master resume)\n" : MasterMarkdown.Render(master)).AppendLine("</candidate>").AppendLine()
            .AppendLine($"<today>{DateTime.Now:yyyy-MM-dd}</today>").AppendLine()
            .AppendLine($"<job_advert company=\"{s.Company}\" role=\"{s.Role}\" location=\"{s.Location}\" url=\"{s.Url}\" captured=\"{s.CapturedAt:yyyy-MM-dd}\">")
            .AppendLine(spec)
            .AppendLine("</job_advert>").AppendLine();
        if (s.Salary?.Advertised is { } known)
            input.AppendLine("<advertised_salary>").AppendLine(JsonSerializer.Serialize(known, Json.Prompt)).AppendLine("</advertised_salary>").AppendLine();
        input.AppendLine("Estimate the pay for this job.");

        var step = options.Value.Claude.Salary;
        var result = await claude.RunAsync(paths.Prompt("salary.md"), input.ToString(), step, ct);
        store.RecordRun(id, "salary", step, result);

        var json = TaggedOutput.Get(result.Text, "salary_json")
            ?? throw new InvalidOperationException("Claude's answer had no <salary_json> block.");
        var answer = JsonSerializer.Deserialize<SalaryAnswer>(json, Json.Files)
            ?? throw new InvalidOperationException("Claude's <salary_json> block was empty.");
        var e = answer.Estimate ?? throw new InvalidOperationException("Claude's answer had no estimate.");
        var ranges = Salaries.Clean(e.Ranges);
        if (ranges.Count == 0) throw new InvalidOperationException("Claude's estimate had no salary range.");
        var estimate = new SalaryEstimate(
            ranges,
            e.Confidence?.Trim().ToLowerInvariant() is "high" or "medium" ? e.Confidence.Trim().ToLowerInvariant() : "low",
            e.Summary, e.Reasoning, e.VsAdvertised, e.Candidate,
            Salaries.CleanSources(e.Sources),
            DateTimeOffset.Now);

        store.Update(id, x =>
        {
            // Extraction's reading of the advert stays; an advert extracted before salaries were read out gets its figures now.
            x.Salary = Salaries.Combine(x.Salary?.Advertised ?? Salaries.Clean(answer.Advertised), estimate);
            x.SalaryResearch = null;
            x.Timeline.Add(new TimelineEvent(DateTimeOffset.Now, "salary.estimated", Salaries.Describe(ranges[0])));
        });
    }

    public async Task ResearchCompanyAsync(string id, CancellationToken ct)
    {
        if (store.Get(id) is not { } job) return;
        var (s, folder) = job;
        if (CompanyStore.Key(s.Company) is not { } key)
            throw new InvalidOperationException("The advert names no company. Score the job first, or check its spec.");

        var input = new StringBuilder()
            .AppendLine($"<today>{DateTime.Now:yyyy-MM-dd}</today>").AppendLine()
            .AppendLine($"<company>{s.Company}</company>")
            .AppendLine($"<advert_url>{s.Url ?? "(none: the advert was pasted as text)"}</advert_url>").AppendLine()
            .AppendLine("<job_advert>")
            .AppendLine(Files.ReadIfExists(Path.Combine(folder, "spec.md")) ?? "(not extracted yet)")
            .AppendLine("</job_advert>").AppendLine()
            .AppendLine("Research this company for the candidate.");

        var step = options.Value.Claude.Company;
        var result = await claude.RunAsync(paths.Prompt("company.md"), input.ToString(), step, ct);
        store.RecordRun(id, "company", step, result);

        var json = TaggedOutput.Get(result.Text, "company_json")
            ?? throw new InvalidOperationException("Claude's answer had no <company_json> block.");
        var a = JsonSerializer.Deserialize<CompanyAnswer>(json, Json.Files)
            ?? throw new InvalidOperationException("Claude's <company_json> block was empty.");
        companies.Save(key, new CompanyProfile(
            string.IsNullOrWhiteSpace(a.Name) ? s.Company! : a.Name.Trim(),
            a.Website, a.Summary, a.Industry, a.Size, a.Headquarters, a.Founded, a.Ownership, a.Profile,
            Strings(a.GreenFlags), Strings(a.RedFlags), Strings(a.Questions),
            a.Confidence?.Trim().ToLowerInvariant() is "high" or "medium" ? a.Confidence.Trim().ToLowerInvariant() : "low",
            a.Caveat,
            Salaries.CleanSources(a.Sources),
            s.Company!,
            DateTimeOffset.Now));

        // The profile is shared, so every job at the company shows it now.
        var now = DateTimeOffset.Now;
        foreach (var other in store.List().Where(j => j.Id == id || CompanyStore.Key(j.Company) == key))
            store.Update(other.Id, x =>
            {
                if (other.Id == id) x.CompanyResearch = null;
                x.Timeline.Add(new TimelineEvent(now, "company.researched"));
            });
    }

    private static List<string> Strings(List<string?>? items) =>
        (items ?? []).Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i!.Trim()).ToList();

    private sealed record SalaryAnswer(AdvertisedSalary? Advertised, EstimateAnswer? Estimate);

    private sealed record EstimateAnswer(
        List<SalaryRange>? Ranges, string? Confidence, string? Summary, string? Reasoning, string? VsAdvertised, string? Candidate,
        List<SourceLink?>? Sources);

    private sealed record CompanyAnswer(
        string? Name, string? Website, string? Summary, string? Industry, string? Size, string? Headquarters, string? Founded,
        string? Ownership, string? Profile, List<string?>? GreenFlags, List<string?>? RedFlags, List<string?>? Questions,
        string? Confidence, string? Caveat, List<SourceLink?>? Sources);
}

public static class Salaries
{
    /// <summary>Null when there's nothing to keep, so job.json has no empty salary.</summary>
    public static Salary? Combine(AdvertisedSalary? advertised, SalaryEstimate? estimate) =>
        advertised is null && estimate is null ? null : new Salary(advertised, estimate);

    /// <summary>The advert's salary, or null when it states no figures ("competitive pay" is not a bracket).</summary>
    public static AdvertisedSalary? Clean(AdvertisedSalary? advertised) =>
        Clean(advertised?.Ranges) is { Count: > 0 } ranges ? new AdvertisedSalary(ranges, advertised!.Quote) : null;

    /// <summary>Ranges with at least one figure, min ≤ max, and the period as one of hour, day, month, year.</summary>
    public static List<SalaryRange> Clean(IEnumerable<SalaryRange?>? ranges) =>
        (ranges ?? [])
            .OfType<SalaryRange>()
            .Where(r => r.Min is > 0 || r.Max is > 0)
            .Select(r => r with
            {
                Min = r.Min is > 0 && r.Max is > 0 ? Math.Min(r.Min.Value, r.Max.Value) : r.Min is > 0 ? r.Min : null,
                Max = r.Min is > 0 && r.Max is > 0 ? Math.Max(r.Min.Value, r.Max.Value) : r.Max is > 0 ? r.Max : null,
                Currency = r.Currency?.Trim().ToUpperInvariant(),
                Period = Period(r.Period),
            })
            .ToList();

    public static List<SourceLink> CleanSources(IEnumerable<SourceLink?>? sources) =>
        (sources ?? [])
            .OfType<SourceLink>()
            .Where(s => Uri.TryCreate(s.Url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            .DistinctBy(s => s.Url)
            .ToList();

    /// <summary>"18000–24000 PLN/month (B2B)", for the timeline.</summary>
    public static string Describe(SalaryRange r)
    {
        var amount = (r.Min, r.Max) switch
        {
            ({ } min, { } max) when min != max => $"{min:0.##}–{max:0.##}",
            ({ } min, _) when r.Max is null => $"from {min:0.##}",
            (null, { } max) => $"up to {max:0.##}",
            ({ } min, _) => $"{min:0.##}",
            _ => "?",
        };
        return $"{amount} {r.Currency}{(r.Period is null ? "" : "/" + r.Period)}{(r.Contract is null ? "" : $" ({r.Contract})")}";
    }

    private static string? Period(string? period) => period?.Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        "h" or "hr" or "hour" or "hourly" or "per hour" => "hour",
        "d" or "day" or "daily" or "per day" => "day",
        "mo" or "month" or "monthly" or "per month" => "month",
        "y" or "yr" or "year" or "yearly" or "annual" or "annually" or "per year" => "year",
        var other => other,
    };
}

/// <summary>Company profiles: data/companies/&lt;key&gt;.json, one per employer, shared by all its jobs.</summary>
public sealed class CompanyStore(Paths paths, ILogger<CompanyStore> logger)
{
    /// <summary>Endings left out of the key, so "Acme Sp. z o.o.", "Acme S.A. (agency)" and "Acme" share one profile.</summary>
    private static readonly string[] Suffixes =
    [
        "agency", "sp-z-o-o", "spolka-z-o-o", "sp-k", "sp-j", "s-a", "sa", "spolka-akcyjna", "gmbh", "ag", "se", "ltd", "limited",
        "plc", "inc", "llc", "corp", "corporation", "co", "bv", "b-v", "nv", "srl", "sas", "oy", "ab", "as", "a-s", "aps", "s-r-o", "kft",
    ];

    /// <summary>The company's file name: its slug without legal-form endings. Null when there's no name.</summary>
    public static string? Key(string? company)
    {
        var key = Slug.Make(company, 80);
        for (var stripped = true; stripped;)
        {
            stripped = false;
            foreach (var suffix in Suffixes)
                if (key.EndsWith("-" + suffix, StringComparison.Ordinal))
                {
                    key = key[..^(suffix.Length + 1)];
                    stripped = true;
                }
        }
        return key.Length > 0 ? key : null;
    }

    public CompanyProfile? Find(string? company)
    {
        if (Key(company) is not { } key || Files.ReadIfExists(FileFor(key)) is not { } text) return null;
        try
        {
            return JsonSerializer.Deserialize<CompanyProfile>(text, Json.Files);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Skipping unreadable company profile {File}", FileFor(key));
            return null;
        }
    }

    public void Save(string key, CompanyProfile profile)
    {
        Directory.CreateDirectory(paths.Companies);
        Files.WriteAtomic(FileFor(key), JsonSerializer.Serialize(profile, Json.Files) + "\n");
    }

    private string FileFor(string key) => Path.Combine(paths.Companies, key + ".json");
}

/// <summary>Research waiting to run. Separate from the processing queue, so it never holds up scoring or tailoring.</summary>
public sealed class ResearchQueue
{
    private readonly Channel<(string Id, ResearchKind Kind)> _channel = Channel.CreateUnbounded<(string, ResearchKind)>();
    private readonly Lock _gate = new();
    private readonly HashSet<(string, ResearchKind)> _queued = [];

    public bool Enqueue(string id, ResearchKind kind)
    {
        lock (_gate)
            if (!_queued.Add((id, kind))) return false;
        _channel.Writer.TryWrite((id, kind));
        return true;
    }

    public async IAsyncEnumerable<(string Id, ResearchKind Kind)> ReadAllAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var item in _channel.Reader.ReadAllAsync(ct))
        {
            lock (_gate) _queued.Remove(item);
            yield return item;
        }
    }

    /// <summary>The job's status for this kind of research; null means idle.</summary>
    public static ResearchStatus? Status(JobState s, ResearchKind kind) => kind == ResearchKind.Salary ? s.SalaryResearch : s.CompanyResearch;

    public static void SetStatus(JobState s, ResearchKind kind, ResearchStatus? status)
    {
        if (kind == ResearchKind.Salary) s.SalaryResearch = status;
        else s.CompanyResearch = status;
    }
}

/// <summary>Runs requested research, several at a time: each is one Claude call that mostly waits on the web.</summary>
public sealed class ResearchWorker(
    JobStore store, ResearchQueue queue, JobResearch research, IOptions<JobHuntingOptions> options, ILogger<ResearchWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Research that was waiting or running when the server stopped starts again.
        foreach (var job in store.List())
            foreach (var (kind, status) in new[] { (ResearchKind.Salary, job.SalaryResearch), (ResearchKind.Company, job.CompanyResearch) })
                if (status?.State is ResearchState.Queued or ResearchState.Running)
                {
                    store.Update(job.Id, s => ResearchQueue.SetStatus(s, kind, new ResearchStatus(ResearchState.Queued)));
                    queue.Enqueue(job.Id, kind);
                }

        var slots = new SemaphoreSlim(Math.Max(1, options.Value.Workers));
        await foreach (var (id, kind) in queue.ReadAllAsync(ct))
        {
            await slots.WaitAsync(ct);
            _ = Task.Run(async () =>
            {
                try
                {
                    await RunAsync(id, kind, ct);
                }
                finally
                {
                    slots.Release();
                }
            }, CancellationToken.None);
        }
    }

    private async Task RunAsync(string id, ResearchKind kind, CancellationToken ct)
    {
        if (store.Update(id, s => ResearchQueue.SetStatus(s, kind, new ResearchStatus(ResearchState.Running))) is null)
            return; // deleted while queued
        logger.LogInformation("Job {Id}: {Kind} research started", id, kind);
        try
        {
            // On success the step itself clears the status, in the same update that saves the result.
            if (kind == ResearchKind.Salary) await research.EstimateSalaryAsync(id, ct);
            else await research.ResearchCompanyAsync(id, ct);
            logger.LogInformation("Job {Id}: {Kind} research finished", id, kind);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // shutting down; it starts again on next start
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Job {Id}: {Kind} research failed", id, kind);
            store.Update(id, s => ResearchQueue.SetStatus(s, kind, new ResearchStatus(ResearchState.Failed, ex.Message)));
        }
    }
}

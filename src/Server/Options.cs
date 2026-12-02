namespace JobHunting.Server;

public sealed class JobHuntingOptions
{
    public const string Section = "JobHunting";

    /// <summary>Repository root, relative to the server's content root.</summary>
    public string RepoRoot { get; set; } = "../..";

    /// <summary>
    /// How many queued AI tasks run at the same time, until you change it on the dashboard (saved in data/queue.json).
    /// Run now and questions don't count against it.
    /// </summary>
    public int Workers { get; set; } = 1;

    // The paths below are relative to RepoRoot. Everything personal lives under data/.
    public string ApplicationsDir { get; set; } = "data/applications";
    public string PromptsDir { get; set; } = "prompts";
    public string MasterResumePath { get; set; } = "data/resume.json";
    /// <summary>Optional folder of .md/.txt files with extra career material, all passed to tailoring.</summary>
    public string BackgroundDir { get; set; } = "data/background";
    /// <summary>Company profiles, one file per employer, shared by all its jobs.</summary>
    public string CompaniesDir { get; set; } = "data/companies";

    public ClaudeOptions Claude { get; set; } = new();
    public RenderOptions Render { get; set; } = new();
}

public sealed class ClaudeOptions
{
    public string Executable { get; set; } = "claude";
    public int TimeoutMinutes { get; set; } = 20;
    public ClaudeStepOptions Extract { get; set; } = new();
    public ClaudeStepOptions Tailor { get; set; } = new();
    public ClaudeStepOptions Review { get; set; } = new() { Effort = "high" };
    public ClaudeStepOptions Match { get; set; } = new() { Effort = "high" };

    /// <summary>The AI recruiter test. No tools: it may know only the advert and the resume.</summary>
    public ClaudeStepOptions RecruiterTest { get; set; } = new() { Effort = "high" };

    // Research and chat search the web: pay data, company news and reviews change faster than any model's knowledge.
    public const string WebTools = "WebSearch,WebFetch";
    public ClaudeStepOptions Salary { get; set; } = new() { Effort = "high", Tools = WebTools };
    public ClaudeStepOptions Company { get; set; } = new() { Effort = "high", Tools = WebTools };
    public ClaudeStepOptions Chat { get; set; } = new() { Effort = "medium", Tools = WebTools };
}

public sealed class ClaudeStepOptions
{
    public string Model { get; set; } = "claude-opus-5-5";
    public string Effort { get; set; } = "xhigh";

    /// <summary>Built-in tools the step may use, comma-separated (e.g. "WebSearch,WebFetch"). Empty: none.</summary>
    public string Tools { get; set; } = "";

    /// <summary>Which model provider runs the step: the Name of a registered <see cref="IModelBackend"/>.</summary>
    public string Provider { get; set; } = ClaudeCli.ProviderName;
}

public sealed class RenderOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Theme id (a folder under themes/ or data/themes/) for jobs that haven't picked one.</summary>
    public string Theme { get; set; } = "classic";

    /// <summary>Chrome or Edge executable; found automatically when not set.</summary>
    public string? ChromePath { get; set; }
}

/// <summary>Absolute paths resolved from <see cref="JobHuntingOptions"/>.</summary>
public sealed class Paths
{
    public Paths(JobHuntingOptions options, string contentRoot)
    {
        // GetFullPath everywhere: folder comparisons rely on normalised separators.
        RepoRoot = Path.GetFullPath(Path.Combine(contentRoot, options.RepoRoot));
        Applications = Path.GetFullPath(Path.Combine(RepoRoot, options.ApplicationsDir));
        Inbox = Path.Combine(Applications, "_inbox");
        Prompts = Path.GetFullPath(Path.Combine(RepoRoot, options.PromptsDir));
        MasterResume = Path.GetFullPath(Path.Combine(RepoRoot, options.MasterResumePath));
        Background = Path.GetFullPath(Path.Combine(RepoRoot, options.BackgroundDir));
        Companies = Path.GetFullPath(Path.Combine(RepoRoot, options.CompaniesDir));
        Themes = Path.Combine(RepoRoot, "themes");
        PersonalThemes = Path.Combine(RepoRoot, "data", "themes");
    }

    public string RepoRoot { get; }
    public string Applications { get; }
    public string Inbox { get; }
    public string Prompts { get; }
    public string MasterResume { get; }
    public string Background { get; }
    public string Companies { get; }
    /// <summary>Built-in themes, shipped with the repo.</summary>
    public string Themes { get; }
    /// <summary>Your own themes; one with the same id as a built-in theme replaces it.</summary>
    public string PersonalThemes { get; }

    public string Prompt(string name) => Path.Combine(Prompts, name);
}

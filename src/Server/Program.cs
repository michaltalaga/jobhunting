using System.Diagnostics;
using JobHunting.Server;
using Microsoft.Extensions.FileProviders;

var builder = WebApplication.CreateBuilder(args);

// Personal overrides live in data/settings.json, next to the rest of the personal data.
// They beat appsettings.json; environment variables and the command line still beat them.
var repoRoot = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath,
    builder.Configuration[$"{JobHuntingOptions.Section}:RepoRoot"] ?? "../.."));
builder.Configuration
    .AddJsonFile(Path.Combine(repoRoot, "data", "settings.json"), optional: true)
    .AddEnvironmentVariables()
    .AddCommandLine(args);

// The log also goes to data/logs/server-yyyy-MM-dd.log, for analysing a run afterwards.
builder.Logging.AddProvider(new FileLoggerProvider(Path.Combine(repoRoot, "data", "logs")));

var section = builder.Configuration.GetSection(JobHuntingOptions.Section);
builder.Services.Configure<JobHuntingOptions>(section);
builder.Services.AddSingleton(new Paths(section.Get<JobHuntingOptions>() ?? new(), builder.Environment.ContentRootPath));
builder.Services.AddSingleton<JobEvents>();
builder.Services.AddSingleton<JobStore>();
builder.Services.AddSingleton<ThemeCatalog>();
builder.Services.AddSingleton<TailoringSettings>();
builder.Services.AddSingleton<ResumeRenderer>();
builder.Services.AddSingleton<PdfMaker>();
builder.Services.AddSingleton<RenderQueue>();
builder.Services.AddHostedService<RenderWorker>();
builder.Services.AddSingleton<CompanyStore>();

// All AI work runs through the engine's one queue. Model providers plug in as IModelBackend; each step's options
// name the one it uses (Provider). The Claude CLI is the only one so far.
builder.Services.AddSingleton<ClaudeCli>();
builder.Services.AddSingleton<IModelBackend>(sp => sp.GetRequiredService<ClaudeCli>());
builder.Services.AddSingleton<JobPipeline>();
builder.Services.AddSingleton<JobResearch>();
builder.Services.AddSingleton<RecruiterTester>();
builder.Services.AddSingleton<JobChat>();
builder.Services.AddSingleton<AiEngine>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AiEngine>());
builder.Services.ConfigureHttpJsonOptions(o => Json.Configure(o.SerializerOptions));

// Full-page captures (rendered HTML of every frame) can be several MB.
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 100 * 1024 * 1024);

var app = builder.Build();

DataFolder.Initialize(app.Services.GetRequiredService<Paths>());
app.Services.GetRequiredService<TailoringSettings>().EnsureGlobalFile();
app.Services.GetRequiredService<JobStore>().Load();

// One console line per API call that changes something, fails or takes over half a second, so a slow
// click can be traced. The event stream is left out: it stays open for as long as the dashboard is.
var apiLog = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Api");
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    if (!path.StartsWithSegments("/api") || path.StartsWithSegments("/api/events"))
    {
        await next();
        return;
    }
    var started = Stopwatch.GetTimestamp();
    try
    {
        await next();
    }
    finally
    {
        var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var status = context.Response.StatusCode;
        if (!HttpMethods.IsGet(context.Request.Method) || status >= 400 || ms >= 500)
            apiLog.Log(status >= 500 ? LogLevel.Error : status >= 400 ? LogLevel.Warning : LogLevel.Information,
                "{Method} {Path} → {Status} in {Ms:N0} ms{Size}", context.Request.Method, path, status, ms,
                context.Request.ContentLength is long bytes and > 0 ? $" ({bytes / 1024:N0} KB sent)" : "");
    }
});

// The dashboard is built into src/web/dist (see BuildSpa in the .csproj).
var spaDir = Path.Combine(repoRoot, "src", "web", "dist");
Directory.CreateDirectory(spaDir);
var spa = new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(spaDir),
    // Browsers must ask for the pages again: a kept one loads the scripts and styles of an older build.
    OnPrepareResponse = file =>
    {
        if (file.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) file.Context.Response.Headers.CacheControl = "no-cache";
    },
};
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = spa.FileProvider });
app.UseStaticFiles(spa);
app.MapApi();
app.MapThemeFiles();
app.MapFallbackToFile("index.html", spa);

app.Run();

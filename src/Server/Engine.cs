using System.Text.Json;
using Microsoft.Extensions.Options;

namespace JobHunting.Server;

public sealed record ModelResult(string Text, long DurationMs, decimal? CostUsd);

/// <summary>
/// Something the model did while answering, streamed as it happens. Type: "text" (a piece of the answer), "thinking"
/// (it started thinking), "tool" (it called Tool, e.g. WebSearch with the query or WebFetch with the URL as Detail).
/// </summary>
public sealed record ModelEvent(string Type, string? Text = null, string? Tool = null, string? Detail = null);

/// <summary>
/// A model provider. Each step's options name one (<see cref="ClaudeStepOptions.Provider"/>), and the engine sends that
/// step's calls to it. To add a provider, implement this and register it in Program.cs. Only <see cref="AiEngine"/> calls it.
/// </summary>
public interface IModelBackend
{
    /// <summary>The name a step's Provider option uses, e.g. "claude-cli".</summary>
    string Name { get; }

    /// <summary>
    /// Runs one prompt: the system prompt from a file, the input as the user turn, with the step's model, effort and tools.
    /// With <paramref name="onEvent"/>, reports the answer and each tool call as they happen.
    /// </summary>
    Task<ModelResult> RunAsync(string systemPromptFile, string input, ClaudeStepOptions step, Func<ModelEvent, Task>? onEvent, CancellationToken ct);
}

/// <summary>Runs the headless Claude CLI: system prompt from a file, input on stdin, only the step's tools.</summary>
public sealed class ClaudeCli(IOptions<JobHuntingOptions> options, ILogger<ClaudeCli> logger) : IModelBackend
{
    public const string ProviderName = "claude-cli";

    private string? _version;

    public string Name => ProviderName;

    /// <summary>`claude --version`, or null when the CLI isn't installed. Only a success is cached.</summary>
    public async Task<string?> VersionAsync()
    {
        if (_version is not null) return _version;
        try
        {
            var result = await ProcessRunner.RunAsync(options.Value.Claude.Executable, ["--version"], null,
                Path.GetTempPath(), TimeSpan.FromSeconds(30), CancellationToken.None);
            return result.ExitCode == 0 ? _version = result.StdOut.Trim() : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null; // not on PATH
        }
    }

    public async Task<ModelResult> RunAsync(
        string systemPromptFile, string input, ClaudeStepOptions step, Func<ModelEvent, Task>? onEvent, CancellationToken ct)
    {
        var o = options.Value.Claude;
        if (!File.Exists(systemPromptFile)) throw new FileNotFoundException("Prompt file not found.", systemPromptFile);

        // A neutral working directory keeps any project CLAUDE.md out of the engine's context.
        var workDir = Path.Combine(Path.GetTempPath(), "jobhunting-engine");
        Directory.CreateDirectory(workDir);

        var streaming = onEvent is not null;
        List<string> args =
        [
            "-p",
            "--model", step.Model,
            "--effort", step.Effort,
            "--output-format", streaming ? "stream-json" : "json",
            "--tools", step.Tools,
        ];
        // Headless runs can't ask for permission, so the step's tools are allowed up front.
        if (step.Tools.Length > 0) args.AddRange(["--allowedTools", step.Tools]);
        if (streaming) args.AddRange(["--verbose", "--include-partial-messages"]);
        args.AddRange(["--no-session-persistence", "--system-prompt-file", systemPromptFile]);

        logger.LogInformation("claude {Prompt} ({Model}, {Effort}{Tools}) with {Chars:N0} chars of input",
            Path.GetFileName(systemPromptFile), step.Model, step.Effort, step.Tools.Length > 0 ? ", " + step.Tools : "", input.Length);

        var started = DateTimeOffset.Now;
        JsonElement? streamed = null;
        ProcessResult result;
        try
        {
            result = await ProcessRunner.RunAsync(o.Executable, args, input, workDir, TimeSpan.FromMinutes(o.TimeoutMinutes), ct,
                psi =>
                {
                    // Set when the server is started from inside a Claude Code session; the child must not inherit it.
                    psi.Environment.Remove("CLAUDECODE");
                    psi.Environment.Remove("CLAUDE_CODE_ENTRYPOINT");
                },
                streaming ? async line => streamed = await OnStreamLineAsync(line, onEvent!) ?? streamed : null);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            logger.LogWarning("claude {Prompt} ended without an answer after {Seconds:0}s: {Reason}",
                Path.GetFileName(systemPromptFile), (DateTimeOffset.Now - started).TotalSeconds, ex.Message);
            throw;
        }
        logger.LogInformation("claude {Prompt} exited with {Code} after {Seconds:0}s ({Out:N0} chars out){Err}",
            Path.GetFileName(systemPromptFile), result.ExitCode, (DateTimeOffset.Now - started).TotalSeconds, result.StdOut.Length,
            string.IsNullOrWhiteSpace(result.StdErr) ? "" : "; stderr: " + ProcessRunner.Tail(result.StdErr, 400));

        ModelResult answer;
        if (streaming)
        {
            answer = Read(streamed ?? throw new InvalidOperationException(
                $"claude exited with code {result.ExitCode} without a result: {ProcessRunner.Tail(result.StdErr + result.StdOut)}"));
        }
        else
        {
            var jsonStart = result.StdOut.IndexOf('{');
            if (jsonStart < 0)
                throw new InvalidOperationException($"claude exited with code {result.ExitCode}: {ProcessRunner.Tail(result.StdErr + result.StdOut)}");
            using var doc = JsonDocument.Parse(result.StdOut[jsonStart..]);
            answer = Read(doc.RootElement);
        }
        logger.LogInformation("claude {Prompt} answered: API {Seconds:0}s, ${Cost:0.00}, {Chars:N0} chars",
            Path.GetFileName(systemPromptFile), answer.DurationMs / 1000.0, answer.CostUsd ?? 0, answer.Text.Length);
        return answer;
    }

    /// <summary>The CLI's final result message, in either output format.</summary>
    private static ModelResult Read(JsonElement root)
    {
        var text = root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString()! : "";

        if (root.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True)
            throw new InvalidOperationException($"claude reported an error: {ProcessRunner.Tail(text)}");
        if (root.TryGetProperty("stop_reason", out var stop) && stop.ValueKind == JsonValueKind.String && stop.GetString() == "max_tokens")
            throw new InvalidOperationException("claude's answer was cut off (max output tokens reached).");

        return new ModelResult(
            text,
            root.TryGetProperty("duration_ms", out var d) && d.TryGetInt64(out var ms) ? ms : 0,
            root.TryGetProperty("total_cost_usd", out var c) && c.TryGetDecimal(out var usd) ? usd : null);
    }

    /// <summary>
    /// One line of stream-json output: passes text, thinking and tool calls on, and returns the final result message
    /// when this line is it. Tool calls are taken from complete assistant messages, which carry the whole input.
    /// </summary>
    private static async Task<JsonElement?> OnStreamLineAsync(string line, Func<ModelEvent, Task> onEvent)
    {
        if (!line.StartsWith('{')) return null;
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return null; // not one of the CLI's messages
        }
        using (doc)
        {
            var root = doc.RootElement;
            switch (Prop(root, "type"))
            {
                case "result":
                    return root.Clone();

                case "stream_event" when root.TryGetProperty("event", out var e):
                    if (Prop(e, "type") == "content_block_delta" && e.TryGetProperty("delta", out var delta) && Prop(delta, "type") == "text_delta")
                        await onEvent(new ModelEvent("text", Text: Prop(delta, "text")));
                    else if (Prop(e, "type") == "content_block_start" && e.TryGetProperty("content_block", out var block) && Prop(block, "type") == "thinking")
                        await onEvent(new ModelEvent("thinking"));
                    break;

                case "assistant" when root.TryGetProperty("message", out var message)
                                      && message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array:
                    foreach (var item in content.EnumerateArray().Where(i => Prop(i, "type") == "tool_use"))
                    {
                        var input = item.TryGetProperty("input", out var i) ? i : default;
                        var detail = input.ValueKind == JsonValueKind.Object ? Prop(input, "query") ?? Prop(input, "url") : null;
                        await onEvent(new ModelEvent("tool", Tool: Prop(item, "name"), Detail: detail));
                    }
                    break;
            }
            return null;
        }
    }

    private static string? Prop(JsonElement e, string property) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(property, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
}

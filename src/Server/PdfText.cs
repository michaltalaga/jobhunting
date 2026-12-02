using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace JobHunting.Server;

/// <summary>A piece of text the resume prints, and where it belongs ("Experience › Acme").</summary>
public sealed record PrintedText(string Where, string Text);

/// <summary>
/// The text a tailored resume prints, in reading order. Mirrors src/web/src/ResumeDocument.tsx, which lays it out: a field
/// printed there and not listed here simply isn't checked. Dates are left out; they're formatted there.
/// </summary>
public static class ResumeText
{
    /// <summary>Written next to resume.pdf after each render: the PDF's text as a parser reads it.</summary>
    public const string FileName = "resume.txt";

    /// <summary>What an ATS has to work with: the PDF's own text, or until there's a PDF, the text it will print. Null without a resume.</summary>
    public static string? Read(string folder)
    {
        if (Files.ReadIfExists(Path.Combine(folder, FileName)) is { } text) return text;
        try
        {
            return Files.ReadIfExists(Path.Combine(folder, "resume.json")) is { } json && JsonNode.Parse(json) is JsonObject resume
                ? string.Join('\n', Blocks(resume).Select(b => b.Text))
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static List<PrintedText> Blocks(JsonObject resume)
    {
        var blocks = new List<PrintedText>();
        void Add(string where, string? text)
        {
            if (!string.IsNullOrWhiteSpace(text)) blocks.Add(new PrintedText(where, text));
        }
        void Heading(string title) => Add("Headings", title);

        // A title, an employer and a place on one line, then whatever the entry says.
        void Entry(string section, JsonObject e, string? title, string? org, string? location)
        {
            var where = $"{section} › {org ?? title}";
            Add(where, title);
            Add(where, org);
            Add(where, location);
            Add(where, Str(e, "summary"));
            foreach (var h in Strings(e, "highlights")) Add(where, h);
        }

        if (resume["basics"] is JsonObject basics)
        {
            foreach (var field in new[] { "name", "label", "email", "phone" }) Add("Header", Str(basics, field));
            foreach (var p in Objects(basics, "profiles")) Add("Header", Str(p, "url") is { } url ? BareUrl(url) : null);
            if (Str(basics, "summary") is { } summary)
            {
                Heading("Summary");
                Add("Summary", summary);
            }
        }
        if (Objects(resume, "skills") is { Count: > 0 } skills)
        {
            Heading("Skills");
            foreach (var s in skills)
            {
                Add("Skills", Str(s, "name"));
                Add($"Skills › {Str(s, "name")}", Joined(s));
            }
        }
        if (Objects(resume, "fit") is { Count: > 0 } fit)
        {
            Heading("Fit for This Role");
            foreach (var f in fit)
            {
                Add("Fit for This Role", Str(f, "requirement"));
                Add("Fit for This Role", Str(f, "evidence"));
            }
        }
        var work = Objects(resume, "work");
        if (work.Count > 0)
        {
            // Positions after the last one with highlights are one line each, under their own heading.
            var lastDetailed = work.FindLastIndex(w => Strings(w, "highlights").Count > 0);
            var detailed = lastDetailed >= 0 ? lastDetailed + 1 : work.Count;
            Heading("Experience");
            for (var i = 0; i < work.Count; i++)
            {
                if (i == detailed) Heading("Earlier Experience");
                Entry(i < detailed ? "Experience" : "Earlier Experience", work[i],
                    Str(work[i], "position"), Str(work[i], "name") ?? Str(work[i], "company"), Str(work[i], "location"));
            }
        }
        if (Objects(resume, "projects") is { Count: > 0 } projects)
        {
            Heading("Projects");
            foreach (var p in projects)
            {
                var where = $"Projects › {Str(p, "name")}";
                Add(where, Str(p, "name"));
                Add(where, Str(p, "description"));
                foreach (var h in Strings(p, "highlights")) Add(where, h);
                Add(where, Joined(p));
            }
        }
        if (Objects(resume, "education") is { Count: > 0 } education)
        {
            Heading("Education");
            foreach (var e in education)
            {
                Add("Education", string.Join(", ", new[] { Str(e, "studyType"), Str(e, "area") }.OfType<string>()));
                Add("Education", Str(e, "institution"));
            }
        }
        var credentials = Objects(resume, "certificates").Select(c => (Title: Str(c, "name"), By: Str(c, "issuer")))
            .Concat(Objects(resume, "awards").Select(a => (Title: Str(a, "title"), By: Str(a, "awarder")))).ToList();
        if (credentials.Count > 0)
        {
            Heading("Certifications & Awards");
            foreach (var (title, by) in credentials)
            {
                Add("Certifications & Awards", title);
                Add("Certifications & Awards", by);
            }
        }
        foreach (var v in Objects(resume, "volunteer")) Entry("Volunteering", v, Str(v, "position"), Str(v, "organization"), null);
        foreach (var l in Objects(resume, "languages")) Add("Languages", Str(l, "language"));
        return blocks;
    }

    private static string BareUrl(string url) => Regex.Replace(url, @"^https?://(www\.)?", "").TrimEnd('/');

    private static string? Str(JsonObject o, string key) => ResumeChecks.Str(o, key);

    private static string? Joined(JsonObject o) => Strings(o, "keywords") is { Count: > 0 } k ? string.Join(", ", k) : null;

    private static List<JsonObject> Objects(JsonObject o, string key) => (o[key] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];

    private static List<string> Strings(JsonObject o, string key) =>
        (o[key] as JsonArray)?.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : "").Where(s => s.Length > 0).ToList() ?? [];
}

/// <summary>
/// Reads a rendered PDF back the way an ATS does, and compares it with what the resume should say: text that's missing,
/// broken up, run together, out of order or made of characters a search won't match.
/// </summary>
public static partial class PdfText
{
    /// <summary>Starts every warning of this check, so a new render replaces the old ones.</summary>
    public const string Warning = "PDF text: ";

    /// <summary>The PDF's text in the order it's stored, which is the order parsers read it.</summary>
    public static string Extract(string pdf)
    {
        using var document = PdfDocument.Open(pdf);
        return string.Join('\n', document.GetPages().Select(p => ContentOrderTextExtractor.GetText(p).Trim())).Replace("\r\n", "\n");
    }

    /// <summary>The problems, worded as warnings; empty when the PDF says what the resume says.</summary>
    public static List<string> Check(JsonObject resume, string extracted)
    {
        if (string.IsNullOrWhiteSpace(extracted))
            return [Warning + "there is none. An ATS would see an empty document."];

        var warnings = new List<string>();
        if (UnreadableCharacter().Match(extracted) is { Success: true } bad)
            warnings.Add($"{Warning}some characters can't be read (near \"{Near(extracted, bad.Index)}\").");
        if (Ligature().Match(extracted) is { Success: true } ligature)
            warnings.Add($"{Warning}letters are joined into one character (\"{Near(extracted, ligature.Index)}\"), so a search may miss those words. " +
                         "The theme should set font-variant-ligatures: none.");

        // Judged as plain letters from here: joined ones have had their warning.
        var text = Normalize(Ligature().Replace(extracted, m => m.Value.Normalize(NormalizationForm.FormKC)));
        var squashed = Squash(text);
        List<PrintedText> missing = [], broken = [], glued = [];
        var order = new List<(int At, PrintedText Block)>();
        foreach (var block in ResumeText.Blocks(resume))
        {
            var expected = Normalize(block.Text);
            if (expected.Length == 0) continue;
            var found = Occurrences(text, expected).ToList();
            if (found.Count == 0)
                (squashed.Contains(Squash(expected), StringComparison.OrdinalIgnoreCase) ? broken : missing).Add(block);
            else if (!found.Any(at => StandsAlone(text, at, expected.Length)))
                glued.Add(block);
            else if (found.Count == 1 && expected.Length >= 25)
                order.Add((found[0], block)); // long and said once, so its place is certain
        }

        Report(missing, "missing from the PDF:");
        Report(broken, "words are split or joined in");
        Report(glued, "runs into the text next to it:");
        for (var i = 1; i < order.Count; i++)
            if (order[i].At < order[i - 1].At)
            {
                warnings.Add($"{Warning}out of order: \"{Excerpt(order[i].Block.Text)}\" ({order[i].Block.Where}) is read before text that should come first.");
                break;
            }
        return warnings;

        void Report(List<PrintedText> blocks, string problem)
        {
            if (blocks.Count == 0) return;
            var more = blocks.Count > 1 ? $" and {blocks.Count - 1} more" : "";
            warnings.Add($"{Warning}{problem} \"{Excerpt(blocks[0].Text)}\" ({blocks[0].Where}){more}.");
        }
    }

    /// <summary>Spaces of every kind and line breaks as one space.</summary>
    public static string Normalize(string text) => Whitespace().Replace(text.Normalize(NormalizationForm.FormC), " ").Trim();

    private static string Squash(string text) => text.Replace(" ", "");

    private static IEnumerable<int> Occurrences(string text, string value)
    {
        for (var at = text.IndexOf(value, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(value, at + 1, StringComparison.OrdinalIgnoreCase))
            yield return at;
    }

    /// <summary>No letter or digit touches it on either side.</summary>
    private static bool StandsAlone(string text, int at, int length)
    {
        static bool Touch(char a, char b) => char.IsLetterOrDigit(a) && char.IsLetterOrDigit(b);
        var end = at + length;
        return !(at > 0 && Touch(text[at - 1], text[at])) && !(end < text.Length && Touch(text[end - 1], text[end]));
    }

    private static string Excerpt(string text) => text.Length <= 70 ? text : text[..70].TrimEnd() + "…";

    private static string Near(string text, int index)
    {
        var start = Math.Max(0, index - 15);
        return Normalize(text[start..Math.Min(text.Length, index + 15)]);
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"[�-]")]
    private static partial Regex UnreadableCharacter();

    [GeneratedRegex(@"[ﬀ-ﬆ]")]
    private static partial Regex Ligature();
}

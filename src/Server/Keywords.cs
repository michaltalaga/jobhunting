using System.Text.RegularExpressions;

namespace JobHunting.Server;

/// <summary>A term of the advert that an ATS may search resumes for.</summary>
public sealed record JobKeyword(string Term, bool Must);

/// <summary>How often a keyword appears in the advert, and in the resume's text.</summary>
public sealed record KeywordCount(string Term, bool Must, int InAdvert, int InResume);

/// <summary>
/// The keyword check: the match step lists the advert's terms, the server keeps those that really are in the advert, and
/// counts them in the resume. Counting is plain text search, so the same texts always give the same result.
/// </summary>
public static class Keywords
{
    private const int Max = 25;

    /// <summary>Only terms that are in the advert word for word, each once.</summary>
    public static List<JobKeyword> Clean(IEnumerable<JobKeyword?>? proposed, string advert) =>
        (proposed ?? [])
            .OfType<JobKeyword>()
            .Where(k => !string.IsNullOrWhiteSpace(k.Term))
            .Select(k => k with { Term = k.Term.Trim() })
            .DistinctBy(k => k.Term, StringComparer.OrdinalIgnoreCase)
            .Where(k => Count(k.Term, advert) > 0)
            .Take(Max)
            .ToList();

    public static List<KeywordCount> Check(IEnumerable<JobKeyword> keywords, string advert, string resume) =>
        keywords.Select(k => new KeywordCount(k.Term, k.Must, Count(k.Term, advert), Count(k.Term, resume))).ToList();

    /// <summary>
    /// Whole words only. Capitals don't matter, except in terms of up to three letters ("Go", "AI"). A space and a hyphen
    /// are the same ("event driven"), and so are singular and plural ("REST APIs").
    /// </summary>
    public static int Count(string term, string text)
    {
        var words = term.Split([' ', '-', ' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return 0;
        var last = words[^1];
        var countable = last.Length >= 3 && char.IsLetter(last[^1]); // may be plural on either side
        if (last.Length > 3 && last[^1] == 's') words[^1] = last[..^1]; // "APIs", but not "ops"

        var pattern = @"(?<![\p{L}\d])" + string.Join(@"[\s\-]+", words.Select(Regex.Escape)) + (countable ? "s?" : "") + @"(?![\p{L}\d+#])";
        var exactCase = term.Length <= 3 && term.All(char.IsLetter);
        // Markdown escapes ("C\#") aren't part of the advert's text.
        return Regex.Count(text.Replace("\\", ""), pattern,
            RegexOptions.CultureInvariant | (exactCase ? RegexOptions.None : RegexOptions.IgnoreCase));
    }
}

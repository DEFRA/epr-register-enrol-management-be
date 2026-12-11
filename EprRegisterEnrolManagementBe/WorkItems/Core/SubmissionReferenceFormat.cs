using System.Text.RegularExpressions;

namespace EprRegisterEnrolManagementBe.WorkItems.Core;

/// <summary>
/// RA-863: the <c>SUB-{yyyy}-{sequence}</c> format
/// <see cref="SubmissionReferenceGenerator"/> produces (a 4-digit year, then a
/// sequence of 4 or more digits), and the newest-first order the Submission
/// reference filter lists references in.
/// </summary>
public static partial class SubmissionReferenceFormat
{
    // ASCII digits only (\d would also accept other scripts' digits) and \z,
    // not $, so a trailing newline does not match.
    [GeneratedRegex(@"\ASUB-(?<year>[0-9]{4})-(?<sequence>[0-9]{4,})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    /// <summary>
    /// True when <paramref name="value"/> is exactly a SUB-format reference,
    /// with nothing before or after it.
    /// </summary>
    public static bool IsValid(string value) => Pattern().IsMatch(value);

    /// <summary>
    /// The SUB-format values of <paramref name="values"/>, each once, newest
    /// first: year descending, then sequence descending, both compared as
    /// numbers, so <c>SUB-2026-10000</c> comes before <c>SUB-2026-9999</c>.
    /// Anything not in the SUB format is left out.
    /// </summary>
    public static IReadOnlyList<string> NewestFirst(IEnumerable<string> values) =>
        values
            .Select(value => Pattern().Match(value))
            .Where(match => match.Success)
            .Select(match => (
                Reference: match.Value,
                Year: match.Groups["year"].Value,
                Sequence: match.Groups["sequence"].Value.TrimStart('0')
            ))
            .DistinctBy(r => r.Reference, StringComparer.Ordinal)
            .OrderByDescending(r => r.Year, StringComparer.Ordinal)
            // Digits only, so a longer (unpadded) sequence is the larger
            // number, and equal lengths compare ordinally. No parsing, so no
            // overflow however long the sequence grows.
            .ThenByDescending(r => r.Sequence.Length)
            .ThenByDescending(r => r.Sequence, StringComparer.Ordinal)
            .ThenBy(r => r.Reference, StringComparer.Ordinal)
            .Select(r => r.Reference)
            .ToList();
}

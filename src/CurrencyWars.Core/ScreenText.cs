using System.Text;

namespace CurrencyWars.Core;

public sealed record TextLine(string Text, Position Center);

public sealed record ScreenText(IReadOnlyList<TextLine> Lines, string? PauseReason = null)
{
    public Position? Locate(ButtonLabel label, bool exact = true)
    {
        var matches = In(label.Area)
            .Where(line => MatchesLabel(line.Text, label, exact))
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Center : null;
    }

    public bool Has(ButtonLabel label, bool exact = true) =>
        In(label.Area).Any(line => MatchesLabel(line.Text, label, exact));

    private static bool MatchesLabel(string text, ButtonLabel label, bool exact)
    {
        string candidate = Normalize(text);
        if (label.IgnoreLatinOcrNoise && candidate.Count(c => c is >= 'A' and <= 'Z') <= 2)
        {
            candidate = new string(candidate.Where(c => c is < 'A' or > 'Z').ToArray());
        }

        return label.Labels.Any(alias => Matches(candidate, alias, exact));
    }

    public IEnumerable<TextLine> In(Area area) => Lines.Where(line => area.Contains(line.Center));

    public static bool Matches(string text, string target, bool exact)
    {
        string candidate = Normalize(text);
        string expected = Normalize(target);
        return expected.Length > 0 && (exact ? candidate == expected : candidate.Contains(expected, StringComparison.Ordinal));
    }

    public static string Normalize(string? text) => new((text ?? "").Normalize(NormalizationForm.FormKC)
        .Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
}

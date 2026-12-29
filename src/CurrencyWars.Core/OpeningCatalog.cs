using System.Text.Json;

namespace CurrencyWars.Core;

public sealed record OpeningCatalog(int Revision, string[] Modifiers, string[] Investments)
{
    // A broken cache must not hide a working bundled catalog, or vice versa.
    public static OpeningCatalog? TryLoad(string path, Action<Exception> reportError)
    {
        try
        {
            return Parse(File.ReadAllText(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            reportError(error);
            return null;
        }
    }

    public static OpeningCatalog Parse(string json)
    {
        var catalog = JsonSerializer.Deserialize<OpeningCatalog>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (catalog is null || catalog.Revision < 1 || !IsValid(catalog.Modifiers) || !IsValid(catalog.Investments))
        {
            throw new InvalidDataException("词条库格式无效。");
        }

        return catalog;
    }

    public static string[] Merge(params IEnumerable<string>[] lists) =>
        lists.SelectMany(terms => terms).DistinctBy(ScreenText.Normalize).ToArray();

    public string[] ExcludeInvestments(IEnumerable<string> modifiers, IEnumerable<string> builtInInvestments)
    {
        var knownInvestments = Investments.Concat(builtInInvestments)
            .Select(ScreenText.Normalize).ToHashSet(StringComparer.Ordinal);
        return modifiers.Where(term => !knownInvestments.Contains(ScreenText.Normalize(term))).ToArray();
    }

    private static bool IsValid(string[]? entries) => entries is { Length: > 0 and <= 2000 }
        && entries.All(term => term is { Length: > 0 and <= 80 } && ScreenText.Normalize(term).Length > 0);
}

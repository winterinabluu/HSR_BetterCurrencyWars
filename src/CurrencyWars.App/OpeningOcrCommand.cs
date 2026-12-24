using System.Drawing;
using System.IO;
using System.Text;
using System.Text.Json;
using CurrencyWars.Core;

namespace CurrencyWars.App;

public static class OpeningOcrCommand
{
    public static async Task<int> RunAsync(string[] args, bool mergedCatalog = false)
    {
        if (args.Length is < 2 or > 3 || (args.Length == 3 && args[2] is not ("investments" or "page")))
        {
            Console.Error.WriteLine("Usage: <image.png> <terms.zh-CN.json> [investments|page]");
            return 2;
        }

        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            var engine = WindowsGameScreen.CreateOcr();
            using var bitmap = new Bitmap(args[0]);
            var screen = await WindowsGameScreen.RecognizeAsync(engine, bitmap, CancellationToken.None);
            if (args.Length == 3 && args[2] == "page")
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    lines = screen.Lines.Select(line => new { text = line.Text, y = line.Center.Y })
                }));
                return 0;
            }

            string json = File.ReadAllText(args[1]);
            var catalog = mergedCatalog
                ? JsonSerializer.Deserialize<OpeningCatalog>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                    ?? throw new InvalidDataException("当前筛选词库格式无效。")
                : OpeningCatalog.Parse(json);
            bool investments = args.Length == 3;
            var terms = (investments ? catalog.Investments : catalog.Modifiers)
                .OrderByDescending(term => ScreenText.Normalize(term).Length);
            var matched = new List<string>();
            var orderedLines = screen.Lines.OrderBy(line => line.Center.X).ToArray();
            foreach (var line in orderedLines)
            {
                string remaining = ScreenText.Normalize(line.Text);
                foreach (string term in terms)
                {
                    string key = ScreenText.Normalize(term);
                    if (investments ? remaining == key : remaining.Contains(key, StringComparison.Ordinal))
                    {
                        matched.Add(term);
                        remaining = remaining.Replace(key, " ", StringComparison.Ordinal);
                    }
                }
            }

            Console.WriteLine(JsonSerializer.Serialize(new
            {
                engine = engine.RecognizerLanguage.LanguageTag,
                raw = (investments ? orderedLines : screen.Lines).Select(line => line.Text),
                matched = matched.Distinct(StringComparer.Ordinal)
            }));
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }
}

using System.Buffers.Binary;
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
            bool investments = args is [_, _, "investments"];
            var result = args is [_, _, "page"]
                ? PageResult(screen)
                : TermResult(screen, engine.RecognizerLanguage.LanguageTag,
                    LoadTerms(args[1], mergedCatalog, investments), investments);
            Console.WriteLine(JsonSerializer.Serialize(result));
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    public static async Task<int> RunServerAsync(string catalogPath)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            var terms = LoadTerms(catalogPath, mergedCatalog: true, investments: true);
            var engine = WindowsGameScreen.CreateOcr();
            using var input = Console.OpenStandardInput();
            Console.WriteLine(JsonSerializer.Serialize(new { ready = true, protocol = 1 }));

            // A single caller sends one little-endian <BII> header and lossless PNG per request.
            // EOF between requests is normal when the Python parent closes its pipe.
            byte[] header = new byte[9];
            while (await input.ReadAsync(header.AsMemory(0, 1)) != 0)
            {
                await input.ReadExactlyAsync(header.AsMemory(1));
                int mode = header[0];
                uint id = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(1));
                int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(5));
                if (mode is not (1 or 2) || length is < 1 or > 16 * 1024 * 1024)
                {
                    throw new InvalidDataException("OCR 请求的模式或图像大小无效。");
                }

                byte[] png = new byte[length];
                await input.ReadExactlyAsync(png);
                using var stream = new MemoryStream(png, writable: false);
                using var bitmap = new Bitmap(stream);
                var screen = await WindowsGameScreen.RecognizeAsync(engine, bitmap, CancellationToken.None);
                var result = mode == 1
                    ? PageResult(screen)
                    : TermResult(screen, engine.RecognizerLanguage.LanguageTag, terms, investments: true);
                Console.WriteLine(JsonSerializer.Serialize(new { id, result }));
            }
            return 0;
        }
        catch (Exception error)
        {
            try
            {
                Console.WriteLine(JsonSerializer.Serialize(new { error = error.Message }));
            }
            catch (IOException)
            {
                // The caller already disconnected.
            }
            return 1;
        }
    }

    private static object PageResult(ScreenText screen) => new
    {
        lines = screen.Lines.Select(line => new { text = line.Text, y = line.Center.Y })
    };

    private static (string Name, string Key)[] LoadTerms(string path, bool mergedCatalog, bool investments)
    {
        string json = File.ReadAllText(path);
        var catalog = mergedCatalog
            ? JsonSerializer.Deserialize<OpeningCatalog>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?? throw new InvalidDataException("当前筛选词库格式无效。")
            : OpeningCatalog.Parse(json);
        return (investments ? catalog.Investments : catalog.Modifiers)
            .Select(name => (Name: name, Key: ScreenText.Normalize(name)))
            .OrderByDescending(term => term.Key.Length).ToArray();
    }

    private static object TermResult(ScreenText screen, string language, (string Name, string Key)[] terms,
        bool investments)
    {
        var matched = new List<string>();
        var orderedLines = screen.Lines.OrderBy(line => line.Center.X).ToArray();
        foreach (var line in orderedLines)
        {
            string remaining = ScreenText.Normalize(line.Text);
            foreach (var term in terms)
            {
                if (investments ? remaining == term.Key : remaining.Contains(term.Key, StringComparison.Ordinal))
                {
                    matched.Add(term.Name);
                    remaining = remaining.Replace(term.Key, " ", StringComparison.Ordinal);
                }
            }
        }

        return new
        {
            engine = language,
            raw = (investments ? orderedLines : screen.Lines).Select(line => line.Text),
            matched = matched.Distinct(StringComparer.Ordinal)
        };
    }
}

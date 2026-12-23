using System.Drawing;
using System.Reflection;
using System.Text;
using System.Text.Json;
using CurrencyWars.App;
using CurrencyWars.Core;
using Windows.Globalization;
using Windows.Media.Ocr;

if (args.Length is < 2 or > 3 || (args.Length == 3 && args[2] != "investments"))
{
    Console.Error.WriteLine("Usage: OcrProbe <image.png> <terms.zh-CN.json> [investments]");
    return 2;
}

Console.OutputEncoding = Encoding.UTF8;
var catalog = OpeningCatalog.Parse(File.ReadAllText(args[1]));
var engine = OcrEngine.TryCreateFromLanguage(new Language("zh-Hans"))
    ?? OcrEngine.TryCreateFromLanguage(new Language("zh-CN"))
    ?? throw new InvalidOperationException("Windows 简体中文 OCR 不可用。");

// Use the same recognizer as the desktop app without invoking its window or input path.
var recognizer = typeof(MainWindow).Assembly.GetType("CurrencyWars.App.WindowsGameScreen", throwOnError: true)!
    .GetMethod("RecognizeAsync", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new MissingMethodException("WindowsGameScreen", "RecognizeAsync");
using var bitmap = new Bitmap(args[0]);
var screen = await (Task<ScreenText>)recognizer.Invoke(null, [engine, bitmap, CancellationToken.None])!;

var matched = new List<string>();
bool investments = args.Length == 3;
string[] terms = investments ? catalog.Investments : catalog.Modifiers;
var orderedLines = screen.Lines.OrderBy(line => line.Center.X).ToArray();
foreach (var line in orderedLines)
{
    string remaining = ScreenText.Normalize(line.Text);
    foreach (string term in terms.OrderByDescending(term => ScreenText.Normalize(term).Length))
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

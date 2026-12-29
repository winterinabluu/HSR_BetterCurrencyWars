using System.IO;
using System.Text.Json;

namespace CurrencyWars.App;

internal sealed record DiagnosticFolder(string Path, string Label);
internal sealed record DiagnosticEvent(string Label, string? Frame);
internal sealed record DiagnosticRegion(int Left, int Top, int Right, int Bottom, string Label);
internal sealed record DiagnosticOverlay(DiagnosticRegion[] Regions, int[] Point);

internal sealed class DiagnosticSession
{
    internal string[] Frames { get; }
    internal string? PreferredFrame { get; }
    internal List<DiagnosticEvent> Events { get; } = [];
    internal Dictionary<string, DiagnosticOverlay> Overlays { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal string Summary { get; private set; } = "暂无运行结果";

    internal DiagnosticSession(string folder)
    {
        Frames = Directory.EnumerateFiles(folder, "*.png")
            .Select(Path.GetFileName).OfType<string>()
            .Where(name => name is not "page-ocr.png")
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var row in ReadRows(Path.Combine(folder, "events.jsonl")))
        {
            ReadEvent(row);
        }
        // Event order reflects what happened, including a successful recovery
        // after a timeout. Filename order does not, especially after action 99.
        var available = Frames.ToHashSet(StringComparer.Ordinal);
        PreferredFrame = Events.LastOrDefault(item => item.Frame is not null && available.Contains(item.Frame))?.Frame
            ?? (available.Contains("timeout.png") ? "timeout.png" : Frames.FirstOrDefault());

        var result = ReadRows(Path.Combine(folder, "result.json")).FirstOrDefault();
        if (Text(result, "status") is "failed")
        {
            Summary = Text(result, "error") ?? "运行失败";
        }
        else if (Text(result, "status") is "stopped")
        {
            Summary = "运行已停止";
        }
        else if (Text(result, "status") is "ok" && result.TryGetProperty("opening", out var opening))
        {
            Summary = Outcome(opening);
        }

        var stop = ReadRows(Path.Combine(folder, "stop-request.json")).FirstOrDefault();
        if (Text(stop, "source") is "F8")
        {
            Summary = "已通过全局 F8 停止";
        }
    }

    private void ReadEvent(JsonElement row)
    {
        string? action = Field(row, "action");
        string? page = Text(row, "page");
        string? frame = null;
        string? label = null;
        switch (Text(row, "event"))
        {
            case "frame_saved" when Text(row, "file") is { } file:
                DiagnosticRegion[] regions = Array(row, "regions")
                    .Select(region => (Box: Numbers(region, "box"), Label: Text(region, "label") ?? ""))
                    .Where(region => region.Box.Length == 4)
                    .Select(region => new DiagnosticRegion(region.Box[0], region.Box[1], region.Box[2], region.Box[3], region.Label))
                    .ToArray();
                Overlays[file] = new(regions, Numbers(row, "framePoint"));
                return;
            case "input_result":
                label = $"{(Field(row, "accepted") == "true" ? "已提交点击" : "点击失败")} · {MaaOpeningProcess.PageLabel(page)} · 客户区 ({string.Join(", ", Numbers(row, "point"))})";
                frame = ActionFrame(row, page, "before");
                break;
            case "page_confirmed":
                label = $"已确认页面 · {MaaOpeningProcess.PageLabel(page)}";
                frame = ActionFrame(row, page, "after");
                break;
            case "page_timeout":
                label = "等待页面超时 · " + string.Join("、", Array(row, "expected")
                    .Where(value => value.ValueKind == JsonValueKind.String)
                    .Select(value => MaaOpeningProcess.PageLabel(value.GetString())));
                Summary = label;
                frame = Text(row, "file") is { Length: > 0 } filename ? filename : "timeout.png";
                break;
            case "board_exit_retry":
                label = "仍在备战页，补点一次退出";
                break;
            case "run_mode":
                label = $"{Text(row, "screencap")} + {Text(row, "input")}";
                break;
            case "opening_result":
                label = Summary = Outcome(row);
                break;
            case "performance":
                label = MaaOpeningProcess.PerformanceLabel(row);
                break;
        }
        if (label is not null)
        {
            string prefix = action is null or "null" ? "" : $"动作 {action} · ";
            Events.Add(new($"第 {Field(row, "round") ?? "—"} 轮 · {prefix}{label}", frame));
        }
    }

    private static string? ActionFrame(JsonElement row, string? page, string timing) =>
        row.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.Number && action.TryGetInt32(out int number)
            ? $"{number:00}-{page}-{timing}.png" : null;

    private static string Outcome(JsonElement row)
    {
        string page = MaaOpeningProcess.PageLabel(Text(row, "page"));
        return Text(row, "outcome") switch
        {
            "matched" => $"已命中，停在{page}",
            "miss" => "已达到轮数上限并返回首页",
            "unknown" => $"识别不确定，停在{page} · {Text(row, "reason") switch
            {
                "unconfirmed_modifiers" => "敌人词条未读全",
                "unconfirmed_exit_cards" => "结算前未能确认三张投资卡",
                "no_ordinary_card" => "没有可用于结算的普通投资",
                _ => "无法确认识别结果"
            }}",
            _ => "暂无运行结果"
        };
    }

    private static IEnumerable<JsonElement> ReadRows(string path)
    {
        if (!File.Exists(path))
        {
            yield break;
        }
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            JsonElement row;
            try
            {
                using var document = JsonDocument.Parse(line);
                row = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                continue;
            }
            if (row.ValueKind == JsonValueKind.Object)
            {
                yield return row;
            }
        }
    }

    private static string? Text(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Field(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) ? value.GetRawText() : null;

    private static int[] Numbers(JsonElement row, string name) =>
        Array(row, name).Where(number => number.ValueKind == JsonValueKind.Number && number.TryGetInt32(out _))
            .Select(number => number.GetInt32()).ToArray();

    private static IEnumerable<JsonElement> Array(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray() : [];
}

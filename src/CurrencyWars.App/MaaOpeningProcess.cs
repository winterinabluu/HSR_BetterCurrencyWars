using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using CurrencyWars.Core;

namespace CurrencyWars.App;

internal sealed record OpeningUpdate(string Message, int? Round = null, string? Page = null, string? DiagnosticPath = null);

internal static class MaaOpeningProcess
{
    internal static async Task<string> RunAsync(OpeningSettings settings, OpeningCatalog catalog,
        string dataDirectory, string diagnosticsDirectory, Action<OpeningUpdate> report, CancellationToken cancellationToken)
    {
        string appDirectory = AppContext.BaseDirectory;
        string? artifacts = FindDevelopmentArtifacts(appDirectory);
        string python = Path.Combine(dataDirectory, "maa-probe-venv", "Scripts", "python.exe");
        if (!File.Exists(python) && artifacts is not null)
        {
            python = Path.Combine(artifacts, "maa-probe-venv", "Scripts", "python.exe");
        }
        if (!File.Exists(python))
        {
            throw new InvalidOperationException("找不到 MaaFramework Python 环境，请按使用说明安装依赖。");
        }

        string[] required = OpeningSettings.Parse(settings.RequiredModifiers);
        string request = JsonSerializer.Serialize(new
        {
            required,
            excluded = OpeningSettings.Parse(settings.ExcludedModifiers),
            investments = OpeningSettings.Parse(settings.TargetInvestments),
            requireAll = settings.RequireAllModifiers && required.Length > 0,
            background = settings.BackgroundMode,
            rounds = settings.MaxRounds,
            catalog
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var start = new ProcessStartInfo(python)
        {
            WorkingDirectory = appDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in new[]
        {
            "-X", "utf8", Path.Combine(appDirectory, "Maa", "live_smoke.py"), "--wpf",
            "--opening-ocr", Path.Combine(appDirectory, "CurrencyWars.App.exe"),
            "--profile", Path.Combine(appDirectory, "Profiles", "opening.zh-CN.json"),
            "--diagnostics-root", diagnosticsDirectory
        })
        {
            start.ArgumentList.Add(argument);
        }
        if (settings.BackgroundMode)
        {
            start.ArgumentList.Add("--background");
        }
        else if (settings.ForegroundFramePoolEnabled)
        {
            start.ArgumentList.Add("--frame-pool");
        }
        // Keep imports scoped to the packaged script and its Python environment.
        start.Environment.Remove("PYTHONPATH");
        start.Environment.Remove("PYTHONHOME");

        cancellationToken.ThrowIfCancellationRequested();
        string modeLabel = settings.BackgroundMode ? "后台" : "前台";
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"无法启动 MaaFramework {modeLabel}流程。");
        if (!settings.BackgroundMode)
        {
            WindowsGameScreen.Native.AllowSetForegroundWindow(process.Id);
        }
        Stream input = process.StandardInput.BaseStream;
        Task<string> errors = process.StandardError.ReadToEndAsync();
        Task<JsonElement?> output = ReadOutputAsync(process.StandardOutput, report);
        try
        {
            await input.WriteAsync(Encoding.UTF8.GetBytes(request + "\n"), cancellationToken);
            // A failed reader can leave the worker blocked on a full pipe. Enter the
            // normal stop/kill path as soon as either stream faults.
            Task exited = process.WaitForExitAsync(cancellationToken);
            var pending = new List<Task> { exited, output, errors };
            while (pending.Count > 0)
            {
                Task completed = await Task.WhenAny(pending);
                await completed;
                if (completed == exited)
                {
                    break;
                }
                pending.Remove(completed);
            }
        }
        catch (IOException) when (process.HasExited)
        {
            // A worker that fails during import may exit before accepting the request.
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    input.Close();
                }
                catch (IOException)
                {
                    // The worker has already closed its end of the pipe.
                }
                Task stopped = process.WaitForExitAsync();
                if (await Task.WhenAny(stopped, Task.Delay(TimeSpan.FromSeconds(3))) != stopped)
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch (InvalidOperationException) when (process.HasExited)
                    {
                        // The worker exited between the timeout and the kill request.
                    }
                }
                await stopped;
            }
            await Task.WhenAll(output, errors);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (await output is not { } result)
        {
            string error = (await errors).Trim();
            throw new InvalidOperationException(error.Length == 0 ? "MaaFramework 未返回运行结果。" : error);
        }
        string? status = Text(result, "status");
        if (status == "stopped")
        {
            return "已停止。";
        }
        if (status != "ok" || process.ExitCode != 0)
        {
            throw new InvalidOperationException(Text(result, "error") ?? "MaaFramework 运行失败。");
        }

        if (!result.TryGetProperty("opening", out var opening) || opening.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("MaaFramework 未返回有效的开局结果。");
        }
        string page = PageLabel(Text(opening, "page"));
        return Text(opening, "outcome") switch
        {
            "matched" => $"已命中，停在{page}。",
            "unknown" => $"识别结果不确定，已停在{page}。",
            "miss" => "达到尝试轮数上限，已回到货币战争首页。",
            _ => throw new InvalidOperationException("MaaFramework 返回了未知结果。")
        };
    }

    private static async Task<JsonElement?> ReadOutputAsync(StreamReader output, Action<OpeningUpdate> report)
    {
        JsonElement? result = null;
        while (await output.ReadLineAsync() is { } line)
        {
            try
            {
                using var json = JsonDocument.Parse(line);
                var row = json.RootElement;
                if (row.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                int? round = NonnegativeInt(row, "round");
                switch (Text(row, "event"))
                {
                    case "diagnostics" when Text(row, "directory") is { Length: > 0 } path:
                        report(new($"诊断目录 · {path}", DiagnosticPath: path));
                        break;
                    case "run_mode":
                        report(new(Text(row, "mode") == "background"
                            ? $"后台模式（测试版） · {Text(row, "screencap")} + {Text(row, "input")}"
                            : $"前台模式 · {Text(row, "screencap")} + {Text(row, "input")}"));
                        break;
                    case "mouse_idle_wait":
                        report(new("检测到鼠标活动中，等待静止后继续点击。"));
                        break;
                    case "board_exit_retry" when round.HasValue:
                        report(new($"第 {round} 轮 · 仍在备战页，重试打开放弃确认框。"));
                        break;
                    case "initial_confirmation" or "page_confirmed" when round.HasValue && Text(row, "page") is { } confirmed:
                        string page = PageLabel(confirmed);
                        report(new($"已确认 · {page}", round, page));
                        break;
                    case "input_result" when round.HasValue && Text(row, "page") is { } clicked
                        && row.TryGetProperty("accepted", out var accepted)
                        && accepted.ValueKind is JsonValueKind.True or JsonValueKind.False:
                        string clickedPage = PageLabel(clicked);
                        string input = accepted.GetBoolean() ? "已提交点击" : "点击失败";
                        report(new($"{input} · {clickedPage}", round, clickedPage));
                        break;
                    case "modifier_result" when Names(row, "modifiers") is { } modifiers:
                        report(new($"词条 · {modifiers}"));
                        break;
                    case "investment_result" when Names(row, "cards") is { } cards:
                        report(new($"投资 · {cards}"));
                        if (Text(row, "outcome") == "matched" && Names(row, "matched") is { } matched)
                        {
                            report(new($"命中投资 · {matched}"));
                        }
                        break;
                    case "investment_exit_card" when Text(row, "name") is { } name:
                        report(new($"本轮未命中，准备选择普通投资「{name}」后结算。"));
                        break;
                    case "performance" when PerformanceLabel(row) is { } performance:
                        report(new(performance));
                        break;
                    case null when Text(row, "status") is "ok" or "stopped" or "failed":
                        result = row.Clone();
                        break;
                }
            }
            catch (JsonException)
            {
                // Native MaaFramework output can share stdout with the probe's JSON lines.
            }
        }
        return result;
    }

    private static string? FindDevelopmentArtifacts(string appDirectory)
    {
        for (var directory = new DirectoryInfo(appDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "BetterCurrencyWars.sln")))
            {
                return Path.Combine(directory.FullName, "artifacts");
            }
        }
        return null;
    }

    private static string? Text(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Names(JsonElement row, string property) =>
        row.TryGetProperty(property, out var names) && names.ValueKind == JsonValueKind.Array
            && names.EnumerateArray().All(value => value.ValueKind == JsonValueKind.String)
            ? string.Join("、", names.EnumerateArray().Select(value => value.GetString())) : null;

    private static int? NonnegativeInt(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out int number) && number >= 0 ? number : null;

    private static double? Seconds(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out double number) && double.IsFinite(number) && number >= 0 ? number : null;

    internal static string? PerformanceLabel(JsonElement row) =>
        NonnegativeInt(row, "ocrCalls") is { } calls && Seconds(row, "ocrSeconds") is { } ocr
            && Seconds(row, "elapsedSeconds") is { } elapsed && NonnegativeInt(row, "savedFrames") is { } frames
            ? $"总耗时 {elapsed:F2} 秒 · OCR {calls} 次，耗时 {ocr:F2} 秒 · 保存 {frames} 帧" : null;

    internal static string PageLabel(string? page) => page switch
    {
        "home" => "货币战争首页",
        "mode" => "模式选择页",
        "difficulty" => "难度选择页",
        "modifiers" => "词条页",
        "route" => "路线选择页",
        "investment" or "confirm_ready" => "投资页",
        "board" or "board_overlay" => "备战页",
        "abandon" => "放弃确认页",
        "failed" or "details" or "return" => "结算页",
        _ => "当前页面"
    };
}

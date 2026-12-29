using System.Text.Json.Serialization;

namespace CurrencyWars.Core;

public sealed record OpeningSettings
{
    public const int ModifierSlots = 4;

    public string RequiredModifiers { get; init; } = "";
    public string ExcludedModifiers { get; init; } = "";
    public string TargetInvestments { get; init; } = "";
    public bool RequireAllModifiers { get; init; }
    public bool BackgroundMode { get; init; }
    public bool UseForegroundFramePool { get; init; }
    public int MaxRounds { get; init; } = 20;

    [JsonIgnore]
    public bool ForegroundFramePoolEnabled => !BackgroundMode && UseForegroundFramePool;

    [JsonIgnore]
    public bool RequiresModifierCountConfirmation => RequireAllModifiers && Required.Length > ModifierSlots;

    internal string[] Required => Parse(RequiredModifiers);
    internal string[] Excluded => Parse(ExcludedModifiers);
    internal string[] Investments => Parse(TargetInvestments);

    public void Validate()
    {
        if (Required.Length + Excluded.Length + Investments.Length == 0)
        {
            throw new ArgumentException("至少填写一个词条条件或投资环境。");
        }

        if (Required.Select(ScreenText.Normalize).Intersect(Excluded.Select(ScreenText.Normalize)).Any())
        {
            throw new ArgumentException("同一个词条不能同时出现在目标和排除列表。");
        }

        if (MaxRounds is < 1 or > 999)
        {
            throw new ArgumentException("最多尝试轮数请输入 1 到 999。");
        }
    }

    public static string[] Parse(string? text) => (text ?? "")
        .Split(['\r', '\n', ',', '，', '、', ';', '；'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Where(term => ScreenText.Normalize(term).Length != 0)
        .DistinctBy(ScreenText.Normalize)
        .ToArray();
}

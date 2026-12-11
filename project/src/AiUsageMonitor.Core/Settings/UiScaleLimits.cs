using System.Globalization;

namespace AiUsageMonitor.Core.Settings;

/// <summary>
/// 表示倍率（%）の上下限と補正規則。正規化・描画計算・両設定画面のラベル・エラー文・入力検証が
/// すべてここを参照し、範囲を1か所で管理する。
/// </summary>
public static class UiScaleLimits
{
    public const double MinimumPercent = 50;
    public const double MaximumPercent = 200;
    public const double DefaultPercent = 100;

    /// <summary>設定画面のラベル（例：表示倍率（50～200%））。</summary>
    public static string FieldLabel => $"表示倍率（{Format(MinimumPercent)}～{Format(MaximumPercent)}%）";

    /// <summary>範囲外・非数値の入力を保存しないときの理由。</summary>
    public static string ValidationMessage =>
        $"表示倍率は{Format(MinimumPercent)}～{Format(MaximumPercent)}の数値で入力してください。";

    /// <summary>保存できる値か。非有限値と範囲外は保存しない。</summary>
    public static bool IsValid(double percent) =>
        double.IsFinite(percent) && percent >= MinimumPercent && percent <= MaximumPercent;

    /// <summary>非有限値は既定の100％、範囲外は上下限へ補正する。範囲内の小数はそのまま保持する。</summary>
    public static double Normalize(double percent) =>
        double.IsFinite(percent) ? Math.Clamp(percent, MinimumPercent, MaximumPercent) : DefaultPercent;

    private static string Format(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}

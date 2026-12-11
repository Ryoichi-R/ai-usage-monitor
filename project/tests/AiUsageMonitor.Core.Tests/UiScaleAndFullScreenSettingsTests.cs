using System.Text.Json;
using AiUsageMonitor.Core.Settings;

namespace AiUsageMonitor.Core.Tests;

public sealed class UiScaleAndFullScreenSettingsTests
{
    [Fact]
    public void LimitsAreFiftyToTwoHundredAndDescribedFromTheConstants()
    {
        Assert.Equal(50, UiScaleLimits.MinimumPercent);
        Assert.Equal(200, UiScaleLimits.MaximumPercent);
        Assert.Equal(100, UiScaleLimits.DefaultPercent);
        Assert.Equal("表示倍率（50～200%）", UiScaleLimits.FieldLabel);
        Assert.Equal("表示倍率は50～200の数値で入力してください。", UiScaleLimits.ValidationMessage);
    }

    [Theory]
    [InlineData(49, 50)]
    [InlineData(50, 50)]
    [InlineData(50.5, 50.5)]
    [InlineData(62.5, 62.5)]
    [InlineData(74.9, 74.9)]
    [InlineData(200, 200)]
    [InlineData(201, 200)]
    [InlineData(double.NaN, 100)]
    [InlineData(double.PositiveInfinity, 100)]
    [InlineData(double.NegativeInfinity, 100)]
    public void NormalizationAndGeometryShareTheSameBoundaries(double input, double expected)
    {
        Assert.Equal(expected, UiScaleLimits.Normalize(input));
        Assert.Equal(expected, new AppSettings { UiScalePercent = input }.Normalized().UiScalePercent);

        AppearanceGeometry geometry = AppearanceGeometryCalculator.Calculate(280, 100, input, new AppSettings());
        Assert.Equal(280 * expected / 100d, geometry.InformationWidth, 6);
        double maximum = AppearanceGeometryCalculator.CalculateMaximumInformationHeight(1000, 0, input);
        Assert.Equal(1000 / (expected / 100d), maximum, 6);
    }

    [Theory]
    [InlineData(49, false)]
    [InlineData(50, true)]
    [InlineData(74.9, true)]
    [InlineData(200, true)]
    [InlineData(201, false)]
    [InlineData(double.NaN, false)]
    public void ValidationAcceptsOnlyTheInclusiveRange(double input, bool valid) =>
        Assert.Equal(valid, UiScaleLimits.IsValid(input));

    [Fact]
    public async Task LegacySettingsWithoutHideOnFullscreenLoadAsDisabledAndRoundTrip()
    {
        string directory = Path.Combine(Path.GetTempPath(), "AiUsageMonitor.Tests", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "settings.json");
        try
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(path, """{"SchemaVersion":2,"AlwaysOnTop":false,"UiScalePercent":62.5}""");
            using var store = new FileSystemSettingsStore(path);
            AppSettings legacy = await store.LoadAsync();
            Assert.False(legacy.HideOnFullscreen);
            Assert.False(legacy.AlwaysOnTop);
            Assert.Equal(62.5, legacy.UiScalePercent);

            // 「常に手前」とは独立して保存される。
            await store.SaveAsync(legacy with { HideOnFullscreen = true });
            AppSettings reloaded = await store.LoadAsync();
            Assert.True(reloaded.HideOnFullscreen);
            Assert.False(reloaded.AlwaysOnTop);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    // 0.4.8の設定のうち、今回の往復に関係する項目と未知項目の扱いを再現する。
    private sealed record LegacySettings(double UiScalePercent, int RefreshIntervalSeconds)
    {
        [System.Text.Json.Serialization.JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtensionData { get; init; }
    }

    [Theory]
    [InlineData(50.5, 75)]
    [InlineData(74.9, 75)]
    [InlineData(87.5, 87.5)]
    public async Task LegacySchemaRoundTripPreservesUnknownFlagAndAppliesOldScaleLimit(double scale, double expected)
    {
        string directory = Path.Combine(Path.GetTempPath(), "AiUsageMonitor.Tests", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "settings.json");
        try
        {
            Directory.CreateDirectory(directory);
            using var store = new FileSystemSettingsStore(path);
            await store.SaveAsync(new AppSettings { HideOnFullscreen = true, UiScalePercent = scale });
            var legacy = JsonSerializer.Deserialize<LegacySettings>(await File.ReadAllTextAsync(path))!;
            Assert.True(legacy.ExtensionData!["HideOnFullscreen"].GetBoolean());
            Assert.Equal(scale, legacy.UiScalePercent);
            var edited = legacy with
            {
                RefreshIntervalSeconds = 600,
                UiScalePercent = Math.Clamp(legacy.UiScalePercent, 75, 200),
            };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(edited));
            AppSettings final = await store.LoadAsync();
            Assert.True(final.HideOnFullscreen);
            Assert.Equal(expected, final.UiScalePercent);
            Assert.Equal(600, final.RefreshIntervalSeconds);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}

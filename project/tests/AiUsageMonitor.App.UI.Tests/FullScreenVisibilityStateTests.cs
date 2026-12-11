using AiUsageMonitor.App.UI.Hosting;
using AiUsageMonitor.Platform;

namespace AiUsageMonitor.App.UI.Tests;

public sealed class FullScreenVisibilityStateTests
{
    private static readonly FullScreenSessionKey A = new(1, 10, "m1");
    private static readonly FullScreenSessionKey B = new(2, 20, "m1");
    private static readonly FullScreenDetection FullA = FullScreenDetection.FullScreen(A);
    private static readonly FullScreenDetection FullB = FullScreenDetection.FullScreen(B);
    private static readonly FullScreenDetection Normal = FullScreenDetection.NotFullScreen("m1");
    private static readonly FullScreenDetection Unknown = FullScreenDetection.Unknown("m1");

    private static FullScreenVisibilityState Enabled()
    {
        var state = new FullScreenVisibilityState();
        Assert.True(state.SetEnabled(true));
        return state;
    }

    [Fact]
    public void DisabledByDefaultAndIgnoresDetections()
    {
        var state = new FullScreenVisibilityState();
        state.Observe(FullA, periodic: true);
        Assert.False(state.Enabled);
        Assert.False(state.Suppressed);
        Assert.True(state.ShouldBeVisible);
        Assert.Equal("m1", state.LastMonitorId);
    }

    [Fact]
    public void FullScreenStartHidesAndEndRestoresWithoutWaiting()
    {
        FullScreenVisibilityState state = Enabled();
        state.Observe(FullA, periodic: true);
        Assert.True(state.Suppressed);
        Assert.False(state.ShouldBeVisible);
        state.Observe(Normal, periodic: false);
        Assert.False(state.Suppressed);
        Assert.True(state.ShouldBeVisible);
    }

    [Fact]
    public void ManualHideSurvivesFullScreenRoundTrip()
    {
        FullScreenVisibilityState state = Enabled();
        state.RequestHide();
        state.Observe(FullA, periodic: true);
        state.Observe(Normal, periodic: true);
        Assert.False(state.ShouldBeVisible);
    }

    [Fact]
    public void ManualShowDuringSuppressionAllowsOnlyTheCurrentSession()
    {
        FullScreenVisibilityState state = Enabled();
        state.Observe(FullA, periodic: true);
        state.RequestShow();
        Assert.Equal(A, state.ExceptedSession);
        Assert.True(state.ShouldBeVisible);
        state.Observe(FullA, periodic: true);
        Assert.True(state.ShouldBeVisible);

        // AからBへの直接切替でAの例外は破棄され、Bで再び隠れる。
        state.Observe(FullB, periodic: true);
        Assert.Null(state.ExceptedSession);
        Assert.False(state.ShouldBeVisible);
    }

    [Fact]
    public void SameWindowBecomingFullScreenAgainIsANewSession()
    {
        FullScreenVisibilityState state = Enabled();
        state.Observe(FullA, periodic: true);
        state.RequestShow();
        state.Observe(Normal, periodic: true);
        state.Observe(FullA, periodic: true);
        Assert.False(state.ShouldBeVisible);
    }

    [Fact]
    public void HideAfterManualShowDiscardsTheExceptionAndStaysHidden()
    {
        FullScreenVisibilityState state = Enabled();
        state.Observe(FullA, periodic: true);
        state.RequestShow();
        state.RequestHide();
        Assert.Null(state.ExceptedSession);
        state.Observe(Normal, periodic: true);
        Assert.False(state.ShouldBeVisible);
    }

    [Fact]
    public void DisablingReleasesOnlyTheTemporarySuppression()
    {
        FullScreenVisibilityState state = Enabled();
        state.Observe(FullA, periodic: true);
        Assert.True(state.SetEnabled(false));
        Assert.False(state.Suppressed);
        Assert.True(state.ShouldBeVisible);
        Assert.Null(state.ActiveSession);

        FullScreenVisibilityState hidden = Enabled();
        hidden.RequestHide();
        hidden.Observe(FullA, periodic: true);
        hidden.SetEnabled(false);
        Assert.False(hidden.ShouldBeVisible); // 手動非表示は保持する。
    }

    [Fact]
    public void ReEnablingDoesNotRestoreAnOldException()
    {
        FullScreenVisibilityState state = Enabled();
        state.Observe(FullA, periodic: true);
        state.RequestShow();
        state.SetEnabled(false);
        Assert.False(state.SetEnabled(false));
        state.SetEnabled(true);
        Assert.Null(state.ExceptedSession);
        state.Observe(FullA, periodic: false);
        Assert.False(state.ShouldBeVisible);
    }

    [Fact]
    public void PeriodicUnknownReleasesSuppressionOnlyAfterThreeConsecutiveFailures()
    {
        FullScreenVisibilityState state = Enabled();
        state.Observe(FullA, periodic: true);
        state.Observe(Unknown, periodic: true);
        state.Observe(Unknown, periodic: true);
        Assert.True(state.Suppressed);
        Assert.Equal(2, state.ConsecutiveUnknown);
        state.Observe(Unknown, periodic: true);
        Assert.False(state.Suppressed);
        Assert.Equal(0, state.ConsecutiveUnknown);
    }

    [Fact]
    public void AdHocUnknownIsNotCountedAndNormalResultsResetTheCount()
    {
        FullScreenVisibilityState state = Enabled();
        state.Observe(FullA, periodic: true);
        state.Observe(Unknown, periodic: true);
        state.Observe(Unknown, periodic: false);
        state.Observe(Unknown, periodic: false);
        Assert.Equal(1, state.ConsecutiveUnknown);
        state.Observe(FullA, periodic: true); // 成功と失敗の交互発生では解除しない。
        Assert.Equal(0, state.ConsecutiveUnknown);
        state.Observe(Unknown, periodic: true);
        state.Observe(FullA, periodic: true);
        state.Observe(Unknown, periodic: true);
        state.Observe(Unknown, periodic: true);
        Assert.True(state.Suppressed);
    }

    [Fact]
    public void ManualShowWithoutSessionOnlyRecordsTheUsersWish()
    {
        FullScreenVisibilityState state = Enabled();
        state.RequestHide();
        state.RequestShow();
        Assert.True(state.UserWantsVisible);
        Assert.Null(state.ExceptedSession);
    }
}

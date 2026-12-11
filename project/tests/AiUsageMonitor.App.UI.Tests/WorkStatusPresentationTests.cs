using AiUsageMonitor.TestSupport;
using AiUsageMonitor.App.UI.ViewModels;
using AiUsageMonitor.App.UI.Runtime;
using AiUsageMonitor.App.UI.Views;
using AiUsageMonitor.Core.Settings;
using AiUsageMonitor.Core.WorkStatus;
using AiUsageMonitor.WorkStatus;
using Avalonia.Headless.XUnit;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace AiUsageMonitor.App.UI.Tests;

public sealed partial class WorkStatusPresentationTests
{
    [Fact]
    public async Task UnexpectedPollFailureKeepsSnapshotAndRecoversOnNextPoll()
    {
        string root = WorkStatusTestDirectory.Create("work-unexpected");
        try
        {
            var now = DateTimeOffset.UtcNow;
            WorkStatusCollector.WriteEvent(root, new(1, "start", WorkProvider.CodexDesktop, "s", "t", WorkEventKind.Started, now, true));
            bool fail = false;
            var reasons = new List<string>();
            await using var runtime = new WorkStatusRuntime(root, (reason, _) => reasons.Add(reason),
                (_, _) => fail ? throw new InvalidOperationException("unexpected") : new Dictionary<string, DateTimeOffset>());
            WorkStatusViewSnapshot first = await runtime.PollAsync(CancellationToken.None, observeClaude: true);
            Assert.Null(first.Problem);

            fail = true;
            WorkStatusViewSnapshot failed = await runtime.PollAsync(CancellationToken.None, observeClaude: true);
            Assert.NotNull(failed.Problem);
            Assert.Null(runtime.ClaudeBusySince);
            Assert.Equal(WorkSessionState.Running, Assert.Single(failed.Model.Sessions).State);
            Assert.Contains("work-status-poll-unexpected", reasons);

            fail = false;
            WorkStatusViewSnapshot recovered = await runtime.PollAsync(CancellationToken.None, observeClaude: true);
            Assert.Null(recovered.Problem);
            Assert.NotNull(runtime.ClaudeBusySince);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task UnreadableEventKeepsBothProvidersUnknownAndWarnedUntilRemoved()
    {
        string root = WorkStatusTestDirectory.Create("work-read-warning");
        try
        {
            var now = DateTimeOffset.UtcNow;
            foreach (WorkProvider provider in Enum.GetValues<WorkProvider>())
                WorkStatusCollector.WriteEvent(root, new(1, "start-" + provider, provider, "session", "turn", WorkEventKind.Started, now, true));
            await using var runtime = new WorkStatusRuntime(root, (_, _) => { });
            await runtime.PollAsync(TestContext.Current.CancellationToken);
            string path = Path.Combine(root, "events", "damaged.json");
            File.WriteAllText(path, "{");
            var view = new WorkStatusViewModel();
            for (int poll = 0; poll < 2; poll++)
            {
                WorkStatusViewSnapshot snapshot = await runtime.PollAsync(TestContext.Current.CancellationToken);
                view.Update(snapshot.Model, true, true, snapshot.Problem, now, snapshot.UnavailableProviders);
                Assert.All(view.Rows, row => { Assert.True(row.HasDetail); Assert.Equal("—", row.Status); });
            }
            File.Delete(path);
            WorkStatusViewSnapshot recovered = await runtime.PollAsync(TestContext.Current.CancellationToken);
            view.Update(recovered.Model, true, true, recovered.Problem, now, recovered.UnavailableProviders);
            Assert.All(view.Rows, row => { Assert.False(row.HasDetail); Assert.Equal("作業中 1", row.Status); });
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(WorkEventKind.StopCandidate)]
    [InlineData(WorkEventKind.Completed)]
    public async Task ClaudeBusyRecoversFromResponseEndWithoutChangingSavedHookState(WorkEventKind stopKind)
    {
        string root = WorkStatusTestDirectory.Create("work-presentation");
        try
        {
            var now = DateTimeOffset.UtcNow;
            WorkStatusCollector.WriteEvent(root, new(1, "stop", WorkProvider.ClaudeCode, "s", "",
                stopKind, now.AddSeconds(-3), true));
            var busySince = new Dictionary<string, DateTimeOffset>();
            await using var runtime = new WorkStatusRuntime(root, (_, _) => { }, (_, _) => busySince);
            var view = new WorkStatusViewModel();
            WorkStatusRowViewModel row = view.Rows[1];

            async Task Poll()
            {
                var snapshot = await runtime.PollAsync(CancellationToken.None, observeClaude: true);
                view.Update(snapshot.Model, false, true, snapshot.Problem, now, snapshot.UnavailableProviders, runtime.ClaudeBusySince);
            }

            await Poll();
            Assert.Equal("応答終了", row.Status);
            string[] notices = [.. row.NoticeIds];
            Assert.Single(notices);

            busySince["s"] = now.AddSeconds(-2);
            await Poll();
            Assert.Equal("作業中 1", row.Status);
            Assert.Equal(notices, row.NoticeIds);
            Assert.Equal(stopKind.ToString(), Assert.Single(new WorkStatusStore(root).Load().Sessions).State.ToString());

            WorkStatusCollector.WriteEvent(root, new(1, "question", WorkProvider.ClaudeCode, "s", "",
                WorkEventKind.Waiting, now.AddSeconds(-1), true, InputPending: true));
            await Poll();
            Assert.Equal("入力待ち", row.Status);

            WorkStatusCollector.WriteEvent(root, new(1, "new-stop", WorkProvider.ClaudeCode, "s", "",
                WorkEventKind.StopCandidate, now, true));
            await Poll();
            Assert.Equal("応答終了", row.Status);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ExplicitClaudeQuestionKeepsTheNormalInputWaitingTextAfterTwelveHours()
    {
        var now = DateTimeOffset.UtcNow;
        var model = new WorkStatusModel();
        model.Apply(new(1, "claude-question", WorkProvider.ClaudeCode, "synthetic-long-wait", "turn",
            WorkEventKind.Waiting, now, true, InputPending: true));
        var view = new WorkStatusViewModel();
        view.Update(model, true, true, null, now.AddHours(12));
        Assert.Equal("入力待ち", view.Rows[1].Status);
        Assert.False(view.Rows[1].HasDetail);
        model.Apply(new(1, "claude-answer", WorkProvider.ClaudeCode, "synthetic-long-wait", "turn",
            WorkEventKind.Activity, now.AddHours(12), true, InputPending: false));
        view.Update(model, true, true, null, now.AddHours(12));
        Assert.Equal("作業中 1", view.Rows[1].Status);
    }
    [Fact]
    public void PendingCodexQuestionIsWaitingAndExcludedFromWorkingCount()
    {
        var model = new WorkStatusModel();
        var now = DateTimeOffset.UtcNow;
        for (int index = 0; index < 4; index++)
            model.Apply(new(1, "start-" + index, WorkProvider.CodexDesktop, "s" + index, "t", WorkEventKind.Started, now, true));
        model.Apply(new(1, "question", WorkProvider.CodexDesktop, "s0", "t", WorkEventKind.QuestionOpened,
            now.AddSeconds(1), true, QuestionIds: ["0123456789ABCDEF01234567"]));
        var view = new WorkStatusViewModel();
        view.Update(model, true, true, null, now.AddSeconds(2));
        Assert.Equal("作業中 3 / 質問待ち", view.Rows[0].Status);
        model.Apply(new(1, "stop", WorkProvider.CodexDesktop, "s0", "t", WorkEventKind.StopCandidate, now.AddSeconds(3), true));
        view.Update(model, true, true, null, now.AddSeconds(4));
        Assert.Equal("作業中 3", view.Rows[0].Status);
        Assert.Equal("—", view.Rows[1].Status);
    }

    private static readonly string[] SurfaceNames = ["Codex Desktop", "Claude Code"];
    [Fact]
    public void WorkStatusIsIndependentOfUsageAndHasNoRemovedSurfaces()
    {
        var usage = new UsageViewModel { ShowCodex = false, ShowClaude = false };
        var model = new WorkStatusModel();
        usage.WorkStatus.Update(model, true, true, null, DateTimeOffset.UtcNow);
        Assert.True(usage.WorkStatus.IsVisible);
        Assert.Equal(SurfaceNames, usage.WorkStatus.Rows.Select(r => r.Name));
        Assert.All(usage.WorkStatus.Rows, row =>
        {
            Assert.Equal("—", row.Status);
            Assert.False(row.HasDetail);
        });
    }

    [Theory]
    [InlineData(WorkEventKind.Started, "作業中 1")]
    [InlineData(WorkEventKind.Waiting, "権限確認中")]
    [InlineData(WorkEventKind.Completed, "応答終了")]
    [InlineData(WorkEventKind.StopCandidate, "応答終了")]
    [InlineData(WorkEventKind.Failed, "—")]
    [InlineData(WorkEventKind.Interrupted, "—")]
    [InlineData(WorkEventKind.Ended, "—")]
    public void NormalRowsUseCurrentResponseStateWithoutNotificationCounts(WorkEventKind kind, string text)
    {
        var model = new WorkStatusModel();
        model.Apply(new(1, "event", WorkProvider.CodexDesktop, "session", "turn", kind, DateTimeOffset.UtcNow, true));
        var view = new WorkStatusViewModel();
        view.Update(model, true, false, null, DateTimeOffset.UtcNow);
        Assert.Equal(text, view.Rows[0].Status);
        Assert.False(view.Rows[1].IsVisible);
        if (kind == WorkEventKind.StopCandidate) Assert.Equal(WorkSessionState.StopCandidate, Assert.Single(model.Sessions).State);
    }

    [Fact]
    public void ArchivedNoticesStayOutOfNormalStatusAndRemainManageable()
    {
        var now = DateTimeOffset.UtcNow;
        var model = new WorkStatusModel();
        model.Apply(new(1, "interrupted", WorkProvider.CodexDesktop, "s", "t", WorkEventKind.Interrupted, now, true));
        model.Sessions.Add(new(WorkProvider.CodexDesktop, "old", "t", WorkSessionState.Unknown, now, 1));
        var view = new WorkStatusViewModel();
        view.Update(model, true, false, null, now);
        var row = view.Rows[0];
        Assert.Equal("—", row.Status);
        Assert.Equal(2, row.NoticeIds.Count);
        row.AcknowledgeRequested += model.Acknowledge;
        row.AcknowledgeCommand.Execute(null);
        view.Update(model, true, false, null, now);
        Assert.Equal("—", row.Status);
        Assert.False(row.HasNotices);
    }

    [Theory]
    [InlineData(WorkProvider.CodexDesktop, 3)]
    [InlineData(WorkProvider.CodexDesktop, 4)]
    [InlineData(WorkProvider.ClaudeCode, 3)]
    [InlineData(WorkProvider.ClaudeCode, 4)]
    public void OldNoticesDoNotOverrideAnActiveTurnAndAcknowledgementDoesNotChangeLiveStatus(WorkProvider provider, int running)
    {
        var now = DateTimeOffset.UtcNow;
        var model = new WorkStatusModel();
        model.Apply(new(1, "completed", provider, "old", "t", WorkEventKind.Completed, now.AddMinutes(-2), true));
        model.Apply(new(1, "interrupted", provider, "interrupted", "t", WorkEventKind.Interrupted, now.AddMinutes(-1), true));
        for (int i = 0; i < running; i++)
            model.Apply(new(1, "started-" + i, provider, "current-" + i, "t", WorkEventKind.Started, now, true));
        var view = new WorkStatusViewModel();
        view.Update(model, true, true, null, now);
        var row = view.Rows.Single(r => r.Provider == provider);
        Assert.Equal($"作業中 {running}", row.Status);
        Assert.Equal(2, row.NoticeIds.Count);
        model.Acknowledge(row.NoticeIds);
        view.Update(model, true, true, null, now);
        Assert.Equal($"作業中 {running}", row.Status);
    }

    [Fact]
    public void ResponseEndUsesTheLatestSessionAndDoesNotDependOnUnreadNotices()
    {
        var now = DateTimeOffset.UtcNow;
        var model = new WorkStatusModel();
        model.Apply(new(1, "completed", WorkProvider.CodexDesktop, "old", "t", WorkEventKind.Completed, now.AddMinutes(-2), true));
        model.Apply(new(1, "stopped", WorkProvider.CodexDesktop, "current", "t", WorkEventKind.StopCandidate, now, true));
        var view = new WorkStatusViewModel();
        view.Update(model, true, false, null, now);
        Assert.Equal("応答終了", view.Rows[0].Status);
        model.Acknowledge(view.Rows[0].NoticeIds);
        view.Update(model, true, false, null, now);
        Assert.Equal("応答終了", view.Rows[0].Status);
        model.Apply(new(1, "interrupted", WorkProvider.CodexDesktop, "other", "t", WorkEventKind.Interrupted, now.AddSeconds(1), true));
        view.Update(model, true, false, null, now.AddSeconds(1));
        Assert.Equal("—", view.Rows[0].Status);
    }

    [Fact]
    public void ParallelLiveWorkTakesPriorityOverOldResponseEndAndStaleWorkIsNotShownAsRunning()
    {
        var now = DateTimeOffset.UtcNow;
        var model = new WorkStatusModel();
        model.Apply(new(1, "running", WorkProvider.CodexDesktop, "running", "t", WorkEventKind.Started, now, true));
        model.Apply(new(1, "waiting", WorkProvider.CodexDesktop, "waiting", "t", WorkEventKind.Waiting, now, true));
        model.Apply(new(1, "stopped", WorkProvider.CodexDesktop, "stopped", "t", WorkEventKind.StopCandidate, now.AddSeconds(-1), true));
        var view = new WorkStatusViewModel();
        view.Update(model, true, false, null, now);
        Assert.Equal("作業中 1 / 権限確認中", view.Rows[0].Status);
        view.Update(model, true, false, null, now.AddMinutes(11));
        Assert.Equal("—", view.Rows[0].Status);
    }

    [Fact]
    public void NormalRowsHaveNoHookDisclaimerButReadFailuresRemainVisible()
    {
        var now = DateTimeOffset.UtcNow;
        var model = new WorkStatusModel();
        model.Apply(new(1, "started", WorkProvider.CodexDesktop, "s", "t", WorkEventKind.Started, now, true));
        var view = new WorkStatusViewModel();
        view.Update(model, true, true, null, now);
        Assert.All(view.Rows, row => Assert.False(row.HasDetail));
        view.Update(model, true, true, "状態を読み込めません", now);
        Assert.True(view.Rows[0].HasDetail);
        Assert.Equal("状態を読み込めません", view.Rows[0].Detail);
    }

    [AvaloniaFact]
    public void WorkOnlyWidgetAndSettingsCanBeConstructedWithoutStartingCollectors()
    {
        var usage = new UsageViewModel { ShowCodex = false, ShowClaude = false };
        var model = new WorkStatusModel();
        var now = DateTimeOffset.UtcNow;
        model.Apply(new(1, "stopped", WorkProvider.CodexDesktop, "s", "t", WorkEventKind.StopCandidate, now, true));
        usage.WorkStatus.Update(model, true, true, null, now);
        var window = new MainWindow { DataContext = usage };
        window.ApplySettings(new AppSettings { ShowCodexUsage = false, ShowCodexWorkStatus = true, ShowClaudeWorkStatus = true }, reposition: false);
        window.Show();
        try
        {
            Assert.True(window.IsVisible);
            Assert.True(usage.WorkStatus.Rows[0].HasNotices);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "確認済み"));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void VisibleWorkRowsUpdateAfterTheWindowHasOpened()
    {
        var usage = new UsageViewModel { ShowCodex = false, ShowClaude = false };
        var window = new MainWindow { DataContext = usage };
        usage.WorkStatus.Update(new WorkStatusModel(), true, true, null, DateTimeOffset.UtcNow);
        window.Show();
        try
        {
            var model = new WorkStatusModel();
            var now = DateTimeOffset.UtcNow;
            for (int index = 0; index < 3; index++)
                model.Apply(new(1, "start-" + index, WorkProvider.CodexDesktop, "s" + index, "t", WorkEventKind.Started, now, true));
            usage.WorkStatus.Update(model, true, true, null, now);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "作業中 3");
        }
        finally { window.Close(); }
    }
    [Fact]
    public async Task ReleasedStartupLockRecoversAndConsumesQueuedEvent()
    {
        string root = WorkStatusTestDirectory.Create("startup-lock");
        try
        {
            var store = new WorkStatusStore(root);
            store.Save(new WorkStatusModel());
            WorkStatusRuntime runtime;
            using (File.Open(Path.Combine(root, "state.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                runtime = new WorkStatusRuntime(root, (_, _) => { });
                Assert.NotNull(runtime.Current.Problem);
                WorkStatusCollector.WriteEvent(root, new(1, "queued", WorkProvider.CodexDesktop, "s", "t",
                    WorkEventKind.Started, DateTimeOffset.UtcNow, true));
            }
            await using (runtime)
            {
                var recovered = await runtime.PollAsync(CancellationToken.None);
                Assert.Null(recovered.Problem);
                Assert.Equal(WorkSessionState.Running, Assert.Single(recovered.Model.Sessions).State);
                Assert.Single(store.Load().Sessions);
                Assert.Empty(Directory.GetFiles(Path.Combine(root, "events")));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CorruptWorkStateStopsOnlyWorkRuntimeAndRetainsOriginal()
    {
        string parent = Environment.GetEnvironmentVariable("AI_USAGE_MONITOR_TEST_ARTIFACTS_ROOT") ?? AppContext.BaseDirectory;
        string root = Path.Combine(parent, "work-runtime", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "state.json"), "{broken");
        await using var runtime = new WorkStatusRuntime(root, (_, _) => { });
        Assert.NotNull((await runtime.PollAsync(CancellationToken.None)).Problem);
        Assert.Equal("{broken", File.ReadAllText(Path.Combine(root, "state.json")));
    }

    [AvaloniaFact]
    public void ConnectionWindowDoesNotInstallHooksOrStartTheLegacyWidget()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "setup-test", Guid.NewGuid().ToString("N"));
        var window = new WorkStatusSetupWindow(root);
        window.Show();
        try
        {
            Assert.True(window.IsVisible);
            Assert.False(Directory.Exists(root));
        }
        finally { window.Close(); }
    }

    [Fact]
    public async Task RuntimeKeepsUnreadOnFailedAcknowledgement()
    {
        string parent = Environment.GetEnvironmentVariable("AI_USAGE_MONITOR_TEST_ARTIFACTS_ROOT") ?? AppContext.BaseDirectory;
        string root = Path.Combine(parent, "work-runtime", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await using var runtime = new WorkStatusRuntime(root, (_, _) => { });
        WorkStatusCollector.WriteEvent(root, new(1, "test-complete", WorkProvider.CodexDesktop, "session", "turn",
            WorkEventKind.Completed, DateTimeOffset.UtcNow, true));
        var current = await runtime.PollAsync(CancellationToken.None);
        string id = Assert.Single(current.Model.Notices).Id;
        File.Move(Path.Combine(root, "state.json"), Path.Combine(root, "retained-state.json"));
        Directory.CreateDirectory(Path.Combine(root, "state.json"));
        var failed = await runtime.AcknowledgeAsync([id]);
        Assert.NotNull(failed.Problem);
        Assert.Equal(id, Assert.Single(failed.Model.Notices).Id);
        Assert.True(File.Exists(Path.Combine(root, "retained-state.json")));
    }

    [Fact]
    public async Task PollAcknowledgementAndImportPreserveEachOthersChangesAndPublishedViews()
    {
        string root = WorkStatusTestDirectory.Create("work-concurrent-runtime");
        try
        {
            string legacy = Directory.CreateDirectory(Path.Combine(root, "old")).FullName;
            string currentRoot = Path.Combine(root, "new");
            const string text = """{"Version":1,"Sessions":[],"Notices":{"CodexDesktop":[{"Id":"legacy-event","SessionId":"legacy-session","TurnId":"legacy-turn","State":"Completed","At":"2026-11-03T00:00:00Z"}]}}""";
            File.WriteAllText(Path.Combine(legacy, "state.json"), text);
            await using var runtime = new WorkStatusRuntime(currentRoot, (_, _) => { });
            DateTimeOffset now = DateTimeOffset.UtcNow;
            WorkStatusCollector.WriteEvent(currentRoot, new(1, "existing", WorkProvider.CodexDesktop,
                "existing-session", "turn", WorkEventKind.Completed, now, true));
            WorkStatusView original = (await runtime.PollAsync(CancellationToken.None)).Model;
            string id = Assert.Single(original.Notices).Id;

            WorkStatusCollector.WriteEvent(currentRoot, new(1, "arrival", WorkProvider.ClaudeCode,
                "new-session", "turn", WorkEventKind.Completed, now, true));
            Task poll = runtime.PollAsync(CancellationToken.None);
            Task ack = runtime.AcknowledgeAsync([id]);
            Task<bool> import = runtime.ImportLegacyAsync(legacy);
            await Task.WhenAll(poll, ack, import);

            Assert.True(await import);
            Assert.Equal(id, Assert.Single(original.Notices).Id);
            WorkStatusModel saved = new WorkStatusStore(currentRoot).Load();
            Assert.Contains(id, saved.AcknowledgedIds);
            Assert.Equal(2, saved.Notices.Count);
            Assert.Contains(saved.Notices, notice => notice.Provider == WorkProvider.CodexDesktop && notice.State == WorkSessionState.Completed);
            Assert.Contains(saved.Notices, notice => notice.Provider == WorkProvider.ClaudeCode && notice.SessionId == "new-session");
            Assert.Equal(text, File.ReadAllText(Path.Combine(legacy, "state.json")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task MalformedLegacyFieldsDoNotEscapeTheRuntimeOrChangeOriginal()
    {
        string parent = Environment.GetEnvironmentVariable("AI_USAGE_MONITOR_TEST_ARTIFACTS_ROOT") ?? AppContext.BaseDirectory;
        string root = Path.Combine(parent, "bad-import-runtime", Guid.NewGuid().ToString("N"));
        string legacy = Path.Combine(root, "old");
        Directory.CreateDirectory(legacy);
        const string text = """{"Version":1,"Sessions":[],"Notices":{"CodexDesktop":[{"Id":"e","SessionId":"s","TurnId":"t","State":"Completed","At":"not-a-date"}]}}""";
        File.WriteAllText(Path.Combine(legacy, "state.json"), text);
        await using var runtime = new WorkStatusRuntime(Path.Combine(root, "new"), (_, _) => { });
        Assert.False(await runtime.ImportLegacyAsync(legacy));
        Assert.Empty(runtime.Current.Model.Notices);
        Assert.Equal(text, File.ReadAllText(Path.Combine(legacy, "state.json")));
    }
}

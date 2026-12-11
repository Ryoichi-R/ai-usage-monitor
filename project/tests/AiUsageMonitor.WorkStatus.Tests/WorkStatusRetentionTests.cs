using AiUsageMonitor.Core.WorkStatus;
using AiUsageMonitor.WorkStatus;

namespace AiUsageMonitor.WorkStatus.Tests;

public sealed class WorkStatusRetentionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Old = Now - WorkStatusModel.Retention - TimeSpan.FromDays(1);
    private static readonly DateTimeOffset Recent = Now - TimeSpan.FromDays(1);
    private static readonly string Question = new('a', 24);

    private static WorkStatusEvent Event(WorkEventKind kind, DateTimeOffset at, string session,
        WorkProvider provider = WorkProvider.CodexDesktop, string[]? questions = null, bool? inputPending = null) =>
        new(1, Guid.NewGuid().ToString("N"), provider, session, "t", kind, at, true, at.UtcTicks,
            QuestionIds: questions, InputPending: inputPending);

    private static string Fixture()
    {
        string parent = Environment.GetEnvironmentVariable("AI_USAGE_MONITOR_TEST_ARTIFACTS_ROOT") ?? AppContext.BaseDirectory;
        string path = Path.Combine(parent, "work-status-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void DelayedStartReplaysOnlyItsOwnStopEvenAcrossRestart()
    {
        string root = Fixture();
        try
        {
            var store = new WorkStatusStore(root);
            var collector = new WorkStatusCollector(store);
            var started = Event(WorkEventKind.Started, Now.AddSeconds(-6), "session") with { TurnId = "next", ModelRequest = true };
            var stopped = Event(WorkEventKind.StopCandidate, Now.AddSeconds(-4), "session") with { TurnId = "next" };
            WorkStatusCollector.WriteEvent(root, Event(WorkEventKind.Started, Now.AddSeconds(-15), "session"));
            WorkStatusCollector.WriteEvent(root, Event(WorkEventKind.StopCandidate, Now.AddSeconds(-12), "session"));
            WorkStatusCollector.WriteEvent(root, stopped);
            collector.PollView(Now);
            Assert.Single(store.Load().DeferredCodexStops);

            WorkStatusCollector.WriteEvent(root, started);
            var restarted = new WorkStatusCollector(store);
            restarted.PollView(Now.AddSeconds(2));
            var saved = store.Load();
            Assert.Empty(saved.DeferredCodexStops);
            var session = Assert.Single(saved.Sessions);
            Assert.Equal("next", session.TurnId);
            Assert.Equal(WorkSessionState.StopCandidate, session.State);
            Assert.Equal(stopped.At, session.LastResponseEndedAt);
            Assert.Equal("next", Assert.Single(saved.Notices).TurnId);
            Assert.Equal(0, saved.Summarize(WorkProvider.CodexDesktop, Now, true).Running);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void UnmatchedStopsCannotEndOtherTurnsOrAccumulateIndefinitely()
    {
        var model = new WorkStatusModel();
        model.Apply(Event(WorkEventKind.Started, Now.AddMinutes(-2), "s"));
        for (int i = 0; i <= WorkStatusModel.MaxDeferredStops; i++)
            model.Apply(Event(WorkEventKind.StopCandidate, Now.AddSeconds(-5), "s") with { TurnId = $"other-{i}" });
        Assert.Equal(WorkStatusModel.MaxDeferredStops, model.DeferredCodexStops.Count);
        model.Apply(Event(WorkEventKind.Started, Now.AddSeconds(-10), "s") with { TurnId = "active" });
        Assert.Equal(WorkSessionState.Running, Assert.Single(model.Sessions).State);
        Assert.Empty(model.Notices);
        var later = Now + WorkStatusModel.Retention;
        Assert.True(model.HasExpiredRecords(later));
        model.PruneExpired(later);
        Assert.Empty(model.DeferredCodexStops);
    }

    [Fact]
    public void PruneRemovesExpiredSessionsWithTheirNoticesAndAcknowledgements()
    {
        var model = new WorkStatusModel();
        Assert.True(model.Apply(Event(WorkEventKind.QuestionOpened, Old.AddMinutes(-2), "old", questions: [Question])));
        Assert.True(model.Apply(Event(WorkEventKind.QuestionAnswered, Old.AddMinutes(-1), "old", questions: [Question])));
        Assert.True(model.Apply(Event(WorkEventKind.Completed, Old, "old")));
        Assert.True(model.Apply(Event(WorkEventKind.Started, Old, "stale", WorkProvider.ClaudeCode)));
        model.Acknowledge(model.Summarize(WorkProvider.CodexDesktop, Now, true).Notices.Select(n => n.Id)
            .Concat(model.Summarize(WorkProvider.ClaudeCode, Now, true).Notices.Select(n => n.Id)).ToArray());
        string legacy = "legacy:" + new string('b', 24);
        model.AcknowledgedIds.Add(legacy);
        Assert.True(model.Apply(Event(WorkEventKind.Completed, Recent, "recent")));
        Assert.Equal(3, model.AcknowledgedIds.Count);
        Assert.Single(model.AnsweredQuestionIds);

        Assert.True(model.HasExpiredRecords(Now));
        Assert.True(model.PruneExpired(Now));

        Assert.Equal("recent", Assert.Single(model.Sessions).SessionId);
        Assert.Equal("recent", Assert.Single(model.Notices).SessionId);
        Assert.Equal(legacy, Assert.Single(model.AcknowledgedIds));
        Assert.Empty(model.AnsweredQuestionIds);
        Assert.False(model.HasExpiredRecords(Now));
        Assert.False(model.PruneExpired(Now));
    }

    [Fact]
    public void PruneKeepsOpenInputWaitsPastRetention()
    {
        var model = new WorkStatusModel();
        Assert.True(model.Apply(Event(WorkEventKind.Waiting, Old, "claude", WorkProvider.ClaudeCode, inputPending: true)));
        Assert.True(model.Apply(Event(WorkEventKind.Started, Old.AddMinutes(-1), "codex")));
        Assert.True(model.Apply(Event(WorkEventKind.QuestionOpened, Old, "codex", questions: [Question])));

        Assert.False(model.HasExpiredRecords(Now));
        Assert.False(model.PruneExpired(Now));

        Assert.Equal(2, model.Sessions.Count);
        Assert.Single(model.PendingQuestions);
        Assert.Equal(1, model.Summarize(WorkProvider.CodexDesktop, Now, true).QuestionWaiting);
        Assert.Equal(1, model.Summarize(WorkProvider.ClaudeCode, Now, true).Waiting);
    }

    [Fact]
    public void PruneRemovesClosedQuestionRecordsOfExpiredCodexSessions()
    {
        var model = new WorkStatusModel();
        Assert.True(model.Apply(Event(WorkEventKind.Started, Old.AddMinutes(-2), "codex")));
        Assert.True(model.Apply(Event(WorkEventKind.QuestionOpened, Old.AddMinutes(-1), "codex", questions: [Question])));
        // The response ended after the card opened, so the card no longer counts as waiting.
        Assert.True(model.Apply(Event(WorkEventKind.Interrupted, Old, "codex")));
        Assert.Single(model.PendingQuestions);

        Assert.True(model.PruneExpired(Now));

        Assert.Empty(model.Sessions);
        Assert.Empty(model.PendingQuestions);
    }

    [Fact]
    public void RestartDropsOldBatchIdsButDoesNotReplayFilesLeftByCrash()
    {
        string root = Fixture();
        try
        {
            var store = new WorkStatusStore(root);
            for (int run = 0; run < 3; run++)
            {
                var started = Event(WorkEventKind.Started, Recent.AddMinutes(run), "current");
                WorkStatusCollector.WriteEvent(root, started);
                new WorkStatusCollector(store).PollView(Now);
                Assert.Equal(started.Id, Assert.Single(store.Load().ProcessedIds));
            }

            var saved = store.Load();
            // Simulate a crash after committing the state but before removing the event file.
            var replay = Event(WorkEventKind.Completed, Recent.AddMinutes(10), "other");
            saved.ProcessedIds.Add(replay.Id);
            store.Save(saved);
            WorkStatusCollector.WriteEvent(root, replay);
            var restarted = new WorkStatusCollector(store);
            Assert.Equal("current", Assert.Single(restarted.PollView(Now).Model.Sessions).SessionId);
            Assert.Empty(restarted.Current.Model.ProcessedIds);
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "events")));
            new WorkStatusCollector(store).PollView(Now);
            Assert.Empty(store.Load().ProcessedIds);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void PollPrunesSavedSnapshotAndConsumesExpiredEventsWithoutApplying()
    {
        string root = Fixture();
        try
        {
            var collector = new WorkStatusCollector(new(root));
            WorkStatusCollector.WriteEvent(root, Event(WorkEventKind.Completed, Old, "old"));
            Assert.Single(collector.PollView(Old.AddMinutes(1)).Model.Sessions);

            WorkStatusViewSnapshot pruned = collector.PollView(Now);
            Assert.Empty(pruned.Model.Sessions);
            Assert.Empty(pruned.Model.Notices);
            WorkStatusModel saved = new WorkStatusStore(root).Load();
            Assert.Empty(saved.Sessions);
            Assert.Empty(saved.Notices);

            // A late event older than the retention must not reopen a question wait.
            WorkStatusCollector.WriteEvent(root, Event(WorkEventKind.QuestionOpened, Old, "late", questions: [Question]));
            WorkStatusViewSnapshot late = collector.PollView(Now);
            Assert.Null(late.Problem);
            Assert.Empty(late.Model.Sessions);
            Assert.Empty(new WorkStatusStore(root).Load().PendingQuestions);
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "events")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}

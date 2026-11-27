using System.Text.Json;
using System.Text.Json.Nodes;
using AiUsageMonitor.Core.WorkStatus;

namespace AiUsageMonitor.WorkStatus.Tests;

public sealed class ClaudeLongWaitingTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 7, 0, 0, TimeSpan.Zero);

    private static WorkStatusEvent Hook(string name, int seconds, string tool = "AskUserQuestion", string turn = "turn")
    {
        using var input = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            hook_event_name = name,
            session_id = "synthetic-long-question",
            turn_id = turn,
            tool_name = tool,
            tool_input = "PRIVATE_QUESTION",
            tool_response = "PRIVATE_ANSWER",
        }));
        return HookNormalizer.Normalize(input.RootElement, WorkProvider.ClaudeCode, true, Now.AddSeconds(seconds))!;
    }

    private static WorkStatusModel Waiting()
    {
        var model = new WorkStatusModel();
        model.Apply(Hook("UserPromptSubmit", 0));
        model.Apply(Hook("PreToolUse", 1));
        return model;
    }

    [Fact]
    public void ExplicitQuestionRemainsWaitingAfterTwelveHours()
    {
        var model = Waiting();
        var summary = model.Summarize(WorkProvider.ClaudeCode, Now.AddHours(12), true);
        Assert.Equal(1, summary.Waiting);
        Assert.Equal(0, summary.Unknown);
        Assert.Equal(0, summary.Running);
        Assert.Empty(summary.Notices);
        Assert.Equal(0, model.Summarize(WorkProvider.ClaudeCode, Now.AddHours(12), false).Waiting);
    }

    [Fact]
    public void PendingQuestionSurvivesPersistenceAndUnrelatedToolActivity()
    {
        var model = Waiting();
        model.Apply(Hook("PreToolUse", 600, "Bash"));
        model.Apply(Hook("PostToolUse", 601, "Bash"));
        model.Apply(Hook("PermissionRequest", 602));
        model = WorkStatusStore.Copy(model);
        Assert.Equal(1, model.Summarize(WorkProvider.ClaudeCode, Now.AddHours(12), true).Waiting);
        string saved = JsonSerializer.Serialize(model, WorkStatusStore.JsonOptions);
        Assert.DoesNotContain("PRIVATE_", saved);
    }

    [Theory]
    [InlineData("PostToolUse")]
    [InlineData("PostToolUseFailure")]
    public void ExactQuestionOutcomeReleasesTheLongWait(string outcome)
    {
        var model = Waiting();
        model.Apply(Hook(outcome, 720));
        var summary = model.Summarize(WorkProvider.ClaudeCode, Now.AddMinutes(13), true);
        Assert.Equal(0, summary.Waiting);
        Assert.Equal(1, summary.Running);
        Assert.Equal(0, summary.Candidates);
    }

    [Theory]
    [InlineData("Stop")]
    [InlineData("StopFailure")]
    [InlineData("SessionEnd")]
    [InlineData("UserPromptSubmit")]
    public void ExplicitTerminalOrNewPromptClosesThePendingQuestion(string hook)
    {
        var model = Waiting();
        model.Apply(Hook(hook, 720));
        Assert.Equal(0, model.Summarize(WorkProvider.ClaudeCode, Now.AddMinutes(13), true).Waiting);
    }

    [Fact]
    public void AnOldTurnOutcomeCannotResolveANewerQuestion()
    {
        var model = Waiting();
        model.Apply(Hook("UserPromptSubmit", 10, turn: "new-turn"));
        model.Apply(Hook("PreToolUse", 11, turn: "new-turn"));
        model.Apply(Hook("PostToolUse", 720));
        Assert.Equal(1, model.Summarize(WorkProvider.ClaudeCode, Now.AddHours(12), true).Waiting);
    }

    [Theory]
    [InlineData("PermissionRequest")]
    [InlineData("UserPromptSubmit")]
    public void OtherWaitsAndRunningKeepTheExistingFreshnessLimit(string hook)
    {
        var model = new WorkStatusModel();
        model.Apply(Hook(hook, 0));
        var summary = model.Summarize(WorkProvider.ClaudeCode, Now.AddMinutes(11), true);
        Assert.Equal(0, summary.Waiting);
        Assert.Equal(0, summary.Running);
        Assert.Equal(1, summary.Unknown);
    }

    [Fact]
    public void OlderSnapshotWithoutOptionalMarkerStillLoadsWithOriginalExpiry()
    {
        var node = JsonNode.Parse(JsonSerializer.Serialize(Waiting(), WorkStatusStore.JsonOptions))!;
        node["Sessions"]![0]!.AsObject().Remove("InputPending");
        var old = node.Deserialize<WorkStatusModel>(WorkStatusStore.JsonOptions)!;
        var copied = WorkStatusStore.Copy(old);
        Assert.Equal(0, copied.Summarize(WorkProvider.ClaudeCode, Now.AddMinutes(11), true).Waiting);
        Assert.Equal(1, copied.Summarize(WorkProvider.ClaudeCode, Now.AddMinutes(11), true).Unknown);
    }
    [Theory]
    [InlineData(WorkProvider.CodexDesktop, WorkEventKind.Waiting, true)]
    [InlineData(WorkProvider.ClaudeCode, WorkEventKind.Activity, true)]
    [InlineData(WorkProvider.ClaudeCode, WorkEventKind.Waiting, false)]
    public void InputMarkerCannotBeUsedOnAnUnrelatedProviderOrEvent(WorkProvider provider, WorkEventKind kind, bool pending)
    {
        WorkStatusEvent value = Hook("PreToolUse", 0) with { Provider = provider, Kind = kind, InputPending = pending };
        Assert.False(WorkStatusModel.Valid(value));
        Assert.False(new WorkStatusModel().Apply(value));
    }

    [Fact]
    public void ExplicitFalseOutcomeSurvivesEventSerializationAndClearsTheMarker()
    {
        WorkStatusEvent outcome = Hook("PostToolUse", 720);
        string json = JsonSerializer.Serialize(outcome, WorkStatusStore.JsonOptions);
        Assert.Contains("\"InputPending\": false", json);
        outcome = JsonSerializer.Deserialize<WorkStatusEvent>(json, WorkStatusStore.JsonOptions)!;
        var model = Waiting();
        model.Apply(outcome);
        Assert.False(Assert.Single(WorkStatusStore.Copy(model).Sessions).InputPending);
    }

    [Fact]
    public void StoreRejectsAMarkerAttachedToAnInvalidSessionState()
    {
        string parent = Environment.GetEnvironmentVariable("AI_USAGE_MONITOR_TEST_ARTIFACTS_ROOT") ?? AppContext.BaseDirectory;
        var store = new WorkStatusStore(Path.Combine(parent, "long-wait-validation", Guid.NewGuid().ToString("N")));
        var model = Waiting();
        model.Sessions[0] = model.Sessions[0] with { State = WorkSessionState.Running };
        Assert.Throws<IOException>(() => store.Save(model));
        Assert.False(Directory.Exists(store.Root));
    }

    private static string QuestionSession => HookNormalizer.Digest("synthetic-long-question");

    [Fact]
    public void IdleReportedAfterTheQuestionClosesTheWaitAsInterrupted()
    {
        // The user interrupted the turn with the card open: Claude Code runs no hook, only its session status turns idle.
        var model = Waiting();
        string[] hookIds = [.. model.ProcessedIds];
        Assert.True(model.RetireAbandonedClaudeQuestions(
            new Dictionary<string, DateTimeOffset> { [QuestionSession] = Now.AddMinutes(15) }, Now.AddMinutes(16)));

        WorkSession session = Assert.Single(model.Sessions);
        Assert.Equal(WorkSessionState.Interrupted, session.State);
        Assert.False(session.InputPending);
        Assert.Equal(HookNormalizer.Digest("turn"), session.TurnId);
        Assert.Equal(hookIds.Order(), model.ProcessedIds.Order());
        var summary = model.Summarize(WorkProvider.ClaudeCode, Now.AddHours(7), true);
        Assert.Equal(0, summary.Waiting);
        Assert.Equal(0, summary.Running);
        Assert.Equal(0, summary.Unknown);
        Assert.Equal(1, summary.Interrupted);
        Assert.False(model.RetireAbandonedClaudeQuestions(
            new Dictionary<string, DateTimeOffset> { [QuestionSession] = Now.AddMinutes(20) }, Now.AddMinutes(21)));

        model.Apply(Hook("UserPromptSubmit", 1800, turn: "next"));
        Assert.Equal(1, model.Summarize(WorkProvider.ClaudeCode, Now.AddMinutes(31), true).Running);
    }

    [Theory]
    [InlineData(-60, 120)]
    [InlineData(1, 0)]
    [InlineData(600, 480)]
    public void IdleReportedBeforeTheQuestionOrFromTheFutureKeepsTheWait(int idleSeconds, int nowSeconds)
    {
        var model = Waiting();
        Assert.False(model.RetireAbandonedClaudeQuestions(
            new Dictionary<string, DateTimeOffset> { [QuestionSession] = Now.AddSeconds(idleSeconds) }, Now.AddSeconds(nowSeconds)));
        Assert.Equal(1, model.Summarize(WorkProvider.ClaudeCode, Now.AddHours(12), true).Waiting);
    }

    [Fact]
    public void IdleDoesNotCloseAPermissionWaitOrAnotherSession()
    {
        var model = new WorkStatusModel();
        model.Apply(Hook("UserPromptSubmit", 0));
        model.Apply(Hook("PermissionRequest", 1));
        var question = Waiting();
        var idle = new Dictionary<string, DateTimeOffset>
        {
            [QuestionSession] = Now.AddMinutes(1),
        };
        Assert.False(model.RetireAbandonedClaudeQuestions(idle, Now.AddMinutes(2)));
        Assert.Equal(WorkSessionState.Waiting, Assert.Single(model.Sessions).State);
        Assert.False(question.RetireAbandonedClaudeQuestions(
            new Dictionary<string, DateTimeOffset> { [HookNormalizer.Digest("other")] = Now.AddMinutes(1) }, Now.AddMinutes(2)));
        Assert.Equal(1, question.Summarize(WorkProvider.ClaudeCode, Now.AddHours(1), true).Waiting);
    }

    [Fact]
    public void CollectorPersistsTheInterruptionAndReadsStatusOnlyWhileAQuestionIsOpen()
    {
        string parent = Environment.GetEnvironmentVariable("AI_USAGE_MONITOR_TEST_ARTIFACTS_ROOT") ?? AppContext.BaseDirectory;
        string root = Path.Combine(parent, "long-wait-abandoned", Guid.NewGuid().ToString("N"));
        var collector = new WorkStatusCollector(new(root));
        int reads = 0;
        IReadOnlyDictionary<string, DateTimeOffset> Read(IReadOnlyList<WorkSession> sessions)
        {
            reads++;
            Assert.Contains(sessions, WorkStatusModel.IsClaudeQuestionWait);
            return new Dictionary<string, DateTimeOffset> { [QuestionSession] = Now.AddMinutes(15) };
        }

        collector.PollView(Now, Read);
        Assert.Equal(0, reads);
        WorkStatusCollector.WriteEvent(root, Hook("UserPromptSubmit", 0));
        WorkStatusCollector.WriteEvent(root, Hook("PreToolUse", 1));
        var view = collector.PollView(Now.AddMinutes(16), Read);
        Assert.Equal(1, reads);
        Assert.Equal(0, view.Model.Summarize(WorkProvider.ClaudeCode, Now.AddMinutes(16), true).Waiting);

        collector.PollView(Now.AddMinutes(17), Read);
        Assert.Equal(1, reads);
        var restarted = new WorkStatusCollector(new(root)).Current.Model;
        Assert.Equal(WorkSessionState.Interrupted, Assert.Single(restarted.Sessions).State);
    }
}
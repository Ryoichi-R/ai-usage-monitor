using System.Text.Json;
using AiUsageMonitor.Core.WorkStatus;
using AiUsageMonitor.WorkStatus;

namespace AiUsageMonitor.WorkStatus.Tests;

public sealed class WorkQuestionTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);

    private static WorkStatusEvent? Hook(string hook, int tick, string tool = "request_user_input_async",
        string call = "call-test", int count = 1, string prompt = "", bool accepted = true, string turn = "t")
    {
        using var input = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            session_id = "s",
            turn_id = turn,
            hook_event_name = hook,
            tool_name = tool,
            tool_use_id = call,
            tool_input = new { questions = Enumerable.Range(0, count).Select(_ => new { title = "PRIVATE_QUESTION" }) },
            tool_response = new { accepted, answer = "PRIVATE_ANSWER" },
            prompt,
        }));
        return HookNormalizer.Normalize(input.RootElement, WorkProvider.CodexDesktop, true, Now.AddSeconds(tick));
    }

    private static string Reply(string call = "call-test", int index = 0) =>
        "<send_user_message_question_reply>\n" + JsonSerializer.Serialize(new[] {
            new { questionItemId = JsonSerializer.Serialize(new object[] { "request_user_input_async", call, index }),
                question = "PRIVATE_QUESTION", answer = "PRIVATE_ANSWER" } }) + "\n</send_user_message_question_reply>";

    [Fact]
    public void SessionEndRejectsDelayedQuestionsAfterReloadAndKeepsNewerCards()
    {
        var model = new WorkStatusModel();
        model.Apply(Hook("UserPromptSubmit", 0)!);
        model.Apply(Hook("SessionEnd", 3)!);
        model = WorkStatusStore.Copy(model);
        model.Apply(Hook("PostToolUse", 2)!);
        model.Apply(Hook("PreToolUse", 1)!);
        Assert.Equal(WorkSessionState.Idle, Assert.Single(model.Sessions).State);
        Assert.Equal(0, model.Summarize(WorkProvider.CodexDesktop, Now.AddMinutes(11), true).QuestionWaiting);
        Assert.Empty(model.EarlyConfirmations);
        Assert.Empty(model.PendingQuestions);

        var newer = Hook("PreToolUse", 7, call: "new")!;
        model.Apply(newer);
        model.Apply(Hook("PreToolUse", 5, call: "ended")!);
        model.Apply(Hook("SessionEnd", 5)!);
        Assert.Equal(Assert.Single(newer.QuestionIds!), Assert.Single(model.PendingQuestions).Id);
        Assert.Equal(1, model.Summarize(WorkProvider.CodexDesktop, Now.AddMinutes(11), true).QuestionWaiting);
    }

    [Fact]
    public void EarlyShownSurvivesRestartUntilEachAnswer()
    {
        string root = Directory.CreateDirectory(Path.Combine(Environment.GetEnvironmentVariable("AI_USAGE_MONITOR_TEST_ARTIFACTS_ROOT") ?? AppContext.BaseDirectory, "early-shown-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var store = new WorkStatusStore(root);
            var model = new WorkStatusModel();
            model.Apply(Hook("PostToolUse", 2, count: 2)!);
            store.Save(model);
            model = store.Load();
            Assert.Empty(model.PendingQuestions);
            model.Apply(Hook("PreToolUse", 1, count: 2)!);
            model.Apply(Hook("PreModelRequest", 3)!);
            model.Apply(Hook("Stop", 4)!);
            Assert.Equal(2, model.PendingQuestions.Count);
            Assert.All(model.PendingQuestions, q => Assert.False(q.Unconfirmed));
            model.Apply(Hook("UserPromptSubmit", 5, prompt: Reply())!);
            Assert.Single(model.PendingQuestions);
            model.Apply(Hook("UserPromptSubmit", 6, prompt: Reply(index: 1))!);
            Assert.Empty(model.PendingQuestions);
            Assert.Empty(model.EarlyConfirmations);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void EarlyShownIsBoundedAndExpiresDuringIdlePoll()
    {
        var model = new WorkStatusModel();
        for (int i = 0; i <= WorkStatusModel.MaxEarlyConfirmations; i++)
            model.Apply(Hook("PostToolUse", i, call: $"call-{i}")!);
        Assert.Equal(WorkStatusModel.MaxEarlyConfirmations, model.EarlyConfirmations.Count);
        Assert.DoesNotContain(model.EarlyConfirmations, q => q.At == Now);
        string root = Directory.CreateDirectory(Path.Combine(Environment.GetEnvironmentVariable("AI_USAGE_MONITOR_TEST_ARTIFACTS_ROOT") ?? AppContext.BaseDirectory, "early-expiry-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var store = new WorkStatusStore(root);
            store.Save(model);
            new WorkStatusCollector(store).Poll(Now.AddDays(2));
            Assert.Empty(store.Load().EarlyConfirmations);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void EarlyConfirmationIsOptionalInVersionOneAndInvalidIdsAreRejected()
    {
        string root = Directory.CreateDirectory(Path.Combine(Environment.GetEnvironmentVariable("AI_USAGE_MONITOR_TEST_ARTIFACTS_ROOT") ?? AppContext.BaseDirectory, "early-schema-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var store = new WorkStatusStore(root);
            string path = Path.Combine(root, "state.json");
            File.WriteAllText(path, """{"Version":1,"Sessions":[],"Notices":[],"ProcessedIds":[],"AcknowledgedIds":[],"Imports":[]}""");
            var model = store.Load();
            Assert.Empty(model.EarlyConfirmations);
            model.EarlyConfirmations.Add(new("s", "invalid", Now));
            Assert.Throws<IOException>(() => store.Save(model));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("request_user_input_async")]
    [InlineData("functions.request_user_input_async")]
    public void AsynchronousAcceptanceDoesNotResolveTheQuestion(string tool)
    {
        var opened = Hook("PreToolUse", 0, tool)!;
        Assert.Equal(WorkEventKind.QuestionOpened, opened.Kind);
        Assert.Single(opened.QuestionIds!);
        var shown = Hook("PostToolUse", 1, tool)!;
        Assert.Equal(WorkEventKind.QuestionShown, shown.Kind);
        Assert.Equal(opened.QuestionIds, shown.QuestionIds);
        var model = new WorkStatusModel();
        model.Apply(opened);
        model.Apply(shown);
        Assert.False(Assert.Single(model.PendingQuestions).Unconfirmed);
        string serialized = JsonSerializer.Serialize(opened) + JsonSerializer.Serialize(shown);
        Assert.DoesNotContain("PRIVATE_", serialized);
        Assert.DoesNotContain("call-test", serialized);
        Assert.DoesNotContain("request_user_input", serialized);
    }

    [Fact]
    public void StoppedQuestionKeepsAnswerCorrelationWithoutReportingAWait()
    {
        var model = new WorkStatusModel();
        model.Apply(Hook("UserPromptSubmit", 0)!);
        model.Apply(Hook("PreToolUse", 1)!);
        model.Apply(Hook("PostToolUse", 2)!);
        model.Apply(Hook("PreToolUse", 2, tool: "exec_command")!);
        model.Apply(Hook("PreModelRequest", 3)!);
        Assert.Equal(1, model.Summarize(WorkProvider.CodexDesktop, Now.AddHours(1), true).Waiting);
        model.Apply(Hook("Stop", 4)!);
        Assert.Equal(0, model.Summarize(WorkProvider.CodexDesktop, Now.AddHours(1), true).Waiting);
        Assert.Equal(0, model.Summarize(WorkProvider.CodexDesktop, Now.AddSeconds(4), true).Running);
        model.Apply(Hook("UserPromptSubmit", 5, prompt: Reply("different"), turn: "newer")!);
        Assert.Single(model.PendingQuestions);
        model.Apply(Hook("UserPromptSubmit", 6, prompt: Reply(), turn: "answered")!);
        Assert.Empty(model.PendingQuestions);
        Assert.Equal(1, model.Summarize(WorkProvider.CodexDesktop, Now.AddSeconds(6), true).Running);
    }

    [Fact]
    public void OrdinaryMessageClearsEarlierCardsOnlyInTheSameChat()
    {
        var model = new WorkStatusModel();
        model.Apply(Hook("PreToolUse", 0, count: 2)!);
        model.Apply(Hook("Stop", 1)!);
        model.Apply(Hook("PreToolUse", 2)! with { SessionId = "other" });
        WorkStatusEvent message = Hook("UserPromptSubmit", 3, prompt: "PRIVATE_ORDINARY_ANSWER", turn: "new")!;
        Assert.True(message.OrdinaryPrompt);
        Assert.Null(message.QuestionIds);
        Assert.DoesNotContain("PRIVATE_", JsonSerializer.Serialize(message));
        model.Apply(message);
        Assert.Equal("other", Assert.Single(model.PendingQuestions).SessionId);
        Assert.Equal(1, model.Summarize(WorkProvider.CodexDesktop, Now.AddSeconds(3), true).Running);
        Assert.Equal(1, model.Summarize(WorkProvider.CodexDesktop, Now.AddSeconds(3), true).Waiting);
        model.Apply(Hook("PreToolUse", 4)!);
        Assert.Equal("other", Assert.Single(model.PendingQuestions).SessionId);
    }

    [Fact]
    public void DelayedPromptKeepsNewerCardAndSessionAndRejectsLateOlderCardsAfterRestart()
    {
        string parent = Environment.GetEnvironmentVariable("AI_USAGE_MONITOR_TEST_ARTIFACTS_ROOT") ?? AppContext.BaseDirectory;
        string root = Path.Combine(parent, "question-tests", Guid.NewGuid().ToString("N"));
        var store = new WorkStatusStore(root);
        WorkStatusEvent oldCard = Hook("PreToolUse", 0)!;
        // A question saved by an older release has no OpenedAt.
        var legacy = new WorkStatusModel();
        legacy.Apply(oldCard);
        legacy.PendingQuestions[0] = legacy.PendingQuestions[0] with { OpenedAt = null };
        store.Save(legacy);
        var collector = new WorkStatusCollector(store);
        WorkStatusEvent newer = Hook("PreToolUse", 3, call: "newer", turn: "new")!;
        WorkStatusCollector.WriteEvent(root, Hook("PreModelRequest", 2, turn: "new")!);
        WorkStatusCollector.WriteEvent(root, newer);
        collector.Poll(Now.AddSeconds(3));
        WorkStatusCollector.WriteEvent(root, Hook("UserPromptSubmit", 1, prompt: "continue here", turn: "new")!);
        WorkStatusModel model = collector.Poll(Now.AddSeconds(4)).Model;
        Assert.Equal(Assert.Single(newer.QuestionIds!), Assert.Single(model.PendingQuestions).Id);
        Assert.Equal(Now.AddSeconds(2), Assert.Single(model.Sessions).At);
        WorkStatusEvent late = Hook("PreToolUse", 0, call: "late")!;
        WorkStatusCollector.WriteEvent(root, late);
        model = new WorkStatusCollector(store).Poll(Now.AddSeconds(5)).Model;
        Assert.Equal(Assert.Single(newer.QuestionIds!), Assert.Single(model.PendingQuestions).Id);
    }

    [Fact]
    public void PartialAnswersAndMultipleCardsAreCorrelatedIndependently()
    {
        var model = new WorkStatusModel();
        model.Apply(Hook("PreToolUse", 0, count: 2)!);
        model.Apply(Hook("PreToolUse", 1, call: "second")!);
        model.Apply(Hook("UserPromptSubmit", 2, prompt: Reply())!);
        Assert.Equal(2, model.PendingQuestions.Count);
        model.Apply(Hook("UserPromptSubmit", 3, prompt: Reply(index: 1))!);
        Assert.Single(model.PendingQuestions);
        model.Apply(Hook("UserPromptSubmit", 4, prompt: Reply("second"))!);
        Assert.Empty(model.PendingQuestions);
    }

    [Fact]
    public void ResolvedQuestionCannotReopenOnDuplicateOrLateDelivery()
    {
        var model = new WorkStatusModel();
        model.Apply(Hook("UserPromptSubmit", 1, prompt: Reply())!);
        model.Apply(Hook("PreToolUse", 0)!);
        model.Apply(Hook("PreToolUse", 2)!);
        Assert.Empty(model.PendingQuestions);
    }

    [Fact]
    public void BlockingQuestionClosesOnToolResultAndRejectedAsyncCloses()
    {
        var model = new WorkStatusModel();
        model.Apply(Hook("PreToolUse", 0, tool: "request_user_input")!);
        model.Apply(Hook("PostToolUse", 1, tool: "request_user_input")!);
        Assert.Empty(model.PendingQuestions);
        model.Apply(Hook("PreToolUse", 2, call: "rejected")!);
        model.Apply(Hook("PostToolUse", 3, call: "rejected", accepted: false)!);
        Assert.Empty(model.PendingQuestions);
    }

    [Theory]
    [InlineData("<send_user_message_question_reply>[]</send_user_message_question_reply>")]
    [InlineData("<send_user_message_question_reply>{broken}</send_user_message_question_reply>")]
    [InlineData("  ")]
    [InlineData("prefix <send_user_message_question_reply>{broken}</send_user_message_question_reply>")]
    public void UnrecognizedReplyDoesNotGuessAnAnswer(string prompt)
    {
        var model = new WorkStatusModel();
        model.Apply(Hook("PreToolUse", 0)!);
        WorkStatusEvent value = Hook("UserPromptSubmit", 1, prompt: prompt)!;
        Assert.False(value.OrdinaryPrompt);
        model.Apply(value);
        Assert.Single(model.PendingQuestions);
    }

    [Fact]
    public void PendingQuestionSurvivesSaveRestartAndAcknowledgementWithoutPrivateData()
    {
        string parent = Environment.GetEnvironmentVariable("AI_USAGE_MONITOR_TEST_ARTIFACTS_ROOT") ?? AppContext.BaseDirectory;
        string root = Path.Combine(parent, "question-tests", Guid.NewGuid().ToString("N"));
        var collector = new WorkStatusCollector(new(root));
        WorkStatusCollector.WriteEvent(root, Hook("PreToolUse", 0)!);
        collector.Poll(Now);
        collector.Acknowledge([]);
        var restarted = new WorkStatusCollector(new(root));
        Assert.Equal(1, restarted.Current.Model.Summarize(WorkProvider.CodexDesktop, Now.AddHours(1), true).Waiting);
        string state = File.ReadAllText(Path.Combine(root, "state.json"));
        Assert.DoesNotContain("PRIVATE_", state);
        Assert.DoesNotContain("call-test", state);
        Assert.DoesNotContain("request_user_input", state);
        WorkStatusCollector.WriteEvent(root, Hook("UserPromptSubmit", 1, prompt: Reply())!);
        Assert.Empty(restarted.Poll(Now.AddSeconds(1)).Model.PendingQuestions);
    }

    [Fact]
    public void LegacyStoppedQuestionStaysHiddenAfterRestartWhileANewerCardCanWait()
    {
        var model = new WorkStatusModel();
        model.Apply(Hook("PreToolUse", 1)!);
        model.Apply(Hook("PostToolUse", 2)!);
        // 0.4.4 persisted the stop in the session, without an explicit response boundary.
        model.Sessions[0] = model.Sessions[0] with { State = WorkSessionState.StopCandidate, At = Now.AddSeconds(3) };
        model = WorkStatusStore.Copy(model);
        Assert.Equal(0, model.Summarize(WorkProvider.CodexDesktop, Now.AddHours(1), true).QuestionWaiting);
        model.Apply(Hook("PreModelRequest", 4)!);
        model = WorkStatusStore.Copy(model);
        model.Apply(Hook("PreToolUse", 2, call: "late-old")!);
        Assert.Equal(0, model.Summarize(WorkProvider.CodexDesktop, Now.AddSeconds(4), true).QuestionWaiting);
        model.Apply(Hook("PreToolUse", 5, call: "fresh")!);
        model.Apply(Hook("Stop", 6, turn: "other-turn")!);
        Assert.Equal(1, model.Summarize(WorkProvider.CodexDesktop, Now.AddHours(1), true).QuestionWaiting);
    }

    [Fact]
    public void SessionEndClearsOnlyItsPendingQuestions()
    {
        var model = new WorkStatusModel();
        model.Apply(Hook("PreToolUse", 0)!);
        model.Apply(Hook("PreToolUse", 1)! with { SessionId = "other" });
        model.Apply(Hook("SessionEnd", 2)!);
        Assert.Equal("other", Assert.Single(model.PendingQuestions).SessionId);
    }

    [Fact]
    public void OldSchemaLoadsWithEmptyQuestionCollectionsAndCorruptQuestionsAreRejected()
    {
        var model = JsonSerializer.Deserialize<WorkStatusModel>("""
            {"Version":1,"Sessions":[],"Notices":[],"ProcessedIds":[],"AcknowledgedIds":[],"Imports":[]}
            """)!;
        Assert.Empty(model.PendingQuestions);
        Assert.Empty(model.AnsweredQuestionIds);
        Assert.False(WorkStatusModel.Valid(Hook("PreToolUse", 0)! with { QuestionIds = ["invalid"] }));
        Assert.False(WorkStatusModel.Valid(Hook("PreToolUse", 0)! with { Provider = WorkProvider.ClaudeCode }));
    }

    [Fact]
    public void CardWhoseCallFailedIsRetiredAtTheNextModelRequest()
    {
        // Codex rejected the first card's arguments, so it was never shown and PostToolUse never ran.
        var model = new WorkStatusModel();
        model.Apply(Hook("UserPromptSubmit", 0, prompt: "PRIVATE_PROMPT")!);
        model.Apply(Hook("PreToolUse", 1, call: "failed")!);
        model.Apply(Hook("PreModelRequest", 2)!);
        model.Apply(Hook("PreToolUse", 3)!);
        model.Apply(Hook("PostToolUse", 4)!);
        model.Apply(Hook("PreModelRequest", 5)!);
        Assert.True(model.QuestionResultsObserved);
        Assert.Equal(Assert.Single(Hook("PreToolUse", 3)!.QuestionIds!), Assert.Single(model.PendingQuestions).Id);
        model.Apply(Hook("UserPromptSubmit", 6, prompt: Reply())!);
        Assert.Empty(model.PendingQuestions);
        WorkStatusSummary summary = model.Summarize(WorkProvider.CodexDesktop, Now.AddSeconds(6), true);
        Assert.Equal(1, summary.Running);
        Assert.Equal(0, summary.QuestionWaiting);
    }

    [Theory]
    [InlineData("PreModelRequest")]
    [InlineData("Stop")]
    public void UnconfirmedCardsCloseAtModelRequestOrStopOnlyAfterResultsWereObserved(string boundary)
    {
        var model = new WorkStatusModel();
        model.Apply(Hook("PreToolUse", 0, call: "shown")!);
        model.Apply(Hook("PostToolUse", 1, call: "shown")!);
        model.Apply(Hook("PreToolUse", 2, call: "failed")!);
        model.Apply(Hook("PreToolUse", 3, call: "failed-blocking", tool: "request_user_input")!);
        model.Apply(Hook(boundary, 4)!);
        WorkQuestion remaining = Assert.Single(model.PendingQuestions);
        Assert.Equal(Assert.Single(Hook("PreToolUse", 0, call: "shown")!.QuestionIds!), remaining.Id);
        Assert.Equal(boundary == "Stop" ? 0 : 1,
            model.Summarize(WorkProvider.CodexDesktop, Now.AddSeconds(4), true).QuestionWaiting);
    }

    [Fact]
    public void WithoutAnyObservedResultUnconfirmedCardsAreKept()
    {
        // Fail safe for a Codex release that does not run PostToolUse for asynchronous cards.
        var model = new WorkStatusModel();
        model.Apply(Hook("PreToolUse", 0)!);
        model.Apply(Hook("PreModelRequest", 1)!);
        model.Apply(Hook("Stop", 2)!);
        Assert.False(model.QuestionResultsObserved);
        Assert.True(Assert.Single(model.PendingQuestions).Unconfirmed);
        Assert.Equal(0, model.Summarize(WorkProvider.CodexDesktop, Now.AddHours(1), true).QuestionWaiting);
    }

    [Fact]
    public void BoundaryClosesOnlyEarlierUnconfirmedCardsInTheSameChat()
    {
        var model = new WorkStatusModel();
        model.Apply(Hook("PreToolUse", 0, call: "observed")!);
        model.Apply(Hook("PostToolUse", 1, call: "observed")!);
        model.Apply(Hook("UserPromptSubmit", 2, prompt: Reply("observed"))!);
        model.Apply(Hook("PreToolUse", 3, call: "other-chat")! with { SessionId = "other" });
        model.Apply(Hook("PreToolUse", 5, call: "later")!);
        // A delayed boundary from before the card opened must not close it.
        model.Apply(Hook("PreModelRequest", 4)!);
        Assert.Equal(2, model.PendingQuestions.Count);
        model.Apply(Hook("Stop", 6)!);
        Assert.Equal("other", Assert.Single(model.PendingQuestions).SessionId);
    }

    [Fact]
    public void QuestionsSavedByOlderReleasesAreNotTreatedAsUnconfirmed()
    {
        var model = JsonSerializer.Deserialize<WorkStatusModel>("""
            {"Version":1,"Sessions":[],"Notices":[],"ProcessedIds":[],"AcknowledgedIds":[],"Imports":[],
             "PendingQuestions":[{"SessionId":"S","Id":"0D34DAF44375E403FA937755","OpenedAt":"2026-11-04T00:00:00+00:00"}],
             "AnsweredQuestionIds":[]}
            """, WorkStatusStore.JsonOptions)!;
        Assert.False(model.QuestionResultsObserved);
        model.Apply(Hook("PreToolUse", 1, call: "observed")! with { SessionId = "S" });
        model.Apply(Hook("PostToolUse", 2, call: "observed")! with { SessionId = "S" });
        model.Apply(Hook("PreModelRequest", 3)! with { SessionId = "S" });
        Assert.Equal(2, model.PendingQuestions.Count);
    }

    [Fact]
    public void ConfirmationStateSurvivesSaveAndRestartWithoutPrivateData()
    {
        string parent = Environment.GetEnvironmentVariable("AI_USAGE_MONITOR_TEST_ARTIFACTS_ROOT") ?? AppContext.BaseDirectory;
        string root = Path.Combine(parent, "question-tests", Guid.NewGuid().ToString("N"));
        var collector = new WorkStatusCollector(new(root));
        WorkStatusCollector.WriteEvent(root, Hook("PreToolUse", 0, call: "shown")!);
        WorkStatusCollector.WriteEvent(root, Hook("PostToolUse", 1, call: "shown")!);
        WorkStatusCollector.WriteEvent(root, Hook("PreToolUse", 2, call: "failed")!);
        collector.Poll(Now.AddSeconds(2));
        string state = File.ReadAllText(Path.Combine(root, "state.json"));
        Assert.DoesNotContain("PRIVATE_", state);
        Assert.DoesNotContain("call-test", state);
        Assert.DoesNotContain("request_user_input", state);
        var restarted = new WorkStatusCollector(new(root));
        Assert.True(restarted.Current.Model.QuestionResultsObserved);
        WorkStatusCollector.WriteEvent(root, Hook("PreModelRequest", 3)!);
        WorkQuestion remaining = Assert.Single(restarted.Poll(Now.AddSeconds(3)).Model.PendingQuestions);
        Assert.False(remaining.Unconfirmed);
    }

    [Fact]
    public void ModelRequestMarkerAndShownCardsAreValidatedStrictly()
    {
        WorkStatusEvent request = Hook("PreModelRequest", 0)!;
        Assert.True(request.ModelRequest);
        Assert.Equal(WorkEventKind.Started, request.Kind);
        Assert.False(Hook("UserPromptSubmit", 0, prompt: "PRIVATE_PROMPT")!.ModelRequest);
        Assert.False(WorkStatusModel.Valid(Hook("Stop", 0)! with { ModelRequest = true }));
        Assert.False(WorkStatusModel.Valid(request with { OrdinaryPrompt = true }));
        Assert.False(WorkStatusModel.Valid(Hook("PostToolUse", 0)! with { QuestionIds = null }));
        Assert.False(WorkStatusModel.Valid(Hook("PostToolUse", 0)! with { Provider = WorkProvider.ClaudeCode }));
        Assert.DoesNotContain("ModelRequest", JsonSerializer.Serialize(Hook("Stop", 0)!, WorkStatusStore.JsonOptions));
    }
}

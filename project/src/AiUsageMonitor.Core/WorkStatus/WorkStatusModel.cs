using System.Text.Json.Serialization;

namespace AiUsageMonitor.Core.WorkStatus;

public enum WorkProvider { CodexDesktop = 0, ClaudeCode = 3 }
public enum WorkEventKind { Connected, Started, Activity, Waiting, StopCandidate, Completed, Interrupted, Failed, Ended, QuestionOpened, QuestionAnswered, QuestionShown }
public enum WorkSessionState { Unknown, Idle, Running, Waiting, StopCandidate, Completed, Interrupted, Failed }

public sealed record WorkStatusEvent([property: JsonRequired] int Protocol, [property: JsonRequired] string Id,
    [property: JsonRequired] WorkProvider Provider, [property: JsonRequired] string SessionId,
    [property: JsonRequired] string TurnId, [property: JsonRequired] WorkEventKind Kind,
    [property: JsonRequired] DateTimeOffset At, [property: JsonRequired] bool DesktopVerified,
    long Order = 0, bool CompletionRetractable = false, string[]? QuestionIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool? InputPending = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool OrdinaryPrompt = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ModelRequest = false);
public sealed record ShownQuestion(string SessionId, string Id, DateTimeOffset At);
// Unconfirmed: the card's tool call has not reported a result yet. A call that failed before showing the card never does.
public sealed record WorkQuestion(string SessionId, string Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] DateTimeOffset? OpenedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Unconfirmed = false);
public sealed record WorkSession(WorkProvider Provider, string SessionId, string TurnId,
    WorkSessionState State, DateTimeOffset At, long Order, bool CompletionRetractable = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool InputPending = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] DateTimeOffset? LastOrdinaryPromptAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] DateTimeOffset? LastResponseEndedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] DateTimeOffset? LastSessionEndedAt = null);
public sealed record WorkNotice(string Id, WorkProvider Provider, string SessionId, string TurnId,
    WorkSessionState State, DateTimeOffset At);
public sealed record WorkStatusSummary(int Running, int Waiting, int Unknown, int Completed,
    int Candidates, int Attention, IReadOnlyList<WorkNotice> Notices)
{
    public int QuestionWaiting { get; init; }
    public int PermissionWaiting { get; init; }
    public int Interrupted => Notices.Count(n => n.State == WorkSessionState.Interrupted);
    public int Failed => Notices.Count(n => n.State == WorkSessionState.Failed);
}

public interface IWorkStatusView
{
    IReadOnlyList<WorkSession> Sessions { get; }
    WorkStatusSummary Summarize(WorkProvider provider, DateTimeOffset now, bool available);
}

public sealed class WorkStatusModel : IWorkStatusView
{
    public const int CurrentVersion = 1;
    [JsonRequired] public int Version { get; set; } = CurrentVersion;
    [JsonRequired] public List<WorkSession> Sessions { get; set; } = [];
    [JsonRequired] public List<WorkNotice> Notices { get; set; } = [];
    [JsonRequired] public HashSet<string> ProcessedIds { get; set; } = [];
    [JsonRequired] public HashSet<string> AcknowledgedIds { get; set; } = [];
    [JsonRequired] public HashSet<string> Imports { get; set; } = [];
    public List<WorkQuestion> PendingQuestions { get; set; } = [];
    public const int MaxEarlyConfirmations = 256;
    public static TimeSpan ConfirmationLifetime => TimeSpan.FromHours(24);
    public List<ShownQuestion> EarlyConfirmations { get; set; } = [];
    // A stop can reach the spool before the matching start is readable. Keep only normalized
    // terminal events, never end a different turn, and survive a restart between polls.
    public const int MaxDeferredStops = 256;
    public List<WorkStatusEvent> DeferredCodexStops { get; set; } = [];
    public HashSet<string> AnsweredQuestionIds { get; set; } = [];
    // Set once Codex has reported a shown asynchronous card. Without that evidence, unconfirmed cards are never retired.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool QuestionResultsObserved { get; set; }

    IReadOnlyList<WorkSession> IWorkStatusView.Sessions => Sessions.AsReadOnly();

    public static bool Valid(WorkStatusEvent? value) => value is { Protocol: 1, DesktopVerified: true } &&
        Enum.IsDefined(value.Provider) && Enum.IsDefined(value.Kind) &&
        value.Id is { Length: > 0 and <= 240 } && value.SessionId is { Length: > 0 and <= 160 } &&
        value.TurnId is { Length: <= 160 } && value.At.Offset == TimeSpan.Zero &&
        (value.InputPending is null || value.Provider == WorkProvider.ClaudeCode &&
            (value.InputPending.Value ? value.Kind == WorkEventKind.Waiting : value.Kind == WorkEventKind.Activity)) &&
        (!value.OrdinaryPrompt || value is { Provider: WorkProvider.CodexDesktop, Kind: WorkEventKind.Started, QuestionIds: null }) &&
        (!value.ModelRequest || value is { Provider: WorkProvider.CodexDesktop, Kind: WorkEventKind.Started, QuestionIds: null, OrdinaryPrompt: false }) &&
        (value.QuestionIds is null || value.Provider == WorkProvider.CodexDesktop &&
            value.Kind is WorkEventKind.Started or WorkEventKind.QuestionOpened or WorkEventKind.QuestionAnswered or WorkEventKind.QuestionShown &&
            value.QuestionIds.Length <= 16 &&
            value.QuestionIds.All(id => id is { Length: 24 } && id.All(char.IsAsciiHexDigit))) &&
        (value.Kind is not (WorkEventKind.QuestionOpened or WorkEventKind.QuestionAnswered or WorkEventKind.QuestionShown) ||
            value.QuestionIds is { Length: > 0 });

    // Older snapshots already record the last stop as the session state and timestamp.
    private static DateTimeOffset? ResponseEndedAt(WorkSession? session) => session?.LastResponseEndedAt ?? (session is
    {
        Provider: WorkProvider.CodexDesktop, State: WorkSessionState.StopCandidate or WorkSessionState.Completed
            or WorkSessionState.Interrupted or WorkSessionState.Failed
    } ? session.At : null);

    public bool Apply(WorkStatusEvent value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!Valid(value) || !ProcessedIds.Add(value.Id)) return false;
        return ApplyAccepted(value);
    }

    public static bool IsCodexStop(WorkStatusEvent value) =>
        value.Provider == WorkProvider.CodexDesktop && value.TurnId.Length != 0 &&
        value.Kind is WorkEventKind.StopCandidate or WorkEventKind.Completed or WorkEventKind.Interrupted or WorkEventKind.Failed;

    private bool ApplyAccepted(WorkStatusEvent value)
    {
        int index = Sessions.FindIndex(s => s.Provider == value.Provider && s.SessionId == value.SessionId);
        WorkSession? previous = index >= 0 ? Sessions[index] : null;
        DateTimeOffset? lastOrdinaryPromptAt = previous?.LastOrdinaryPromptAt;
        if (value.OrdinaryPrompt && (lastOrdinaryPromptAt is null || value.At > lastOrdinaryPromptAt))
        {
            lastOrdinaryPromptAt = value.At;
            RetireQuestions(value.SessionId, value.At);
        }
        bool sameTurn = previous is null || previous.TurnId.Length == 0 || value.TurnId.Length == 0 ||
            previous.TurnId == value.TurnId;
        DateTimeOffset? sessionEndedAt = previous?.LastSessionEndedAt;
        if (sameTurn && value is { Provider: WorkProvider.CodexDesktop, Kind: WorkEventKind.Ended } &&
            (sessionEndedAt is null || value.At > sessionEndedAt))
        {
            sessionEndedAt = value.At;
            RetireQuestions(value.SessionId, value.At, inclusive: true);
        }
        if (value.Kind is WorkEventKind.QuestionOpened or WorkEventKind.QuestionShown && value.At <= sessionEndedAt)
            return true;
        bool codexResponseEnded = sameTurn && value.Provider == WorkProvider.CodexDesktop &&
            value.Kind is WorkEventKind.StopCandidate or WorkEventKind.Completed or WorkEventKind.Interrupted or WorkEventKind.Failed;
        DateTimeOffset? responseEndedAt = ResponseEndedAt(previous);
        if (codexResponseEnded && (responseEndedAt is null || value.At > responseEndedAt))
            responseEndedAt = value.At;
        // Codex reports every shown card before it requests the model again or stops. A card still unconfirmed
        // at that boundary came from a call that failed before showing it (for example, invalid arguments).
        if (QuestionResultsObserved && value.Provider == WorkProvider.CodexDesktop &&
            (value.ModelRequest || sameTurn && value.Kind is WorkEventKind.StopCandidate or WorkEventKind.Completed))
            RetireQuestions(value.SessionId, value.At, unconfirmedOnly: true);
        if (value.QuestionIds is not null)
        {
            foreach (string id in value.QuestionIds)
            {
                string key = value.SessionId + ":" + id;
                int pending = PendingQuestions.FindIndex(q => q.SessionId == value.SessionId && q.Id == id);
                if (value.Kind == WorkEventKind.QuestionOpened)
                {
                    bool shown = EarlyConfirmations.RemoveAll(q => q.SessionId == value.SessionId && q.Id == id) > 0;
                    if (value.At < lastOrdinaryPromptAt) AnsweredQuestionIds.Add(key);
                    else if (!AnsweredQuestionIds.Contains(key) && pending < 0)
                        PendingQuestions.Add(new(value.SessionId, id, value.At, Unconfirmed: !shown));
                }
                else if (value.Kind == WorkEventKind.QuestionShown)
                {
                    QuestionResultsObserved = true;
                    if (pending >= 0) PendingQuestions[pending] = PendingQuestions[pending] with { Unconfirmed = false };
                    else if (!AnsweredQuestionIds.Contains(key) && !(value.At < lastOrdinaryPromptAt) &&
                        !EarlyConfirmations.Exists(q => q.SessionId == value.SessionId && q.Id == id))
                    {
                        EarlyConfirmations.Add(new(value.SessionId, id, value.At));
                        if (EarlyConfirmations.Count > MaxEarlyConfirmations)
                            EarlyConfirmations.Remove(EarlyConfirmations.MinBy(q => q.At)!);
                    }
                }
                else
                {
                    AnsweredQuestionIds.Add(key);
                    EarlyConfirmations.RemoveAll(q => q.SessionId == value.SessionId && q.Id == id);
                    PendingQuestions.RemoveAll(q => q.SessionId == value.SessionId && q.Id == id);
                }
            }
        }
        if (value.Kind is WorkEventKind.QuestionOpened or WorkEventKind.QuestionAnswered or WorkEventKind.QuestionShown)
        {
            if (previous is null && value.Kind == WorkEventKind.QuestionOpened)
                Sessions.Add(new(value.Provider, value.SessionId, value.TurnId, WorkSessionState.Running, value.At, value.Order));
            return true;
        }
        if (previous is not null && (value.At < previous.At ||
            value.At == previous.At && value.Order <= previous.Order))
        {
            // A later activity can arrive before its prompt. Retain the question boundary
            // without rolling back the newer session state.
            if (lastOrdinaryPromptAt != previous.LastOrdinaryPromptAt || responseEndedAt != previous.LastResponseEndedAt ||
                sessionEndedAt != previous.LastSessionEndedAt)
                Sessions[index] = previous with
                {
                    LastOrdinaryPromptAt = lastOrdinaryPromptAt,
                    LastResponseEndedAt = responseEndedAt,
                    LastSessionEndedAt = sessionEndedAt,
                };
            return true;
        }
        if (!sameTurn && value.Kind != WorkEventKind.Started)
        {
            if (IsCodexStop(value))
            {
                int pending = DeferredCodexStops.FindIndex(e => e.SessionId == value.SessionId && e.TurnId == value.TurnId);
                if (pending < 0) DeferredCodexStops.Add(value);
                else if (IsLater(value, DeferredCodexStops[pending])) DeferredCodexStops[pending] = value;
                if (DeferredCodexStops.Count > MaxDeferredStops)
                    DeferredCodexStops.Remove(DeferredCodexStops.MinBy(e => e.At)!);
            }
            return true;
        }
        // Uncorrelated Claude terminal hooks cannot safely close a newer generation.
        string turn = value.TurnId.Length > 0 ? value.TurnId :
            value.Kind == WorkEventKind.Started ? value.Id : previous?.TurnId ?? value.Id;
        WorkSessionState state = value.Kind switch
        {
            WorkEventKind.Connected => WorkSessionState.Idle,
            WorkEventKind.Started => WorkSessionState.Running,
            WorkEventKind.Activity => previous?.State is WorkSessionState.Waiting or WorkSessionState.StopCandidate ||
                previous?.CompletionRetractable == true ? WorkSessionState.Running : previous?.State ?? WorkSessionState.Unknown,
            WorkEventKind.Waiting => WorkSessionState.Waiting,
            WorkEventKind.StopCandidate => WorkSessionState.StopCandidate,
            WorkEventKind.Completed => WorkSessionState.Completed,
            WorkEventKind.Interrupted => WorkSessionState.Interrupted,
            WorkEventKind.Failed => WorkSessionState.Failed,
            WorkEventKind.Ended => WorkSessionState.Idle,
            _ => WorkSessionState.Unknown,
        };
        // Only the exact question outcome clears an explicit Claude input wait.
        // Unrelated tool activity or repeated permission notifications are not an answer.
        bool inputPending = value.Kind is WorkEventKind.Waiting or WorkEventKind.Activity &&
            (value.InputPending ?? previous?.InputPending ?? false);
        if (inputPending) state = WorkSessionState.Waiting;
        // A Stop-derived completion is retracted when the same turn continues before the next prompt:
        // tool activity, a new wait, or another Stop (stop_hook_active=true arrives as a candidate).
        bool retracts = previous?.CompletionRetractable == true &&
            value.Kind is WorkEventKind.Activity or WorkEventKind.Waiting or WorkEventKind.StopCandidate;
        bool clearsCandidates = value.Kind is WorkEventKind.Started or WorkEventKind.Activity or WorkEventKind.Completed;
        if (clearsCandidates || retracts)
            Notices.RemoveAll(n => n.Provider == value.Provider && n.SessionId == value.SessionId &&
                (clearsCandidates && n.State == WorkSessionState.StopCandidate ||
                    retracts && n.TurnId == turn && n.State == WorkSessionState.Completed));
        var session = new WorkSession(value.Provider, value.SessionId, turn, state, value.At,
            value.Order, value.Kind == WorkEventKind.Completed && value.CompletionRetractable, inputPending,
            lastOrdinaryPromptAt, responseEndedAt, sessionEndedAt);
        if (index >= 0) Sessions[index] = session; else Sessions.Add(session);
        if (state is WorkSessionState.Completed or WorkSessionState.Interrupted or WorkSessionState.Failed or WorkSessionState.StopCandidate)
        {
            string id = $"{value.Provider}:{value.SessionId}:{turn}:{state}";
            if (!AcknowledgedIds.Contains(id) && !Notices.Any(n => n.Id == id))
                Notices.Add(new(id, value.Provider, value.SessionId, turn, state, value.At));
        }
        if (value is { Provider: WorkProvider.CodexDesktop, Kind: WorkEventKind.Started } && DeferredCodexStops.Count > 0)
        {
            WorkStatusEvent? stop = DeferredCodexStops.Find(e => e.SessionId == value.SessionId && e.TurnId == value.TurnId);
            DeferredCodexStops.RemoveAll(e => e.SessionId == value.SessionId &&
                (e.TurnId == value.TurnId || !IsLater(e, value)));
            if (stop is not null && IsLater(stop, value)) ApplyAccepted(stop);
        }
        return true;
    }

    private static bool IsLater(WorkStatusEvent first, WorkStatusEvent second) =>
        first.At > second.At || first.At == second.At && first.Order > second.Order;

    public static bool IsClaudeQuestionWait(WorkSession session) =>
        session is { Provider: WorkProvider.ClaudeCode, State: WorkSessionState.Waiting, InputPending: true };

    // Claude Code runs no hook when the user interrupts a turn while an AskUserQuestion card is open, so the
    // explicit wait would never clear. Its session status file reports idle once that turn has ended (it reports
    // waiting while the card is open and busy after an answer). An idle report newer than the wait closes it as
    // interrupted. Older reports, reports from the future and other waits are left unchanged.
    public bool RetireAbandonedClaudeQuestions(IReadOnlyDictionary<string, DateTimeOffset> idleSince, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(idleSince);
        bool changed = false;
        foreach (WorkSession session in Sessions.Where(IsClaudeQuestionWait).ToArray())
        {
            if (!idleSince.TryGetValue(session.SessionId, out var idleAt) || idleAt <= session.At || idleAt > now.AddMinutes(1))
                continue;
            DateTimeOffset at = idleAt.ToUniversalTime();
            var value = new WorkStatusEvent(1, Guid.NewGuid().ToString("N"), WorkProvider.ClaudeCode, session.SessionId,
                session.TurnId, WorkEventKind.Interrupted, at, true, at.UtcTicks);
            if (!Apply(value)) continue;
            // No spool file carries this ID; the session order already prevents applying it again.
            ProcessedIds.Remove(value.Id);
            changed = true;
        }
        return changed;
    }

    private void RetireQuestions(string sessionId, DateTimeOffset before, bool unconfirmedOnly = false, bool inclusive = false)
    {
        bool Keep(DateTimeOffset? at) => inclusive ? at > before : at >= before;
        if (!unconfirmedOnly)
            EarlyConfirmations.RemoveAll(q =>
            {
                if (q.SessionId != sessionId || Keep(q.At)) return false;
                AnsweredQuestionIds.Add(sessionId + ":" + q.Id);
                return true;
            });
        PendingQuestions.RemoveAll(question =>
        {
            if (question.SessionId != sessionId || Keep(question.OpenedAt) ||
                unconfirmedOnly && (!question.Unconfirmed || question.OpenedAt is null)) return false;
            AnsweredQuestionIds.Add(sessionId + ":" + question.Id);
            return true;
        });
    }

    /// <summary>How long a session, notice or acknowledgement is kept after its last update.</summary>
    public static TimeSpan Retention => TimeSpan.FromDays(30);

    // An open input wait (a Claude question or a Codex card still counted as waiting) is kept past the retention.
    private bool IsAwaitingInput(WorkSession session) => IsClaudeQuestionWait(session) ||
        session.Provider == WorkProvider.CodexDesktop && PendingQuestions.Exists(q => q.SessionId == session.SessionId &&
            (ResponseEndedAt(session) is not { } endedAt || q.OpenedAt > endedAt));

    private bool Expired(WorkSession session, DateTimeOffset cutoff) => session.At < cutoff && !IsAwaitingInput(session);

    public bool HasExpiredRecords(DateTimeOffset now)
    {
        DateTimeOffset cutoff = now - Retention;
        return Notices.Exists(n => n.At < cutoff) || Sessions.Exists(s => Expired(s, cutoff)) ||
            DeferredCodexStops.Exists(e => e.At < cutoff);
    }

    /// <summary>
    /// Removes sessions and notices last updated before the retention period, with the acknowledgement and
    /// question records of those sessions. Without this the snapshot grows until it exceeds its size limit
    /// and can no longer be saved. A late event for a removed session can only recreate records older than
    /// the retention, which the same pass removes again. Unattributed IDs (such as legacy imports) are kept.
    /// </summary>
    public bool PruneExpired(DateTimeOffset now)
    {
        DateTimeOffset cutoff = now - Retention;
        var removed = Sessions.Where(s => Expired(s, cutoff)).Select(s => (s.Provider, s.SessionId)).ToHashSet();
        int changes = Sessions.RemoveAll(s => removed.Contains((s.Provider, s.SessionId))) +
            Notices.RemoveAll(n => n.At < cutoff) + DeferredCodexStops.RemoveAll(e => e.At < cutoff);
        if (removed.Count == 0) return changes > 0;
        var codexSessions = removed.Where(s => s.Provider == WorkProvider.CodexDesktop).Select(s => s.SessionId)
            .ToHashSet(StringComparer.Ordinal);
        changes += AcknowledgedIds.RemoveWhere(id => TryGetAcknowledgedSession(id, out var key) && removed.Contains(key));
        // Question records are keyed "<session>:<24-hex question id>".
        changes += AnsweredQuestionIds.RemoveWhere(key => key.Length > 25 && key[^25] == ':' &&
            codexSessions.Contains(key[..^25]));
        changes += PendingQuestions.RemoveAll(q => codexSessions.Contains(q.SessionId));
        changes += EarlyConfirmations.RemoveAll(q => codexSessions.Contains(q.SessionId));
        return changes > 0;
    }

    // Notice IDs are "<provider>:<session>:<turn>:<state>"; check IDs add a "status:" prefix.
    private static bool TryGetAcknowledgedSession(string id, out (WorkProvider Provider, string SessionId) key)
    {
        key = default;
        string[] parts = id.Split(':');
        int offset = parts.Length > 0 && parts[0] == "status" ? 1 : 0;
        if (parts.Length < offset + 3 || !Enum.TryParse(parts[offset], ignoreCase: false, out WorkProvider provider) ||
            !Enum.IsDefined(provider) || parts[offset] != provider.ToString() || parts[offset + 1].Length == 0)
            return false;
        key = (provider, parts[offset + 1]);
        return true;
    }

    public void Acknowledge(IEnumerable<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var selected = ids.ToHashSet(StringComparer.Ordinal);
        foreach (WorkNotice notice in Notices.Where(n => selected.Contains(n.Id))) AcknowledgedIds.Add(notice.Id);
        foreach (WorkSession session in Sessions.Where(s => s.State is WorkSessionState.Unknown or WorkSessionState.Running or WorkSessionState.Waiting))
            if (selected.Contains(CheckId(session))) AcknowledgedIds.Add(CheckId(session));
        Notices.RemoveAll(n => selected.Contains(n.Id));
    }

    private static string CheckId(WorkSession session) =>
        $"status:{session.Provider}:{session.SessionId}:{session.TurnId}:{session.At.UtcTicks}:{session.Order}";

    public WorkStatusSummary Summarize(WorkProvider provider, DateTimeOffset now, bool available)
    {
        WorkSession[] sessions = [.. Sessions.Where(s => s.Provider == provider)];
        bool Fresh(WorkSession session) => available &&
            (session.InputPending || now - session.At < TimeSpan.FromMinutes(10));
        bool QuestionPending(WorkSession session) => provider == WorkProvider.CodexDesktop &&
            PendingQuestions.Any(q => q.SessionId == session.SessionId &&
                (ResponseEndedAt(session) is not { } endedAt || q.OpenedAt > endedAt));
        WorkNotice[] notices = [.. Notices.Where(n => n.Provider == provider)];
        WorkNotice[] checks = [.. sessions.Where(s => !QuestionPending(s) && (s.State == WorkSessionState.Unknown || !Fresh(s) &&
                s.State is WorkSessionState.Running or WorkSessionState.Waiting) && !AcknowledgedIds.Contains(CheckId(s)))
            .Select(s => new WorkNotice(CheckId(s), s.Provider, s.SessionId, s.TurnId, WorkSessionState.Unknown, s.At))];
        return new(sessions.Count(s => !QuestionPending(s) && Fresh(s) && s.State == WorkSessionState.Running),
            sessions.Count(s => available && QuestionPending(s) || !QuestionPending(s) && Fresh(s) && s.State == WorkSessionState.Waiting),
            checks.Length,
            notices.Count(n => n.State == WorkSessionState.Completed),
            notices.Count(n => n.State == WorkSessionState.StopCandidate),
            notices.Count(n => n.State is WorkSessionState.Failed or WorkSessionState.Interrupted), [.. notices, .. checks])
        {
            QuestionWaiting = sessions.Count(s => available && QuestionPending(s)),
            PermissionWaiting = provider == WorkProvider.CodexDesktop
                ? sessions.Count(s => !QuestionPending(s) && Fresh(s) && s.State == WorkSessionState.Waiting) : 0,
        };
    }
}

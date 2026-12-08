using System.Text.Json;
using AiUsageMonitor.Core.WorkStatus;
using AiUsageMonitor.TestSupport;

namespace AiUsageMonitor.WorkStatus.Tests;

public sealed class ClaudeSessionStatusTests : IDisposable
{
    private static readonly DateTimeOffset Asked = DateTimeOffset.FromUnixTimeSeconds(1_795_708_253);
    private const string SessionId = "a1b2c3d4-1234-4678-9123-1d2e3f4a5678";
    private static readonly string SessionHash = HookNormalizer.Digest(SessionId);
    private readonly string _root = WorkStatusTestDirectory.Create("claude-session-status");

    private string Sessions => Directory.CreateDirectory(Path.Combine(_root, "sessions")).FullName;

    private void WriteRecord(string file, object record) =>
        File.WriteAllText(Path.Combine(Sessions, file), JsonSerializer.Serialize(record));

    private static WorkSession Question(string sessionId = "", bool inputPending = true,
        WorkSessionState state = WorkSessionState.Waiting) =>
        new(WorkProvider.ClaudeCode, sessionId.Length > 0 ? sessionId : SessionHash, "turn", state, Asked, 0,
            InputPending: inputPending);

    [Theory]
    [InlineData("idle", "claude-desktop", "interactive", 42, true)]
    [InlineData("waiting", "claude-desktop", "interactive", 42, false)]
    [InlineData("busy", "claude-desktop", "interactive", 42, false)]
    [InlineData("idle", "sdk-cli", "interactive", 42, false)]
    [InlineData("idle", "claude-desktop", "headless", 42, false)]
    [InlineData("idle", "claude-desktop", "interactive", 43, false)]
    public void ReportsOnlyTheIdleStatusOfAnInteractiveDesktopSession(
        string status, string entrypoint, string kind, int pid, bool expected)
    {
        DateTimeOffset idleAt = Asked.AddMinutes(15);
        WriteRecord("42.json", new
        {
            pid,
            sessionId = SessionId,
            status,
            entrypoint,
            kind,
            statusUpdatedAt = idleAt.ToUnixTimeMilliseconds(),
            procStart = "Thu Nov 26 16:10:33 2026",
            name = "PRIVATE_TITLE",
        });
        File.WriteAllText(Path.Combine(Sessions, "44.json"), "{");
        File.WriteAllText(Path.Combine(Sessions, "42.peer.key"), "{");

        var idle = new ClaudeSessionStatus(_root, _root).ReadIdleSince([Question()]);

        if (expected) Assert.Equal(idleAt, idle[SessionHash]);
        else Assert.Empty(idle);
    }

    [Fact]
    public void LaterPollFindsIdleRecordBeyondTheFirst256Files()
    {
        for (int pid = 1000; pid < 1256; pid++) WriteRecord(pid + ".json", new { });
        DateTimeOffset idleAt = Asked.AddMinutes(1);
        WriteRecord("1256.json", new
        {
            pid = 1256,
            sessionId = SessionId,
            status = "idle",
            entrypoint = "claude-desktop",
            kind = "interactive",
            statusUpdatedAt = idleAt.ToUnixTimeMilliseconds(),
        });
        var source = new ClaudeSessionStatus(_root, _root);
        Assert.Empty(source.ReadIdleSince([Question()]));
        Assert.Equal(idleAt, source.ReadIdleSince([Question()])[SessionHash]);
        Assert.Empty(source.ReadIdleSince([Question()]));
        Assert.Equal(idleAt, source.ReadIdleSince([Question()])[SessionHash]);
    }

    [Fact]
    public void ReadsNothingWithoutAnOpenQuestionWaitOrForAnotherSession()
    {
        WriteRecord("42.json", new
        {
            pid = 42,
            sessionId = SessionId,
            status = "idle",
            entrypoint = "claude-desktop",
            kind = "interactive",
            statusUpdatedAt = Asked.AddMinutes(1).ToUnixTimeMilliseconds(),
        });
        var source = new ClaudeSessionStatus(_root, _root);

        Assert.Empty(source.ReadIdleSince([Question(inputPending: false)]));
        Assert.Empty(source.ReadIdleSince([Question(state: WorkSessionState.Running)]));
        Assert.Empty(source.ReadIdleSince([Question(HookNormalizer.Digest("another-session"))]));
        Assert.Empty(new ClaudeSessionStatus(_root, Path.Combine(_root, "missing")).ReadIdleSince([Question()]));
    }

    [Fact]
    public void IgnoresOversizedRecordsAndUsesTheDefaultConfigDirectory()
    {
        WriteRecord("42.json", new
        {
            pid = 42,
            sessionId = SessionId,
            status = "idle",
            entrypoint = "claude-desktop",
            kind = "interactive",
            statusUpdatedAt = Asked.AddMinutes(1).ToUnixTimeMilliseconds(),
            padding = new string('x', 9000),
        });
        Assert.Empty(new ClaudeSessionStatus(_root, _root).ReadIdleSince([Question()]));

        string profile = Directory.CreateDirectory(Path.Combine(_root, "profile")).FullName;
        string sessions = Directory.CreateDirectory(Path.Combine(profile, ".claude", "sessions")).FullName;
        File.WriteAllText(Path.Combine(sessions, "42.json"), JsonSerializer.Serialize(new
        {
            pid = 42,
            sessionId = SessionId,
            status = "idle",
            entrypoint = "claude-desktop",
            kind = "interactive",
            statusUpdatedAt = Asked.AddMinutes(2).ToUnixTimeMilliseconds(),
        }));
        Assert.Equal(Asked.AddMinutes(2), new ClaudeSessionStatus(profile).ReadIdleSince([Question()])[SessionHash]);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}

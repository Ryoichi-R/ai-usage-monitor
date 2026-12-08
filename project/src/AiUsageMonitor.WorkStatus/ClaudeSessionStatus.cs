using System.Globalization;
using System.Text.Json;
using AiUsageMonitor.Core.WorkStatus;

namespace AiUsageMonitor.WorkStatus;

/// <summary>
/// Reads the status that Claude Code records for each Desktop session in its config directory
/// (<c>sessions/&lt;pid&gt;.json</c>). While an AskUserQuestion card is open the status is <c>waiting</c>, after the
/// answer it is <c>busy</c>, and once the turn has ended it is <c>idle</c>. Claude Code runs no hook when the user
/// interrupts a turn with the card still open, so <c>idle</c> is the only record that the question was abandoned.
/// Only the session ID, status, PID and time are read; names, paths and conversation data are ignored.
/// </summary>
public sealed class ClaudeSessionStatus(string userProfile, string? configDirectory = null)
{
    private const int MaxSessionFiles = 256;
    private const int MaxMetadataBytes = 8192;
    private string? _lastFile;
    private readonly string _sessions = Path.Combine(
        Path.IsPathFullyQualified(configDirectory ?? "") ? configDirectory! : Path.Combine(userProfile, ".claude"), "sessions");

    /// <summary>Returns, by session hash, when each open Claude question's Desktop session last reported idle.</summary>
    public IReadOnlyDictionary<string, DateTimeOffset> ReadIdleSince(IReadOnlyList<WorkSession> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        var waiting = sessions.Where(WorkStatusModel.IsClaudeQuestionWait).Select(s => s.SessionId)
            .ToHashSet(StringComparer.Ordinal);
        var idle = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        if (waiting.Count == 0 || !Directory.Exists(_sessions)) return idle;
        try
        {
            WorkStatusPaths.RejectLinks(_sessions);
            string[] batch = Directory.EnumerateFiles(_sessions, "*.json")
                .Where(path => string.CompareOrdinal(path, _lastFile) > 0)
                .Order(StringComparer.Ordinal).Take(MaxSessionFiles + 1).ToArray();
            _lastFile = batch.Length > MaxSessionFiles ? batch[MaxSessionFiles - 1] : null;
            foreach (string path in batch.Take(MaxSessionFiles))
            {
                if (!int.TryParse(Path.GetFileNameWithoutExtension(path), NumberStyles.None, CultureInfo.InvariantCulture,
                    out int pid) || pid <= 0) continue;
                ReadSession(path, pid, waiting, idle);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return idle;
    }

    private static void ReadSession(string path, int pid, HashSet<string> waiting, Dictionary<string, DateTimeOffset> idle)
    {
        try
        {
            WorkStatusPaths.RejectLinks(path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = file.Length;
            if (length is <= 0 or > MaxMetadataBytes) return;
            byte[] bytes = new byte[(int)length];
            file.ReadExactly(bytes);
            using var document = JsonDocument.Parse(bytes);
            JsonElement record = document.RootElement;
            if (record.ValueKind != JsonValueKind.Object ||
                !HasText(record, "entrypoint", "claude-desktop") || !HasText(record, "kind", "interactive") ||
                !HasText(record, "status", "idle") || ReadNumber(record, "pid") != pid ||
                !record.TryGetProperty("sessionId", out var id) || id.ValueKind != JsonValueKind.String ||
                id.GetString() is not { } sessionId || !Guid.TryParseExact(sessionId, "D", out _)) return;
            string hash = HookNormalizer.Digest(sessionId);
            long idleSince = ReadNumber(record, "statusUpdatedAt");
            if (!waiting.Contains(hash) || idleSince <= 0) return;
            DateTimeOffset at = DateTimeOffset.FromUnixTimeMilliseconds(idleSince);
            if (!idle.TryGetValue(hash, out var previous) || previous < at) idle[hash] = at;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentOutOfRangeException) { }
    }

    private static bool HasText(JsonElement record, string name, string expected) =>
        record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.ValueEquals(expected);

    private static long ReadNumber(JsonElement record, string name) =>
        record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out long number) ? number : 0;
}

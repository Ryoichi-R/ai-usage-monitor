using System.Text.Json;

namespace AiUsageMonitor.Core.Settings;

public sealed class FileSystemSettingsStore(string path) : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    public string Path { get; } = path;

    public void Dispose() => _saveGate.Dispose();

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await ReadAsync(Path, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException) { return new AppSettings(); }
        catch (DirectoryNotFoundException) { return new AppSettings(); }
        catch (JsonException)
        {
            try
            {
                return await ReadAsync(Path + ".bak", cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is JsonException or FileNotFoundException or DirectoryNotFoundException)
            {
                TryArchiveCorrupted();
                return new AppSettings();
            }
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        // 位置保存・設定ダイアログ保存・初回起動ウィザードなど複数経路から並行して
        // 呼ばれうる。直列化しないと同時書き込みで内容を取り違えたり、一時fileの
        // 奪い合いで失敗しうる。
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string temporary = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                FileStream stream = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None);
                await using (stream.ConfigureAwait(false))
                {
                    await JsonSerializer.SerializeAsync(stream, settings.Normalized(), JsonOptions, cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
                if (File.Exists(Path)) File.Replace(temporary, Path, Path + ".bak", true);
                else File.Move(temporary, Path);
            }
            catch
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (Exception cleanupException) when (
                    cleanupException is IOException or UnauthorizedAccessException)
                {
                }
                throw;
            }
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private void TryArchiveCorrupted()
    {
        try
        {
            string corrupted = Path + ".corrupt";
            if (File.Exists(corrupted)) File.Delete(corrupted);
            File.Move(Path, corrupted);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static async Task<AppSettings> ReadAsync(string path, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                return (await JsonSerializer.DeserializeAsync<AppSettings>(stream, JsonOptions, cancellationToken).ConfigureAwait(false)
                    ?? new AppSettings()).Normalized();
            }
            catch (IOException error) when (attempt < 20 && IsSharingViolation(error))
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool IsSharingViolation(IOException error) => OperatingSystem.IsWindows()
        ? (error.HResult & 0xffff) is 32 or 33
        : (error.HResult & 0xffff) is 11 or 35;
}

using System.Diagnostics;
using AiUsageMonitor.Platform;
using System.Reflection;
using AiUsageMonitor.Codex.Protocol;

namespace AiUsageMonitor.Codex.Process;

public sealed class CodexAppServerProcess : IAsyncDisposable
{
    private readonly CancellationTokenSource _processLifetime = new();
    private System.Diagnostics.Process? _process;
    private JsonRpcConnection? _connection;
    private Task? _stderrTask;
    private IDisposable? _lifetimeGuard;
    private IManagedProcessSession? _session;
    private int _disposed;

    public JsonRpcConnection Connection =>
        _connection ?? throw new InvalidOperationException("App server is not started.");

    public Task StartAsync(
        string executablePath,
        TimeSpan startupTimeout,
        CancellationToken cancellationToken) =>
        StartAsync(executablePath, null, startupTimeout, null, cancellationToken);

    public Task StartAsync(string executablePath, string? codexHomePath, TimeSpan startupTimeout,
        Func<System.Diagnostics.Process, IDisposable>? lifetimeGuardFactory, CancellationToken cancellationToken) =>
        StartAsync(executablePath, codexHomePath, startupTimeout, lifetimeGuardFactory, null, cancellationToken);

    public async Task StartAsync(
        string executablePath,
        string? codexHomePath,
        TimeSpan startupTimeout,
        Func<System.Diagnostics.Process, IDisposable>? lifetimeGuardFactory,
        IManagedProcessLauncher? processLauncher, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_process is not null || _session is not null)
            throw new InvalidOperationException("App server is already started.");

        using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        startupCts.CancelAfter(startupTimeout);
        startupCts.Token.ThrowIfCancellationRequested();
        try
        {
            var startInfo = new ProcessStartInfo(executablePath)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("app-server");
            if (codexHomePath is not null)
                startInfo.Environment["CODEX_HOME"] = codexHomePath;
            if (processLauncher is not null)
            {
                _session = await processLauncher.StartAsync(startInfo, startupCts.Token).ConfigureAwait(false);
                _stderrTask = DrainStderrAsync(_session.StandardError, _processLifetime.Token);
                _connection = new JsonRpcConnection(_session.StandardOutput, _session.StandardInput);
            }
            else
            {
                _process = new System.Diagnostics.Process { StartInfo = startInfo };
                if (!_process.Start())
                    throw new InvalidOperationException("Failed to start Codex app-server.");
                try
                {
                    _lifetimeGuard = lifetimeGuardFactory?.Invoke(_process);
                }
                catch
                {
                    if (!_process.HasExited)
                        _process.Kill(entireProcessTree: true);
                    await _process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                    throw;
                }

                _stderrTask = DrainStderrAsync(ReadOnDedicatedThread(_process.StandardError, "codex-app-server-stderr"),
                    _processLifetime.Token);
                _connection = new JsonRpcConnection(
                    ReadOnDedicatedThread(_process.StandardOutput, "codex-app-server-stdout"), _process.StandardInput);
            }
            _connection.Start();

            await _connection.RequestAsync(
                "initialize",
                new
                {
                    clientInfo = new
                    {
                        name = "ai-usage-monitor",
                        title = "AI Usage Monitor",
                        version = GetClientVersion(),
                    }
                },
                startupCts.Token).ConfigureAwait(false);
            await _connection.NotifyAsync("initialized", new { }, startupCts.Token).ConfigureAwait(false);
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static string GetClientVersion()
    {
        string? version = typeof(CodexAppServerProcess).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        return string.IsNullOrWhiteSpace(version) ? "0.0.0" : version;
    }

    // Windows redirection pipes cannot do overlapped I/O, so ReadAsync would hold a thread-pool thread
    // until the long-lived child writes. Two such reads per child exhaust the pool once several
    // app-servers run, delaying startup timers and response continuations by seconds.
    private static StreamReader ReadOnDedicatedThread(StreamReader processReader, string threadName) =>
        OperatingSystem.IsWindows()
            ? new StreamReader(new DedicatedThreadReadStream(processReader.BaseStream, threadName),
                processReader.CurrentEncoding, detectEncodingFromByteOrderMarks: true, bufferSize: 4096)
            : processReader;

    private static async Task DrainStderrAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        char[] buffer = new char[1024];
        try
        {
            while (await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false) > 0) { }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (IOException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // The connection, process and guard are released independently: a failure while closing
        // one of them must not leave the app-server process running or its lifetime guard open.
        if (_connection is not null)
        {
            try { await _connection.DisposeAsync().ConfigureAwait(false); }
            catch (Exception) { }
        }

        if (_process is not null)
        {
            try
            {
                _process.StandardInput.Close();
                using var exitTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
                try { await _process.WaitForExitAsync(exitTimeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    if (!_process.HasExited)
                        _process.Kill(entireProcessTree: true);
                    await _process.WaitForExitAsync().ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (
                exception is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
            {
            }
        }

        _processLifetime.Cancel();
        try
        {
            if (_session is not null) await _session.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (_stderrTask is not null)
            {
                // stderr is only drained; a pipe failure observed before shutdown is not actionable.
                try { await _stderrTask.ConfigureAwait(false); }
                catch (Exception) { }
            }
            _process?.Dispose();
            _lifetimeGuard?.Dispose();
            _processLifetime.Dispose();
        }
    }
}

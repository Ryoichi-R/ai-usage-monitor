using System.Runtime.Versioning;
using AiUsageMonitor.App.UI.Hosting;
using AiUsageMonitor.Platform.Mac;
using AiUsageMonitor.Claude.Mac;
using AiUsageMonitor.Claude.Cli;

namespace AiUsageMonitor.App.Mac;

/// <summary>macOS用composition root。App.UIの<see cref="WidgetHost"/>へPlatform.Macの実装を注入する（D9）。</summary>
[SupportedOSPlatform("macos")]
internal static class MacComposition
{
    public static WidgetHostServices Create(MacAppPathProvider paths, DiagnosticLog log, bool workStatusOnly = false)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(log);
        string baseDirectory = AppContext.BaseDirectory;
        var workspace = new AppPathClaudeWorkspace(paths);
        string helper = Path.Combine(baseDirectory, "ai-usage-process-supervisor");
        string journal = Path.Combine(paths.ApplicationSupportDirectory, "ProcessSessions");
        string bridge = Path.Combine(baseDirectory, "ai-usage-claude-statusline");
        var policy = new ClaudeLaunchPolicy(paths.UserHomeDirectory);
        var compatibility = new ClaudeCompatibilityStore(Path.Combine(paths.ApplicationSupportDirectory, "ClaudeCompatibility"),
            Path.Combine(paths.ApplicationSupportDirectory, "claude-active-quarantine"));
        return new WidgetHostServices
        {
            AppPaths = paths,
            WorkStatusOnly = workStatusOnly,
            ReadClaudeIdleSince = workStatusOnly ? null : new AiUsageMonitor.WorkStatus.ClaudeSessionStatus(
                paths.UserHomeDirectory, Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")).ReadIdleSince,
            UserProfile = paths.UserHomeDirectory,
            InheritedCodexHome = workStatusOnly ? null : Environment.GetEnvironmentVariable("CODEX_HOME"),
            Startup = workStatusOnly ? new AiUsageMonitor.Platform.NoStartupService() : new LaunchAgentStartupService(
                paths.LaunchAgentsDirectory,
                () => LaunchAgentStartupService.ResolveProgramArguments(
                    Environment.ProcessPath ?? throw new InvalidOperationException("The process path is unavailable."),
                    typeof(MacComposition).Assembly.Location)),
            ShellOpener = new MacShellOpener(),
            CreateLayerController = () => new MacWidgetLayerController(),
            ClaudeSourceFactory = configuration => new MacClaudeAutomaticSource(configuration.ExecutablePath,
                helper, journal, bridge, configuration.StartupTimeout, workspace, policy, compatibility, code => log.Write(code, null)),
            ClaudeWorkspace = workspace,
            ClaudeBridgePath = bridge,
            ClaudeSetupExample = ClaudeStatusLineBridge.CreateSetupExample(bridge),
            StartPowerResumeMonitor = workStatusOnly
                ? null : request => new MacPowerResumeMonitor(request, log.Write),
            CreateClaudeListener = () => new ClaudeUsageSocketListener(),
            CodexProcessLauncher = new MacManagedProcessLauncher(
                Path.Combine(baseDirectory, "ai-usage-process-supervisor"),
                Path.Combine(paths.ApplicationSupportDirectory, "ProcessSessions")),
            ResolveScreenStableId = screen =>
            {
                Avalonia.Platform.IPlatformHandle? handle = screen.TryGetPlatformHandle();
                return handle is null ? null : MacDisplayIdentity.TryGetStableId(handle.Handle, handle.HandleDescriptor);
            },
            ReadmePath = Path.GetFullPath(Path.Combine(baseDirectory, "..", "Resources", "README.md")),
            StatusIcon = MacStatusIcon.Create(),
            Diagnostic = log.Write,
        };
    }
}

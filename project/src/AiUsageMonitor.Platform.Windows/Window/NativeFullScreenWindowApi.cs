using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace AiUsageMonitor.Platform.Windows.Window;

[ExcludeFromCodeCoverage(
    Justification = "Thin user32/dwmapi interop boundary verified by detector tests and interactive UI testing.")]
internal sealed unsafe partial class NativeFullScreenWindowApi : IFullScreenWindowApi
{
    private const int GwlStyle = -16;
    private const uint DwmwaExtendedFrameBounds = 9;
    private const uint DwmwaCloaked = 14;
    private const int MaxClassNameLength = 256;

    private readonly IMonitorNativeApi _monitors;

    internal static NativeFullScreenWindowApi Instance { get; } = new(NativeMonitorApi.Instance);

    private NativeFullScreenWindowApi(IMonitorNativeApi monitors) => _monitors = monitors;

    public bool TryGetMonitors(ICollection<FullScreenMonitorInfo> monitors)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        var handles = new List<nint>();
        if (!_monitors.TryEnumerateMonitors(handles, out _)) return false;
        foreach (nint handle in handles)
        {
            if (!_monitors.TryGetMonitorInfo(handle, out NativeMonitorInfo info, out _)) return false;
            string id = _monitors.GetStableId(info.DeviceName) ?? info.DeviceName;
            monitors.Add(new FullScreenMonitorInfo(
                id,
                new PhysicalPixelRect(info.Bounds.Left, info.Bounds.Top, info.Bounds.Right, info.Bounds.Bottom),
                new PhysicalPixelRect(info.WorkingArea.Left, info.WorkingArea.Top, info.WorkingArea.Right, info.WorkingArea.Bottom),
                info.IsPrimary));
        }
        return true;
    }

    public nint GetForegroundWindow() => NativeMethods.GetForegroundWindow();

    public bool IsWindow(nint window) => window != 0 && NativeMethods.IsWindow(window);

    public bool TryGetProcessId(nint window, out uint processId)
    {
        uint thread = NativeMethods.GetWindowThreadProcessId(window, out processId);
        return thread != 0 && processId != 0;
    }

    public bool TryGetClassName(nint window, out string className)
    {
        char* buffer = stackalloc char[MaxClassNameLength];
        int length = NativeMethods.GetClassNameW(window, buffer, MaxClassNameLength);
        className = length > 0 ? new string(buffer, 0, length) : string.Empty;
        return length > 0;
    }

    public bool IsIconic(nint window) => NativeMethods.IsIconic(window);

    public bool IsZoomed(nint window) => NativeMethods.IsZoomed(window);

    public bool TryGetCloaked(nint window, out bool cloaked)
    {
        uint value = 0;
        int result = NativeMethods.DwmGetWindowAttribute(window, DwmwaCloaked, &value, sizeof(uint));
        cloaked = result >= 0 && value != 0;
        return result >= 0;
    }

    public bool TryGetFrameBounds(nint window, out PhysicalPixelRect bounds)
    {
        NativeMethods.RECT rect;
        int result = NativeMethods.DwmGetWindowAttribute(window, DwmwaExtendedFrameBounds, &rect, (uint)sizeof(NativeMethods.RECT));
        bounds = result >= 0 ? new PhysicalPixelRect(rect.Left, rect.Top, rect.Right, rect.Bottom) : default;
        return result >= 0;
    }

    public bool TryGetStyle(nint window, out long style)
    {
        nint value = NativeMethods.GetWindowLongPtrW(window, GwlStyle);
        int error = Marshal.GetLastPInvokeError();
        style = value;
        return value != 0 || error == 0;
    }

    private static partial class NativeMethods
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct RECT
        {
            internal int Left;
            internal int Top;
            internal int Right;
            internal int Bottom;
        }

        [LibraryImport("user32.dll")]
        internal static partial nint GetForegroundWindow();

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool IsWindow(nint window);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool IsIconic(nint window);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool IsZoomed(nint window);

        [LibraryImport("user32.dll", SetLastError = true)]
        internal static partial uint GetWindowThreadProcessId(nint window, out uint processId);

        [LibraryImport("user32.dll", SetLastError = true)]
        internal static partial int GetClassNameW(nint window, char* className, int maxCount);

        [LibraryImport("user32.dll", SetLastError = true)]
        internal static partial nint GetWindowLongPtrW(nint window, int index);

        [LibraryImport("dwmapi.dll")]
        internal static partial int DwmGetWindowAttribute(nint window, uint attribute, void* value, uint size);
    }
}

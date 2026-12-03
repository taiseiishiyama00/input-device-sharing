using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Platform.Windows.Native;

namespace InputDeviceSharing.Platform.Windows.Display;

/// <summary>
/// Win32 API (<c>EnumDisplayMonitors</c>, <c>GetMonitorInfo</c>, <c>GetCursorPos</c>, <c>SetCursorPos</c>)
/// を用いて物理ピクセルベースのディスプレイ構成とカーソル座標を提供する。
/// </summary>
public sealed class Win32DisplayTopologyProvider : IDisplayTopologyProvider
{
    public unsafe IReadOnlyList<MonitorRect> GetMonitors()
    {
        var monitors = new List<MonitorRect>();
        GCHandle handle = GCHandle.Alloc(monitors);
        try
        {
            bool succeeded = NativeMethods.EnumDisplayMonitors(
                IntPtr.Zero,
                IntPtr.Zero,
                &MonitorEnumCallback,
                GCHandle.ToIntPtr(handle));

            if (!succeeded && monitors.Count == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "EnumDisplayMonitors failed.");
            }
        }
        finally
        {
            handle.Free();
        }

        return monitors;
    }

    public PointInt GetCursorPosition()
    {
        if (!NativeMethods.GetCursorPos(out NativeMethods.POINT pt))
        {
            return default;
        }

        return new PointInt(pt.X, pt.Y);
    }

    public void SetCursorPosition(PointInt position)
    {
        _ = NativeMethods.SetCursorPos(position.X, position.Y);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int MonitorEnumCallback(
        nint hMonitor,
        nint hdcMonitor,
        NativeMethods.RECT* lprcMonitor,
        nint dwData)
    {
        if (dwData == IntPtr.Zero)
        {
            return 1;
        }

        var handle = GCHandle.FromIntPtr(dwData);
        if (handle.Target is not List<MonitorRect> monitors)
        {
            return 1;
        }

        var info = new NativeMethods.MONITORINFO
        {
            CbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>(),
        };

        if (NativeMethods.GetMonitorInfo(hMonitor, ref info))
        {
            bool isPrimary = (info.DwFlags & NativeMethods.MonitorInfoPrimary) != 0;
            monitors.Add(new MonitorRect(
                info.RcMonitor.Left,
                info.RcMonitor.Top,
                info.RcMonitor.Right,
                info.RcMonitor.Bottom,
                isPrimary));
        }

        return 1;
    }
}

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using InputDeviceSharing.Platform.Windows.Native;

namespace InputDeviceSharing.Platform.Windows.Display;

public enum SoftwareCursorMode
{
    /// <summary>
    /// RDP セッション、物理マウス未接続、または OS ハードウェアカーソル非表示時に自動でソフトウェアカーソルを描画する。
    /// </summary>
    Auto = 0,

    /// <summary>
    /// リモート操作受信中は常にソフトウェアカーソルを描画する。
    /// </summary>
    AlwaysOn = 1,

    /// <summary>
    /// ソフトウェアカーソルを描画しない。
    /// </summary>
    Off = 2,
}

/// <summary>
/// RDP セッションやマウス未接続 PC でハードウェアカーソルが表示されない問題を解消するための、
/// クリック透過・非アクティブ化・最前面レイヤードウィンドウ方式のソフトウェアカーソル描画器。
/// </summary>
public sealed class SoftwareCursorOverlay : IDisposable
{
    private const int CursorSize = 24;
    private const uint WmUpdateCursorPos = NativeMethods.WmApp + 1;
    private const uint WmHideCursor = NativeMethods.WmApp + 2;
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(2);

    // 24x24 の明瞭な矢印カーソルパターン ('B'=黒縁, 'W'=白塗り, '.'=透明)
    private static readonly string[] ArrowBitmapPattern =
    [
        "B.......................",
        "BB......................",
        "BWB.....................",
        "BWWB....................",
        "BWWWB...................",
        "BWWWWB..................",
        "BWWWWWB.................",
        "BWWWWWWB................",
        "BWWWWWWWB...............",
        "BWWWWWWWWB..............",
        "BWWWWWWWWWB.............",
        "BWWWWWWWWWWB............",
        "BWWWWWWBBBBBB...........",
        "BWWWBWWB................",
        "BWWB.BWWB...............",
        "BWB..BWWB...............",
        "BB....BWWB..............",
        "B.....BWWB..............",
        ".......BWWB.............",
        ".......BWWB.............",
        "........BB..............",
        "........................",
        "........................",
        "........................",
    ];

    private readonly Lock _lifecycleLock = new();
    private SoftwareCursorMode _mode;
    private Thread? _windowThread;
    private uint _windowThreadId;
    private nint _hwnd;
    private long _packedTargetPos;
    private int _visibleRequested;
    private int _disposed;

    public SoftwareCursorOverlay(SoftwareCursorMode mode = SoftwareCursorMode.Auto)
    {
        _mode = mode;
    }

    public SoftwareCursorMode Mode
    {
        get => _mode;
        set
        {
            _mode = value;
            if (!ShouldDrawForCurrentEnvironment(value))
            {
                Hide();
            }
        }
    }

    public bool IsWindowCreated => Volatile.Read(ref _hwnd) != IntPtr.Zero;

    public bool IsActiveForCurrentEnvironment => ShouldDrawForCurrentEnvironment(_mode);

    public static bool ShouldDrawForCurrentEnvironment(SoftwareCursorMode mode) => mode switch
    {
        SoftwareCursorMode.Off => false,
        SoftwareCursorMode.AlwaysOn => true,
        SoftwareCursorMode.Auto => IsRemoteSession() || !IsPhysicalMousePresent() || !IsHardwareCursorVisible(),
        _ => false,
    };

    public static bool IsRemoteSession()
        => NativeMethods.GetSystemMetrics(NativeMethods.SmRemoteSession) != 0;

    public static bool IsPhysicalMousePresent()
        => NativeMethods.GetSystemMetrics(NativeMethods.SmMousePresent) != 0;

    public static bool IsHardwareCursorVisible()
    {
        var ci = new NativeMethods.CURSORINFO
        {
            CbSize = (uint)Marshal.SizeOf<NativeMethods.CURSORINFO>(),
        };

        return NativeMethods.GetCursorInfo(ref ci) &&
               (ci.Flags & NativeMethods.CursorShowing) != 0 &&
               ci.HCursor != IntPtr.Zero;
    }

    public void ShowAt(int x, int y)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!ShouldDrawForCurrentEnvironment(_mode))
        {
            Hide();
            return;
        }

        EnsureStarted();

        Interlocked.Exchange(ref _packedTargetPos, PackPoint(x, y));
        Volatile.Write(ref _visibleRequested, 1);

        nint hwnd = Volatile.Read(ref _hwnd);
        if (hwnd != IntPtr.Zero)
        {
            _ = NativeMethods.PostMessage(hwnd, WmUpdateCursorPos, 0, IntPtr.Zero);
        }
    }

    public void Hide()
    {
        Volatile.Write(ref _visibleRequested, 0);

        nint hwnd = Volatile.Read(ref _hwnd);
        if (hwnd != IntPtr.Zero)
        {
            _ = NativeMethods.PostMessage(hwnd, WmHideCursor, 0, IntPtr.Zero);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_lifecycleLock)
        {
            Volatile.Write(ref _visibleRequested, 0);

            uint threadId = Volatile.Read(ref _windowThreadId);
            if (threadId != 0)
            {
                _ = NativeMethods.PostThreadMessage(threadId, NativeMethods.WmQuit, 0, IntPtr.Zero);
            }

            Thread? thread = _windowThread;
            _windowThread = null;
            if (thread is not null && thread != Thread.CurrentThread && thread.IsAlive)
            {
                thread.Join(ShutdownTimeout);
            }
        }
    }

    private void EnsureStarted()
    {
        if (Volatile.Read(ref _hwnd) != IntPtr.Zero)
        {
            return;
        }

        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _windowThread is not null)
            {
                return;
            }

            using var readySignal = new ManualResetEventSlim(false);
            var thread = new Thread(() => RunOverlayWindowLoop(readySignal))
            {
                IsBackground = true,
                Name = "SoftwareCursorOverlayLoop",
            };

            _windowThread = thread;
            thread.Start();
            readySignal.Wait(ShutdownTimeout);
        }
    }

    private unsafe void RunOverlayWindowLoop(ManualResetEventSlim readySignal)
    {
        nint hInstance = NativeMethods.GetModuleHandle(null);
        string className = $"IdsSoftCursor_{Environment.ProcessId}_{Guid.NewGuid():N}";
        nint classNamePtr = IntPtr.Zero;
        bool classRegistered = false;
        nint hwnd = IntPtr.Zero;

        try
        {
            uint threadId = NativeMethods.GetCurrentThreadId();
            Volatile.Write(ref _windowThreadId, threadId);
            _ = NativeMethods.PeekMessage(out _, IntPtr.Zero, 0, 0, NativeMethods.PmNoRemove);

            classNamePtr = Marshal.StringToHGlobalUni(className);
            var wndClass = new NativeMethods.WNDCLASSEXW
            {
                CbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
                LpfnWndProc = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint>)&OverlayWndProc,
                HInstance = hInstance,
                LpszClassName = classNamePtr,
            };

            if (NativeMethods.RegisterClassEx(ref wndClass) == 0)
            {
                readySignal.Set();
                return;
            }

            classRegistered = true;

            uint exStyle = NativeMethods.WsExLayered
                         | NativeMethods.WsExTransparent
                         | NativeMethods.WsExTopMost
                         | NativeMethods.WsExToolWindow
                         | NativeMethods.WsExNoActivate;

            hwnd = NativeMethods.CreateWindowEx(
                exStyle,
                className,
                string.Empty,
                NativeMethods.WsPopup,
                0,
                0,
                CursorSize,
                CursorSize,
                IntPtr.Zero,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);

            if (hwnd == IntPtr.Zero)
            {
                readySignal.Set();
                return;
            }

            ApplyCursorBitmap(hwnd);
            Volatile.Write(ref _hwnd, hwnd);
            readySignal.Set();

            while (NativeMethods.GetMessage(out NativeMethods.MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.Message == WmUpdateCursorPos)
                {
                    if (Volatile.Read(ref _visibleRequested) != 0)
                    {
                        (int x, int y) = UnpackPoint(Interlocked.Read(ref _packedTargetPos));
                        _ = NativeMethods.SetWindowPos(
                            hwnd,
                            NativeMethods.HwndTopMost,
                            x,
                            y,
                            0,
                            0,
                            NativeMethods.SwpNoSize | NativeMethods.SwpNoActivate | NativeMethods.SwpShowWindow);
                    }

                    continue;
                }

                if (msg.Message == WmHideCursor)
                {
                    _ = NativeMethods.ShowWindow(hwnd, NativeMethods.SwHide);
                    continue;
                }

                _ = NativeMethods.TranslateMessage(ref msg);
                _ = NativeMethods.DispatchMessage(ref msg);
            }
        }
        finally
        {
            Volatile.Write(ref _hwnd, IntPtr.Zero);
            Volatile.Write(ref _windowThreadId, 0);

            if (hwnd != IntPtr.Zero)
            {
                _ = NativeMethods.DestroyWindow(hwnd);
            }

            if (classRegistered)
            {
                _ = NativeMethods.UnregisterClass(className, hInstance);
            }

            if (classNamePtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(classNamePtr);
            }

            if (!readySignal.IsSet)
            {
                readySignal.Set();
            }
        }
    }

    private static unsafe void ApplyCursorBitmap(nint hwnd)
    {
        nint screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            return;
        }

        nint memDc = IntPtr.Zero;
        nint dib = IntPtr.Zero;
        nint prevObj = IntPtr.Zero;

        try
        {
            memDc = NativeMethods.CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
            {
                return;
            }

            var bmi = new NativeMethods.BITMAPINFO
            {
                BmiHeader = new NativeMethods.BITMAPINFOHEADER
                {
                    BiSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                    BiWidth = CursorSize,
                    BiHeight = -CursorSize, // top-down DIB
                    BiPlanes = 1,
                    BiBitCount = 32,
                    BiCompression = NativeMethods.BiRgb,
                },
            };

            dib = NativeMethods.CreateDIBSection(memDc, ref bmi, NativeMethods.DibRgbColors, out nint bitsPtr, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bitsPtr == IntPtr.Zero)
            {
                return;
            }

            uint* pixels = (uint*)bitsPtr;
            for (int row = 0; row < CursorSize; row++)
            {
                string line = ArrowBitmapPattern[row];
                for (int col = 0; col < CursorSize; col++)
                {
                    pixels[(row * CursorSize) + col] = line[col] switch
                    {
                        'B' => 0xFF000000u, // 不透明黒縁 (BGRA)
                        'W' => 0xFFFFFFFFu, // 不透明白塗り (BGRA)
                        _ => 0x00000000u,   // 完全透明
                    };
                }
            }

            prevObj = NativeMethods.SelectObject(memDc, dib);

            var dstPt = new NativeMethods.POINT { X = 0, Y = 0 };
            var srcPt = new NativeMethods.POINT { X = 0, Y = 0 };
            var size = new NativeMethods.SIZE { Cx = CursorSize, Cy = CursorSize };
            var blend = new NativeMethods.BLENDFUNCTION
            {
                BlendOp = NativeMethods.AcSrcOver,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = NativeMethods.AcSrcAlpha,
            };

            _ = NativeMethods.UpdateLayeredWindow(
                hwnd,
                screenDc,
                ref dstPt,
                ref size,
                memDc,
                ref srcPt,
                0,
                ref blend,
                NativeMethods.UlwAlpha);
        }
        finally
        {
            if (prevObj != IntPtr.Zero && memDc != IntPtr.Zero)
            {
                _ = NativeMethods.SelectObject(memDc, prevObj);
            }

            if (dib != IntPtr.Zero)
            {
                _ = NativeMethods.DeleteObject(dib);
            }

            if (memDc != IntPtr.Zero)
            {
                _ = NativeMethods.DeleteDC(memDc);
            }

            _ = NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint OverlayWndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
        => NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);

    private static long PackPoint(int x, int y)
        => ((long)x << 32) | (uint)y;

    private static (int X, int Y) UnpackPoint(long packed)
        => ((int)(packed >> 32), unchecked((int)packed));
}

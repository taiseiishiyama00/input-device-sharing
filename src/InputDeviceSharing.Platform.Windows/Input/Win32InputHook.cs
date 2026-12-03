using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Platform.Windows.Native;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Platform.Windows.Input;

/// <summary>
/// <c>WH_MOUSE_LL</c> / <c>WH_KEYBOARD_LL</c> を専用メッセージループスレッドで管理する
/// <see cref="IInputCapture"/> 実装。
/// フックコールバック内では I/O やブロッキングロックを行わず、有界 <see cref="Channel{T}"/> へ
/// 構造体を <c>TryWrite</c> するだけにとどめる。
/// </summary>
public sealed class Win32InputHook : IInputCapture
{
    private const int DefaultChannelCapacity = 2048;
    private static readonly TimeSpan ShutdownJoinTimeout = TimeSpan.FromSeconds(2);

    private readonly Lock _lifecycleLock = new();
    private readonly EmergencyHotkeyDetector _emergencyHotkeyDetector = new();

    // GC によるデリゲート回収を防ぐためインスタンスフィールドでルート保持する
    private readonly LowLevelHookProc _mouseHookProc;
    private readonly LowLevelHookProc _keyboardHookProc;

    private Thread? _hookThread;
    private uint _hookThreadId;
    private nint _mouseHookHandle;
    private nint _keyboardHookHandle;

    private Channel<HookEventItem>? _eventChannel;
    private CancellationTokenSource? _consumerCts;
    private Task? _consumerTask;

    private bool _suppressLocalInput;
    private long _suppressionEpoch;
    private long _packedAnchor;
    private long _packedLastCursor;
    private bool _hasLastCursor;
    private bool _disposed;

    public Win32InputHook()
    {
        _mouseHookProc = MouseHookCallback;
        _keyboardHookProc = KeyboardHookCallback;
    }

    public event Action<MouseMoveEvent>? MouseMoved;

    public event Action<MouseButtonEvent>? MouseButtonChanged;

    public event Action<MouseWheelEvent>? MouseWheelScrolled;

    public event Action<KeyboardInputEvent>? KeyChanged;

    public event Action? EmergencyReturnTriggered;

    public void Start()
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_hookThread is not null)
            {
                return;
            }

            Volatile.Write(ref _suppressLocalInput, false);
            Volatile.Write(ref _hasLastCursor, false);
            _emergencyHotkeyDetector.Reset();

            var channel = Channel.CreateBounded<HookEventItem>(new BoundedChannelOptions(DefaultChannelCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            });

            var cts = new CancellationTokenSource();
            using var startedSignal = new ManualResetEventSlim(false);
            Exception? startupError = null;

            _eventChannel = channel;
            _consumerCts = cts;
            _consumerTask = Task.Run(() => ConsumeEventsAsync(channel.Reader, cts.Token));

            var thread = new Thread(() => RunHookMessageLoop(startedSignal, error => startupError = error))
            {
                IsBackground = true,
                Name = "Win32InputHookLoop",
            };

            _hookThread = thread;
            thread.Start();

            startedSignal.Wait();

            if (startupError is not null)
            {
                StopLocked();
                throw startupError;
            }
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            StopLocked();
        }
    }

    public void SetSuppressLocalInput(bool suppress, PointInt? anchorPosition = null)
    {
        if (suppress)
        {
            PointInt requestedAnchor;
            if (anchorPosition.HasValue)
            {
                requestedAnchor = anchorPosition.Value;
                _ = NativeMethods.SetCursorPos(requestedAnchor.X, requestedAnchor.Y);
            }
            else if (NativeMethods.GetCursorPos(out NativeMethods.POINT pt))
            {
                requestedAnchor = new PointInt(pt.X, pt.Y);
            }
            else
            {
                requestedAnchor = new PointInt(0, 0);
            }

            // SetCursorPos 後の実際の OS カーソル位置を基準アンカーに採用し、
            // 昇格ウィンドウや DPI 補正による 1px 以上のズレ・巨大デルタ暴走を防ぐ。
            PointInt effectiveAnchor = NativeMethods.GetCursorPos(out NativeMethods.POINT actualPt)
                ? new PointInt(actualPt.X, actualPt.Y)
                : requestedAnchor;

            Interlocked.Exchange(ref _packedAnchor, PackPoint(effectiveAnchor.X, effectiveAnchor.Y));
            Interlocked.Increment(ref _suppressionEpoch);
            Volatile.Write(ref _suppressLocalInput, true);
        }
        else
        {
            Volatile.Write(ref _suppressLocalInput, false);
            Interlocked.Increment(ref _suppressionEpoch);
            Volatile.Write(ref _hasLastCursor, false);
            _emergencyHotkeyDetector.Reset();
        }
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopLocked();
        }
    }

    private void StopLocked()
    {
        Volatile.Write(ref _suppressLocalInput, false);
        Volatile.Write(ref _hasLastCursor, false);
        _emergencyHotkeyDetector.Reset();

        uint threadId = Volatile.Read(ref _hookThreadId);
        if (threadId != 0)
        {
            _ = NativeMethods.PostThreadMessage(threadId, NativeMethods.WmQuit, 0, IntPtr.Zero);
        }

        Thread? thread = _hookThread;
        _hookThread = null;

        if (thread is not null && thread != Thread.CurrentThread && thread.IsAlive)
        {
            thread.Join(ShutdownJoinTimeout);
        }

        Channel<HookEventItem>? channel = _eventChannel;
        _eventChannel = null;
        channel?.Writer.TryComplete();

        CancellationTokenSource? cts = _consumerCts;
        _consumerCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        Task? consumerTask = _consumerTask;
        _consumerTask = null;
        if (consumerTask is not null)
        {
            try
            {
                consumerTask.Wait(ShutdownJoinTimeout);
            }
            catch (AggregateException)
            {
            }
        }

        cts?.Dispose();
    }

    private void RunHookMessageLoop(ManualResetEventSlim startedSignal, Action<Exception> reportError)
    {
        nint mouseHook = IntPtr.Zero;
        nint keyboardHook = IntPtr.Zero;

        try
        {
            uint threadId = NativeMethods.GetCurrentThreadId();
            Volatile.Write(ref _hookThreadId, threadId);

            // メッセージキューを事前に生成して PostThreadMessage(WM_QUIT) の取りこぼしを防ぐ
            _ = NativeMethods.PeekMessage(out _, IntPtr.Zero, 0, 0, NativeMethods.PmNoRemove);

            nint moduleHandle = NativeMethods.GetModuleHandle(null);
            nint mouseProcPtr = Marshal.GetFunctionPointerForDelegate(_mouseHookProc);
            nint keyboardProcPtr = Marshal.GetFunctionPointerForDelegate(_keyboardHookProc);

            mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WhMouseLl, mouseProcPtr, moduleHandle, 0);
            if (mouseHook == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to install WH_MOUSE_LL hook.");
            }

            Volatile.Write(ref _mouseHookHandle, mouseHook);

            keyboardHook = NativeMethods.SetWindowsHookEx(NativeMethods.WhKeyboardLl, keyboardProcPtr, moduleHandle, 0);
            if (keyboardHook == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to install WH_KEYBOARD_LL hook.");
            }

            Volatile.Write(ref _keyboardHookHandle, keyboardHook);
            startedSignal.Set();

            while (NativeMethods.GetMessage(out NativeMethods.MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                _ = NativeMethods.TranslateMessage(ref msg);
                _ = NativeMethods.DispatchMessage(ref msg);
            }
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _suppressLocalInput, false);
            if (!startedSignal.IsSet)
            {
                reportError(ex);
                startedSignal.Set();
            }
        }
        finally
        {
            Volatile.Write(ref _suppressLocalInput, false);

            if (keyboardHook != IntPtr.Zero)
            {
                _ = NativeMethods.UnhookWindowsHookEx(keyboardHook);
                Volatile.Write(ref _keyboardHookHandle, IntPtr.Zero);
            }

            if (mouseHook != IntPtr.Zero)
            {
                _ = NativeMethods.UnhookWindowsHookEx(mouseHook);
                Volatile.Write(ref _mouseHookHandle, IntPtr.Zero);
            }

            Volatile.Write(ref _hookThreadId, 0);
            GC.KeepAlive(_mouseHookProc);
            GC.KeepAlive(_keyboardHookProc);
        }
    }

    private unsafe nint KeyboardHookCallback(int nCode, nint wParam, nint lParam)
    {
        nint hookHandle = Volatile.Read(ref _keyboardHookHandle);

        try
        {
            if (nCode >= 0 && lParam != IntPtr.Zero)
            {
                NativeMethods.KBDLLHOOKSTRUCT kbd = *(NativeMethods.KBDLLHOOKSTRUCT*)lParam;

                if (!Win32KeyMapper.IsInjected(kbd.Flags))
                {
                    uint msg = unchecked((uint)wParam);
                    bool isKeyDownMsg = msg is NativeMethods.WmKeyDown or NativeMethods.WmSysKeyDown;
                    bool isKeyUpMsg = msg is NativeMethods.WmKeyUp or NativeMethods.WmSysKeyUp;

                    if (isKeyDownMsg || isKeyUpMsg)
                    {
                        bool isKeyUp = isKeyUpMsg || (kbd.Flags & Win32KeyMapper.LlkhfUp) != 0;
                        ushort vk = unchecked((ushort)kbd.VkCode);

                        // 最上位で緊急復帰ホットキーを評価（抑止フラグより前）
                        if (_emergencyHotkeyDetector.ProcessKey(vk, isKeyUp))
                        {
                            Volatile.Write(ref _suppressLocalInput, false);
                            _eventChannel?.Writer.TryWrite(HookEventItem.EmergencyReturn());
                            return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);
                        }

                        if (Volatile.Read(ref _suppressLocalInput))
                        {
                            long epoch = Volatile.Read(ref _suppressionEpoch);
                            KeyboardInputEvent keyEvent = Win32KeyMapper.FromHook(
                                kbd.VkCode,
                                kbd.ScanCode,
                                kbd.Flags,
                                isKeyUp);

                            _eventChannel?.Writer.TryWrite(HookEventItem.Key(keyEvent, epoch));
                            return (nint)1;
                        }
                    }
                }
            }
        }
        catch
        {
            // フェイルセーフ: 例外時は即座にローカル抑止を解除する
            Volatile.Write(ref _suppressLocalInput, false);
        }

        return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);
    }

    private unsafe nint MouseHookCallback(int nCode, nint wParam, nint lParam)
    {
        nint hookHandle = Volatile.Read(ref _mouseHookHandle);

        try
        {
            if (nCode >= 0 && lParam != IntPtr.Zero)
            {
                NativeMethods.MSLLHOOKSTRUCT ms = *(NativeMethods.MSLLHOOKSTRUCT*)lParam;

                if ((ms.Flags & (NativeMethods.LlmhfInjected | NativeMethods.LlmhfLowerIlInjected)) == 0)
                {
                    uint msg = unchecked((uint)wParam);
                    bool suppress = Volatile.Read(ref _suppressLocalInput);

                    if (msg == NativeMethods.WmMouseMove)
                    {
                        long epoch = Volatile.Read(ref _suppressionEpoch);
                        if (suppress)
                        {
                            // ライブ OS カーソル位置を基準にして差分を算出することで、
                            // SetCursorPos 失敗・他アプリによる移動時にも巨大デルタ暴走を防ぐ。
                            int refX;
                            int refY;
                            if (NativeMethods.GetCursorPos(out NativeMethods.POINT currentOsPt))
                            {
                                refX = currentOsPt.X;
                                refY = currentOsPt.Y;
                            }
                            else
                            {
                                (refX, refY) = UnpackPoint(Interlocked.Read(ref _packedAnchor));
                            }

                            if (AnchorDeltaCalculator.TryCalculateDelta(
                                    ms.Pt.X,
                                    ms.Pt.Y,
                                    refX,
                                    refY,
                                    out int dx,
                                    out int dy))
                            {
                                _eventChannel?.Writer.TryWrite(
                                    HookEventItem.MouseMove(new MouseMoveEvent(ms.Pt.X, ms.Pt.Y, dx, dy), epoch));
                            }

                            // 抑止中は必ず OS 側のカーソル移動を止めてアンカーに留める
                            return (nint)1;
                        }
                        else
                        {
                            int dx = 0;
                            int dy = 0;
                            long currentPacked = PackPoint(ms.Pt.X, ms.Pt.Y);
                            if (Volatile.Read(ref _hasLastCursor))
                            {
                                long prevPacked = Interlocked.Exchange(ref _packedLastCursor, currentPacked);
                                (int prevX, int prevY) = UnpackPoint(prevPacked);
                                dx = ms.Pt.X - prevX;
                                dy = ms.Pt.Y - prevY;
                            }
                            else
                            {
                                Interlocked.Exchange(ref _packedLastCursor, currentPacked);
                                Volatile.Write(ref _hasLastCursor, true);
                            }

                            _eventChannel?.Writer.TryWrite(
                                HookEventItem.MouseMove(new MouseMoveEvent(ms.Pt.X, ms.Pt.Y, dx, dy), epoch));
                        }
                    }
                    else if (suppress)
                    {
                        long epoch = Volatile.Read(ref _suppressionEpoch);
                        if (TryMapMouseButton(msg, ms.MouseData, out MouseButton button, out bool isDown))
                        {
                            _eventChannel?.Writer.TryWrite(
                                HookEventItem.MouseButton(new MouseButtonEvent(button, isDown), epoch));
                            return (nint)1;
                        }

                        if (msg == NativeMethods.WmMouseWheel)
                        {
                            short deltaY = unchecked((short)((ms.MouseData >> 16) & 0xFFFF));
                            _eventChannel?.Writer.TryWrite(
                                HookEventItem.MouseWheel(new MouseWheelEvent(0, deltaY), epoch));
                            return (nint)1;
                        }

                        if (msg == NativeMethods.WmMouseHWheel)
                        {
                            short deltaX = unchecked((short)((ms.MouseData >> 16) & 0xFFFF));
                            _eventChannel?.Writer.TryWrite(
                                HookEventItem.MouseWheel(new MouseWheelEvent(deltaX, 0), epoch));
                            return (nint)1;
                        }
                    }
                }
            }
        }
        catch
        {
            // フェイルセーフ: 例外時は即座にローカル抑止を解除する
            Volatile.Write(ref _suppressLocalInput, false);
        }

        return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);
    }

    private async Task ConsumeEventsAsync(ChannelReader<HookEventItem> reader, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (HookEventItem item in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    if (item.Kind != HookEventKind.EmergencyReturn &&
                        item.Epoch != Volatile.Read(ref _suppressionEpoch))
                    {
                        continue;
                    }

                    switch (item.Kind)
                    {
                        case HookEventKind.MouseMove:
                            MouseMoved?.Invoke(new MouseMoveEvent(item.X, item.Y, item.DeltaX, item.DeltaY));
                            break;
                        case HookEventKind.MouseButton:
                            MouseButtonChanged?.Invoke(new MouseButtonEvent(item.Button, item.IsDown));
                            break;
                        case HookEventKind.MouseWheel:
                            MouseWheelScrolled?.Invoke(new MouseWheelEvent(item.DeltaX, item.DeltaY));
                            break;
                        case HookEventKind.Key:
                            KeyChanged?.Invoke(new KeyboardInputEvent(item.VirtualKey, item.ScanCode, item.KeyFlags));
                            break;
                        case HookEventKind.EmergencyReturn:
                            EmergencyReturnTriggered?.Invoke();
                            break;
                    }
                }
                catch
                {
                    // ハンドラ例外時もロックアウトさせない
                    Volatile.Write(ref _suppressLocalInput, false);
                    uint threadId = Volatile.Read(ref _hookThreadId);
                    if (threadId != 0)
                    {
                        _ = NativeMethods.PostThreadMessage(threadId, NativeMethods.WmQuit, 0, IntPtr.Zero);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static bool TryMapMouseButton(uint message, uint mouseData, out MouseButton button, out bool isDown)
    {
        switch (message)
        {
            case NativeMethods.WmLButtonDown:
                button = MouseButton.Left;
                isDown = true;
                return true;
            case NativeMethods.WmLButtonUp:
                button = MouseButton.Left;
                isDown = false;
                return true;
            case NativeMethods.WmRButtonDown:
                button = MouseButton.Right;
                isDown = true;
                return true;
            case NativeMethods.WmRButtonUp:
                button = MouseButton.Right;
                isDown = false;
                return true;
            case NativeMethods.WmMButtonDown:
                button = MouseButton.Middle;
                isDown = true;
                return true;
            case NativeMethods.WmMButtonUp:
                button = MouseButton.Middle;
                isDown = false;
                return true;
            case NativeMethods.WmXButtonDown:
            case NativeMethods.WmXButtonUp:
                uint xButton = (mouseData >> 16) & 0xFFFF;
                isDown = message == NativeMethods.WmXButtonDown;
                if (xButton == NativeMethods.XButton1)
                {
                    button = MouseButton.XButton1;
                    return true;
                }

                if (xButton == NativeMethods.XButton2)
                {
                    button = MouseButton.XButton2;
                    return true;
                }

                button = default;
                return false;
            default:
                button = default;
                isDown = false;
                return false;
        }
    }

    private static long PackPoint(int x, int y)
        => ((long)x << 32) | (uint)y;

    private static (int X, int Y) UnpackPoint(long packed)
        => ((int)(packed >> 32), unchecked((int)packed));

    private enum HookEventKind : byte
    {
        MouseMove = 1,
        MouseButton = 2,
        MouseWheel = 3,
        Key = 4,
        EmergencyReturn = 5,
    }

    private readonly struct HookEventItem
    {
        public HookEventKind Kind { get; init; }

        public long Epoch { get; init; }

        public int X { get; init; }

        public int Y { get; init; }

        public int DeltaX { get; init; }

        public int DeltaY { get; init; }

        public MouseButton Button { get; init; }

        public bool IsDown { get; init; }

        public ushort VirtualKey { get; init; }

        public ushort ScanCode { get; init; }

        public KeyFlags KeyFlags { get; init; }

        public static HookEventItem MouseMove(MouseMoveEvent e, long epoch) => new()
        {
            Kind = HookEventKind.MouseMove,
            Epoch = epoch,
            X = e.X,
            Y = e.Y,
            DeltaX = e.DeltaX,
            DeltaY = e.DeltaY,
        };

        public static HookEventItem MouseButton(MouseButtonEvent e, long epoch) => new()
        {
            Kind = HookEventKind.MouseButton,
            Epoch = epoch,
            Button = e.Button,
            IsDown = e.IsDown,
        };

        public static HookEventItem MouseWheel(MouseWheelEvent e, long epoch) => new()
        {
            Kind = HookEventKind.MouseWheel,
            Epoch = epoch,
            DeltaX = e.DeltaX,
            DeltaY = e.DeltaY,
        };

        public static HookEventItem Key(KeyboardInputEvent e, long epoch) => new()
        {
            Kind = HookEventKind.Key,
            Epoch = epoch,
            VirtualKey = e.VirtualKey,
            ScanCode = e.ScanCode,
            KeyFlags = e.Flags,
        };

        public static HookEventItem EmergencyReturn() => new()
        {
            Kind = HookEventKind.EmergencyReturn,
        };
    }
}

using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using InputDeviceSharing.Core.Abstractions;
using InputDeviceSharing.Platform.Windows.Native;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Platform.Windows.Clipboard;

/// <summary>
/// Win32 メッセージ専用ウィンドウ（<c>HWND_MESSAGE</c>）と <c>AddClipboardFormatListener</c> を用いた
/// <see cref="IClipboardProvider"/> の Windows 実装。
/// 専用の STA スレッド上でクリップボード監視・読み書きを行い、
/// 購読者への通知は非同期チャネル経由でメッセージループ外へディスパッチする。
/// </summary>
public sealed class Win32ClipboardProvider : IClipboardProvider
{
    private const uint WmInvokeWork = NativeMethods.WmApp + 1;
    private const int MaxOpenClipboardAttempts = 8;
    private const int OpenClipboardRetryDelayMs = 15;
    private static readonly TimeSpan LifecycleTimeout = TimeSpan.FromSeconds(5);

    [ThreadStatic]
    private static Win32ClipboardProvider? s_currentThreadInstance;

    private readonly int _maxRawBytes;
    private readonly Lock _lifecycleLock = new();
    private readonly ConcurrentQueue<ClipboardWorkItem> _workQueue = new();

    private Thread? _clipboardThread;
    private uint _clipboardThreadId;
    private nint _hwnd;
    private Channel<ClipboardPayload>? _eventChannel;
    private Task? _eventDispatcherTask;
    private int _disposed;

    // 自己適用（SetContentAsync）による WM_CLIPBOARDUPDATE の再帰通知を抑止するための STA スレッド専用状態
    private bool _isApplyingRemoteUpdate;
    private bool _hasSuppressedSequenceNumber;
    private uint _suppressedSequenceNumber;

    public Win32ClipboardProvider(int maxRawBytes = ProtocolConstants.DefaultMaxClipboardBytes * 4)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRawBytes);
        _maxRawBytes = maxRawBytes;
    }

    public event Action<ClipboardPayload>? ClipboardChanged;

    public bool IsRunning => Volatile.Read(ref _hwnd) != IntPtr.Zero;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_clipboardThread is not null)
            {
                return;
            }

            var channel = Channel.CreateBounded<ClipboardPayload>(new BoundedChannelOptions(16)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
            });
            _eventChannel = channel;
            _eventDispatcherTask = Task.Run(() => DispatchEventsAsync(channel.Reader));

            Exception? startupError = null;
            using var readySignal = new ManualResetEventSlim(false);
            var thread = new Thread(() => RunMessageLoop(readySignal, ex => startupError = ex))
            {
                IsBackground = true,
                Name = "Win32ClipboardMonitor",
            };
            thread.SetApartmentState(ApartmentState.STA);

            _clipboardThread = thread;
            thread.Start();

            if (!readySignal.Wait(LifecycleTimeout))
            {
                StopLocked();
                throw new TimeoutException("Win32 クリップボード監視スレッドの起動がタイムアウトしました。");
            }

            if (startupError is not null)
            {
                StopLocked();
                throw new InvalidOperationException("Win32 クリップボード監視の初期化に失敗しました。", startupError);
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

    public Task<ClipboardPayload?> GetContentAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (Volatile.Read(ref _hwnd) != IntPtr.Zero)
        {
            return InvokeOnClipboardThreadAsync(
                () => ReadClipboardCore(Volatile.Read(ref _hwnd)),
                cancellationToken);
        }

        return RunOneShotOnStaThreadAsync(() => ReadClipboardCore(IntPtr.Zero), cancellationToken);
    }

    public Task SetContentAsync(ClipboardPayload payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        (uint format, byte[] nativeData) = PrepareNativeClipboardData(payload);

        if (Volatile.Read(ref _hwnd) == IntPtr.Zero)
        {
            throw new InvalidOperationException("クリップボードへ書き込む前に Start() を呼び出してください。");
        }

        return InvokeOnClipboardThreadAsync(
            () =>
            {
                SetClipboardCore(Volatile.Read(ref _hwnd), format, nativeData);
                return true;
            },
            cancellationToken);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_lifecycleLock)
        {
            StopLocked();
        }
    }

    private void StopLocked()
    {
        uint threadId = Volatile.Read(ref _clipboardThreadId);
        if (threadId != 0)
        {
            _ = NativeMethods.PostThreadMessage(threadId, NativeMethods.WmQuit, 0, IntPtr.Zero);
        }

        Thread? thread = _clipboardThread;
        _clipboardThread = null;
        if (thread is not null && thread != Thread.CurrentThread && thread.IsAlive)
        {
            _ = thread.Join(LifecycleTimeout);
        }

        Channel<ClipboardPayload>? channel = _eventChannel;
        _eventChannel = null;
        channel?.Writer.TryComplete();

        Task? dispatcherTask = _eventDispatcherTask;
        _eventDispatcherTask = null;
        if (dispatcherTask is not null)
        {
            try
            {
                _ = dispatcherTask.Wait(LifecycleTimeout);
            }
            catch (AggregateException)
            {
                // 停止時のディスパッチャ例外は握りつぶす
            }
        }
    }

    private Task<T> InvokeOnClipboardThreadAsync<T>(Func<T> work, CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration registration = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(static state => ((TaskCompletionSource<T>)state!).TrySetCanceled(), tcs)
            : default;

        _workQueue.Enqueue(new ClipboardWorkItem(
            Execute: () =>
            {
                using (registration)
                {
                    if (tcs.Task.IsCompleted || cancellationToken.IsCancellationRequested)
                    {
                        tcs.TrySetCanceled(cancellationToken);
                        return;
                    }

                    try
                    {
                        tcs.TrySetResult(work());
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                }
            },
            Cancel: () =>
            {
                using (registration)
                {
                    tcs.TrySetCanceled(cancellationToken);
                }
            }));

        nint hwnd = Volatile.Read(ref _hwnd);
        if (hwnd == IntPtr.Zero || !NativeMethods.PostMessage(hwnd, WmInvokeWork, 0, IntPtr.Zero))
        {
            registration.Dispose();
            tcs.TrySetCanceled(cancellationToken);
        }

        return tcs.Task;
    }

    private static Task<T> RunOneShotOnStaThreadAsync<T>(Func<T> work, CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(cancellationToken);
                return;
            }

            try
            {
                tcs.TrySetResult(work());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "Win32ClipboardOneShot",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private unsafe void RunMessageLoop(ManualResetEventSlim readySignal, Action<Exception> reportError)
    {
        nint hInstance = NativeMethods.GetModuleHandle(null);
        string className = $"IdsClipboard_{Environment.ProcessId}_{Guid.NewGuid():N}";
        nint classNamePtr = IntPtr.Zero;
        bool classRegistered = false;
        nint hwnd = IntPtr.Zero;
        bool listenerAdded = false;

        s_currentThreadInstance = this;
        try
        {
            uint threadId = NativeMethods.GetCurrentThreadId();
            Volatile.Write(ref _clipboardThreadId, threadId);
            _ = NativeMethods.PeekMessage(out _, IntPtr.Zero, 0, 0, NativeMethods.PmNoRemove);

            classNamePtr = Marshal.StringToHGlobalUni(className);
            var wndClass = new NativeMethods.WNDCLASSEXW
            {
                CbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
                LpfnWndProc = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint>)&ClipboardWndProc,
                HInstance = hInstance,
                LpszClassName = classNamePtr,
            };

            if (NativeMethods.RegisterClassEx(ref wndClass) == 0)
            {
                reportError(new Win32Exception(Marshal.GetLastWin32Error(), "RegisterClassExW failed."));
                readySignal.Set();
                return;
            }

            classRegistered = true;

            hwnd = NativeMethods.CreateWindowEx(
                0,
                className,
                string.Empty,
                0,
                0,
                0,
                0,
                0,
                ClipboardNativeMethods.HwndMessage,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);

            if (hwnd == IntPtr.Zero)
            {
                reportError(new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowExW(HWND_MESSAGE) failed."));
                readySignal.Set();
                return;
            }

            if (!ClipboardNativeMethods.AddClipboardFormatListener(hwnd))
            {
                reportError(new Win32Exception(Marshal.GetLastWin32Error(), "AddClipboardFormatListener failed."));
                readySignal.Set();
                return;
            }

            listenerAdded = true;
            Volatile.Write(ref _hwnd, hwnd);
            readySignal.Set();

            while (NativeMethods.GetMessage(out NativeMethods.MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.Message == WmInvokeWork)
                {
                    DrainPendingWorkItems();
                    continue;
                }

                _ = NativeMethods.TranslateMessage(ref msg);
                _ = NativeMethods.DispatchMessage(ref msg);
            }
        }
        catch (Exception ex) when (!readySignal.IsSet)
        {
            reportError(ex);
        }
        finally
        {
            Volatile.Write(ref _hwnd, IntPtr.Zero);
            Volatile.Write(ref _clipboardThreadId, 0);

            // 終了時に未実行のワークをキャンセルして待機側のハングを防ぐ
            CancelPendingWorkItems();

            if (listenerAdded && hwnd != IntPtr.Zero)
            {
                _ = ClipboardNativeMethods.RemoveClipboardFormatListener(hwnd);
            }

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

            s_currentThreadInstance = null;

            if (!readySignal.IsSet)
            {
                readySignal.Set();
            }
        }
    }

    private void DrainPendingWorkItems()
    {
        while (_workQueue.TryDequeue(out ClipboardWorkItem work))
        {
            try
            {
                work.Execute();
            }
            catch
            {
                // 個別ワークの例外は TaskCompletionSource 経由で呼び出し元へ返却される
            }
        }
    }

    private void CancelPendingWorkItems()
    {
        while (_workQueue.TryDequeue(out ClipboardWorkItem work))
        {
            try
            {
                work.Cancel();
            }
            catch
            {
                // シャットダウン時のキャンセル例外は無視
            }
        }
    }

    private readonly record struct ClipboardWorkItem(Action Execute, Action Cancel);

    private void OnClipboardUpdateMessage()
    {
        if (_isApplyingRemoteUpdate)
        {
            return;
        }

        uint currentSequence = ClipboardNativeMethods.GetClipboardSequenceNumber();
        if (_hasSuppressedSequenceNumber && currentSequence == _suppressedSequenceNumber)
        {
            return;
        }

        _hasSuppressedSequenceNumber = false;

        nint hwnd = Volatile.Read(ref _hwnd);
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        ClipboardPayload? payload = ReadClipboardCore(hwnd);
        if (payload is not null)
        {
            _eventChannel?.Writer.TryWrite(payload);
        }
    }

    private async Task DispatchEventsAsync(ChannelReader<ClipboardPayload> reader)
    {
        await foreach (ClipboardPayload payload in reader.ReadAllAsync().ConfigureAwait(false))
        {
            Action<ClipboardPayload>? handlers = ClipboardChanged;
            if (handlers is null)
            {
                continue;
            }

            try
            {
                handlers(payload);
            }
            catch
            {
                // 購読者の例外でクリップボード監視ディスパッチャを停止させない
            }
        }
    }

    private unsafe ClipboardPayload? ReadClipboardCore(nint ownerHwnd)
    {
        if (!TryOpenClipboard(ownerHwnd))
        {
            return null;
        }

        IReadOnlyList<string>? dropFiles = null;
        byte[]? rawDibBytes = null;
        string? unicodeText = null;

        try
        {
            // 優先順位 1: CF_HDROP（ファイル/フォルダコピー）
            if (ClipboardNativeMethods.IsClipboardFormatAvailable(ClipboardNativeMethods.CfHDrop))
            {
                nint hDrop = ClipboardNativeMethods.GetClipboardData(ClipboardNativeMethods.CfHDrop);
                if (hDrop != IntPtr.Zero)
                {
                    IReadOnlyList<string> paths = ReadDropFiles(hDrop);
                    if (paths.Count > 0)
                    {
                        dropFiles = paths;
                    }
                }
            }
            // 優先順位 2: CF_DIB（画像）
            else if (ClipboardNativeMethods.IsClipboardFormatAvailable(ClipboardNativeMethods.CfDib))
            {
                nint hDib = ClipboardNativeMethods.GetClipboardData(ClipboardNativeMethods.CfDib);
                if (hDib != IntPtr.Zero)
                {
                    nuint size = ClipboardNativeMethods.GlobalSize(hDib);
                    if (size > 0 && size <= (nuint)_maxRawBytes)
                    {
                        nint ptr = ClipboardNativeMethods.GlobalLock(hDib);
                        if (ptr != IntPtr.Zero)
                        {
                            try
                            {
                                rawDibBytes = new ReadOnlySpan<byte>((void*)ptr, (int)size).ToArray();
                            }
                            finally
                            {
                                _ = ClipboardNativeMethods.GlobalUnlock(hDib);
                            }
                        }
                    }
                }
            }
            // 優先順位 3: CF_UNICODETEXT（テキスト）
            else if (ClipboardNativeMethods.IsClipboardFormatAvailable(ClipboardNativeMethods.CfUnicodeText))
            {
                nint hText = ClipboardNativeMethods.GetClipboardData(ClipboardNativeMethods.CfUnicodeText);
                if (hText != IntPtr.Zero)
                {
                    nuint size = ClipboardNativeMethods.GlobalSize(hText);
                    if (size >= 2 && size <= (nuint)_maxRawBytes)
                    {
                        nint ptr = ClipboardNativeMethods.GlobalLock(hText);
                        if (ptr != IntPtr.Zero)
                        {
                            try
                            {
                                int maxChars = (int)(size / 2);
                                ReadOnlySpan<char> chars = new((char*)ptr, maxChars);
                                int nulIndex = chars.IndexOf('\0');
                                if (nulIndex >= 0)
                                {
                                    chars = chars[..nulIndex];
                                }

                                if (!chars.IsEmpty)
                                {
                                    unicodeText = new string(chars);
                                }
                            }
                            finally
                            {
                                _ = ClipboardNativeMethods.GlobalUnlock(hText);
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            _ = ClipboardNativeMethods.CloseClipboard();
        }

        // 重い変換・ハッシュ計算はクリップボードを閉じた後に実行する
        if (dropFiles is not null)
        {
            return new ClipboardPayload(
                ClipboardContentKind.FileDropList,
                ReadOnlyMemory<byte>.Empty,
                string.Empty,
                dropFiles);
        }

        if (rawDibBytes is not null)
        {
            try
            {
                byte[] pngBytes = DibPngConverter.DibToPng(rawDibBytes);
                string sha256Hex = ComputeSha256LowerHex(pngBytes);
                return new ClipboardPayload(ClipboardContentKind.PngImage, pngBytes, sha256Hex);
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }

        if (unicodeText is not null)
        {
            byte[] utf8Bytes = Encoding.UTF8.GetBytes(unicodeText);
            string sha256Hex = ComputeSha256LowerHex(utf8Bytes);
            return new ClipboardPayload(ClipboardContentKind.Text, utf8Bytes, sha256Hex);
        }

        return null;
    }

    private unsafe void SetClipboardCore(nint ownerHwnd, uint format, ReadOnlySpan<byte> data)
    {
        _isApplyingRemoteUpdate = true;
        try
        {
            if (!TryOpenClipboard(ownerHwnd))
            {
                throw new InvalidOperationException("Windows クリップボードのオープンに失敗しました（リトライ上限到達）。");
            }

            try
            {
                if (!ClipboardNativeMethods.EmptyClipboard())
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "EmptyClipboard failed.");
                }

                nint hGlobal = ClipboardNativeMethods.GlobalAlloc(
                    ClipboardNativeMethods.GmemMoveable | ClipboardNativeMethods.GmemZeroInit,
                    (nuint)data.Length);
                if (hGlobal == IntPtr.Zero)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "GlobalAlloc failed.");
                }

                bool transferredToOs = false;
                try
                {
                    nint lockedPtr = ClipboardNativeMethods.GlobalLock(hGlobal);
                    if (lockedPtr == IntPtr.Zero)
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "GlobalLock failed.");
                    }

                    try
                    {
                        data.CopyTo(new Span<byte>((void*)lockedPtr, data.Length));
                    }
                    finally
                    {
                        _ = ClipboardNativeMethods.GlobalUnlock(hGlobal);
                    }

                    nint setResult = ClipboardNativeMethods.SetClipboardData(format, hGlobal);
                    if (setResult == IntPtr.Zero)
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "SetClipboardData failed.");
                    }

                    // SetClipboardData 成功後は OS が HGLOBAL の所有権を持つため GlobalFree してはならない
                    transferredToOs = true;
                }
                finally
                {
                    if (!transferredToOs)
                    {
                        _ = ClipboardNativeMethods.GlobalFree(hGlobal);
                    }
                }

                _suppressedSequenceNumber = ClipboardNativeMethods.GetClipboardSequenceNumber();
                _hasSuppressedSequenceNumber = true;
            }
            finally
            {
                _ = ClipboardNativeMethods.CloseClipboard();
            }

            _suppressedSequenceNumber = ClipboardNativeMethods.GetClipboardSequenceNumber();
            _hasSuppressedSequenceNumber = true;
        }
        finally
        {
            _isApplyingRemoteUpdate = false;
        }
    }

    private static (uint Format, byte[] Data) PrepareNativeClipboardData(ClipboardPayload payload)
    {
        switch (payload.Kind)
        {
            case ClipboardContentKind.Text:
            {
                string text = Encoding.UTF8.GetString(payload.Data.Span);
                int byteCount = Encoding.Unicode.GetByteCount(text);
                byte[] utf16WithNull = new byte[byteCount + 2];
                _ = Encoding.Unicode.GetBytes(text, utf16WithNull);
                return (ClipboardNativeMethods.CfUnicodeText, utf16WithNull);
            }

            case ClipboardContentKind.PngImage:
            {
                byte[] dibBytes = DibPngConverter.PngToDib(payload.Data.Span);
                return (ClipboardNativeMethods.CfDib, dibBytes);
            }

            case ClipboardContentKind.FileDropList:
            {
                if (payload.FilePaths is null || payload.FilePaths.Count == 0)
                {
                    throw new ArgumentException("FileDropList には 1 件以上の FilePaths が必要です。", nameof(payload));
                }

                byte[] dropFilesBytes = DropFilesCodec.Encode(payload.FilePaths);
                return (ClipboardNativeMethods.CfHDrop, dropFilesBytes);
            }

            default:
                throw new NotSupportedException($"未対応のクリップボード種別です: {payload.Kind}");
        }
    }

    private static bool TryOpenClipboard(nint ownerHwnd)
    {
        for (int attempt = 0; attempt < MaxOpenClipboardAttempts; attempt++)
        {
            if (ClipboardNativeMethods.OpenClipboard(ownerHwnd))
            {
                return true;
            }

            if (attempt + 1 < MaxOpenClipboardAttempts)
            {
                Thread.Sleep(OpenClipboardRetryDelayMs);
            }
        }

        return false;
    }

    private static unsafe IReadOnlyList<string> ReadDropFiles(nint hDrop)
    {
        uint count = ClipboardNativeMethods.DragQueryFileW(hDrop, ClipboardNativeMethods.DragQueryFileCount, null, 0);
        if (count == 0)
        {
            return [];
        }

        var paths = new List<string>((int)Math.Min(count, 1024));
        for (uint i = 0; i < count; i++)
        {
            uint charCount = ClipboardNativeMethods.DragQueryFileW(hDrop, i, null, 0);
            if (charCount == 0)
            {
                continue;
            }

            int bufferLength = checked((int)charCount + 1);
            char[] rented = ArrayPool<char>.Shared.Rent(bufferLength);
            try
            {
                fixed (char* ptr = rented)
                {
                    uint copied = ClipboardNativeMethods.DragQueryFileW(hDrop, i, (ushort*)ptr, (uint)bufferLength);
                    if (copied > 0)
                    {
                        paths.Add(new string(ptr, 0, (int)copied));
                    }
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }

        return paths;
    }

    private static string ComputeSha256LowerHex(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        _ = SHA256.HashData(data, hash);
        return Convert.ToHexStringLower(hash);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint ClipboardWndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == ClipboardNativeMethods.WmClipboardUpdate)
        {
            try
            {
                s_currentThreadInstance?.OnClipboardUpdateMessage();
            }
            catch
            {
                // UnmanagedCallersOnly 境界からマネージ例外を送出しない
            }

            return IntPtr.Zero;
        }

        return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
    }
}

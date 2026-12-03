using System.Text;
using InputDeviceSharing.Core.Abstractions;

namespace InputDeviceSharing.Core.Tests.Fakes;

internal sealed class FakeClipboardProvider : IClipboardProvider
{
    private readonly Lock _sync = new();
    private readonly List<ClipboardPayload> _appliedPayloads = [];
    private ClipboardPayload? _current;

    public bool IsStarted { get; private set; }

    public int StartCount { get; private set; }

    public int StopCount { get; private set; }

    /// <summary>
    /// Windows の WM_CLIPBOARDUPDATE 相当の挙動を再現する。
    /// true のとき SetContentAsync 実行時に ClipboardChanged を発火し、ループ防止の動作を検証できる。
    /// </summary>
    public bool RaiseClipboardChangedOnSetContent { get; set; } = true;

    /// <summary>
    /// true のとき SetContentAsync 由来のエコー通知で Sha256Hex を空にして発火する（OS 側リスナ相当）。
    /// </summary>
    public bool ClearSha256OnEchoedClipboardChanged { get; set; }

    public event Action<ClipboardPayload>? ClipboardChanged;

    public void Start()
    {
        lock (_sync)
        {
            IsStarted = true;
            StartCount++;
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            IsStarted = false;
            StopCount++;
        }
    }

    public Task<ClipboardPayload?> GetContentAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            return Task.FromResult(_current);
        }
    }

    public Task SetContentAsync(ClipboardPayload payload, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            _current = payload;
            _appliedPayloads.Add(payload);
        }

        if (RaiseClipboardChangedOnSetContent)
        {
            var echoed = ClearSha256OnEchoedClipboardChanged
                ? payload with { Sha256Hex = string.Empty }
                : payload;
            ClipboardChanged?.Invoke(echoed);
        }

        return Task.CompletedTask;
    }

    public IReadOnlyList<ClipboardPayload> GetAppliedPayloads()
    {
        lock (_sync)
        {
            return _appliedPayloads.ToArray();
        }
    }

    public void SimulateLocalTextCopy(string text, string sha256Hex = "")
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        SimulateLocalChange(new ClipboardPayload(ClipboardContentKind.Text, bytes, sha256Hex));
    }

    public void SimulateLocalPngCopy(byte[] pngBytes, string sha256Hex = "")
    {
        SimulateLocalChange(new ClipboardPayload(ClipboardContentKind.PngImage, pngBytes, sha256Hex));
    }

    public void SimulateLocalFileDropCopy(IReadOnlyList<string> filePaths, string sha256Hex = "")
    {
        SimulateLocalChange(new ClipboardPayload(
            ClipboardContentKind.FileDropList,
            ReadOnlyMemory<byte>.Empty,
            sha256Hex,
            filePaths));
    }

    public void SimulateLocalChange(ClipboardPayload payload)
    {
        lock (_sync)
        {
            _current = payload;
        }

        ClipboardChanged?.Invoke(payload);
    }

    public void Dispose()
    {
        Stop();
    }
}

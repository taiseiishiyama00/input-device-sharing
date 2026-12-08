using InputDeviceSharing.Platform.Windows.Audio;

namespace InputDeviceSharing.Platform.Windows.Tests;

public sealed class WasapiAudioDeviceEnumeratorTests
{
    [Theory]
    [InlineData("CABLE Input (VB-Audio Virtual Cable)", true)]
    [InlineData("cable input", true)]
    [InlineData("VB-Audio Virtual Cable", true)]
    [InlineData("Virtual Audio Cable (Line 1)", true)]
    [InlineData("VoiceMeeter Input (VB-Audio VoiceMeeter VAIO)", true)]
    [InlineData("voicemeeter input", true)]
    [InlineData("Realtek(R) Audio Speakers", false)]
    [InlineData("Headphones (Sony WH-1000XM5)", false)]
    [InlineData("Microphone (USB Audio Device)", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void IsVirtualCableDeviceName_DetectsVirtualAudioEndpoints(string friendlyName, bool expected)
    {
        bool actual = WasapiAudioDeviceEnumerator.IsVirtualCableDeviceName(friendlyName);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void LiveEnumeration_GetCaptureAndRenderDevices_CompletesWithoutThrowing()
    {
        IReadOnlyList<AudioDeviceInfo> captureDevices = WasapiAudioDeviceEnumerator.GetCaptureDevices();
        IReadOnlyList<AudioDeviceInfo> renderDevices = WasapiAudioDeviceEnumerator.GetRenderDevices();

        Assert.NotNull(captureDevices);
        Assert.NotNull(renderDevices);

        Assert.All(captureDevices, device =>
        {
            Assert.False(string.IsNullOrWhiteSpace(device.DeviceId));
            Assert.False(string.IsNullOrWhiteSpace(device.FriendlyName));
        });

        Assert.All(renderDevices, device =>
        {
            Assert.False(string.IsNullOrWhiteSpace(device.DeviceId));
            Assert.False(string.IsNullOrWhiteSpace(device.FriendlyName));
            Assert.Equal(
                WasapiAudioDeviceEnumerator.IsVirtualCableDeviceName(device.FriendlyName),
                device.IsLikelyVirtualCable);
        });
    }

    [Fact]
    public async Task WasapiAudioCaptureSource_LifecycleGuardsAndIdempotentDispose_WorkCleanly()
    {
        var source = new WasapiAudioCaptureSource(sessionId: 42, streamId: 3);
        Assert.Equal(PcmResampler.UnifiedAudioFormat, source.Format);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => source.StartAsync(null, cts.Token));

        await source.DisposeAsync();
        await source.DisposeAsync(); // 冪等

        await Assert.ThrowsAsync<ObjectDisposedException>(() => source.StartAsync(null, CancellationToken.None));
    }

    [Fact]
    public async Task WasapiAudioOutputSink_LifecycleGuardsAndIdempotentDispose_WorkCleanly()
    {
        var sink = new WasapiAudioOutputSink();
        Assert.Equal(PcmResampler.UnifiedAudioFormat, sink.Format);

        Assert.Throws<InvalidOperationException>(() => sink.WriteFrame(new byte[960]));
        Assert.Throws<InvalidOperationException>(() => sink.WriteSilence(1));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => sink.OpenAsync(string.Empty, cts.Token));

        await sink.DisposeAsync();
        await sink.DisposeAsync(); // 冪等

        // Dispose 後の WriteFrame / WriteSilence は安全に無視され例外にならない
        sink.WriteFrame(new byte[960]);
        sink.WriteSilence(1);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => sink.OpenAsync(string.Empty, CancellationToken.None));
    }

    [Theory]
    [InlineData(0, 500)]
    [InlineData(1, 1000)]
    [InlineData(2, 2000)]
    [InlineData(3, 3000)]
    [InlineData(10, 3000)]
    public void WasapiAudioCaptureSource_ComputeRetryBackoff_CapsAtThreeSeconds(int failures, int expectedMs)
    {
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), WasapiAudioCaptureSource.ComputeRetryBackoff(failures));
    }

    [Fact]
    public async Task WasapiAudioDevices_ExposeInitialHealthProperties()
    {
        await using var source = new WasapiAudioCaptureSource();
        await using var sink = new WasapiAudioOutputSink();

        Assert.False(source.IsCapturing);
        Assert.Equal(0, source.RecoveryCount);
        Assert.Null(source.LastError);

        Assert.False(sink.IsPlaying);
        Assert.Equal(0, sink.RecoveryCount);
        Assert.Null(sink.LastError);
    }
}

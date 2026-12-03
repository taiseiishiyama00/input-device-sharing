using InputDeviceSharing.Core.Audio;
using InputDeviceSharing.Protocol;

namespace InputDeviceSharing.Core.Tests;

public sealed class PcmS16LeCodecTests
{
    [Fact]
    public void CodecId_ReturnsPcmS16Le()
    {
        var codec = new PcmS16LeCodec();

        Assert.Equal(CodecId.PcmS16Le, codec.CodecId);
    }

    [Fact]
    public void EncodeAndDecode_RoundTripsDefaultAudioFrameWithoutDataLoss()
    {
        var codec = new PcmS16LeCodec();
        var raw = new byte[ProtocolConstants.DefaultAudioFrameBytes];
        for (var i = 0; i < raw.Length; i++)
        {
            raw[i] = (byte)(i * 31 + 7);
        }

        var encoded = new byte[raw.Length];
        var decoded = new byte[raw.Length];

        var encodedLen = codec.Encode(raw, encoded);
        var decodedLen = codec.Decode(encoded, decoded);

        Assert.Equal(raw.Length, encodedLen);
        Assert.Equal(raw.Length, decodedLen);
        Assert.Equal(raw, encoded);
        Assert.Equal(raw, decoded);
    }

    [Fact]
    public void EncodeAndDecode_WithLargerDestination_WritesExactBytesOnly()
    {
        var codec = new PcmS16LeCodec();
        byte[] raw = [1, 2, 3, 4];
        byte[] encoded = [0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA];
        byte[] decoded = [0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB];

        var encodedLen = codec.Encode(raw, encoded);
        var decodedLen = codec.Decode(encoded.AsSpan(0, encodedLen), decoded);

        Assert.Equal(4, encodedLen);
        Assert.Equal(4, decodedLen);
        Assert.Equal([1, 2, 3, 4, 0xAA, 0xAA], encoded);
        Assert.Equal([1, 2, 3, 4, 0xBB, 0xBB], decoded);
    }

    [Fact]
    public void EncodeAndDecode_EmptyInput_ReturnsZero()
    {
        var codec = new PcmS16LeCodec();

        Assert.Equal(0, codec.Encode([], []));
        Assert.Equal(0, codec.Decode([], []));
    }

    [Fact]
    public void Encode_WhenDestinationTooSmall_ThrowsArgumentException()
    {
        var codec = new PcmS16LeCodec();
        var raw = new byte[16];
        var tooSmall = new byte[15];

        Assert.Throws<ArgumentException>(() => codec.Encode(raw, tooSmall));
    }

    [Fact]
    public void Decode_WhenDestinationTooSmall_ThrowsArgumentException()
    {
        var codec = new PcmS16LeCodec();
        var encoded = new byte[16];
        var tooSmall = new byte[15];

        Assert.Throws<ArgumentException>(() => codec.Decode(encoded, tooSmall));
    }
}

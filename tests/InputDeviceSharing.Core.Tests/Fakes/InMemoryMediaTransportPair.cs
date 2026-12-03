using System.Runtime.CompilerServices;
using System.Threading.Channels;
using InputDeviceSharing.Protocol;
using InputDeviceSharing.Transport;

namespace InputDeviceSharing.Core.Tests.Fakes;

internal sealed class InMemoryMediaTransportPair : IAsyncDisposable
{
    private readonly Channel<ReceivedMediaPacket> _hostToClient = Channel.CreateUnbounded<ReceivedMediaPacket>();
    private readonly Channel<ReceivedMediaPacket> _clientToHost = Channel.CreateUnbounded<ReceivedMediaPacket>();

    public InMemoryMediaTransportPair(int hostPort = 24851, int clientPort = 24852)
    {
        HostTransport = new InMemoryMediaTransport(hostPort, _hostToClient.Writer, _clientToHost.Reader);
        ClientTransport = new InMemoryMediaTransport(clientPort, _clientToHost.Writer, _hostToClient.Reader);
    }

    public InMemoryMediaTransport HostTransport { get; }

    public InMemoryMediaTransport ClientTransport { get; }

    public async ValueTask DisposeAsync()
    {
        await HostTransport.DisposeAsync().ConfigureAwait(false);
        await ClientTransport.DisposeAsync().ConfigureAwait(false);
    }
}

internal sealed class InMemoryMediaTransport : IMediaTransport
{
    private readonly ChannelWriter<ReceivedMediaPacket> _writer;
    private readonly ChannelReader<ReceivedMediaPacket> _reader;
    private readonly Lock _sync = new();
    private readonly List<ReceivedMediaPacket> _sentPackets = [];
    private readonly Queue<ReceivedMediaPacket> _delayedPackets = new();
    private long _droppedPacketCount;
    private int _disposed;

    public InMemoryMediaTransport(
        int boundPort,
        ChannelWriter<ReceivedMediaPacket> writer,
        ChannelReader<ReceivedMediaPacket> reader)
    {
        BoundPort = boundPort;
        _writer = writer;
        _reader = reader;
    }

    public int BoundPort { get; }

    public Func<MediaFrameHeader, bool>? DropPredicate { get; set; }

    public Func<MediaFrameHeader, bool>? DelayPredicate { get; set; }

    public long DroppedPacketCount => Interlocked.Read(ref _droppedPacketCount);

    public IReadOnlyList<ReceivedMediaPacket> GetSentPackets()
    {
        lock (_sync)
        {
            return _sentPackets.ToArray();
        }
    }

    public Task SendFrameAsync(
        MediaFrameHeader header,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        // 実 UDP 送信と同様に呼び出し側のプールバッファを独立コピーする。
        var packet = new ReceivedMediaPacket(header, payload.ToArray());

        lock (_sync)
        {
            _sentPackets.Add(packet);
        }

        if (DropPredicate?.Invoke(header) == true)
        {
            Interlocked.Increment(ref _droppedPacketCount);
            return Task.CompletedTask;
        }

        if (DelayPredicate?.Invoke(header) == true)
        {
            lock (_sync)
            {
                _delayedPackets.Enqueue(packet);
            }

            return Task.CompletedTask;
        }

        _writer.TryWrite(packet);
        return Task.CompletedTask;
    }

    public void FlushDelayedPackets()
    {
        List<ReceivedMediaPacket> toFlush;
        lock (_sync)
        {
            if (_delayedPackets.Count == 0)
            {
                return;
            }

            toFlush = [.. _delayedPackets];
            _delayedPackets.Clear();
        }

        for (var i = 0; i < toFlush.Count; i++)
        {
            _writer.TryWrite(toFlush[i]);
        }
    }

    public async IAsyncEnumerable<ReceivedMediaPacket> ReceiveFramesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var packet in _reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return packet;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _writer.TryComplete();
        }

        return ValueTask.CompletedTask;
    }
}

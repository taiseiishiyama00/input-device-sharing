using System.Runtime.CompilerServices;
using System.Threading.Channels;
using InputDeviceSharing.Protocol;
using InputDeviceSharing.Transport;

namespace InputDeviceSharing.Core.Tests.Fakes;

internal sealed class InMemoryTransportSessionPair : IAsyncDisposable
{
    private readonly Channel<ProtocolMessage> _hostToClient = Channel.CreateUnbounded<ProtocolMessage>();
    private readonly Channel<ProtocolMessage> _clientToHost = Channel.CreateUnbounded<ProtocolMessage>();

    public InMemoryTransportSessionPair(PeerId hostPeerId, PeerId clientPeerId, uint sessionId = 1)
    {
        HostSession = new InMemoryTransportSession(hostPeerId, clientPeerId, sessionId, _hostToClient.Writer, _clientToHost.Reader);
        ClientSession = new InMemoryTransportSession(clientPeerId, hostPeerId, sessionId, _clientToHost.Writer, _hostToClient.Reader);
    }

    public InMemoryTransportSession HostSession { get; }

    public InMemoryTransportSession ClientSession { get; }

    public void SimulateDisconnect(string reason = "Simulated disconnect")
    {
        HostSession.ForceDisconnect(reason);
        ClientSession.ForceDisconnect(reason);
    }

    public async ValueTask DisposeAsync()
    {
        await HostSession.DisposeAsync();
        await ClientSession.DisposeAsync();
    }
}

internal sealed class InMemoryTransportSession : ITransportSession
{
    private readonly ChannelWriter<ProtocolMessage> _writer;
    private readonly ChannelReader<ProtocolMessage> _reader;
    private readonly Lock _sync = new();
    private readonly List<ProtocolMessage> _sentMessages = [];
    private int _connected = 1;

    public InMemoryTransportSession(
        PeerId localPeerId,
        PeerId remotePeerId,
        uint sessionId,
        ChannelWriter<ProtocolMessage> writer,
        ChannelReader<ProtocolMessage> reader)
    {
        LocalPeerId = localPeerId;
        RemotePeerId = remotePeerId;
        SessionId = sessionId;
        _writer = writer;
        _reader = reader;
    }

    public PeerId LocalPeerId { get; }

    public PeerId RemotePeerId { get; }

    public uint SessionId { get; }

    public bool IsConnected => Volatile.Read(ref _connected) != 0;

    public Func<ProtocolMessage, Exception?>? SendExceptionFactory { get; set; }

    public Action<ProtocolMessage>? OnBeforeSend { get; set; }

    public event Action<string>? Disconnected;

    public IReadOnlyList<ProtocolMessage> GetSentMessages()
    {
        lock (_sync)
        {
            return _sentMessages.ToArray();
        }
    }

    public Task SendAsync(ProtocolMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        OnBeforeSend?.Invoke(message);

        var exception = SendExceptionFactory?.Invoke(message);
        if (exception is not null)
        {
            throw exception;
        }

        if (!IsConnected)
        {
            throw new IOException("Session is disconnected.");
        }

        lock (_sync)
        {
            _sentMessages.Add(message);
        }

        if (!_writer.TryWrite(message))
        {
            throw new IOException("Target channel is closed.");
        }

        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<ProtocolMessage> ReceiveAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var message in _reader.ReadAllAsync(cancellationToken))
        {
            yield return message;
        }
    }

    public void ForceDisconnect(string reason)
    {
        if (Interlocked.Exchange(ref _connected, 0) == 0)
        {
            return;
        }

        _writer.TryComplete();
        Disconnected?.Invoke(reason);
    }

    public ValueTask DisposeAsync()
    {
        ForceDisconnect("Disposed");
        return ValueTask.CompletedTask;
    }
}

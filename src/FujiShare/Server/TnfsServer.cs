using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using FujiShare.Protocol;

namespace FujiShare.Server;

/// <summary>
/// Network front end. UDP and TCP listeners only receive packets and put them in a queue;
/// one processing loop executes them in order, so all TNFS state is single-threaded.
/// </summary>
public sealed class TnfsServer(Options options, CommandProcessor processor)
{
    private abstract record Work;
    private sealed record MessageWork(IncomingMessage Message) : Work;
    private sealed record TickWork : Work;
    private sealed record TcpClosedWork(int ConnectionId) : Work;

    private readonly Channel<Work> _queue = Channel.CreateUnbounded<Work>(new UnboundedChannelOptions { SingleReader = true });
    private int _nextTcpId;

    public async Task RunAsync(CancellationToken ct)
    {
        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        if (OperatingSystem.IsWindows())
        {
            // SIO_UDP_CONNRESET off: otherwise an ICMP "port unreachable" breaks the next ReceiveFrom on Windows.
            udp.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
        }
        udp.Bind(new IPEndPoint(IPAddress.Any, options.Port));

        TcpListener? tcp = null;
        if (options.Tcp)
        {
            tcp = new TcpListener(IPAddress.Any, options.Port);
            tcp.Start();
        }

        var tasks = new List<Task> { UdpLoop(udp, ct), ProcessLoop(ct), TickLoop(ct) };
        if (tcp is not null) tasks.Add(TcpAcceptLoop(tcp, ct));

        try
        {
            await Task.WhenAll(tasks);
        }
        finally
        {
            tcp?.Stop();
            int open = processor.ActiveSessions;
            processor.CloseAll();
            if (open > 0) Log.Info($"Closed {open} active session(s).");
        }
    }

    private async Task UdpLoop(Socket udp, CancellationToken ct)
    {
        var buffer = new byte[2048];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);

        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await udp.ReceiveFromAsync(buffer, SocketFlags.None, any, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
            {
                continue;
            }

            var remote = (IPEndPoint)result.RemoteEndPoint;
            var message = new IncomingMessage
            {
                Data = buffer.AsSpan(0, result.ReceivedBytes).ToArray(),
                Remote = remote,
                Transport = TransportKind.Udp,
                Send = reply => udp.SendToAsync(new ReadOnlyMemory<byte>(reply), SocketFlags.None, remote).AsTask(),
            };
            _queue.Writer.TryWrite(new MessageWork(message));
        }
    }

    private async Task TcpAcceptLoop(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { continue; }

            _ = HandleTcpClient(client, Interlocked.Increment(ref _nextTcpId), ct);
        }
    }

    private async Task HandleTcpClient(TcpClient client, int connectionId, CancellationToken ct)
    {
        var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
        Log.Debug($"{remote} TCP connection #{connectionId} opened");

        using (client)
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            var buffer = new byte[TnfsConst.MaxMessageSize * 2];
            try
            {
                while (true)
                {
                    // Like tnfsd, every read is treated as one TNFS message (TNFS has no length prefix).
                    // TODO: verify with FujiNet that requests never arrive split or coalesced.
                    int n = await stream.ReadAsync(buffer, ct);
                    if (n == 0) break;

                    var message = new IncomingMessage
                    {
                        Data = buffer.AsSpan(0, n).ToArray(),
                        Remote = remote,
                        Transport = TransportKind.Tcp,
                        TcpConnectionId = connectionId,
                        Send = reply => stream.WriteAsync(reply, ct).AsTask(),
                    };
                    _queue.Writer.TryWrite(new MessageWork(message));
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (SocketException) { }
        }

        Log.Debug($"{remote} TCP connection #{connectionId} closed");
        _queue.Writer.TryWrite(new TcpClosedWork(connectionId));
    }

    private async Task TickLoop(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
                _queue.Writer.TryWrite(new TickWork());
        }
        catch (OperationCanceledException) { }
    }

    private async Task ProcessLoop(CancellationToken ct)
    {
        try
        {
            await foreach (var work in _queue.Reader.ReadAllAsync(ct))
            {
                switch (work)
                {
                    case MessageWork { Message: var message }:
                        byte[]? reply;
                        try
                        {
                            reply = processor.Handle(message);
                        }
                        catch (Exception ex)
                        {
                            Log.Error($"{message.Remote} internal error: {ex.Message}");
                            continue;
                        }
                        if (reply is null) continue;
                        try
                        {
                            await message.Send(reply);
                        }
                        catch (Exception ex)
                        {
                            Log.Debug($"{message.Remote} reply not sent: {ex.Message}");
                        }
                        break;

                    case TickWork:
                        processor.ExpireSessions();
                        break;

                    case TcpClosedWork closed:
                        processor.CloseTcpSessions(closed.ConnectionId);
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
    }
}

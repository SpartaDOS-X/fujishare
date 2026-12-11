using System.Net;
using FujiShare.Protocol;

namespace FujiShare.Server;

/// <summary>
/// Active sessions plus recently closed ones (kept briefly so a retransmitted UMOUNT still gets its reply).
/// Not thread-safe: used only from the single processing loop.
/// </summary>
public sealed class SessionManager
{
    private static readonly TimeSpan ClosedRetention = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MountReplayWindow = TimeSpan.FromSeconds(30);

    private readonly Dictionary<ushort, Session> _active = new();
    private readonly Dictionary<ushort, Session> _closed = new();

    public int Count => _active.Count;
    public IReadOnlyCollection<Session> Active => _active.Values;

    public Session Create(IPEndPoint remote, TransportKind transport, int tcpConnectionId,
                          string mountPath, string mountFullPath, string? user)
    {
        ushort id;
        do { id = (ushort)Random.Shared.Next(1, 0x10000); }
        while (_active.ContainsKey(id) || _closed.ContainsKey(id));

        var session = new Session
        {
            Id = id,
            RemoteEndPoint = remote,
            Transport = transport,
            TcpConnectionId = tcpConnectionId,
            MountPath = mountPath,
            MountFullPath = mountFullPath,
            User = user,
        };
        _active[id] = session;
        return session;
    }

    public Session? Get(ushort id) => _active.GetValueOrDefault(id);

    public Session? GetRecentlyClosed(ushort id) => _closed.GetValueOrDefault(id);

    /// <summary>A MOUNT whose reply was lost arrives again with session id 0 and the same sequence number.</summary>
    public Session? FindMountReplay(IPEndPoint remote, byte sequence) =>
        _active.Values.FirstOrDefault(s =>
            s.RemoteEndPoint.Equals(remote) &&
            s.LastCommand == (byte)TnfsCommand.Mount &&
            s.LastSequence == sequence &&
            DateTime.UtcNow - s.Created < MountReplayWindow);

    public void Close(Session session)
    {
        session.CloseAllHandles();
        _active.Remove(session.Id);
        session.ClosedAt = DateTime.UtcNow;
        _closed[session.Id] = session;
    }

    public List<Session> ExpireIdle(TimeSpan idle)
    {
        var now = DateTime.UtcNow;
        var expired = _active.Values.Where(s => now - s.LastActivity > idle).ToList();
        foreach (var s in expired) Close(s);

        foreach (var s in _closed.Values.Where(s => now - s.ClosedAt > ClosedRetention).ToList())
            _closed.Remove(s.Id);

        return expired;
    }

    public List<Session> ByTcpConnection(int connectionId) =>
        _active.Values.Where(s => s.Transport == TransportKind.Tcp && s.TcpConnectionId == connectionId).ToList();
}

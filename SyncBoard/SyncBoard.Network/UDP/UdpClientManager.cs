using System.Collections.Concurrent;
using System.Net;
using SyncBoard.Network.Connections;

namespace SyncBoard.Network.UDP;

/// <summary>
/// Maps a registered UDP endpoint (ip:port) back to the authenticated TCP session that registered it.
/// This map is the ONLY thing that identifies the sender of a datagram - the userId/roomId written inside
/// a datagram are ignored, so nobody can spoof another user by typing a different id into a packet.
/// </summary>
public sealed class UdpClientManager
{
    private readonly ConcurrentDictionary<IPEndPoint, ClientSession> _byEndpoint = new();

    public int Count => _byEndpoint.Count;

    public static IPEndPoint Normalize(IPEndPoint ep)
        => ep.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(ep.Address.MapToIPv4(), ep.Port) : ep;

    public void Register(ClientSession session, IPEndPoint endpoint)
    {
        endpoint = Normalize(endpoint);
        var old = session.UdpEndPoint;
        if (old != null && !old.Equals(endpoint)) _byEndpoint.TryRemove(old, out _);   // NAT rebinding / new socket
        _byEndpoint[endpoint] = session;
        session.UdpEndPoint = endpoint;
        session.TouchUdp();
    }

    public bool TryGetSession(IPEndPoint endpoint, out ClientSession session)
        => _byEndpoint.TryGetValue(Normalize(endpoint), out session!);

    public void Unregister(ClientSession session)
    {
        var ep = session.UdpEndPoint;
        if (ep == null) return;
        _byEndpoint.TryRemove(new KeyValuePair<IPEndPoint, ClientSession>(ep, session));
        session.UdpEndPoint = null;
    }

    /// <summary>Forget endpoints that have been silent for longer than <paramref name="timeout"/> (heartbeat missed).</summary>
    public IReadOnlyList<ClientSession> SweepExpired(long nowTicks, TimeSpan timeout)
    {
        var expired = new List<ClientSession>();
        foreach (var (ep, s) in _byEndpoint)
        {
            if (nowTicks - s.LastUdpTicks > timeout.TotalMilliseconds)
            {
                if (_byEndpoint.TryRemove(new KeyValuePair<IPEndPoint, ClientSession>(ep, s)))
                {
                    s.UdpEndPoint = null;
                    expired.Add(s);
                }
            }
        }
        return expired;
    }
}

using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SyncBoard.Core.DTOs;
using SyncBoard.Core.Enums;
using SyncBoard.Core.Options;
using SyncBoard.Core.Protocol;
using SyncBoard.Core.Validation;
using SyncBoard.Network.Connections;
using SyncBoard.Network.Rooms;
using SyncBoard.Network.Security;
using SyncBoard.Network.UDP;

namespace SyncBoard.Network.TCP;

/// <summary>
/// Protocol logic for TCP messages. It is stateless and shared by all connections; everything it needs about the
/// caller comes from the <see cref="ClientSession"/> argument (never from a global "current room").
/// </summary>
public sealed class TcpMessageHandler
{
    private readonly RoomManager _rooms;
    private readonly TicketStore _tickets;
    private readonly ConnectionManager _connections;
    private readonly UdpClientManager _udp;
    private readonly NetworkOptions _options;
    private readonly ILogger<TcpMessageHandler> _log;

    public TcpMessageHandler(RoomManager rooms, TicketStore tickets, ConnectionManager connections, UdpClientManager udp,
        IOptions<NetworkOptions> options, ILogger<TcpMessageHandler> log)
    {
        _rooms = rooms;
        _tickets = tickets;
        _connections = connections;
        _udp = udp;
        _options = options.Value;
        _log = log;
    }

    // ------------------------------------------------------------------ authentication

    /// <summary>First message of every connection. Returns the new session, or null (after queueing AuthFail) on failure.</summary>
    public async Task<ClientSession?> AuthenticateAsync(TcpClientHandler conn, Envelope envelope, CancellationToken ct)
    {
        if (envelope.MessageType != MessageType.Auth)
            return Fail(conn, "Authenticate first.");

        AuthRequest? request = null;
        try { if (envelope.Payload is { } p) request = ProtocolJson.FromElement<AuthRequest>(p); }
        catch (JsonException) { /* handled below */ }

        // A generic message on purpose: do not reveal whether the ticket never existed, expired, or was revoked.
        if (string.IsNullOrEmpty(request?.Ticket) || !_tickets.TryGet(request.Ticket, out var ticket))
            return Fail(conn, "Invalid or expired ticket.");

        var room = await _rooms.GetOrLoadAsync(ticket.RoomCode, ct);
        if (room == null || !room.Members.ContainsKey(ticket.UserId))
            return Fail(conn, "Room is not available.");

        if (room.SessionCount >= _options.MaxConnectionsPerRoom && !room.HasSessionFor(ticket.UserId))
            return Fail(conn, "Room is full.");

        // One live connection per user: a reconnect replaces a half-open old connection.
        foreach (var old in _connections.GetByUser(ticket.UserId).ToList())
            old.Sender.Close("replaced by a newer connection");

        var session = new ClientSession(ticket.UserId, room.Members[ticket.UserId].DisplayName, ticket.Role, room, conn, _options);
        _connections.Add(session);
        room.AttachSession(session);                      // sends AuthOk + board state atomically
        _log.LogInformation("User joined room {Room} (connection {Conn})", room.Code, session.ConnectionId[..8]);
        return session;
    }

    private ClientSession? Fail(TcpClientHandler conn, string reason)
    {
        conn.TrySend(Envelope.Create(MessageType.AuthFail, null, null, new AuthFailPayload(reason)).ToFrame());
        return null;
    }

    public void OnDisconnected(ClientSession session)
    {
        _connections.Remove(session);
        _udp.Unregister(session);                         // clean up UDP endpoint information
        session.Room.DetachSession(session);              // notifies the other members
        _log.LogInformation("User left room {Room} (connection {Conn})", session.RoomCode, session.ConnectionId[..8]);
    }

    // ------------------------------------------------------------------ authenticated traffic

    public Task HandleAsync(ClientSession session, Envelope envelope, CancellationToken ct)
    {
        // Never trust identifiers inside the message: the session already says who/where this is.
        if (envelope.RoomId != null && !string.Equals(envelope.RoomId, session.RoomCode, StringComparison.OrdinalIgnoreCase))
        {
            Reject(session, envelope, "Room mismatch.");
            return Task.CompletedTask;
        }

        switch (envelope.MessageType)
        {
            case MessageType.Ping:
                session.Send(Envelope.Create(MessageType.Pong, session.RoomCode, null, messageId: envelope.MessageId));
                break;

            case MessageType.RequestState:
                session.Room.SendStateTo(session);
                break;

            case MessageType.Leave:
                session.Sender.Close("client requested leave");
                break;

            case var t when t.IsDrawingOperation():
                HandleDrawingOperation(session, envelope);
                break;

            default:
                session.Send(Envelope.Create(MessageType.Error, session.RoomCode, null, new ErrorPayload($"Unsupported message type {envelope.MessageType}.")));
                break;
        }
        return Task.CompletedTask;
    }

    private void HandleDrawingOperation(ClientSession session, Envelope envelope)
    {
        if (!PayloadValidator.IsValidMessageId(envelope.MessageId))
        { Reject(session, envelope, "Invalid messageId."); return; }

        if (!session.OpLimiter.TryTake())
        { Reject(session, envelope, "Rate limit exceeded."); return; }

        if (!PayloadValidator.Validate(envelope.MessageType, envelope.Payload, out var error))
        { Reject(session, envelope, error); return; }

        session.Room.SubmitOperation(session, envelope);   // sequencing, persistence and broadcast happen inside the room lock
    }

    private static void Reject(ClientSession session, Envelope envelope, string reason)
        => session.Send(Envelope.Create(MessageType.OperationRejected, session.RoomCode, null,
            new OperationRejectedPayload(envelope.MessageId, reason)));
}

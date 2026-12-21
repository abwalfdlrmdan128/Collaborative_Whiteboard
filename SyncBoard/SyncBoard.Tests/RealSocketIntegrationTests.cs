using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SyncBoard.Core.DTOs;
using SyncBoard.Core.Enums;
using SyncBoard.Core.Options;
using SyncBoard.Core.Protocol;
using SyncBoard.Network;
using SyncBoard.Network.Connections;
using SyncBoard.Network.Rooms;
using SyncBoard.Network.TCP;
using SyncBoard.Network.UDP;
using Xunit;

namespace SyncBoard.Tests;

/// <summary>
/// Real-socket integration tests: every test spins up the actual TcpServer + UdpServer + RoomService on 127.0.0.1:0
/// and talks to them with real TcpClient and UdpClient sockets.
/// </summary>
public sealed class RealSocketIntegrationTests
{
    private sealed class TestServer : IAsyncDisposable
    {
        public IHost Host { get; }
        public RoomService Rooms => Host.Services.GetRequiredService<RoomService>();
        public TcpServer Tcp => Host.Services.GetRequiredService<TcpServer>();
        public UdpServer Udp => Host.Services.GetRequiredService<UdpServer>();
        public UdpMessageHandler UdpHandler => Host.Services.GetRequiredService<UdpMessageHandler>();
        public ServerEndpointInfo Endpoints => Host.Services.GetRequiredService<ServerEndpointInfo>();

        private TestServer(IHost host) => Host = host;

        public static async Task<TestServer> StartAsync(Dictionary<string, string?>? overrides = null)
        {
            var settings = new Dictionary<string, string?>
            {
                ["SyncBoard:Network:BindAddress"] = "127.0.0.1",
                ["SyncBoard:Network:TcpPort"] = "0",
                ["SyncBoard:Network:UdpPort"] = "0",
                ["SyncBoard:Network:MaxTcpMessageBytes"] = "65536",
                ["SyncBoard:Network:MaxUdpDatagramBytes"] = "1200",
                ["SyncBoard:Network:OpsMaxPerSecond"] = "200",
                ["SyncBoard:Network:OpsBurst"] = "200",
                ["SyncBoard:Network:UdpMaxPerSecond"] = "200",
                ["SyncBoard:Network:UdpBurst"] = "200"
            };
            if (overrides != null)
                foreach (var (k, v) in overrides) settings[k] = v;

            var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Services.AddSyncBoardNetwork(builder.Configuration, useInMemoryStorage: true);

            var host = builder.Build();
            await host.StartAsync();
            return new TestServer(host);
        }

        public async Task<RawTcpPeer> ConnectAndAuthAsync(string ticket)
        {
            var peer = new RawTcpPeer();
            await peer.ConnectAsync(Endpoints.TcpPort);
            await peer.SendAsync(Envelope.Create(MessageType.Auth, null, null, new AuthRequest(ticket)));
            peer.AuthOk = await peer.ReadPayloadAsync<AuthOkPayload>(MessageType.AuthOk);
            peer.InitialState = await peer.ReadPayloadAsync<BoardStatePayload>(MessageType.BoardState);
            return peer;
        }

        public async ValueTask DisposeAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Host.StopAsync(cts.Token);
            Host.Dispose();
        }
    }

    private sealed class RawTcpPeer : IAsyncDisposable
    {
        private readonly TcpClient _client = new() { NoDelay = true };
        private NetworkStream _stream = null!;
        public AuthOkPayload? AuthOk { get; set; }
        public BoardStatePayload? InitialState { get; set; }
        public NetworkStream Stream => _stream;

        public async Task ConnectAsync(int port)
        {
            await _client.ConnectAsync(IPAddress.Loopback, port);
            _stream = _client.GetStream();
        }

        public Task SendAsync(Envelope env) => FrameCodec.WriteFrameAsync(_stream, env.ToFrame(), CancellationToken.None).AsTask();

        public async Task<Envelope?> ReadAsync(int timeoutMs = 4000)
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            var body = await FrameCodec.ReadFrameAsync(_stream, 262_144, cts.Token);
            return body == null ? null : ProtocolJson.Deserialize<Envelope>(body);
        }

        public async Task<Envelope> ReadUntilAsync(MessageType expected, int timeoutMs = 4000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                int left = Math.Max(100, (int)(deadline - DateTime.UtcNow).TotalMilliseconds);
                var env = await ReadAsync(left);
                Assert.NotNull(env);
                if (env!.MessageType == expected) return env;
            }
            throw new TimeoutException($"Timed out waiting for TCP {expected}.");
        }

        public async Task<T> ReadPayloadAsync<T>(MessageType expected, int timeoutMs = 4000)
        {
            var env = await ReadUntilAsync(expected, timeoutMs);
            return ProtocolJson.FromElement<T>(env.Payload!.Value)!;
        }

        public ValueTask DisposeAsync()
        {
            _client.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static object SampleLine(double x0 = 10, double y0 = 20, double x1 = 100, double y1 = 120)
        => new { startX = x0, startY = y0, endX = x1, endY = y1, color = "#4f46e5", lineWidth = 4 };

    [Fact]
    public async Task Tcp_Auth_Draw_Broadcast_Ack_And_UndoRedo_EndToEnd()
    {
        await using var srv = await TestServer.StartAsync();
        var owner = (await srv.Rooms.CreateRoomAsync("Alice", "Demo Board", null)).Session!;
        var guest = (await srv.Rooms.JoinRoomAsync(owner.RoomCode, "Bob", null)).Session!;

        await using var alice = await srv.ConnectAndAuthAsync(owner.Ticket);
        await using var bob = await srv.ConnectAndAuthAsync(guest.Ticket);

        // Alice receives UserJoined when Bob connects.
        var joined = await alice.ReadUntilAsync(MessageType.UserJoined);
        Assert.Equal("Bob", ProtocolJson.FromElement<UserJoinedPayload>(joined.Payload!.Value)!.User.DisplayName);

        // Alice commits a DrawLine -> Alice gets OperationAck(seq=1), Bob gets DrawLine(seq=1).
        await alice.SendAsync(Envelope.Create(MessageType.DrawLine, owner.RoomCode, owner.UserId.ToString("N"), SampleLine(), "alice-line-01"));
        var ack = await alice.ReadUntilAsync(MessageType.OperationAck);
        Assert.Equal(1, ack.Sequence);
        Assert.Equal("alice-line-01", ack.MessageId);

        var relayed = await bob.ReadUntilAsync(MessageType.DrawLine);
        Assert.Equal(1, relayed.Sequence);
        Assert.Equal(owner.UserId.ToString("N"), relayed.SenderId);

        // Alice undoes her line -> Alice gets Ack(seq=2), Bob gets Undo(seq=2).
        await alice.SendAsync(Envelope.Create(MessageType.Undo, owner.RoomCode, null, messageId: "alice-undo-01"));
        Assert.Equal(2, (await alice.ReadUntilAsync(MessageType.OperationAck)).Sequence);
        Assert.Equal(2, (await bob.ReadUntilAsync(MessageType.Undo)).Sequence);

        // Bob requests full state -> receives BoardState reflecting seq 2 with op #1 inactive.
        await bob.SendAsync(Envelope.Create(MessageType.RequestState, owner.RoomCode, null));
        var state = await bob.ReadPayloadAsync<BoardStatePayload>(MessageType.BoardState);
        Assert.Equal(2, state.LastSequence);
        Assert.Single(state.Ops);
        Assert.False(state.Ops[0].Active);
    }

    [Fact]
    public async Task Tcp_Ping_Returns_Pong_With_Same_MessageId()
    {
        await using var srv = await TestServer.StartAsync();
        var owner = (await srv.Rooms.CreateRoomAsync("Alice", "Ping Room", null)).Session!;
        await using var alice = await srv.ConnectAndAuthAsync(owner.Ticket);

        await alice.SendAsync(Envelope.Create(MessageType.Ping, owner.RoomCode, null, messageId: "ping-rtt-0001"));
        var pong = await alice.ReadUntilAsync(MessageType.Pong);
        Assert.Equal("ping-rtt-0001", pong.MessageId);
    }

    [Fact]
    public async Task Tcp_InvalidTicket_Returns_AuthFail_And_Closes()
    {
        await using var srv = await TestServer.StartAsync();
        await using var peer = new RawTcpPeer();
        await peer.ConnectAsync(srv.Endpoints.TcpPort);

        await peer.SendAsync(Envelope.Create(MessageType.Auth, null, null, new AuthRequest("bogus-ticket")));
        var fail = await peer.ReadUntilAsync(MessageType.AuthFail);
        Assert.Equal(MessageType.AuthFail, fail.MessageType);
        Assert.Null(await peer.ReadAsync()); // server closes the socket right after AuthFail
    }

    [Fact]
    public async Task Tcp_OversizedFrame_DisconnectsBadClient_WithoutCrashingServer()
    {
        await using var srv = await TestServer.StartAsync();
        var owner = (await srv.Rooms.CreateRoomAsync("Alice", "Resilience", null)).Session!;
        await using var good = await srv.ConnectAndAuthAsync(owner.Ticket);

        // Bad client sends a 4-byte length header declaring 10 MB (> 64 KB limit).
        await using var bad = new RawTcpPeer();
        await bad.ConnectAsync(srv.Endpoints.TcpPort);
        var badHeader = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(badHeader, 10_000_000);
        await bad.Stream.WriteAsync(badHeader);
        Assert.Null(await bad.ReadAsync()); // dropped cleanly by server

        // Good client is completely unaffected and can still commit operations.
        await good.SendAsync(Envelope.Create(MessageType.DrawLine, owner.RoomCode, null, SampleLine(), "healthy-op-01"));
        var ack = await good.ReadUntilAsync(MessageType.OperationAck);
        Assert.Equal(1, ack.Sequence);
    }

    [Fact]
    public async Task Tcp_ConcurrentMultiClient_ProducesGapFreeOrderedSequences()
    {
        await using var srv = await TestServer.StartAsync();
        var owner = (await srv.Rooms.CreateRoomAsync("User0", "Concurrency Stress", null)).Session!;

        const int clientCount = 4;
        const int opsPerClient = 15;
        const int totalOps = clientCount * opsPerClient;

        var sessions = new List<RoomSession> { owner };
        for (int i = 1; i < clientCount; i++)
            sessions.Add((await srv.Rooms.JoinRoomAsync(owner.RoomCode, $"User{i}", null)).Session!);

        var peers = new List<RawTcpPeer>();
        try
        {
            foreach (var s in sessions) peers.Add(await srv.ConnectAndAuthAsync(s.Ticket));

            // All 4 real TCP clients blast operations concurrently.
            await Task.WhenAll(peers.Select((peer, idx) => Task.Run(async () =>
            {
                for (int k = 0; k < opsPerClient; k++)
                {
                    await peer.SendAsync(Envelope.Create(MessageType.DrawLine, owner.RoomCode, null,
                        SampleLine(idx * 10, k * 5, idx * 10 + 20, k * 5 + 20), $"c{idx}-op-{k:D4}-xx"));
                }
            })));

            // Each client must receive every single sequence 1..60 (via OperationAck for its own + DrawLine for peers).
            await Task.WhenAll(peers.Select(async peer =>
            {
                var seen = new List<long>(totalOps);
                var deadline = DateTime.UtcNow.AddSeconds(8);
                while (seen.Count < totalOps && DateTime.UtcNow < deadline)
                {
                    var env = await peer.ReadAsync(3000);
                    Assert.NotNull(env);
                    if (env!.MessageType is MessageType.OperationAck or MessageType.DrawLine && env.Sequence.HasValue)
                        seen.Add(env.Sequence.Value);
                }
                Assert.Equal(totalOps, seen.Count);
                Assert.Equal(Enumerable.Range(1, totalOps).Select(x => (long)x), seen);
            }));
        }
        finally
        {
            foreach (var p in peers) await p.DisposeAsync();
        }
    }

    [Fact]
    public async Task Tcp_MultiRoom_Isolation_NeverLeaksBetweenRooms()
    {
        await using var srv = await TestServer.StartAsync();
        var roomA = (await srv.Rooms.CreateRoomAsync("Alice", "Room A", null)).Session!;
        var roomB = (await srv.Rooms.CreateRoomAsync("Bob", "Room B", null)).Session!;

        await using var alice = await srv.ConnectAndAuthAsync(roomA.Ticket);
        await using var bob = await srv.ConnectAndAuthAsync(roomB.Ticket);

        await alice.SendAsync(Envelope.Create(MessageType.DrawLine, roomA.RoomCode, null, SampleLine(), "roomA-op-0001"));
        Assert.Equal(1, (await alice.ReadUntilAsync(MessageType.OperationAck)).Sequence);

        // Bob sends a Ping and must receive Pong directly without ever seeing Room A's DrawLine.
        await bob.SendAsync(Envelope.Create(MessageType.Ping, roomB.RoomCode, null, messageId: "roomB-ping-01"));
        var nextForBob = await bob.ReadAsync();
        Assert.NotNull(nextForBob);
        Assert.Equal(MessageType.Pong, nextForBob!.MessageType);
    }

    [Fact]
    public async Task Tcp_Reconnect_And_DuplicateMessageId_IsIdempotent()
    {
        await using var srv = await TestServer.StartAsync();
        var owner = (await srv.Rooms.CreateRoomAsync("Alice", "Reconnect Room", null)).Session!;

        await using (var first = await srv.ConnectAndAuthAsync(owner.Ticket))
        {
            await first.SendAsync(Envelope.Create(MessageType.DrawLine, owner.RoomCode, null, SampleLine(), "idempotent-01"));
            var ack1 = await first.ReadUntilAsync(MessageType.OperationAck);
            Assert.Equal(1, ack1.Sequence);
        }

        // Reconnect with the same ticket and resend the same messageId (simulating an unacked retry).
        await using var second = await srv.ConnectAndAuthAsync(owner.Ticket);
        Assert.Equal(1, second.InitialState!.LastSequence);

        await second.SendAsync(Envelope.Create(MessageType.DrawLine, owner.RoomCode, null, SampleLine(), "idempotent-01"));
        var ack2 = await second.ReadUntilAsync(MessageType.OperationAck);
        Assert.Equal(1, ack2.Sequence); // original sequence returned, NOT 2!

        await second.SendAsync(Envelope.Create(MessageType.RequestState, owner.RoomCode, null));
        var state = await second.ReadPayloadAsync<BoardStatePayload>(MessageType.BoardState);
        Assert.Single(state.Ops);
        Assert.Equal(1, state.LastSequence);
    }

    [Fact]
    public async Task Tcp_RateLimit_RejectsBurstOverflow()
    {
        await using var srv = await TestServer.StartAsync(new Dictionary<string, string?>
        {
            ["SyncBoard:Network:OpsMaxPerSecond"] = "1",
            ["SyncBoard:Network:OpsBurst"] = "2"
        });
        var owner = (await srv.Rooms.CreateRoomAsync("Alice", "Rate Limit", null)).Session!;
        await using var alice = await srv.ConnectAndAuthAsync(owner.Ticket);

        // Send 3 ops immediately -> first 2 succeed, 3rd is rate-limited.
        for (int i = 1; i <= 3; i++)
            await alice.SendAsync(Envelope.Create(MessageType.DrawLine, owner.RoomCode, null, SampleLine(), $"rl-msg-000{i}"));

        Assert.Equal(MessageType.OperationAck, (await alice.ReadAsync())!.MessageType);
        Assert.Equal(MessageType.OperationAck, (await alice.ReadAsync())!.MessageType);
        var third = await alice.ReadAsync();
        Assert.Equal(MessageType.OperationRejected, third!.MessageType);
        Assert.Contains("Rate limit", ProtocolJson.FromElement<OperationRejectedPayload>(third.Payload!.Value)!.Reason);
    }

    [Fact]
    public async Task Udp_Register_And_Relay_OverwritesSpoofedSenderAndRoom()
    {
        await using var srv = await TestServer.StartAsync();
        var owner = (await srv.Rooms.CreateRoomAsync("Alice", "UDP Room", null)).Session!;
        var guest = (await srv.Rooms.JoinRoomAsync(owner.RoomCode, "Bob", null)).Session!;

        await using var aliceTcp = await srv.ConnectAndAuthAsync(owner.Ticket);
        await using var bobTcp = await srv.ConnectAndAuthAsync(guest.Ticket);

        var serverEp = new IPEndPoint(IPAddress.Loopback, srv.Endpoints.UdpPort);
        using var aliceUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var bobUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));

        // Both register their UDP endpoints using the secret udpToken received over TCP AuthOk.
        var regA = new UdpMessage { Type = UdpMessageType.Register, ConnectionId = aliceTcp.AuthOk!.ConnectionId, Token = aliceTcp.AuthOk.UdpToken }.ToBytes();
        var regB = new UdpMessage { Type = UdpMessageType.Register, ConnectionId = bobTcp.AuthOk!.ConnectionId, Token = bobTcp.AuthOk.UdpToken }.ToBytes();
        await aliceUdp.SendAsync(regA, serverEp);
        await bobUdp.SendAsync(regB, serverEp);

        using var cts = new CancellationTokenSource(4000);
        var ackA = ProtocolJson.Deserialize<UdpMessage>((await aliceUdp.ReceiveAsync(cts.Token)).Buffer);
        var ackB = ProtocolJson.Deserialize<UdpMessage>((await bobUdp.ReceiveAsync(cts.Token)).Buffer);
        Assert.Equal(UdpMessageType.RegisterAck, ackA!.Type);
        Assert.Equal(UdpMessageType.RegisterAck, ackB!.Type);

        // Alice sends a CursorMove attempting to spoof SenderId & RoomId.
        var spoofed = new UdpMessage
        {
            Type = UdpMessageType.CursorMove,
            SenderId = "spoofed-attacker-id",
            RoomId = "SB-ZZZZZZ",
            Sequence = 5,
            X = 320,
            Y = 180
        }.ToBytes();
        await aliceUdp.SendAsync(spoofed, serverEp);

        var received = ProtocolJson.Deserialize<UdpMessage>((await bobUdp.ReceiveAsync(cts.Token)).Buffer);
        Assert.NotNull(received);
        Assert.Equal(UdpMessageType.CursorMove, received!.Type);
        Assert.Equal(owner.UserId.ToString("N"), received.SenderId); // overwritten with authentic Alice ID!
        Assert.Equal("Alice", received.SenderName);
        Assert.Equal(owner.RoomCode, received.RoomId);               // overwritten with authentic room!
        Assert.Equal(320, received.X);
        Assert.Equal(180, received.Y);
    }

    [Fact]
    public async Task Udp_Unregistered_Stale_And_Oversized_Datagrams_AreDropped()
    {
        await using var srv = await TestServer.StartAsync();
        var owner = (await srv.Rooms.CreateRoomAsync("Alice", "UDP Security", null)).Session!;
        await using var aliceTcp = await srv.ConnectAndAuthAsync(owner.Ticket);

        var serverEp = new IPEndPoint(IPAddress.Loopback, srv.Endpoints.UdpPort);

        // 1. Unregistered client sends CursorMove -> silently dropped & counted.
        using var rogueUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await rogueUdp.SendAsync(new UdpMessage { Type = UdpMessageType.CursorMove, Sequence = 1, X = 1, Y = 1 }.ToBytes(), serverEp);

        // 2. Oversized datagram (> 1200 bytes) -> dropped before parsing & counted.
        await rogueUdp.SendAsync(new byte[1500], serverEp);

        // 3. Registered client sends seq 10 then stale seq 4 -> seq 4 counted as stale.
        using var aliceUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await aliceUdp.SendAsync(new UdpMessage { Type = UdpMessageType.Register, ConnectionId = aliceTcp.AuthOk!.ConnectionId, Token = aliceTcp.AuthOk.UdpToken }.ToBytes(), serverEp);
        using var cts = new CancellationTokenSource(4000);
        var ack = ProtocolJson.Deserialize<UdpMessage>((await aliceUdp.ReceiveAsync(cts.Token)).Buffer);
        Assert.Equal(UdpMessageType.RegisterAck, ack!.Type);

        await aliceUdp.SendAsync(new UdpMessage { Type = UdpMessageType.CursorMove, Sequence = 10, X = 50, Y = 50 }.ToBytes(), serverEp);
        await aliceUdp.SendAsync(new UdpMessage { Type = UdpMessageType.CursorMove, Sequence = 4, X = 10, Y = 10 }.ToBytes(), serverEp);

        // Give UdpServer receive loop a brief moment to process all 4 datagrams.
        var waitUntil = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < waitUntil &&
               (srv.UdpHandler.Unregistered < 1 || srv.Udp.OversizedDropped < 1 || srv.UdpHandler.Stale < 1))
        {
            await Task.Delay(25);
        }

        Assert.True(srv.UdpHandler.Unregistered >= 1, "Expected unregistered datagram to be counted.");
        Assert.True(srv.Udp.OversizedDropped >= 1, "Expected oversized datagram to be counted.");
        Assert.True(srv.UdpHandler.Stale >= 1, "Expected stale/reordered datagram to be counted.");
    }

    [Fact]
    public async Task RoomService_PrivateRoom_EnforcesPasscode_And_LeaveRevokesAccess()
    {
        await using var srv = await TestServer.StartAsync();
        var created = await srv.Rooms.CreateRoomAsync("Alice", "Secret Room", "pass-9999");
        Assert.True(created.Succeeded);
        var code = created.Session!.RoomCode;

        Assert.Equal(RoomError.PasscodeRequired, (await srv.Rooms.JoinRoomAsync(code, "Bob", null)).Error);
        Assert.Equal(RoomError.WrongPasscode, (await srv.Rooms.JoinRoomAsync(code, "Bob", "wrong")).Error);

        var joined = await srv.Rooms.JoinRoomAsync(code, "Bob", "pass-9999");
        Assert.True(joined.Succeeded);

        // After Bob leaves, his ticket must be revoked and TCP Auth must fail.
        await srv.Rooms.LeaveAsync(joined.Session!.UserId, code);
        await using var bobTcp = new RawTcpPeer();
        await bobTcp.ConnectAsync(srv.Endpoints.TcpPort);
        await bobTcp.SendAsync(Envelope.Create(MessageType.Auth, null, null, new AuthRequest(joined.Session.Ticket)));
        Assert.Equal(MessageType.AuthFail, (await bobTcp.ReadUntilAsync(MessageType.AuthFail)).MessageType);
    }
}

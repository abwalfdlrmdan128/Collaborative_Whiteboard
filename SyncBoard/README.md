# SyncBoard – Real-Time Collaborative Whiteboard (TCP + UDP, no SignalR)

An academic **Network Programming** project: a collaborative whiteboard whose real-time layer is written directly on
`System.Net.Sockets` (`TcpListener`/`TcpClient`/`NetworkStream`, `UdpClient`) – no SignalR, no networking libraries, no HTTP polling.

```
Browser ──(local WebSocket, 127.0.0.1 only)── SyncBoard.Agent ──(TCP + UDP, System.Net.Sockets)── Central server (inside ASP.NET Core MVC host)
                                                                                                         │ TCP + UDP
Other user's Browser ──(local WebSocket)── Other user's Agent ───────────────────────────────────────────┘
```

Browsers cannot open raw TCP/UDP sockets, so every user runs a tiny **local agent**. The WebSocket is *only* the
browser↔agent bridge; the agent↔server protocol is custom TCP framing + UDP datagrams.

## 1. Quick start

Prerequisites: **.NET 10 SDK**. SQL Server / LocalDB is optional (see "in-memory" below).

```bash
# 1. server (web app + TCP 9000 + UDP 9001). No database needed for a first try:
scripts/run-server.sh inmemory            # Windows: scripts\run-server.ps1 -InMemory
#    -> https://localhost:5003   (trust the dev cert once:  dotnet dev-certs https --trust)

# 2. on EACH user's computer: the local agent
scripts/run-agent.sh                      # prints a pairing code, e.g. K7QM-2XWD

# 3. open https://localhost:5003, enter a name, "Create room", copy the invite link, open it in another browser.
#    The whiteboard page asks for the agent's pairing code once.
```

**Two users on one computer** (to test): use two different browsers (or a normal + an incognito window – the room membership
lives in a cookie) and two agents on different ports:
`scripts/run-agent.sh --port 17001` and `scripts/run-agent.sh --port 17002 --pairing-code BBBB-3333`;
in the second window open `…/Room/Board/SB-XXXXXX?agentPort=17002`.

**Over a LAN**: run the server on one machine (allow TCP 9000 + UDP 9001 in its firewall), and on every other machine start
`scripts/run-agent.sh --server <server-ip>`. Add the page origin to `Agent:AllowedOrigins` in the agent's `appsettings.json`
(or `--origin https://<server-ip>:5003`).

### With SQL Server (default)
`appsettings.json` → `ConnectionStrings:SyncBoard` (default = LocalDB). On startup the schema is created automatically.
To use real **EF Core migrations**:

```bash
scripts/create-migration.sh InitialCreate     # or scripts\create-migration.ps1
```
(`dotnet ef migrations add InitialCreate --project SyncBoard.Infrastructure --output-dir Migrations` + `database update`.
Once a migration exists the app applies migrations at startup instead of `EnsureCreated`. If you created the DB with
`EnsureCreated` first, drop it before the first migration.)

## 2. Solution structure and responsibilities

```
SyncBoard.sln
├── SyncBoard.Core            Pure, dependency-free: entities, enums, protocol (Envelope, UdpMessage, FrameCodec = length-prefix
│                             framing), RoomBoardState (ordered board + undo/redo + dedupe), payload validation, token bucket,
│                             room-code generator, PBKDF2 hasher, store interfaces (IRoomStore / IBoardStore).
├── SyncBoard.Network         The socket server (hosted as BackgroundServices) + room logic. Knows nothing about MVC or EF.
│   ├── TCP/                  TcpServer, TcpClientHandler (read loop + writer task per connection), TcpMessageHandler, TcpConnectionManager
│   ├── UDP/                  UdpServer (receive / send / sweeper loops), UdpMessageHandler, UdpClientManager, UdpOutbox
│   ├── Rooms/                RoomManager (live rooms), RoomRuntime (per-room lock, sequencing, broadcast), RoomService (create/join/leave)
│   ├── Connections/          ClientSession (per-connection user+room context), ConnectionManager, ServerEndpointInfo
│   ├── Persistence/          PersistenceQueue + PersistenceWorker (async batched DB writer, flush on shutdown)
│   ├── Security/             TicketStore (HTTP→TCP bridge credentials)
│   └── Storage/              In-memory stores (demo/tests)
├── SyncBoard.Infrastructure  EF Core + SQL Server: DbContext, entity configurations (indexes/relations), RoomStore, BoardStore
├── SyncBoard.MVC             ASP.NET Core MVC UI + HTTP API (Home/Room controllers, RoomsApiController, views, canvas JS)
├── SyncBoard.Agent           Local console/worker app: TcpClientService, UdpClientService, LocalWebSocketServer (127.0.0.1), AgentSession
└── SyncBoard.Tests           xUnit unit + real-socket integration tests          (tests/e2e: optional Node end-to-end test)
```

## 3. Protocols

### TCP (committed operations, control) – `[4-byte big-endian length][UTF-8 JSON envelope]`
`FrameCodec` reads exactly 4 bytes, validates `0 < length ≤ MaxTcpMessageBytes` (256 KB; otherwise the connection is closed), then reads
exactly `length` bytes (loops until full – a single `ReadAsync` may return less). Envelope:
`{ messageId, messageType, roomId, senderId, timestamp, sequence?, payload }`. `roomId`/`senderId` from clients are **never trusted**.

| Client → server | Server → client |
|---|---|
| `Auth`, `Ping`, `RequestState`, `Leave` | `AuthOk`, `AuthFail`, `Pong`, `BoardState` (chunked), `UserJoined`, `UserLeft`, `Error` |
| `DrawStroke`, `DrawLine`, `DrawRectangle`, `DrawCircle`, `AddText`, `ClearBoard`, `Undo`, `Redo` | the same op types (to the *other* members) with a room `sequence`; `OperationAck` (to the sender); `OperationRejected` |

*Design note:* the spec's `DrawStart/DrawMove/DrawEnd` are the `phase` field (`start|move|end`) of the UDP **DrawingPreview**;
the finished stroke is committed over TCP as one `DrawStroke` (persisting every mouse-move would flood the log).

### UDP (lossy, real-time): `CursorMove`, `CursorLeave`, `DrawingPreview`, `UserPresence`, `Register`/`RegisterAck`
JSON datagrams ≤ 1200 bytes with a per-sender `sequence`; receivers (server and browser) drop stale/out-of-order ones.

### Flows
**Join:** MVC validates room id (+passcode) → `RoomService` creates user/membership, registers it in `RoomManager`, issues a random 256-bit
**ticket** → page embeds the ticket → browser sends `hello{pairingCode, ticket}` to the agent → agent opens TCP and sends `Auth{ticket}` →
server validates, replaces any stale connection of that user, and – *inside the room lock* – adds the session and sends `AuthOk` + the board
(`BoardState` chunks) → other members get `UserJoined`.
**UDP registration (secure):** `AuthOk` carries `connectionId` + secret `udpToken`. The agent sends UDP `Register{connectionId, token}`; if it matches a live
TCP session the datagram's source `ip:port` is bound to that session (`RegisterAck`). Every later datagram is identified **only** by its source endpoint;
`senderId/roomId` inside it are overwritten with the authenticated values. Register doubles as heartbeat (5 s); silent endpoints are dropped after 20 s.
**Draw:** browser → agent (WS) → TCP → server: validate → rate-limit → room lock { dedupe → sequence → apply → enqueue DB write → enqueue frame into every member's outgoing channel }
→ other agents → browsers. Sender gets `OperationAck{sequence}`. Meanwhile UDP carries cursor/preview traffic.

## 4. Concurrency strategy (important for the report)
* **One private lock per room** (`RoomRuntime._gate`); no global lock. Different rooms run fully in parallel.
* Inside the lock (microseconds, no I/O, no `await`): dedupe check → sequence number → apply to `RoomBoardState` → `PersistenceQueue.Enqueue` →
  `TrySend` into each session's bounded `Channel<byte[]>`. Because the broadcast enqueue is inside the lock, **every client receives operations in sequence order**.
* One **writer task per TCP connection** drains that channel → a slow client can't block the room; if its queue overflows it is disconnected and re-syncs on reconnect.
* **Joining is atomic** with respect to commits (attach + board snapshot under the same lock) → no missed or duplicated operations.
* **Duplicate protection:** every operation has a client `messageId`; the server remembers recent `(user, messageId) → sequence` (also restored from snapshots/DB). Resent ops after a reconnect are acked, not re-applied.
* **Undo/Redo:** per-user stacks resolved by the server inside the lock → simultaneous Undo from two users can never undo each other's work or the same element twice. Clear is undoable.
* `ConcurrentDictionary` for registries (rooms, sessions, UDP endpoints, tickets); per-room async load lock; UDP receive loop never sends (enqueues to `UdpOutbox`, `DropOldest`).
* **Persistence:** one writer reads a FIFO channel → a snapshot is always written after the operations it contains; on shutdown the queue is flushed (`HostOptions.ShutdownTimeout = 20 s`). DB `UNIQUE(RoomId, SequenceNumber)` guards the log.

## 5. Persistence & recovery
Tables: `Users`, `Rooms` (unique `RoomCode`), `RoomMembers` (unique room+user), `DrawingOperations` (unique room+sequence, raw JSON payload, `ClientMessageId`),
`BoardSnapshots` (every 100 ops, newest 3 kept). Restore = latest snapshot + replay of later operations through the same `RoomBoardState` code.
Reconnect = same ticket → server resends the board; the browser keeps unacknowledged drawings as *pending* and resends them.

## 6. Security measures
Secure random room codes (`SB-XXXXXX`, 32-symbol alphabet, 30 bits) · private rooms with PBKDF2 passcodes · per-room membership required for every API read ·
tickets (256-bit, expiring, revoked on leave) · max TCP frame / UDP datagram size · payload validation (ranges, colors, lengths) · rate limits (UDP 60/s, ops 30/s per client,
HTTP 20/min/IP) · malformed-message/oversized-frame handling that never crashes the server · UDP endpoint validated against the authenticated TCP session ·
agent bridge bound to **127.0.0.1**, **Origin allow-list** (403 otherwise), **pairing code** (constant-time compare), commands before `hello` refused ·
signed HttpOnly SameSite=Strict room cookie · antiforgery on forms · CSP without inline scripts (`connect-src` limited to `ws://127.0.0.1:*`) · no tickets/tokens in logs.
Known limits: no TLS on the raw TCP/UDP channel (use a VPN/TLS terminator for the internet); UDP source-IP spoofing is out of scope.
Safari blocks `ws://127.0.0.1` from HTTPS pages (mixed content) – use Chrome/Edge/Firefox.

## 7. Configuration
`SyncBoard.MVC/appsettings.json` → `SyncBoard:Network` (ports, limits, timeouts, snapshot interval), `SyncBoard:Storage:Provider` (`SqlServer`|`InMemory`),
`SyncBoard:Agent:DefaultPort`. Agent: `SyncBoard.Agent/appsettings.json` (`ServerHost`, `TcpPort`, `UdpPort`, `LocalPort`, `AllowedOrigins`) or CLI
`--server --tcp --udp --port --origin --pairing-code`.

## 8. Tests – see `docs/TESTING.md`
`dotnet test` (50 xUnit tests: framing, board state/undo/redo/snapshots, validation, rate limiting, **real TCP/UDP integration**) and `tests/e2e` (full-stack).

## 9. Main technical challenges (and how they are solved)
TCP is a byte stream → length-prefix framing · UDP identity is spoofable → endpoint binding to the TCP session · ordering under concurrency → per-room lock + sequence + ordered per-client queues ·
slow consumers → bounded channels + disconnect · reconnect without losing work → pending queue + dedupe by `messageId` · browser can't use sockets → local agent with a hardened loopback bridge ·
DB latency off the hot path → async persistence queue with snapshot+replay recovery.

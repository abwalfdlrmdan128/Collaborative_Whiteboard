# SyncBoard – Testing & Live Discussion Playbook

This guide covers both the **automated xUnit test suite** (`SyncBoard.Tests`) and a **5-minute live demonstration flow** tailored for a Network Programming project discussion.

---

## 1. Automated Test Suite (`dotnet test`)

Run all tests across the solution:

```bash
./scripts/run-tests.sh
# or directly:
dotnet test SyncBoard/SyncBoard.sln --logger "console;verbosity=normal"
```

### What Is Tested

| Test Class | Focus | Key Network Programming Concepts Proven |
|---|---|---|
| `FrameCodecTests` | TCP Length-Prefix Framing | `[4-byte big-endian length][body]` round-trip, **1-byte fragmented stream reassembly**, coalesced multi-frame reads, clean EOF, truncated header/body (`EndOfStreamException`), zero/negative/oversized length rejection (`InvalidDataException`). |
| `RoomBoardStateTests` | Authoritative Room State | Gap-free monotonic sequence assignment, **per-user Undo/Redo isolation** (User B cannot undo User A), undoable/redoable `ClearBoard`, `clientMessageId` **idempotency/deduplication**, snapshot JSON round-trip + incremental replay recovery. |
| `PayloadValidatorTests` | Server-Side Validation | Bounds checking for strokes, lines, rectangles (including `fillColor`), circles, text, `#RRGGBB` colors, max point count, font sizes, and `messageId` format. |
| `SecurityAndRateLimitTests` | Security & Throttling | Cryptographic `RoomCode` generation (`SB-XXXXXX`, no ambiguous chars), PBKDF2 salted hashing (`SecretHasher`), deterministic `TokenBucket` burst + refill, constant-time `PairingCode` comparison. |
| `RealSocketIntegrationTests` | **Real `TcpClient` + `UdpClient` Loopback Sockets** | Spins up the real `TcpServer` + `UdpServer` + `RoomService` on `127.0.0.1:0` and verifies:<br>• Full Auth → `AuthOk` + `BoardState` → `DrawLine` → `OperationAck` + Peer broadcast → `Undo` → `RequestState`<br>• Framed TCP `Ping` → `Pong` correlation<br>• Invalid ticket → `AuthFail` + disconnect<br>• Oversized TCP frame drops rogue client without crashing server<br>• **Concurrency stress:** 4 real TCP clients × 15 simultaneous ops = 60 gap-free, identically ordered operations<br>• Multi-room isolation (Room A never leaks to Room B)<br>• Reconnect + duplicate `messageId` retry does not duplicate stroke<br>• Server-side TCP operation rate limiting (`OperationRejected`)<br>• **UDP anti-spoofing:** `Register` + `RegisterAck` bound to TCP session; spoofed `SenderId`/`RoomId` overwritten by server<br>• **UDP resilience:** unregistered, stale/out-of-order, and oversized (> 1200 B) datagrams dropped & counted<br>• Private room passcode enforcement & ticket revocation on `Leave` |

---

## 2. Quick Live Demo Setup (Two Users on One PC)

Stop any running instance first, then launch the entire demo stack with **one command**:

```bash
./scripts/demo-two-users.sh
```

This starts:
- **Central Server** (`InMemory` mode): `https://localhost:5003` · TCP `:9000` · UDP `:9001`
- **User 1 Agent**: port `17001` · pairing code `DEMO-1111`
- **User 2 Agent**: port `17002` · pairing code `DEMO-2222`

---

## 3. 5-Minute Live Discussion Choreography

Place two browser windows side-by-side (left = normal browser, right = incognito window).

### Step 1 – Architecture Overview (30s)
- Open `https://localhost:5003` in the left window.
- Point to the **Protocol Architecture Strip** on the Home page:
  - Browser ↔ `SyncBoard.Agent` over loopback `ws://127.0.0.1` (Origin allow-list + pairing code)
  - `SyncBoard.Agent` ↔ Central Server over raw **`TcpClient` (:9000)** and **`UdpClient` (:9001)** — zero SignalR.

### Step 2 – Create Room & Connect Both Users (45s)
- Left window: enter `Alice`, click **Create room**.
- Click **Copy User-2 link (port 17002)** on the Room Created page, then click **Open whiteboard**.
- Enter pairing code `DEMO-1111` → watch **Agent / TCP / UDP** pills turn green.
- Right window (incognito): paste the User-2 link, enter `Bob`, click **Join room**.
- Port `17002` is pre-filled automatically; enter `DEMO-2222` → **Alice immediately receives `UserJoined`** and sees Bob's chip appear.

### Step 3 – Prove TCP vs. UDP Live Using the Network Inspector (90s)
- Open **Inspector** (top bar button or press `I`) in either window.
- **Move Bob's mouse** over the canvas without clicking:
  - Point to the **UDP Datagrams** counter climbing (`pkt/s`) and `UDP ↓ CursorMove` entries in the live feed, while **TCP Frames** stays completely flat!
- **Start dragging a stroke / filled rectangle** and pause before releasing:
  - Show `UDP ↓ Preview:start / move` streaming the in-progress stroke live to Alice.
- **Release the mouse**:
  - Point to the single **`TCP ↑ DrawStroke`** → **`TCP ↓ OperationAck (seq=#N, X ms)`** and Bob receiving **`TCP ↓ DrawStroke (seq=#N)`**!
  - Click a log entry to expand the raw JSON protocol frame.
- Click **TCP Ping** in the Inspector to demonstrate live framed `Ping` → `Pong` round-trip latency, and point to **Server Socket Counters** (`TCP Conns`, `Room Sessions`, `UDP Relayed`, `UDP Stale`, `UDP Oversized`).

### Step 4 – Concurrency, Per-User Undo & Reconnect Resilience (60s)
- **Per-user Undo:** Both Alice and Bob draw shapes. Click **Undo** (`Ctrl+Z`) on Bob's window → only Bob's shape disappears; Alice's work is untouched because the server resolves per-user stacks inside `RoomRuntime._gate`.
- **Offline Queue & Deduplication:** In Alice's Inspector, click **Simulate Offline**. Draw 2 strokes on Alice's canvas:
  - They appear optimistically on Alice's board (`seq #N · 2 unsent`), while Bob does not see them yet.
  - Click **Reconnect Agent** → Alice reconnects, receives `AuthOk` + `BoardState`, automatically flushes the 2 queued operations with their `messageId`s, gets `OperationAck`, and both strokes instantly appear on Bob's canvas!
- **Sync State & Export:** Click **Sync State** (`RequestState` → chunked `BoardState`), and optionally click **Export** to save a PNG snapshot.

### Step 5 – Run Automated Real-Socket Tests (45s)
- Switch to the terminal and run:
  ```bash
  ./scripts/run-tests.sh
  ```
- Highlight the **real TCP + UDP socket tests** (4-client concurrent stress test, 1-byte TCP fragmentation reassembly, UDP anti-spoofing, oversized packet protection, rate limiting) all passing in ~2 seconds.

---

## 4. Quick Professor Q&A Cheat Sheet

1. **Why is there a local `SyncBoard.Agent`?**
   Browsers cannot open raw TCP or UDP sockets for security reasons. The agent is a tiny local bridge bound exclusively to `127.0.0.1` (protected by an `Origin` allow-list and an 8-character constant-time-checked pairing code) that translates browser events into genuine `System.Net.Sockets` TCP and UDP traffic.
2. **Why use BOTH TCP and UDP instead of only one?**
   Committed strokes, shapes, text, and undo/redo must be **ordered and lossless** → TCP. Mouse cursors and live stroke previews are **ephemeral and high-frequency (30 Hz)** where dropping an old frame is better than head-of-line blocking → UDP. If a UDP preview packet is dropped, the final TCP commit still guarantees identical boards.
3. **How do you solve TCP message boundaries (byte-stream problem)?**
   `FrameCodec` prefixes every UTF-8 JSON envelope with a **4-byte big-endian integer length**. Readers loop until exactly 4 header bytes and `length` body bytes arrive (verified by `FrameCodecTests.ReadFrame_FragmentedOneByteAtATime_ReassemblesCompletely`). Frames > 256 KB immediately close the connection.
4. **How do you prevent race conditions when multiple users draw simultaneously?**
   Each room has its own private lock (`RoomRuntime._gate`) — no global lock, so separate rooms run in parallel. Inside the lock (microseconds, zero I/O or `await`), the server deduplicates `clientMessageId`, assigns the next sequence number, mutates `RoomBoardState`, queues async persistence, and enqueues the pre-framed bytes into each session's bounded `Channel<byte[]>`. A dedicated writer task per TCP connection drains that channel so slow clients never block the room.
5. **How do you stop UDP identity spoofing or stale packets?**
   After authenticating over TCP, `AuthOk` returns a secret `udpToken`. The agent sends UDP `Register{connectionId, token}` to bind its source `ip:port` to that TCP session. All subsequent datagrams are authenticated solely by source endpoint, and `UdpMessageHandler` overwrites `SenderId` and `RoomId` before forwarding. Per-sender/type `sequence` numbers drop stale/reordered datagrams on both server and browser.

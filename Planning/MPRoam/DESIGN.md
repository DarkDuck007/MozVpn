# MPRoam (MultiPath Roam): design

MPRoam extends MZRoam so that one session can carry its LiteNet traffic over UDP **and** over TCP or
WebSocket connections ("stream routes"). If UDP stops working, traffic moves to the stream routes without
dropping the LiteNet connection or any proxied stream, and moves back when UDP recovers.

## Why on top of MZRoam

MZRoam already has the right shape:

- On both ends a relay sits between a loopback LiteNet socket and the wire, so LiteNet does not know which
  route a packet takes.
- A session (`SessionId`, client nonce, connection key) owns a set of routes, and switches between them
  make-before-break (route Open / Probe / Confirm).

MPRoam adds route types to that session. LiteNet stays the end-to-end reliability layer, which is what makes a
switch lossless: packets in flight on a route that dies are resent by LiteNet on whichever route is left.

Rejected alternatives (see [OVERHEAD.md](OVERHEAD.md)):

- LiteNet inside the FORCESPEED Go binary: works, but FORCESPEED's reorder buffer, NACK repair and rescue
  duplicate LiteNet's own reordering and resends, and the reorder buffer delays LiteNet's ACKs.
- Moz streams directly over TCP without LiteNet: least overhead, but in-flight streams cannot survive a
  switch between UDP and TCP, which is the point of MPRoam.

From FORCESPEED we take the transport ideas (pool of connections, writer per connection with a bounded queue,
coalesced writes, reconnect with backoff, path health from in-band pings), not its repair machinery.

## Topology

```
client                                                            server
LiteNet ──udp──► MZRoamClientRelay ──UDP (window ports)──────────► MZRoamServerService ──udp──► LNClient (LiteNet)
                   │                                                ▲
                   └─ StreamRoutePool ──TCP / WS (N connections)────┘ (TCP listener, Kestrel WebSocket endpoint)
```

## Session binding

Every route presents the session's MZRoam Hello (same client nonce). The server's `GetOrCreateSession` is
keyed by the nonce, so the first Hello (over UDP or over a stream) creates the session and every later one
attaches to it. The reply is the normal HelloAck (session ID + connection key).

- UDP first (normal case): the session starts on UDP; stream connections attach in the background.
- Stream first (UDP blocked): the session starts on a stream route. The client keeps sending route Opens to the
  current bucket's UDP ports; the server answers a session without a UDP route by probing the new route, and
  the client's Confirm makes it the session's UDP route.

The client advertises `MozProtocolCapabilities.MPRoamStreamRoutes` (bit 5) in its Hello when it has stream
routes configured. Servers without MPRoam have no TCP/WS endpoint, so the stream connections fail and the
client stays on plain MZRoam.

## Stream framing

Every frame is `[length u16 BE][frame]`. Raw TCP writes them back to back; a WebSocket binary message
carries one or more of them (the writer sends everything queued as one message, so a busy connection pays the
2–14-byte WebSocket header, the mask and, on WSS, the TLS record overhead once per batch rather than per packet).
The first byte of every frame is a type XORed with the seed's type mask, as in MZRoam.

| Frame | Layout | Direction |
| --- | --- | --- |
| Hello | the MZRoam Hello packet, unchanged | client → server, first frame |
| HelloAck | the MZRoam HelloAck packet, unchanged | server → client, first frame |
| Data | `[0x57^mask][LiteNet packet]` | both |
| Control | `[0x58^mask][kind][...]` | both |

Control kinds:

| Kind | Payload | Meaning |
| --- | --- | --- |
| 1 Mode | `[mode u8]` 0 = UDP, 1 = stream | Client → server: which route class the server uses for downstream |
| 2 Ping | `[timestamp i64]` | Liveness and RTT per connection; either end may send it (the sender of data also uses it as a head-of-line probe behind its queued data, see `StreamRouteProbe`). The value is opaque to the receiver, which echoes it in a Pong |
| 3 Pong | `[timestamp i64]` | Echo |
| 4 Drain | - | Client → server: stop scheduling on this connection, it is about to close |

Data frames omit the session ID: the connection is bound to its session by the Hello.

## Route selection (failover, milestone 1)

The client decides and tells the server with Mode frames; the server follows.

- **UDP → stream**: the current UDP port has left a send unanswered for 1.2 s (the same signal MZRoam uses to
  rotate ports) and at least one stream connection is ready. Only LiteNet packets that the server answers
  arm that timer: Pongs and ACKs do not. Counting them made an idle connection flap, because the client's
  Pong to a server ping can leave about 1 s of silence before the next server packet. An idle client
  therefore detects a dead UDP path in about 3 s; a busy one in 1.2 s.
- **Stream → UDP**: while on streams the client keeps sending route Opens to the UDP port every 250 ms and
  rotates ports when they go unanswered. UDP must answer continuously for a hold time before traffic
  returns. The hold starts at 3 s and doubles each time the session flaps back within 30 s (cap 60 s).
- **Server**: sends downstream on stream connections while the mode is stream and one is usable, otherwise
  on the UDP route. A session with no UDP route always uses streams.
- Within the stream class, packets go round-robin in bursts over ready connections whose send queue is
  below its limit. A packet is dropped only if every queue is full (LiteNet resends it).

Aggregation of UDP and streams at the same time is deliberately left out: RACK's reorder window
(min RTT / 4) would read the delay difference as loss (see FUTURE.md, item 6).

## MTU

LiteNet's MTU discovery ends with a 9000-byte probe. A stream route would carry it, LiteNet would switch to
huge packets, and the session would break as soon as it returned to UDP (the MZRoam `DontFragment` lesson).
Stream routes therefore drop any LiteNet packet larger than 1432 bytes (the 1500-byte Ethernet entry of
`NetConstants.PossibleMtu`), in both directions.

MPRoam sessions (Hello capability `MPRoamStreamRoutes`) drop LiteNet packets above 1432 bytes **on UDP too**,
on both relays, so the MTU LiteNet settles on is the same on every route. Without this, the 9000-byte probe
succeeded on loopback (and would on a jumbo-frame path), and after a switch to a stream route every full-size
packet was dropped: new transfers stalled completely while pings and ACKs still passed. Found in the local
tests; plain MZRoam sessions are unaffected.

A UDP path smaller than 1500 bytes that only becomes usable after a session started on streams is a known gap
(the session would keep the larger MTU).

## Connections

- Each stream connection has a writer thread with a bounded queue (256 KiB) that coalesces queued frames
  into one write, and a reader thread. A reader that stops for any reason closes its connection (a handler
  exception once left a route half-open on the server, taking downstream data that never arrived).
- Socket buffers: no fixed `SO_SNDBUF` (the UDP relays' 1 MiB, doubled by the kernel, held ~170 ms of packets
  at 12 MB/s); Linux gets `TCP_NOTSENT_LOWAT` = 32 KiB so unsent data waits in our queue, where the scheduler
  sees it, not in the kernel.
- In stream class a packet that finds every queue full is dropped (LiteNet resends it); it never falls back
  to the UDP path the client just left. UDP is used only while no stream connection is ready. Blocking calls on dedicated threads, as the MZRoam relays (the async
  relays cost 3x the CPU). The server's WebSocket routes use Kestrel's async WebSocket; measure their CPU.
- Pings every second; a connection with no frame from the peer for 5 s is closed and replaced. Linux sockets
  also get `TCP_USER_TIMEOUT` so dead connections error out on their own.
- The server closes a route the client has not sent anything on for 10 s (the client pings every second), so a
  connection that died without a FIN or RST stops taking downstream data.
- **Route types and the rotation** (2026-12-11): the endpoints come from an ordered, editable list of route
  types, `MPRoamRouteTypes.Default` (MozUtil/NatUtils/MPRoamRouteTypes.cs): `wss` (the profile's WebSocket
  URL, normally wss on 443 through nginx), then raw TCP (length-prefixed frames, no WebSocket, as FORCESPEED
  does) on 993, 123, 554, 4381, 5004, 7070 and 8554. A new way is one more `MPRoamRouteType(name, spec)` in
  server-line route grammar (`{ws}` = the profile's WebSocket, `{host}` = the server host). Profiles and catalogue
  entries pick types with `StreamRoutes` / `streamRoutes` (empty = default; names, `default` or raw specs);
  the app expands them into `ws=`/`tcp=` entries on the server line, in order.
- The pool keeps 8 connections by default (`conns=`). All slots share one cursor over the endpoints: every dial
  (first connections, retry after a failure, lifetime rotation, too-slow replacement) takes the next endpoint
  after the previous dial's, whether that one failed or connected. With 8 types and 8 slots the first lap
  dials each type once; failed types are tried again on later laps.
- An endpoint that failed is skipped while it backs off (1 s doubling to 30 s, with jitter); the slot moves on
  to the next type at once. TCP connect timeout per dial is 5 s (a filtered port), the handshake timeout 10 s.
- **Too slow**: once a second the pool samples each live connection's data bytes (both directions, pings
  excluded). A connection at least 30 s old whose rate over the last 30 s is below 20% of the fair share
  (total of the judged connections / their count) is drained and closed with reason "too slow", and its slot
  dials the next type. It is judged only with two or more judged connections and a fair share of at least
  16 KiB/s (an idle session says nothing), at most one eviction per 5 s. The schedulers on both ends prefer
  connections with queue room and short head-of-line delay, so a slow link gets even less and the test
  separates it clearly. Its type is then skipped for 30 s, doubling with each verdict in a row up to 5 min;
  one of its connections keeping up clears that. Example: 8 Mbit/s over 8 connections = 1 Mbit/s share, so
  anything under 0.2 Mbit/s goes. Local test (throttled proxy at 30 KB/s in front of one port, ~16 MB/s
  total): evicted at 30 s with 20.8 KiB/s against a 1950 KiB/s share.
- Link table: rows are labelled with kind and port (`tcp:993#12`); a draining too-slow connection shows
  `slow`, and failed dials (`fail`) and closed connections (`too slow`, `dead`, `closed`) stay listed for 10 s.
- **Rotation** (client-driven; default on): each connection draws its lifetime uniformly from a range,
  30–120 s by default (profile setting "MPRoam connection rotation", or `rotate=` on the server line).
  Replacement is make-before-break: a new connection is opened, and it takes over only after a Ping/Pong went
  through it (framing works end to end, not just the handshake). A replacement that never answers within 5 s
  is dropped and the old connection keeps going for another 5 s before the next try (with the next type). The old connection then
  gets a Drain frame, takes no new packets, and is closed once it has been quiet for max(500 ms, 2 RTT) and
  draining for max(1 s, 4 RTT), or after 15 s. The server keeps using every attached connection until the
  client drains or closes it.
- TIME_WAIT: the client closes first, so the TIME_WAIT entries (60 s on Linux) are on the client: with 8
  connections rotating every 30–120 s that is about 4–16 sockets at a time. The old 8 s test setting would have
  been ~30.

## One-way connections (2026-12-14)

Every other stream connection carries data only up, the others only down. With the default of 8 that is 4 + 4 per interface.

- The client asks per connection with a Hello bit (`StreamRouteUpOnly` / `StreamRouteDownOnly`). The server confirms with a
  `Direction` frame right after the HelloAck. Only then is the connection one-way, so an older server or client keeps
  two-way connections and nothing else changes.
- Pings, Mode, Drain and the other control frames go both ways on every connection.
- While no connection of a direction is open and answering (the very first one, or after losing them; silent for 2 s counts as
  lost), data borrows the others. The session could not start otherwise.
- A replacement keeps its predecessor's direction. Which type and port a dial takes is unchanged: the next one, whether or
  not the last succeeded.
- "Too slow" compares connections of the same direction only, and only while that direction is busy.

**More connections where they help** (`StreamRouteGrowth`, per direction). LiteNet asks for room only when a packet is waiting, so
"no room" means data waits because every connection is full. The client sees that itself for uploads; for downloads the
server reports it once a second (`Limited` frame).

- Limited for 3 s: double that direction's connections, up to 16 per interface.
- Judge the new ones after 3 s of settling and 3 s of measuring. At least 10% faster: keep them, and maybe double again.
  Otherwise go back and wait 60 s before the next try, doubling up to 15 min.
- 60 s without the limit: back to the base number.

Results (emulated, 40 ms RTT, 8 transfers, `bench-2026-12-14/`; Mbit/s at the end of 20-32 s, small requests p50):

| Network | Old down / up | New down / up | Connections |
| --- | --- | --- | --- |
| 20 Mbit/s per connection | 145 / 145 | **294-303 / 288-300** | 4 -> 8 -> 16, each direction by itself |
| 100 Mbit/s for everything | 93-95 / 93-98 | 93-94 / 93-95 | 8 tried, back to 4 |
| Two networks: 20 per connection + 30 in total | 179 / 176 | **343 / 323** | 16 per interface |

The old column of the last row is the new client with the old server. The price: on a network that limits each connection, the first seconds are
slower (first 5 s: 84 instead of 144 down), until connections were added. `conns=` raises the starting number. Small
requests during uploads took 373-641 ms instead of 323 (one valid old run) when the link was full.

## One server address per direction (2026-12-14)

For a server with two public IPs: all upstream connections go to one, all downstream connections to the other. The client dials
everything, so this is a client setting; the wire format is unchanged. Plan, results and rollout: [2026-12-14-split-ip.md](2026-12-14-split-ip.md).

- `up=HOST` and `down=HOST` (server line, or among a profile's or catalogue entry's `streamRoutes`) split every route. Only the
  dialled address changes; Host and SNI stay, so a wss certificate still matches. `@dir=up|down` after a single `tcp=`/`ws=` spec
  restricts just that one.
- Each direction rotates through its own endpoints. If one direction's address is blocked, the other is not held up, and the data
  uses it (the rule above).
- An older server ignores directions. What the client sends still keeps to the upstream address; the server answers on both.

## Congestion control on stream routes

Striped over several TCP connections, LiteNet packets are reordered but not lost in transit: when one
connection stalls on its own TCP retransmit (through mirai's upload policer, 200 ms+), later packets overtake
it on the others. Losses happen only at the loopback hops (a busy client drops into LiteNet's UDP socket:
~700 `RcvbufErrors` in one 300 MiB download) and on full queues.

Stock behaviour on such a path, measured mirai → oracle uploads: RACK and the RTO declared the delayed packets
lost, ~20% of the upload was resent, RACK losses fed the congestion model, and throughput fell to 6.5 MB/s
(UDP 12 MB/s, plain TCP 12 MB/s). The LiteNet fork now has `NetPeer.ReorderTolerantPath`, set on both ends
while the route class is Stream (client: by the relay on each class switch; server: by the Mode frame):

- RACK stays on, but its reorder window follows the reordering actually seen (a never-resent packet ACKed
  after one sent later than it): 5 ms minimum, 1.25 × the largest seen, at most 300 ms, halving after 5 s
  without a new maximum (RFC 8985's adaptive window without DSACK). Turning RACK off entirely fixed uploads but
  left the loopback drops to the RTO, and downloads stalled at ~11 MiB/s (a full 2048-packet window per RTO).
- RACK resends there are not congestion evidence.
- RTO floor: max(`CcReorderTolerantMinRto` = 250 ms, 3 × SRTT).

UDP sessions are unaffected (the flag is off there).

## Endpoints

`MPRoamEndpoint`: route kind (TCP or WebSocket), TLS on/off, the address to dial, port, `Host` header, SNI
and path, each independent so that CDN fan-out (FUTURE.md, item 1) needs no format change.

Server line parameters (in the URI fragment next to `seed=`):

| Parameter | Example | Meaning |
| --- | --- | --- |
| `tcp` | `tcp=6890` or `tcp=1.2.3.4:6890` | Raw TCP route endpoint (host defaults to the server host) |
| `ws` | `ws=ws://de.example.com/mproam`, `ws=wss://cdn.example.com/mproam` | WebSocket route endpoint; repeatable |
| `ws` with overrides | `ws=ws://104.16.1.2:80/mproam@host=a.example.com` , `...@sni=b.example.com` | Dial the URL's host, send another `Host`/SNI |
| either with a direction | `tcp=1.2.3.4:993@dir=down`, `ws=/mproam@dir=up` | Only for connections of that direction |
| `up`, `down` | `up=168.110.52.213&down=129.203.176.236` | Where to dial the upstream / downstream connections of every route without `@dir` |
| `conns` | `conns=8` | Stream connections per interface at rest, half up and half down (default 8; more are added when needed; dials rotate over the endpoints in order) |
| `rotate` | `rotate=30-120`, `rotate=180` | Connection lifetime range in seconds; one number N means N·3/4..N·5/4; 0 = never rotate. Overrides the profile setting |

Server environment (in `moz.env`, only used when `MOZ_ROAM_ENABLED=true`):

| Variable | Meaning |
| --- | --- |
| `MOZ_MPROAM_TCP_PORTS` | Raw TCP route listener ports, comma/space separated, or `default` (993,123,554,4381,5004,7070,8554). Ports below 1024 need root or `CAP_NET_BIND_SERVICE`; a port that cannot be bound is logged and skipped. Only one instance per host can own a port, so the VoM instance leaves it unset (its catalogue entries use `streamRoutes: "wss"`) |
| `MOZ_MPROAM_TCP_PORT` | One more raw TCP route listener port (older single-port setting, still honoured) |
| `MOZ_MPROAM_WS_PATH` | WebSocket route path on the server's HTTP port (unset = `/mproam`, `off` disables) |

## Test knobs (client)

| Variable | Effect |
| --- | --- |
| `MOZ_MPROAM_FORCE=stream` / `udp` | Pin the route class (no automatic switching) |
| `MOZ_MPROAM_UDP_BLACKHOLE_AFTER=<s>` and `MOZ_MPROAM_UDP_BLACKHOLE_FOR=<s>` | Drop all UDP from <s> after start, for <s> seconds (simulates a network that blocks UDP) |
| `MOZ_MPROAM_UDP_OFF=1` | Never use UDP (stream-only session) |
| `MOZ_ROAM_DEBUG=1` | Logs route class switches and stream connection events |

`MozVPN_CLI` runs non-interactively when `MOZ_CLI_SERVER` is set (server line); also `MOZ_CLI_TRANSPORT`
(`MZRoam`, `LiteNet`, ...), `MOZ_CLI_SOCKS`, `MOZ_CLI_HTTP`, `MOZ_CLI_STUN`, `MOZ_CLI_CHANNELS`. It runs until
killed.

## Several network interfaces (2026-12-12)

Stream connections are spread over the usable network interfaces, and large transfers use streams on all of them even
while UDP works. See [MultiInterface](../MultiInterface/2026-12-12/01-results.md).

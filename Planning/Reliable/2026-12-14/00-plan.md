# Reliable: several peers, several networks, real reconnect (plan, 2026-12-14)

Status: **phase 0 is built and deployed (all servers but h-tk); phase 1 is built, client only ([plan](01-phase1-plan.md), [results](02-phase1-results.md)); phases 2 and 3 are only planned.** "Reliable" is the hole-punched LiteNet transport (`TransportMode.LiteNet`);
plain VoM runs on it and gets the same benefits.

Goals:
1. Several LiteNet peers to the same server, on the same or different network interfaces, whose speeds add up over plain UDP.
2. A dropped network never ends the session while another one works, and a full outage recovers by itself.

## How it worked before phase 0

`/InitLN` creates one server session (`LNClient`): its own UDP port, key and stream table. The client opens one socket,
one LiteNet peer, and carries every proxied stream over that peer. The socket follows the system's routing.

Measured on 2026-12-14 against the server build that is deployed now (`bench/`, emulated network):

| Finding | Evidence |
| --- | --- |
| **A server session already accepts several peers.** It accepts every peer with the session's key, and answers a stream on the peer that opened it | 4 peers on 4 sockets in one session, each limited to 20 Mbit/s: 77.1 Mbit/s together, 19.3 with one; every byte correct (downloads; server without NAT) |
| **Reconnecting corrupts open streams** | 24 s outage during a download, two runs: LiteNet reconnects, the stream goes on, but bytes are missing in the middle. LiteNet forgets unacknowledged packets with the old peer, and the new peer gets the same id (0), so both ends carry on as if nothing happened |

From reading the code (not tested):

- The app never gets that far: `OnPeerDisconnected` raises `UDPReconnecting` and at once `UDPDisconnected`, on which
  `ConnectionViewModel` tears the connection down. So a drop ends the connection in the app, and corrupts in the CLI.
- At most 5 reconnects, without any delay, to the same address from the same socket. The counter resets on success.
- `StartNonSymmetric` waits for the first peer forever. A failed `/InitLN` is never retried.
- `InitiateConnection` subscribes `ServerCommandOverHTTP` every time it runs, so a second run handles each answer twice.
- `/ReconLN` is an empty handler; `AttemptReconnectAsync` is not called and answers 501.
- The server keeps a session 45 s after its last peer left. That is the window for resuming.
- Nothing binds the STUN, port-range or LiteNet sockets to an interface (`NetworkPathBinder` exists, used by MPRoam only).

## Choice

| | What | Adds up | Server change |
| --- | --- | --- | --- |
| A | Several independent sessions, one `/InitLN` each | Separate streams | none |
| **B** | **One session, several peers; each stream stays on one peer** | **Separate streams** | **none when the server's UDP port is reachable** |
| **C** | **B, plus each stream cut into numbered chunks spread over all peers** | **Every stream, also a single download** | **yes, capability bit** |
| D | One LiteNet peer over several sockets | Every stream | yes |

**Build B first, then C on top of it.** A costs the server a socket, threads and timers per peer (the 1-CPU hosts feel that)
and cannot lead to C; keep it as the fallback for servers that cannot be reached directly. D needs one congestion
controller to describe two different networks, which is what made MPRoam hard; in B and C every peer has its own.

## Phase 0: make reconnecting safe (client; small server part): built 2026-12-14

Results, emulated network, link cut during a download of counted numbers (`bench/outage.sh`). No run had a wrong byte, and traffic
was at most 17 B/s (pings) after the last stream closed:

| Client / server | Outage | Open download | New connections |
| --- | --- | --- | --- |
| new / new | 5 s | continues, nothing lost | - |
| new / new | 24 s | reset after 21.6 s | work 0.3 s after the link is back |
| new / new | 70 s | reset after 21.6 s | work 0.8-11 s after the link is back (6 runs; new session, same SOCKS port). It depends on where the outage ends between two attempts, 5, 10, 20, then 30 s apart |
| new / deployed build | 24 s | reset | 0.4 s |
| old / new | 24 s | closed on reconnect | 0.4 s |
| MZRoam, new / new | 24 s | reset | 0.4 s |

MPRoam speed is unchanged. Code: `LiteNetMozClient.Session.cs`, `ReconnectPolicy.cs`; server `LNClient.CloseStreamsOf` and
`AnnounceLostStreams`. Different from the plan below:

- A stream belongs to a `NetPeer` object instead of a never-reused id, which gives the same guarantee.
- Requests for a new session come after 0, 5, 10, 20 and then every 30 s, instead of every 30 s from the start.
- MZRoam and MPRoam try the same session for 40 s and then end as before; they do not request a new one.
- The states are the existing `StatusResult` values plus `IsReconnecting` in the app, not a new state class.

The plan as written:


1. Client: when a peer is lost, close its streams, locally and with a close frame on the next peer. Programs retry a closed
   connection; they cannot detect missing bytes. Server: close a peer's streams when it leaves, and never reuse a peer id
   within a session. Until servers have this, the client must use fresh stream ids after a reconnect.
2. One owner for the session's state (`ReliableSession`): `Connecting -> Up -> Degraded (some peers) -> Reconnecting -> Failed`.
   `UDPDisconnected` is raised only for `Failed` or a user's disconnect. The app already has texts for reconnecting
   (`EasyModeViewModel.IsReconnecting`).
3. The SOCKS/HTTP listeners belong to the session, not to a peer, and stay open. While reconnecting, new connections wait up to
   10 s, then are refused.
4. Retry: same session first (0.5, 1, 2, 4 ... s, ±20%) for 40 s, then a new `/InitLN`, then every 30 s until the user stops.
   An interface change starts an attempt at once. First connect and `/InitLN` get a timeout.
5. Fix the double subscription.

Check: the integrity test in `bench/rel.sh` (the stream must close, or continue without a gap), with outages of 5, 24 and 60 s.

## Phase 1: several peers, streams shared out (client only)

Details and corrections: [01-phase1-plan.md](01-phase1-plan.md).

1. `ReliablePeer` = interface + socket + `NetManager` + state. The session holds a list. Start the first as today; the others join
   once it is up.
2. **Joining**: connect a new socket straight to the session's address with its key. Most servers need no hole punching for
   this. If no answer comes in 3 s, use a session of its own for that interface (option A). Phase 2 adds punching.
3. **Interfaces** from `NetworkPathSet`, the same settings and rules as MPRoam (metered networks, excluded names, foreign VPN).
   LiteNet fork: a hook to prepare the socket before it binds, so `NetworkPathBinder` can tie it to the interface. The STUN and
   port-range sockets need the same binding, or they describe the wrong network.
4. **Which peer takes a new stream**: the one with the lowest expected delay: RTT + queued bytes / measured rate. This replaces the
   hard-coded peer 0; the channel is chosen per peer.
5. **Several peers per interface**: start with one. Reuse `StreamRouteGrowth` (built for MPRoam): add a peer while packets
   wait, keep it only if the total grew by 10%, at most 4. This helps where each UDP flow is limited. Where the link itself
   is full it must fall back to one, because several controllers on one link also crowd out other traffic.
6. Losing a peer closes only its streams; new ones go to the rest.
7. UI: the link table lists every peer with its interface.

Result: browsers, parallel downloads and torrents add up. A single download does not, yet.

Check: two emulated networks (20 + 30 Mbit/s), eight downloads, at least 85% of the sum; unplug one, the other goes on; one
real run over Wi-Fi + cellular.

## Phase 2: one stream over all peers, and real resume (client + server)

Capability `ReliableMultiPeer` (next free bit: 10), in the LiteNet hello. Used only when both ends have it; otherwise phase 1.

1. **Session id in the hello** groups peers, so a peer id no longer means anything to a stream.
2. **Chunk frame**: stream id, 64-bit offset, data. Each chunk goes to the peer where it should arrive first, only while that
   peer has room (a small queue per peer, about 2 bandwidth-delay products), as MPRoam does per connection.
3. **Receiver** puts each stream in order again by offset, with a limit per stream (start: 4 MiB) and per session. The limit is
   announced to the sender, so a slow program cannot fill memory.
4. **Acknowledged offset** per stream, every 50 ms or 64 KiB. The sender keeps unacknowledged chunks and sends those of a lost
   peer again over the others. The same data resumes the session after a full outage, within the server's 45 s.
5. **Close carries the final offset.** A close must never overtake data (see the retired `ReliableUnorderedStreamClose`).
6. **Punching for extra peers**: a command over a working peer asks the server to punch towards the new socket's public address.
7. Server: streams send through
   the session instead of their peer. (The table is safe since phase 0.)

Costs to measure: 10 bytes per chunk, reordering memory, CPU on the 1-CPU hosts.

Check: one download over two networks, at least 80% of the sum; unplugging one mid-transfer gives no wrong byte; outages of
5, 24 and 40 s continue, 60 s closes cleanly; traffic is 0 B/s after a cancelled transfer; old client/new server and new
client/old server.

## Phase 3: later

- Move a peer to a new address without reconnecting (`AllowPeerAddressChange` in the fork, off today).
- IPv6 peers beside IPv4 ones.

## Risks

- **Symmetric NAT** (common on cellular): today's path opens 100 sockets per attempt. Joining an open server needs just one,
  so always try that first.
- **Latency**: a stream spread over a 20 ms and a 150 ms network waits for the slower one. Small requests must stay on the near
  peer; the earliest-arrival rule does that only while the RTT and rate estimates are good.
- **High-jitter mode** stays per peer.
- The runaway-traffic incident (AGENTS.md) came from stream closing. Phases 0 and 2 both touch it, so run that check for each.

## Order and size

Phase 0 (small) -> 1 (medium, no deployment, most of the everyday gain) -> 2 (large, servers first). Phase 0 is worth doing alone:
it fixes the corruption.

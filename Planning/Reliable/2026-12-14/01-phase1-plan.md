# Reliable phase 1: several peers, streams shared out (detailed plan, 2026-12-14)

Status: **built, except step 6 (not needed). Results and differences: [02-phase1-results.md](02-phase1-results.md).** Builds on phase 0 (`LiteNetMozClient.Session.cs`). Overview and later phases: [00-plan.md](00-plan.md).

Result: one Reliable (or plain VoM) connection uses every allowed network at once. Parallel downloads, browsers and torrents
add up; one single download does not (phase 2). Client only: no wire change, no deployment needed.

## Design

```
LiteNetMozClient   listeners, stream table, stream ids, session loop
 +- ReliablePeer   Wi-Fi      own NetManager + NetPeer, joined to the session
 +- ReliablePeer   cellular   same session key, its own socket
```

A stream already belongs to one `NetPeer` for life (phase 0). So phase 1 is: hold several, choose one per new stream.

### 1. `ReliablePeer` (new, `MozUtil/Clients/Reliable/`)

Holds what is one-per-client today: `NetworkPath?` (null = system routing), `NetManager`, `NetPeer?`, `JitterDetector`, streams per
channel, measured rate, server address and key. Stored in `NetPeer.Tag`, so callbacks find it without a lookup. LiteNet peer
ids start at 0 in every manager, so they cannot identify a peer any more: `GetPeerById`, `LatencyUpdate(peer.Id, ...)` and the link
table's `"p" + peer.Id` key change to a client-wide number.

`_peer` becomes a list; `ActivePeer` becomes "the nearest peer" (lowest RTT), used for server statistics and UDP relays. Totals
(`NetStats`, link table, congestion log, `HighJitterPath`) go over all peers.

### 2. Binding to an interface

- **LiteNet fork**: one hook, `NetManager.PrepareSocket` (`Action<Socket>?`), called in `BindSocket` before `Bind`. Nothing else changes there.
- **`NetworkPathBinder`**: on Windows `Bind` also calls `socket.Bind(address, 0)`, after which LiteNet's own bind fails. Split it into
  `Restrict(socket, path)` (the option only) and `Bind` (both); the hook uses `Restrict`, and the address goes to `NetManager.Start`.
  Linux and Android only set an option and work as they are.
- **STUN and port-range sockets** get the same path argument, otherwise they describe the wrong network. Needed only for step 4's
  fallback. `GetPortRangeCachedAsync` waits for the first detection of *any* network; its key must include the path.

### 3. Which interfaces

`NetworkPathSet` with the existing settings (all/single, excluded names, metered rule, foreign VPN), as MPRoam uses it. One usable
interface: no binding and exactly one peer, i.e. today's behaviour. `MozManager.PathPolicy` applies live: a peer on an interface that
is now excluded takes no new streams, and closes when its last stream ends or after 30 s.

### 4. Joining

The first peer starts as today (STUN, `/InitLN`, punching). Once it is up, each other interface:

1. connects a new bound socket straight to the session's address with its key (3 s);
2. if nothing answers, gets a session of its own: bound STUN, then its own `/InitLN`. Never send `0.0.0.0` as the address there: the
   server would replace it with the address the HTTP request came from, which is the other network;
3. if that fails too, retries after 5, 10, 20, then every 60 s, and at once when the interfaces change.

`RequestSessionAsync` allows one request at a time (`_sessionRequest`, `WebReq`), so fallback requests queue behind it.

### 5. Choosing the peer for a new stream

The size of a stream is unknown, and the client cannot see the server's queue. So it compares the expected time for a
typical 256 KiB:

    score = RTT + 256 KiB / (rate / (active streams + 1))        lowest wins

- `rate`: the best one-second rate of the last minute, the larger of up and down. Unknown: the mean of the known peers.
- `active`: streams that moved data in the last 2 s or are younger than 2 s. Idle keep-alive connections do not count.
- An idle 20 ms network therefore takes small requests, and parallel downloads spread in proportion to speed.
- A peer whose ping is overdue by 3 s gets no new streams while another is healthy. Ping interval: 1 s with several peers (now 5 s).

UDP relays (SOCKS UDP) keep one peer for their whole life, since the server answers on that peer.

### 6. Losing one

`LosePeer` already resets only that peer's streams. New: the session loop reports `UDPReconnecting` only when **no** peer is left;
before that the peer just rejoins in the background. An interface that disappears is dropped at once instead of after
LiteNet's 20 s. The server session lives as long as one peer is connected.

### 7. Several peers on one interface

For networks that limit each UDP flow (measured: 19.3 -> 77.1 Mbit/s with four). Built last, because phase 1 can judge it only
roughly: existing streams cannot move, and the client does not see that a download is being held back.

`StreamRouteGrowth` is reused with a stricter start: at least two active streams and a flat rate for 3 s. New streams then go to the new peer
first; judging starts when it carries two active ones. Kept only if the interface's total grew by 10%, at most 4 peers, dropped after a minute
without need. If the measurements are not clear, this step waits for phase 2, where chunks make it easy.

### 8. Threads

Today one LiteNet thread calls every callback. With several managers they run at the same time, so before anything else:

- `Connections` is a plain `Dictionary`, and `OnNetworkReceive` reads it once without the lock. Make it a `ConcurrentDictionary`.
- `ServerCapabilities`, the jitter detector and the orphan counters need an owner: per peer.
- `udpRelaysDictionary[RelayKey]` throws on an unknown key. Since 2026-12-14 the receive callback catches and logs it, so it no
  longer blocks the channel.
- The server resets a stream when anything for it arrives from another peer (2026-12-14). A stream stays on one peer in this phase,
  so that fits.

## Steps

Each one builds, passes the tests and leaves the app usable.

| # | Work | Done when |
| --- | --- | --- |
| 0 | Join check on the real servers, with a small test client and a second address | Known per server: direct join works, or needs the fallback |
| 1 | Thread safety (8), `ReliablePeer` with exactly one peer | No change in behaviour; phase 0 outage runs still pass |
| 2 | LiteNet hook, `Restrict`, bound sockets | A test sees the bound device on the socket (Linux) |
| 3 | Join by key, peer choice, losing one peer | Two-network bench below |
| 4 | Fallback with its own session; bound STUN | Same bench with direct joining blocked |
| 5 | Link table rows with the interface name, live policy changes | Table and settings agree |
| 6 | Several peers per interface | Per-flow limit bench; full-link bench stays at one peer |

Step 0 first, because it decides how much step 4 matters. It needs the user's go-ahead: it opens test sessions on live servers.

## Checks

Emulated, two networks of 20 Mbit/s (8 ms) and 30 Mbit/s (30 ms), existing `bench/` scripts:

- eight parallel downloads, and uploads: at least 85% of the sum (42.5 Mbit/s);
- small requests alone: median no worse than on the 20 Mbit/s network by itself;
- unplug either one during downloads: streams on the other never pause, the lost ones are reset, new ones work at once;
- unplug both for 24 and 70 s: same results as phase 0;
- one interface: same speed and CPU as before;
- against the deployed server build and the new one; after a cancelled transfer 0 B/s and no open connections.

Then one real run over Wi-Fi + cellular, and Windows by hand (binding there has never been tested).

## Risks

- **Older servers do not close a lost peer's streams** until a close frame arrives. Phase 0 sends those on reconnect; here they go
  to any other peer at once. Server peer ids are reused there, so a stream not closed in time could continue on a joining
  peer: send the closes before joining again.
- **Cellular NAT is often symmetric.** Joining by key avoids the 100-socket search whenever the server is directly reachable.
- **Each peer costs two threads.** Fine for up to about 8.
- **VoM with multiplexing** puts everything in one stream, which gains nothing before phase 2.

# Moz protocol compatibility

Protocol version 1 is the legacy framing. Version 2 adds capability negotiation without changing any existing
command number or payload layout.

Clients advertise these HTTP headers on every initialization, keep-alive, and reconnect request:

- `X-Moz-Protocol-Version`
- `X-Moz-Protocol-Min-Version`
- `X-Moz-Protocol-Capabilities` (unsigned integer bit mask)

Legacy HTTP servers ignore these headers. After LiteNet connects, a version 2 client also sends
`ClientCommands.ProtocolHello` (`4`) as reliable-unordered control traffic. Its payload is little-endian:

| Offset | Size | Value |
| --- | ---: | --- |
| 0 | 4 | Zero control prefix |
| 4 | 2 | Command number |
| 6 | 2 | Current protocol version |
| 8 | 2 | Minimum compatible version |
| 10 | 4 | Capability flags |

A version 2 server may reply with the same layout using `ServerCommands.ProtocolHello` (`7`). Old servers ignore
client command `4`; old clients ignore server command `7`. A new server must treat a missing header/hello as version
1 with no advertised capabilities and retain legacy behavior.

The server integration in `MozASPServer` is intentionally conditional:

1. Read the three HTTP headers when present; otherwise store version `1`, minimum `1`, capabilities `0`.
2. Add `case ClientCommands.ProtocolHello` to the existing UDP command switch. Parse offset `6` with
   `MozProtocol.TryReadHello`, store the values per peer, and reply with
   `ServerCommandUtils.BuildProtocolHelloCommand(serverCapabilities)`.
3. Check `MozProtocol.IsCompatible`; reject only when the local and remote version ranges do not overlap.
4. Gate every future v2-only operation on its advertised capability bit. Do not infer support merely from a version.

The current server advertises `StreamCloseAcknowledgement`. It accepts clients without either header or hello as
legacy v1 clients. The HTTP response repeats the server's version range and capability mask, while the UDP hello is
sent only in response to a client hello so an old client never receives a new command unexpectedly.

Stream-close frames retain their existing four-byte `[0, 0, connection-id]` layout. Clients send their own close
(a cancellation) on the reliable-unordered control lane so it is not blocked behind reliable-ordered stream data.
Servers must accept the close frame on either reliable lane so version 1 clients remain supported.

Server-to-client close frames mean end-of-stream and are always sent reliable-ordered on the stream's channel, for
every client version. They must never overtake the stream's data.

### Retired: `ReliableUnorderedStreamClose` (bit 0)

Early v2 servers sent their end-of-stream close reliable-unordered to clients that advertised bit 0. Under any
latency or loss, that close overtook data still in flight on the ordered lane:

1. The client closed the local socket early, so responses were truncated.
2. The rest of the stream then arrived for a connection the client no longer knew (orphan traffic).
3. The client answered with close requests, and its orphan-flood guard stopped the tunnel. The server's idle guard
   could also disconnect the peer because it saw megabytes sent "with zero proxy connections".

The symptom was a tunnel that worked briefly and then degraded into close/ACK chatter, which looked like a
LiteNetLib window mismatch.

Current clients no longer advertise bit 0, so an unpatched v2 server falls back to ordered closes. Current servers
ignore the bit, so already-shipped clients that still advertise it are fixed by updating the server. The bit stays
reserved and must not be reused.

Both flood guards also give a 15 second drain grace after a stream closes, because the reliable window can still
hold several megabytes of legitimate data:

- the client's orphan-traffic guard;
- the server's idle-transport guard.

Capabilities are opt-in. A server must not require `StreamCloseAcknowledgement` or `PerStreamFlowControl` until the
client advertises the corresponding flag. Unsupported protocol ranges should be rejected during HTTP initialization
with a clear response rather than by changing UDP framing.

## LiteNetLib wire constants

Moz's version 1 deployment uses a LiteNetLib reliable-window size of 2048 and an MTU probe table ending at 9000.
These are wire-protocol constants, not local performance tuning. LiteNetLib's ACK payload contains one bit for every
entry in `DefaultWindowSize`; a peer built with the stock size of 64 therefore rejects ACK packets from a Moz v1 peer
because their packet sizes differ. The unacknowledged reliable packets are then retransmitted forever, producing
bandwidth that increases with every proxied request.

Do not change `NetConstants.DefaultWindowSize` independently on either endpoint. A future window-size change requires
negotiation before LiteNetLib creates its reliable channels, or a separate transport protocol version/port.

## Sender-side congestion control (wire compatible)

Stock LiteNetLib has no congestion control: every reliable channel puts its whole 2048-packet window on the wire at
once, and resends anything unacknowledged after `25 ms + 2.1 x ping RTT`, where the RTT comes only from pings. Through
any bottleneck queue or policer the queueing delay exceeds that resend delay, so the same data is sent several times
(measured 3-14x wire/payload, up to 29x when a download is aborted mid-transfer), goodput collapses, and aborted streams
keep draining their committed windows (the "backtail").

The fork's `CongestionController` (`NetManager.SenderCongestionControl`) fixes this on the sending side only. It never
changes packets, ACKs or window sizes, so either endpoint can enable it independently and it works against every
existing peer:

- resend timer from ACK round-trip samples (Karn's rule, RFC 6298, never below 1.5x the latest sample);
- RACK-style loss detection: a packet is resent as soon as a packet sent after it was acknowledged;
- a per-peer congestion window and pacing from a BBR-style bandwidth x min-RTT model (random loss does not throttle it),
  with retransmissions paced too and resends serviced before new data;
- a loss bound for policers/shallow queues: when an epoch loses more than 10% (RACK losses only), pacing is capped at
  the delivered rate, held for 1 s, then probed upward.

The server enables it by default (`MOZ_SENDER_CC=false` in `moz.env` restores stock behavior); clients enable it through
`MozStatic.SenderCongestionControl` (env `MOZ_SENDER_CC=false` to disable). Downloads only need the server; uploads
need the client. `MOZ_CC_DEBUG=1` on the server logs each peer's controller state every 500 ms while data flows.
With it, channel count (32/64) no longer affects overhead, because the window is per peer rather than per channel.

Two sender-side fixes from 2026-12-14 (also wire compatible; downloads need the server, uploads the client):

- **Channels take turns.** The first busy channel used to fill the window on every update, so of eight parallel
  downloads one got all the bandwidth and the others almost none. Channels now send 16 packets each in rotation.
- **Pacing makes up for a stalled process**, up to `CcPacingCatchUpMs` (100 ms). On a shared host the process is frozen for
  25-77 ms at a time. Pacing threw that time away, the lower delivery rate became the next bandwidth estimate, and the speed
  sank to about 1 Mbit/s on la, whose path carries 170 with TCP. Idle time earns no credit, because the update loop refills on
  every tick.

### High-jitter link mode (`HighJitterPath`, bit 6)

Hundreds of ms of delay jitter (unstable mobile, satellite and heavily congested paths) broke the controller. In a
netem test it fell to 0.01-0.04 MiB/s at 300-2000 ms RTT with +-100-1000 ms jitter, while stock LiteNet reached 0.7-6 MiB/s
and kernel TCP collapsed like the controller did. The causes:

- the min RTT is a lucky outlier (a packet crosses in ~1 ms while the typical one takes a second), so the window was sized
  for that outlier;
- late packets were declared lost by RACK, resent and counted as congestion;
- SRTT is biased low: an ACK rides the first of several ACK packets to arrive, and slow packets are resent before their
  ACK, which drops their sample (Karn). An RTO from it resent 24% of packets spuriously, and with a lucky first sample
  every packet could be resent before its ACK, so no valid sample ever arrived;
- a lucky packet also ends a BBR "round" in milliseconds, so Startup exited at a fraction of the link rate;
- the 2048-packet channel window only slides past its oldest packet, so one packet in a delay spike stalls the channel.

The switch is on by default since 2026-12-12 and means "allowed": since then both ends engage the mode only while packets
really overtake each other (more than 10% of a 128-ACK window by more than 10 ms or min RTT / 8) and leave it after two
windows in order. Older servers keep it engaged whenever the bit is set, so the client does not set it for them on MPRoam
stream routes. The client sets `NetPeer.HighJitterPath` on its own peer (uploads) and
advertises `HighJitterPath` in the LiteNet protocol hello; the server sets the flag on that peer only (downloads). Old
servers ignore the bit. While the mode is engaged:

- RACK's reorder window follows the reordering seen, starting from 4 x RTTVAR, up to max(300 ms, SRTT + 4 RTTVAR,
  recent max RTT), and RACK resends are not congestion;
- the RTO is at least 1.25 x the recent max RTT (a decaying max with a 20 s time constant, also raised by the lower bound
  that ambiguous ACKs give) and never below stock LiteNet's ping-based resend delay;
- the model RTT (BDP, rate sampling, ProbeBW cycle) is max(min RTT, SRTT + 2 RTTVAR, max RTT / 2), and a round lasts at
  least max(model RTT, max RTT);
- head-of-line rescue: once half a channel's window is in use, packets in its first quarter older than the model RTT are
  sent again (paced).

Result (netem, no rate limit, 20 s transfers; MiB/s down / up, stock LiteNet in brackets): 300 ms +-100 ms 5.55 / 5.46
(6.3 / 5.85), 1000 ms +-500 ms 1.17 / 1.15 (1.41 / 1.40), 2000 ms +-1000 ms 0.46 / 0.50 (0.69 / 0.72), with wire/payload
1.15-1.39 (stock 1.12-1.47). The policer loss bound counts only RACK losses, so it is effectively off while
the mode is engaged; on paths that keep packets in order the mode stays idle and the bound works. `MOZ_CLI_HIGH_JITTER=1` enables it in `MozVPN_CLI`.

## Streams of a lost peer (2026-12-14, no wire change)

LiteNet forgets unacknowledged packets when a peer times out, so a stream that goes on over the next peer has a hole in its
data. Both ends now tie each stream to the peer that opened it and reset it when that peer is lost.

- New server, older client: the server sends normal close frames for those streams to the next peer of the session.
- New client, older server (which keeps such streams and goes on sending them): the client sends close frames for them after
  reconnecting, and ignores what still arrives.

## Stream route scheduling (`StreamRouteScheduling`, bit 7)

The server advertises that it sends each packet on the stream route where it should arrive first, instead of in turn. The
client then uses all network interfaces at once all the time; with older servers only during large transfers. There is no
new packet: each end measures routes with the existing Ping/Pong frames, so either end gains from it alone. Design and
numbers: `Planning/MultiInterface/2026-12-12/02-phase2-results.md`.

## One-way stream routes (`StreamRouteUpOnly` bit 8, `StreamRouteDownOnly` bit 9)

These two bits describe one stream connection, not the client: they appear only in that connection's MPRoam Hello, and the
server removes them before it stores the session's capabilities. A server that knows them answers with a `Direction` control
frame (kind 5) right after the HelloAck and then sends data only on connections that are not up-only. The client stops
sending data on down-only connections when it has that frame. A `Limited` frame (kind 6, server to client, once a second)
carries the percentage of time in which downstream data waited because all connections were full. Both frames are 3 bytes,
like `Mode`.

Compatible both ways: older servers ignore the bits and never send the frames, so connections stay two-way and the client
adds none; older clients never set the bits. Design: `Planning/MPRoam/DESIGN.md`.

## Direct UDP sessions over the roam session (`DirectUdpSession`, bit 10)

A server capability. The client may then

- send an **address query** (type 0x59, padded to at least 48 bytes, HMAC) to any roam port; the server answers with the
  address it sees (0x5A). The answer is never larger than the query.
- send `OpenDirectSession` (client command 5: request id, then the same punch information as the body of `/InitLN`) over its
  LiteNet roam session. The server opens a session of its own on a public port and answers `DirectSession` (server command 8:
  request id, port, 16-byte key, the server's public address; no key = refused). When the client does not know its own address
  (0.0.0.0 and its local port), the server punches every address it knows of that client from its roam and stream routes.
- carry a direct session that has stopped working over the roam session (`DirectRelay`): the LiteNet packets of the direct
  connection travel as **unreliable** messages of the roam peer, both ways: `00 00`, port of the direct session (2), packet
  number (2), piece index << 4 | pieces (1), data. Without data it only says "use this way now". The server answers the same
  way from the first such message on, and only for direct sessions opened over that roam session. Streams do not notice.

`/InitLN` accepts 0.0.0.0 as well: the server then takes the address from the HTTP request (`CF-Connecting-IP`, `X-Real-IP`,
`X-Forwarded-For`, then the remote address).

Compatible both ways: without the bit the client uses `/InitLN` as Reliable does; older clients never send either. Design and
results: `Planning/MPRoam/2026-12-14-direct-udp.md`.

## Adjustable keep-alive (`AdjustableKeepAlive`, bit 11)

A server capability (2026-12-23). For a phone whose screen is off, every packet costs about 10 s of full radio power, so it asks
the server to keep quiet: `SetKeepAlive` (client command 6: ping interval and timeout in seconds, two `ushort`; `0, 0` = the
usual 5 s and 20 s). The server keeps the ping between 5 and 600 s and the timeout between twice the ping (at least 20 s) and
1800 s. It then

- pings that seldom, and gives the session up only after that timeout (also its roam session and silent stream routes),
- keeps retired roam ports open for such a session, because the client does not move to the new ones while it sleeps.

The client answers these pings and pings its stream routes at the same moment, so the phone wakes up once for everything. It
sends the command with the usual times when the screen comes on; a session that is replaced starts with the usual times.

The HTTP request that only stays open (`isConnected: True`) gets `KAP` every 30 s. With the header `X-Moz-Hold-Interval` (seconds,
10-600) it is that often instead. The client replaces the request when standby begins and ends. Older servers ignore the header.

Without the bit nothing is sent; the client then only saves what it can on its own side. Design and results:
`Planning/Power/2026-12-23/`.

## MZRoam route confirmation (`MZRoamRouteConfirmation`, bit 4)

MZRoam carried the same LiteNet traffic as a direct session yet ran at about 60% of its speed between two VPSes and
collapsed on networks where some ports are filtered or slow to open. There were two causes:

- **Relay CPU.** Both relays used async receive/send loops with a few allocations per packet. The server spent about 3x
  the CPU per byte of a direct LiteNet session (oracle: 23 s vs 8 s for 300 MB), which saturated the box. Once the relay
  fell behind, its loopback socket dropped packets and the congestion controller read the drops as path loss. Relays now
  run blocking `ReceiveFrom`/`SendTo` calls on dedicated threads, frame packets in place behind a constant 5-byte
  header, and cache `SocketAddress`es (about 1.4x a direct session's CPU, at the same speed). Keep the relay sockets
  free of async calls: on Unix one async operation leaves the socket non-blocking, and its sync calls are then emulated.
- **Route churn.** The client hopped to another port every 32 packets and at every bucket change. The server moved
  downstream to whichever endpoint sent last, and a port that does not work from the client's network
  (filtered, or slow to open) silently took every 10th upstream packet. With half the ports dropped, an old client
  got 1.6 MB/s where a new one gets 43 MB/s.

Ports now switch make-before-break in both directions, using three 9-byte route control packets (`type ^ mask`,
`sessionId ^ mask`, `probeId`):

1. At a bucket change the client keeps its data on the proven port and sends `Open` (0x56) to the new port every 50 ms.
2. The server answers any packet from a route that is not its current one, `Open` included, with `Probe` (0x54)
   through that route. It sends at most one probe per 100 ms per candidate route.
3. The client answers a probe from its pending or current port with `Confirm` (0x55) through that port and moves its data
   there. The server moves its downstream when the confirm (matching `probeId`) arrives.
4. If a pending port gets no probe within 1 s, the client tries the next port of the bucket. Its data stays on the proven port.

Compatibility:

- The client advertises the bit only in the roam Hello (`MZRoamProtocol.ClientHelloCapabilities`). For clients without
  it, the server keeps its downstream on the current route until that route has been silent for 1 s (the client roamed
  away). NAT mappings outlive that, so the old route still delivers in the meantime.
- Old servers ignore `Open`/`Confirm` and never probe. The client sends `Open` on its handshake port and treats a
  probe as proof that the server confirms routes. Without one, it commits a pending port after 1 s, and the old server
  follows the data as before.
- A retired window port stays open, for up to 30 s, while a session still routes its downstream through it.

`MOZ_ROAM_DEBUG=1` (server and client) logs each route switch and its reason.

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

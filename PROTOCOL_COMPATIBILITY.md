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

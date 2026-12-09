# Wire overhead: Moz over UDP, MZRoam, TCP and WebSocket

Worked out on 2026-12-09 to decide how a TCP transport should be added. The conclusion: the extra bytes of
carrying LiteNet over TCP are small (2 to 4 points). The real costs are behavioural (two reliability layers,
reordering read as loss, MTU discovery). See [DESIGN.md](DESIGN.md) for how MPRoam deals with those.

## Assumptions

- IPv4, path MTU 1500. LiteNet MTU = 1500 - 68 = 1432 (`NetConstants.PossibleMtu`).
- TCP with timestamps: MSS 1448, 52 bytes of IP+TCP header per segment.
- Bulk transfer. Both ends read a proxied socket in chunks of up to 4094 bytes
  (`MozLiteNetReliableConnection.CopyBufferLength`, server `LNConnection.CopyBufferLength`) and prefix a 2-byte
  connection ID: 4096 bytes per Moz message.
- LiteNet ReliableOrdered: 4-byte channeled header, +6 bytes when fragmented. Max fragment payload
  1432 - 10 = 1422, so one 4096-byte message = 3 packets: 1432 + 1432 + 1262 bytes (4126 bytes in total).

## Per 4094 bytes of payload

| Transport | Per-packet framing | Bytes on the wire | Overhead |
| --- | --- | ---: | ---: |
| Plain TCP (for comparison, e.g. VLESS-WS directly) | - | ~4241 | ~3.6% |
| Moz, direct UDP | 28 (UDP/IP) | 4210 | 2.8% |
| Moz over MZRoam | +5 (masked type + session ID) | 4225 | 3.2% |
| Moz over an MPRoam TCP route (length 2 + type 1) | TCP headers shared across packets | ~4284 | ~4.6% |
| Moz over FORCESPEED raw TCP (len 2 + type 1 + seq 4) | TCP headers shared | 4296 | 4.9% |
| Moz over WebSocket, one message per packet (WS header 4 down / 8 up, +1 type) | | ~4291 / ~4303 | ~4.8% / ~5.1% |
| Moz over WSS, one message and TLS record (22 bytes) per packet | | ~4371 | ~6.8-7.1% |
| **As implemented**: WS/WSS message = a batch of `[len 2][type 1][packet]` frames | header/record per batch | ~4284 + batch share | ~4.6% under load |
| TCP-only with 9000-byte LiteNet packets (1 packet per message) | | ~4255 | ~3.9% |

HTTPS costs about 2 points more than plain HTTP when every packet becomes its own TLS record. The MPRoam
writers send everything queued on a connection as one WebSocket message of length-prefixed frames (up to
64 KiB), so under load WS costs the same per packet as the raw TCP route, plus one 4–14-byte WS header and
(WSS) one 22-byte TLS record per 16 KiB, i.e. well under 0.5%. A lone packet on an idle connection still pays
the full per-message cost; that is noise.

## Overhead that does not scale with payload

- **LiteNet ACKs**: each one carries the 2048-bit window bitmap, so it is about 261 bytes. The client
  ticks every 1 ms (`UpdateTime = 1`), so a download can produce up to ~261 KB/s of upstream ACKs per active
  channel. This exists over UDP today; over TCP it is mostly redundant, but harmless.
- **Keepalives on stream routes**: one small ping per connection per second. FORCESPEED's default of 64
  connections pinging every 100 ms would cost up to ~100 KB/s; MPRoam uses a few connections and slower pings.

## VoM (VLESS over Moz)

The inner VLESS-WS to xray is plain `ws` (no TLS) and sing-box terminates the app's TCP at the TUN, so the
inner WebSocket adds 2-14 bytes per frame of several KB: under 0.3%. "WS inside LiteNet inside WS" therefore
costs bytes only once; the cost that matters is CPU and the number of user-space hops.

## Should the LiteNet MTU be raised (e.g. to 4296) so messages fill their packets?

No. Over UDP, LiteNet packets larger than the path MTU only work through IP fragmentation, which is exactly
the MZRoam `DontFragment` regression (~8 KiB packets, any lost fragment loses the whole packet, downloads
decayed to ~1 MB/s). In an MPRoam session the MTU must stay at what the UDP path carries, because the session
can move from a TCP route back to UDP at any time.

What does help is the opposite direction, sizing the messages to the MTU: see "MTU-aligned chunking" in
[FUTURE.md](FUTURE.md). LiteNet's packet merging does not fill the gap: it only merges small packets into one
datagram (a 1262-byte tail fragment leaves ~170 bytes, which no ACK fits into).

# Phase 2: adding two networks up (2026-12-12)

Client and server. The server build is deployed to all hosts (mirai's `mozvpn_socks` runs it after its next restart). Replaces the plan in
"Next: server side" of [01-results.md](01-results.md); `near-first-scheduler.patch` is obsolete, do not apply it.

## What balances now

The old server gave every stream connection equal turns, so a transfer ran at (slowest connection x their number) and
small requests waited for the slowest network. Now, in both directions (shared code, `StreamRouteProbe.cs`):

1. **Each connection is measured.** Ping frames queued behind data act as acknowledgements: bytes in flight, RTT, rate.
   From these comes a window of about two bandwidth-delay products. Old peers answer Ping too.
2. **Each packet takes the connection on which it should arrive first** (RTT/2 + bytes in flight / rate). Small requests use
   the near network; transfers fill it and spill over to the far one. A connection more than about 200 ms later than the
   best gets nothing; one whose ping is overdue counts as slower.
3. **LiteNet sends while a connection has room** (`INetOutboundPath.HasRoom`) instead of using its own congestion window,
   which cannot describe two networks at once. TCP already does congestion control there.
4. **Losses are known, not guessed.** Each packet remembers its connection and position (`OutboundTicket`). It is resent
   only if its connection closed or is stuck, or confirmed later data. Timers across two networks resent 35-60%.
5. **LiteNet's loopback UDP socket is bypassed** for stream data (its buffer overflowed), and streams are not read while
   LiteNet has more than 1 MiB left to process, so the sender sees a slow receiver.
6. 8 connections **per interface**; always combined when the server has capability bit 7 (`StreamRouteScheduling`). With
   older servers `InterfaceCombiner` from phase 1 still decides.

## Results (JP oracle, Wi-Fi + phone over USB, Mbit/s)

Mostly single runs of 6-10 s; the networks drift by the minute, the cellular uplink fell from about 25-60 to about 15-25.

| Setup | Down | Up |
| --- | --- | --- |
| Old client + old server, both, high jitter off | 167 | 3 |
| **New + new, both** (6 runs over the last four builds, high jitter on) | **521-626** | **249-307** |
| New + new, both, high jitter off | 562 | 290 |
| New + new, Wi-Fi only | 345-425 | 241-324 |
| New + new, cellular only, streams | 300-305 | 16-20 |
| New + new, cellular only, UDP | 237-294 | 14-29 |
| Raw TCP, cellular | 271 | 28-32 |
| Raw TCP, Wi-Fi + cellular together | not measured | 379 |
| Old client + new server, both | 411 | 200 |
| New client + old server, both | 262-298 | **7-10** |
| New client + old server, Wi-Fi only | 237-257 | 189 |

Download is about 75-90% of the two single results added up. Upload gains little because the cellular uplink adds only
about 20. Idle small requests: 27 ms (was 146). During a download p50 150-220 ms, during an upload 385-450 ms.

**New client + old server still uploads badly with both networks**: the old server's side is unchanged, and the client
picked cellular. Deploy the servers before or together with the client.

## High jitter: why it helped cellular and hurt Wi-Fi

The mode replaced the congestion model whenever it was on.
- Cellular over UDP: the minimum RTT (20 ms) is a lucky packet, typical is 35-50 ms. The normal model sized its window with
  the minimum and its bandwidth estimate slid down; the mode used a longer RTT. It paid with 24-45% resent packets.
- Wi-Fi (streams over TCP): nothing overtakes, but the mode's long timers and head-of-line rescue fought with TCP.

Now the switch means "allowed". The mode engages only while packets really overtake each other, and never on streams that
are scheduled as above. The normal model got the cellular part: window RTT up to 2.5 x min RTT (at most 50 ms), RTO floor
100 ms. On and off are now equal on cellular (237-294 / 281) and with both networks (521-626 / 562).

Also found: **the Drain phase could last forever** (0 Mbit/s for good, shallow buffers and policers, old builds too): it waited for
in-flight data that was lost while its slow pacing lowered the target. Now limited in time.

| netem path (down/up) | before | now |
| --- | --- | --- |
| 100 Mbit, shallow buffer | 0 / 93 | 94 / 93 |
| 100 Mbit policer (download only), high jitter off | 0 / - | 96 / - |
| 300 +-100 ms (now: +-50 ms) | 199 / 196 | 283 / 248 |

The default is on, once also for existing settings (`HighJitterDefaultApplied`); turning it off sticks. Servers without bit 7
are not asked for the mode on streams, unless the client combines interfaces there.

## The hang (100% CPU, reconnect failed)

- `SocketRelay` (local HTTP proxy) ignored send errors: after a reset it repeated the same failing send forever, one
  core per connection. Reproduced by `LocalRelayTests` (fails on the old code).
- LiteNet's receive thread waited for the local program to read (`.Wait()`), so one program that stopped reading froze the
  whole tunnel. Now queued (32 MiB); a program that then reads nothing for 5 s loses its connection.
- Handshakes of the local HTTP proxy had no timeout and survived Disconnect. Now 60 s, and closed on stop.

## Not tested

Windows, the GUI by hand, mirai's policed link with high jitter on beyond one short check, 300+ MB transfers, route
rotation during long transfers, three interfaces, Android on a device (it compiles).

`bench/phase2/` has the scripts as run; paths point to a session scratch directory.

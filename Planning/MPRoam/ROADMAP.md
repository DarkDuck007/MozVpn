# MPRoam roadmap

Status legend: done, in progress, planned.

## M1: stream routes with failover (in progress)

- [x] Planning docs (this folder).
- [x] Protocol: stream frame types, `MPRoamStreamRoutes` capability bit, endpoint parsing from the server line.
- [x] Client: `StreamRoutePool` (TCP, WS, WSS with independent dial address / Host / SNI), writer and reader
      threads per connection, pings, reconnect with backoff, optional make-before-break rotation.
- [x] Client relay: attach the pool to `MZRoamClientRelay`, stream-first handshake when UDP is blocked,
      UDP ↔ stream failover with hold-down, Mode frames.
- [x] Server: sessions without a UDP route, stream route attachment by Hello, downstream on streams when the
      client asks for it, raw TCP listener, Kestrel WebSocket endpoint.
- [x] MTU guard (drop LiteNet packets > 1432 bytes on stream routes, and on UDP for MPRoam sessions).
- [x] Test knobs (forced mode, UDP blackhole), CLI non-interactive mode for tests.
- [x] Local tests: stream-only session, UDP → stream failover during a transfer, return to UDP, rotation.
- [x] Server closes stream routes silent for 10 s.
- [x] VPS tests (mirai client → oracle server, temporary `systemd-run` instance; results below).
- [x] Client-driven rotation with a randomized range (default 30–120 s, profile setting), ping-confirmed
      promotion, quiet-drain close.
- [x] Reorder-tolerant congestion control on stream routes (LiteNet fork, see DESIGN.md).
- [ ] CPU on a 1-vCPU server (la), WebSocket path especially.

### Local test results (2026-12-09, loopback, one machine)

| Test | Result |
| --- | --- |
| TCP-only session (`MOZ_MPROAM_UDP_OFF=1`, 4 conns), 200 MiB down ×2 | intact, ~60 MB/s |
| Same, 100 MiB up | intact, ~43 MB/s, spread evenly over the 4 connections |
| Idle after transfers | route counters flat (< 1 KiB / 10 s), 0 active connections |
| UDP + WS, UDP blackholed during a 20 MiB/s download | 1 s dip, then 20 MiB/s on WS; back to UDP with no dip; 600 MiB intact |
| New download started in stream class after 25 s on UDP | stalled completely before the UDP MTU cap; 20 MiB/s after |
| Idle client for 70 s | no class switches (flapped before the Pong/ACK fix) |
| `rotate=8`, `conns=2`, forced stream, 500 MiB at 20 MiB/s | 6 rotations, flat 20.0 MiB/s, intact; server detached every old connection |
| Client frozen (SIGSTOP) 15 s | server closed both silent routes at 10 s; client reconnected; 100 MiB at full speed after |
| Plain MZRoam client (no stream routes) on the new server | unchanged, no MPRoam capability, 300 MiB intact |

Loopback says nothing about CPU per byte on a 1-vCPU server, real-path loss, or policers. That is the VPS step.

### VPS test results (2026-12-09, mirai → oracle, ~2 ms RTT, mirai upload policed at ~100 Mbit)

Server: oracle (aarch64, 2 cores). Client: mirai (x64, 2 cores). 4 stream connections unless noted. Sizes:
200 MiB up, 300 MiB down; CPU is process CPU for the whole run.

| Test | UDP | TCP ×4 | WS ×4 |
| --- | --- | --- | --- |
| Upload, before the stream CC changes | 12.0 MB/s | 6.4–6.8 MB/s, ~20% resent | 6.2 MB/s |
| Upload, final build | 12.0 MB/s (client 6.0 s / server 17.7 s CPU) | 11.5 MB/s, ~4% resent (8.2 s / 13.5 s) | 11.6 MB/s (8.5 s / 19.2 s) |
| Download, final build | 41 MiB/s (6.1 s / 12.7 s) | 36.8 MiB/s | 37.0 MiB/s |

Plain TCP from mirai to oracle (one connection / four) reaches 11.8 / 12.3 MB/s, so stream uploads are now at
the policer's limit. Downloads on streams cost the client ~10 s CPU per 300 MiB against ~6 s on UDP.

| Test | Result |
| --- | --- |
| UDP blackholed 10 s during a 20 MiB/s download, TCP or WS standing by | switch after ~1.2 s; one second at 1–5 MiB/s, then 30–45 MiB/s catch-up; back to UDP 3 s after it answers; 600 MiB intact |
| Same, before the peer-list race fix | a server route reader died (`Collection was modified` from a concurrent `ConnectedPeerList`); the route went silent and was closed at 10 s. Fixed; readers now close their route if they stop |
| Default rotation (30–120 s), forced TCP, 8 MiB/s for 180 s | 7 rotations, each old connection closed after ~1 s of quiet drain; slowest second 7.7 MiB/s |
| Idle client 90 s, TCP routes attached | no class switches, 4/4 routes up, ~2 s CPU each side (incl. startup) |
| Plain MZRoam (no stream routes) on the new server | 37 MiB/s down, unchanged |
| Queue-full drops | 0 on both sides in every run |

## M2: congestion control and LiteNet fork changes

- [x] Reorder-tolerant RACK window and RTO floor while on stream routes (done early, in M1).
- Reset the congestion model's bandwidth/RTT filters on a route-class switch (the stream-class bandwidth
  estimate swings 70–400 Mbit through the policer; UDP's is a steady ~100).
- Optional resend suppression on progressing TCP connections (FUTURE.md, item 7).
- Measure duplicate (wire/payload) ratio on stream routes against mirai's policer.

## M3: path measurement and aggregation within a class

- Per-connection RTT and delivery rate from pings (FORCESPEED §5), earliest-delivery scheduling across
  connections and endpoints instead of round-robin.
- Several interfaces (FUTURE.md, item 8).

## M4: CDN fan-out and HTTP variants

- Many endpoints per session (edge IPs, domains) with per-endpoint backoff (FUTURE.md, item 1).
- Half-duplex virtual connections (FUTURE.md, item 3).

## M5: server-side TCP port rotation (FUTURE.md, item 4)

## M6: UI

- Profile editor: stream endpoints, connection count, rotation.
- Easy-server JSON entries with stream routes.
- Connection details: current route class and per-connection stats.

## Independent of MPRoam

- MTU-aligned chunking of proxied streams (FUTURE.md, item 5): server-only change, helps every client.

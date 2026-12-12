# Multiple network interfaces: what was built, findings, next steps (2026-12-12)

Phase 1 of [00-plan.md](00-plan.md): client only, works with every deployed server. Nothing was deployed.

## Behaviour

| Transport | "Use all" (default) | "Stay on one" |
| --- | --- | --- |
| MPRoam | UDP on the system's preferred interface, stream connections spread over all. Large transfers use all interfaces at once. | Everything on the interface it started with |
| MZRoam | One interface at a time, moves when it fails, returns when the preferred one works again | Same, but moves only when the interface disappears, and then stays there |
| VoM over either | Same as above | Same as above |
| Reliable, plain VoM | Unchanged: the system decides | Unchanged |

- An interface is usable when it is up, has an address and a default route, and is not a tunnel.
- With one usable interface sockets are not bound, so plain setups behave exactly as before.
- Turned-off interfaces are never used, not even as a last resort (metered cellular). All off = no connection.
- If another VPN (not `moz-tun`) owns the route to the server, the system routes: binding would silently leave that VPN.
- Android and macOS: binding unsupported, the section is hidden, behaviour unchanged.

## Decisions made while building

1. **"Stay on one" is bound**, unlike the plan (which followed the OS): the request was "stick to the one the connection
   started with". It moves only when that interface disappears.
2. **MPRoam needed a reason to use streams.** It uses TCP streams only when UDP fails, so "use all" would never have
   combined anything on a healthy network. `InterfaceCombiner` switches to streams for large transfers:
   - starts after at least 3 s above 2 Mbit/s once the rate is steady, ends after 5 s below 0.5 Mbit/s;
   - not when the interfaces' RTTs are more than 100 ms apart;
   - judged after 3 + 4 s by application bytes (not packets, which include duplicates). Less than 5% faster than one
     interface = back to UDP, next try after 2 minutes, doubling to 15.
3. **Why only for large transfers:** the deployed server hands packets to all stream routes in turn, so every small
   request also waits for the slowest interface (see latency below).
4. **High-jitter mode is switched on while combining** (existing capability bit 6). LiteNet's congestion window uses the
   minimum RTT, i.e. the fastest interface's, and starves the others: 50 + 20 Mbit/s gave 32 without it, 57-60 with it.
5. UDP failover looks like a NAT rebinding to the server. Triggers: interface gone or turned off (at once), or two port
   changes without an answer. Return is make-before-break, retried after 10 s, doubling to 5 min if it fails.

## Measurements

Local bench (`bench/run.sh`: two veth "networks" with netem, real server and CLI, 4 downloads, Mbit/s):

| Links (RTT) | One interface | Use all |
| --- | --- | --- |
| 50 (10 ms) + 50 (10 ms) | 48 | 85 |
| 50 (10 ms) + 50 (10 ms), upload | 47 | 73 |
| 8 (40 ms) + 6 (80 ms) | 7.7 | 12.6 |
| 50 (10 ms) + 30 (16 ms) | 48 | 51 |
| 50 (10 ms) + 20 (60 ms) | 48 | gives up after 7 s, stays at 48 |
| 50 (10 ms) + 10 (120 ms) | 48 | gives up after 7 s, stays at 48 |

Single runs; run to run about +-10%. During the 7 s trial the two losing cases ran at 38-49.

Time of a small request, p50: 53 ms on one interface, 54 ms with "Use all" as built. Combining all the time would have
given 104 ms (10 + 60 ms RTT) and 245 ms (10 + 200 ms RTT).

Failover, 4 downloads running, all of them survived every case:

| Event | Gap |
| --- | --- |
| Interface removed, MZRoam | about 1 s |
| Interface removed while MPRoam was combining | about 5 s at 0-10 Mbit/s: packets lost with the dead streams are resent late |
| Silent blackhole (link up, packets lost), MZRoam | about 5 s |
| Silent blackhole while MPRoam was combining | about 4 s at 2-10 Mbit/s |
| Turned off in settings while connected | under 1 s |

Live, this machine, `wlan0` + `wlan1` -> oracle over wss 443 (UDP blocked here), 3 downloads of 90 MB: 179 MB went
through `wlan0` and 168 MB through `wlan1`. Excluding `wlan0` moved everything to `wlan1`; dropping `wlan1` mid-download
broke nothing. Both bands share one internet line, so this shows the split, not a speed gain. Interface counters
include other traffic on the machine.

## Known limits

- After a move to a much slower interface the download needs about 7-8 s to ramp up (server congestion control: burst
  loss, then slow growth). Not new, but failover makes it visible.
- Up to 20% of a combined download over unequal links is duplicates (high-jitter head-of-line rescue on the server).
- **Not tested: Windows** (`IP_UNICAST_IF`, also together with the sing-box TUN), real cellular, IPv6 servers.
- Each "Use all" interface really carries traffic; metered networks are not detected yet.

## Next: server side (phase 2)

**Done differently, see [02-phase2-results.md](02-phase2-results.md).** The notes below are history.

Unequal links (the Wi-Fi + cellular case) need the server to choose routes by delay:

1. `near-first-scheduler.patch` (not applied): fill routes near the best RTT first, others only when those are full.
   Small requests stayed at 55 ms with both interfaces in use, 50 + 20 Mbit/s gave 55-60.
2. It must come with a congestion control fix. After light traffic the download stuck at 2-10 Mbit/s: high-jitter mode's
   `ModelRtt` uses half the recent maximum RTT (remembers the far interface for about 20 s), and `OnAckedModel` ignores
   rate samples shorter than half of `ModelRtt`, so on the 10 ms route the bandwidth estimate never grew.
3. Then advertise a server capability (bit 7), so the client can combine all the time with such servers.
4. UDP over several interfaces, as planned in 00-plan.md.

Measure Wi-Fi + cellular first: run once with `MOZ_PATHS=single`, once with `all`, `MOZ_ROAM_DEBUG=1`, and look for
"combining" / "Stopped combining" in the log.

## Test knobs

`MOZ_PATHS=all|single`, `MOZ_PATHS_EXCLUDE=wlan1,...`, `MOZ_PATHS_DROP=wlan1@20` or `wlan1@20-40` (pretend it vanished 20 s
after start). The first two are for the CLI; the app uses its settings. `bench/` holds the scripts as run; paths in them
point to a session scratch directory and need adjusting.

## Code

- `MozUtil/Net/`: discovery, binding, policy and selection, per-interface traffic counters.
- `MozUtil/Clients/MZRoamClientRelay.Links.cs`: UDP links, failover, return. `MPRoam/InterfaceCombiner.cs`: when to combine.
- `MozUtil/Clients/MPRoam/StreamRoutePool.cs`: connections spread per interface, back-off and "too slow" judged per interface.
- `Moz.App.Core/ViewModels/NetworkInterfacesViewModel.cs` and the section in `Moz_Avalonia/Views/SplitTunnelView.axaml`.
- Tests: `Moz.App.Core.Tests/NetworkInterfaceTests.cs`.

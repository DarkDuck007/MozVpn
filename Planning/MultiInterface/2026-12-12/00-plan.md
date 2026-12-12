# Multiple network interfaces: plan (2026-12-12)

Goal: one Moz connection can use several network interfaces at once (Wi-Fi + cellular, two Wi-Fi bands, Ethernet +
Wi-Fi), adds interfaces as they appear, and survives losing one. Settings choose the default behaviour; a table
shows which interfaces are usable and lets the user leave some out.

Branch: `app-core-split` (current working branch at the time of writing).

> Phase 1 is built. Where this plan and [01-results.md](01-results.md) differ, the results file is right: "Stay on one"
> is bound to its interface, the monitor is pull-based, and MPRoam combines interfaces only during large transfers.

## Facts found before starting

- Dev machine: `wlan0` 192.168.0.120 (SSID `DarkDuck_RT`) and `wlan1` 192.168.0.119 (`DarkDuck_RT_6G`), same
  /24, same gateway 192.168.0.1, default routes metric 600 / 601. `moz-tun` (sing-box TUN) was up at the time.
- Because both addresses sit in one subnet, binding a socket to the local **address** is not enough on Linux
  (weak host model: the route lookup still picks `wlan0`). `SO_BINDTODEVICE` is needed. Since Linux 5.7 it needs
  no privileges; verified unprivileged on this machine (kernel 7.3): TCP to oc1:443 via `wlan0` 38 ms, via
  `wlan1` 267 ms, local addresses .120 / .119 as expected.
- A socket bound with `SO_BINDTODEVICE` skips sing-box's table 2022 (its default route is `dev moz-tun`, which
  does not match the forced output interface), so Moz's own traffic on a bound socket bypasses the TUN without
  needing the process rule.
- From the dev machine TCP 6889 (Moz HTTP / raw TCP) to oracle times out on both interfaces; TCP 443 works.
  Outbound UDP is mostly blocked here (see AGENTS.md), so live tests from this machine use MPRoam over `wss`
  on 443; UDP paths are tested VPS to VPS or locally.
- LiteNetLib (our fork) has `AllowPeerAddressChange` (off). Not used by Moz today.

## How each transport can use several interfaces

| Transport | Where the paths live | Without server changes | With server changes |
| --- | --- | --- | --- |
| MPRoam stream routes (TCP / WS / WSS) | each stream connection is its own socket | **Aggregation**: bind each connection to an interface; the server already schedules downstream over all attached connections by queue room / head-of-line delay, and the session already runs reorder-tolerant | nothing needed |
| MZRoam / MPRoam UDP | relay's remote socket | **Failover**: one UDP path at a time; switching interface looks to the server like a NAT rebinding, which the route Open / Probe / Confirm machinery already handles | **Aggregation**: several confirmed UDP routes per session, downstream split by measured path quality (phase 2) |
| VoM-MZRoam / VoM-MPRoam | same relay | same as above | same as above |
| Reliable (LiteNet direct, hole punched) | LiteNet's own socket, peer keyed by endpoint on the server | single path (system default) | failover via `AllowPeerAddressChange` or by moving Reliable behind a local relay; later |
| VoM (plain) | Reliable underneath | single path | later |

So MPRoam gets real bandwidth aggregation from a client-only change, MZRoam UDP gets interface failover from a
client-only change, and UDP aggregation needs a server protocol extension (capability bit, deployment).

## Decisions

1. **Interface discovery** lives in MozUtil (`MozUtil/Net`), no UI dependency:
   - `NetworkPath`: interface name, index, kind (Wi-Fi / Ethernet / Cellular / Other), IPv4/IPv6 addresses,
     gateway, link speed.
   - Usable = up, not loopback, not a tunnel/virtual device (our `moz-tun`, `tun*`, `wg*`, `docker*`, `br-*`,
     `veth*`, `virbr*`, `lxcbr*`, `vboxnet*`, ...), has a unicast address **and a default gateway**.
   - `NetworkPathMonitor`: one process-wide instance; polls every 2 s plus `NetworkChange.NetworkAddressChanged`;
     raises `Changed` with the new list. Kind on Linux from sysfs (`/sys/class/net/X/wireless`, `wwan*` names).
2. **Socket binding** (`NetworkPathBinder`): Linux `SO_BINDTODEVICE` (+ bind to the interface address);
   Windows bind to the interface address + `IP_UNICAST_IF` / `IPV6_UNICAST_IF`; macOS `IP_BOUND_IF`;
   Android through a host hook (`Network.bindSocket`, phase 3), until then Android stays single-path.
3. **Modes** (global setting, Settings → Network interfaces):
   - `All` - use every usable interface and add new ones as they appear (default, as asked).
   - `Single` - one interface: the system default route, sockets left unbound (exactly today's behaviour, which
     also follows the OS when it changes the default route, e.g. Wi-Fi to cellular). Chosen over a hard pin to
     the starting interface, which would only make the connection die when that interface leaves.
   - Per-interface **Use** switch: interfaces turned off are never used (stored by interface name, so the
     choice survives reconnects; e.g. keep metered cellular out). In `All` mode with fewer than two interfaces
     left, everything behaves as `Single`.
   - Changes apply to live connections (like `ConnectionTuning.HighJitterLink`): new interfaces get connections,
     removed / excluded ones are drained.
   - Per-profile override: later, if needed.
4. **MPRoam streams**: the pool's dials rotate over (interface, route type) pairs. Slots are spread so each
   interface gets about `conns / interfaces` connections; endpoint back-off is per interface (a port blocked on
   cellular may be open on Wi-Fi). A new interface takes over its share through early make-before-break
   replacements; a vanished interface's connections are closed at once. The too-slow eviction works per interface
   (judged against the fair share of that interface), otherwise a slow cellular link would see every connection
   evicted for being slower than Wi-Fi.
5. **MZRoam UDP failover** (client only, works with every deployed server):
   - In `All` mode every UDP socket is bound to a known interface. Initial path: the interface the OS would use
     for the server (connected-UDP source address lookup).
   - A path is abandoned when its interface disappears or its ports stay unanswered across two port rotations
     while another interface is usable. Switching = new bound socket, data goes to the current port; the server
     sees a new source, probes, and our Confirm moves its downstream (exactly the NAT-rebinding path).
   - Return to the preferred (earlier in the list) interface make-before-break: route Opens through it, move
     once the server's probe came back through it. Never while a port switch is pending (the server keeps one
     route candidate).
   - Standby interfaces are **not** probed with route Opens on servers without multipath support: each Open
     replaces the server's single route candidate and would break a pending port switch.
6. **UDP aggregation (phase 2, server change)**: capability bit 7 `MultiPathUdp` in the Hello; new route-control
   kinds `PathOpen` / `PathProbe` / `PathConfirm` carrying a path id; the server keeps up to N confirmed routes per
   session and splits downstream by per-path weights driven by client `PathReport`s (bytes received per path per
   interval: the server derives per-path loss and adjusts weights, AIMD). The client sends upstream with the same
   weights. LiteNet runs reorder-tolerant while more than one path carries data. Old servers ignore the unknown
   kinds, so the client falls back to failover.
7. **UI**:
   - Settings → new "Network interfaces" section: the mode (segmented: "All interfaces" / "One interface") with a
     sentence each, then a live table: interface, kind, address, state (in use / available / off / no gateway),
     current up/down rate summed over all connections, and a Use switch per row.
   - Link table (simple view): each UDP / TCP row label gets the interface (`wlan1 · tcp:993#12`).
   - Later: per-interface rates in the connection card, a per-profile override.
8. **Test knobs** (CLI / env): `MOZ_PATHS=all|single`, `MOZ_PATHS_EXCLUDE=wlan1,...`,
   `MOZ_PATHS_DROP=wlan1@20` (pretend the interface vanished 20 s after start, to test failover without touching
   the real network).

## Phases

1. Discovery + binding, MPRoam streams over interfaces, MZRoam UDP failover, settings + table UI, CLI knobs,
   tests (unit + live over `wlan0`/`wlan1` to oracle via wss 443). **This session.**
2. Server: multipath UDP routes (capability bit 7), downstream weights, client upstream split. Deploy to one
   server first (`systemd-run` test instance), then the fleet.
3. Android: `Network.bindSocket` hook, `requestNetwork(TRANSPORT_CELLULAR)` to keep cellular up next to Wi-Fi
   (needs `CHANGE_NETWORK_STATE`), interface list from `ConnectivityManager`.
4. Reliable / VoM: failover (LiteNet address change or relay), measurement over Wi-Fi + cellular.

## Risks to watch

- Cellular data use: `All` sends real traffic over every usable interface. The Use switch is the guard; phase 3
  should mark metered networks (Android `NET_CAPABILITY_NOT_METERED`, Windows cost API) and default them off.
- RACK reorder window with paths of very different RTT: stream sessions already run `ReorderTolerantPath`;
  UDP aggregation (phase 2) must turn it on too.
- Same-subnet interfaces (this machine): the router sees two clients; fine. Must use `SO_BINDTODEVICE`.
- Windows with sing-box TUN: binding the source address of the physical NIC plus `IP_UNICAST_IF` should keep
  Moz off the TUN; needs a Windows test (`Moz_Avalonia.WinTests`).

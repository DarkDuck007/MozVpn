# Reliable over several networks: results (2026-12-14)

Built as planned in [01-phase1-plan.md](01-phase1-plan.md), steps 0-5. Client only: it works with every server build. Parallel
transfers add up; a single download still uses one network (phase 2).

Code: `MozUtil/Clients/LiteNetMozClient.Links.cs` and `.Session.cs`, `Clients/Reliable/ReliableLink.cs` (`LinkChooser`, `LinkRateMeter`),
`MozManager.cs` (bound STUN and session requests), LiteNet hook `NetManager.PrepareSocket`. Tests: `ReliableLinksTests.cs`.

## Results

Emulated, 20 Mbit/s (8 ms) + 30 Mbit/s (30 ms), unless noted. No run had a wrong byte.

| Check | Result |
| --- | --- |
| 2 to 16 parallel downloads or uploads | 50.0 Mbit/s on the wire, about 48 of payload |
| 100 + 100 Mbit/s, eight downloads | 200 |
| 100 + 5 Mbit/s | 100-105; the slow network never slows the rest down |
| Small requests | 25-28 ms, as on the near network alone |
| One network unplugged | streams on the other pause up to 0.23 s; lost ones are reset after about 3 s; the interface rejoins about 5 s after it is back |
| Silent loss on one network | a request in the first 2-3 s may time out |
| Both gone for 24 s / 70 s | recovers, as in phase 0 |
| Direct joining blocked | the second network gets its own session; still 50 |
| Servers of 2026-12-12 and older, and old clients on the new server | 50 both ways; old clients work |
| One network only | same speed and CPU as before |

Live, two separately limited paths from oracle-de2:

| Server | Limits | Down | Up |
| --- | --- | --- | --- |
| oracle | 20 + 30 | 50 | 50 |
| oracle | 100 + 150 | 247 | 215 |
| la, deployed build | 20 + 30 | 1.3, most streams at 0 | 21.5 |
| la, new build | 20 + 30 | 11.0, all eight streams moving | 17.9 |

Direct joining works on la, ionos, oracle, oracle-de2 and mirai. h-tk was offline.

## Two old server faults found on the way

Both are in every build since the congestion control of 2026-12-06 and are described in `PROTOCOL_COMPATIBILITY.md`:

1. **One download starved the others.** Fixed by letting channels take turns.
2. **Downloads from la sank to about 1 Mbit/s.** la's host freezes the server for 25-77 ms at a time (a fifth of the time in gaps
   above 50 ms) and pacing never made up for it. One download, one network, three alternating pairs: 1.0-1.1 -> 9-13 Mbit/s.
   The rest is la's CPU. Emulated freezes at 100 Mbit/s: 32-53 -> 55-78. Without freezes, behind a 100 Mbit/s policer and from oracle to
   mirai (about 300 Mbit/s; the old policer no longer shows there): unchanged.

Downloads get these fixes only with a new server build: `artifacts/server_20261214_pacing.tgz`, deployed on 2026-12-14 to every server but h-tk (offline).

## Different from the plan

- The score also counts what is queued: 3 x RTT + (256 KiB + 1 MiB per light stream + 4 MiB per heavy one) / rate. A network not yet
  measured costs 8 times as much while another one is measured, so an unknown one gets one stream at first.
- A new link counts as 500 ms away until its first ping is answered. LiteNet reports 0 before that.
- **Step 6 (several peers per network) is not built.** One peer fills its network in every measurement. It would help only where
  each UDP flow is limited, and the client cannot tell that case apart before phase 2.

## Limits

- `/InitLN` is an HTTP request and follows the system's routing, so a new session needs the default network to work.
- Without STUN (`_SkipStun`) there is no fallback when joining directly fails.
- Streams do not move. Downloads opened at the same moment right after a quiet spell can end up 7 to 1: the sum is full, but the
  shares are uneven until the next ones open.

## Not tested

Real Wi-Fi + cellular, Windows and Android binding, and the app's link table on screen.

## Next: phase 2

One stream over all networks, and resuming after an outage. It changes the wire format and needs the servers first. Start it after
phase 1 has run on a real pair of networks.

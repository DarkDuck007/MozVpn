# Planning

Design notes, roadmaps and ideas that are not built yet. Code-level documentation stays next to the code
(`PROTOCOL_COMPATIBILITY.md`, READMEs); this folder holds the reasoning and the parts nobody should forget.

| Topic | Files |
| --- | --- |
| MPRoam (MultiPath Roam): MZRoam sessions that can also use TCP and WebSocket routes | [MPRoam/DESIGN.md](MPRoam/DESIGN.md), [MPRoam/ROADMAP.md](MPRoam/ROADMAP.md), [MPRoam/FUTURE.md](MPRoam/FUTURE.md), [MPRoam/OVERHEAD.md](MPRoam/OVERHEAD.md), [one server IP per direction](MPRoam/2026-12-14-split-ip.md) |
| Several network interfaces per connection (Wi-Fi + cellular, ...) | [plan](MultiInterface/2026-12-12/00-plan.md), [results and next steps](MultiInterface/2026-12-12/01-results.md) |
| Reliable: several networks at once, reconnecting (both built; one stream over several networks is planned) | [plan and reconnect results](Reliable/2026-12-14/00-plan.md), [several networks: plan](Reliable/2026-12-14/01-phase1-plan.md), [several networks: results](Reliable/2026-12-14/02-phase1-results.md) |
| Power and CPU: idle mode, standby on phones, recovery after sleep | [what was changed, results, open points](Power/2026-12-23/README.md) |

Branch: `MPRoam`.

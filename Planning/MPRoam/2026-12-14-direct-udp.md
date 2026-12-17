# MPRoam: a direct UDP connection beside the roam session

MPRoam keeps one more LiteNet connection per network interface, straight to one server port ("Reliable"), beside its MZRoam
ports and TCP/WebSocket connections. Each has a server session of its own. New streams are shared out by `LinkChooser`; a stream
never moves to another LiteNet peer. When a direct connection stops working its packets travel inside the roam session, so its
streams go on (see "Recovery").

## Finding out about the NAT

Only symmetric or not matters. In this order:

1. **Server with `DirectUdpSession` (bit 10):** a raw socket asks a few roam ports "how do you see me?" (`AskServerAsync`).
   Two ports that see different addresses mean symmetric. The session is requested over the roam session, and the answer
   contains the server's own public address. No STUN, no HTTP.
2. **Roam ports silent, but a TCP/WS connection works:** the client sends 0.0.0.0 and its local port; the server punches every
   address it knows of this client. **Older server whose roam ports answer:** the same over `/InitLN`.
3. **STUN** only if 2 failed or the roam ports are silent: the whole list, 10 servers per 200 ms from one socket, until two
   different servers have answered.

**Nothing but HTTP works** (server behind NAT, HTTP behind a CDN): after 3 s without any roam or stream answer STUN is asked, and
after 6 s (10 s when STUN is silent) MPRoam becomes a full Reliable connection over `/InitLN`, which also returns the server's
address and starts its punching. It stays Reliable until the next connect.

Symmetric NAT: attempts alternate between one plain socket and the port-range method (100 sockets, server punches the range).

## What is remembered (`UdpNetworkState`, per interface and address, shared by all connections)

- The NAT result stays until the network changes (interface, address or default route; our own tunnels do not count), or
  until 10 minutes after the first failed connection without a later success.
- **Blocked** = the whole STUN list was silent and no Moz server has answered over UDP in the last minute. Then: no STUN, no
  direct attempts, one MZRoam probe per 10 s (normally 4 per second). It ends when the network changes or a server answers.
- Retries otherwise: 2, 5, 10, 20, 30, 60, 120, 300 s, and at once when UDP works again after an outage.

## Recovery

A direct connection gets no new streams after 1.6 s (plus two round trips) without a pong. If the roam session goes on:

- **Server with bit 10:** after about 2.2 s of silence, or at once when the interface is gone, `DirectRelay` carries its LiteNet
  packets as unreliable messages of the roam session. Streams notice a pause, nothing else. It never goes back; it closes with
  its last stream, and a new direct connection is made meanwhile for new streams.
- **Older server:** reset after 4.5 s of silence (was 9.7 s).

If everything is silent the connection is kept (LiteNet timeout 20 s), since resetting would gain nothing.

Two more causes of slow recovery, both fixed:

- **Dead TCP connections** are closed with a reset. After an orderly close the kernel went on resending what they still held, and
  seconds later the server got an old "use streams" message and switched its downstream although the client was on UDP.
- **LiteNet's estimates:** (a) the resend delay doubles up to 3 s during an outage; what is due is now sent as soon as anything
  arrives after over 1 s of silence (`NetPeer.NotePathChange`). (b) Packets lost in the outage counted as congestion: in Startup
  32 of them capped the upload at what was delivered *during the outage* (0.1 Mbit/s), and regrowing took up to 7 s. Losses and
  rate samples from before the path change no longer count. This helps Reliable and MZRoam as well.

Local bench (`all.sh`: 8 echo streams, 6 downloads at 1 MB/s, a new connection every 100 ms, 80 ms round trip). Before -> after:

| Cut for | Streams reset | Longest pause | New connections failed | Back to normal after the return |
| --- | --- | --- | --- | --- |
| Direct UDP, 15 s | 7 -> 0 | 9.7 -> 3.1 s | 3 -> 0 | new direct link 13 -> 4-6 s |
| MZRoam, 15 s | 0 | 1.7 -> 1.5 s | 0 | UDP again after 3 s (hold time) |
| All UDP, 15 s | 6 -> 0 | 9.7 -> 2.6 s | 12 -> 0 | new direct link 11 -> 0.5 s |
| All TCP, dropped or reset, 15 s | 0 | none | 0 | stream routes 0.9 s |
| Everything, 5 s | 0 | 6.0-6.6 -> 5.2-5.8 s | 0 | new connections up to 11.8 s (about every second run) -> 0.2-0.8 s |
| Everything, 20 s | 6 -> 0 | 20.8 s | 16 -> 0 | 0.8 s |
| One of two interfaces unplugged | 0 (no baseline) | 0.8 s | 0 | 0.4 s |

One connection opened just before the 20 s cut ran into the script's own 15 s limit. `integ.py` compares every byte of 8 echo streams
(2 MB/s each) across the switch to the relay and across the 5 s outage: all correct.

Real, Frankfurt (oracle-de2) -> temporary server on oracle, 240 ms: direct cut, all UDP cut, everything cut for 5 s: no reset and no
failed connection; longest pauses 3.7, 3.6 and 5.5 s.

## Results

Local (`bench-2026-12-14-direct/`, namespaces, 80 ms round trip). Time = from the start of the attempt.

| Client's network | New server | Server of 2026-12-14 (no bit 10) |
| --- | --- | --- |
| Open | 175 ms | not run |
| Cone NAT | 196 ms | 230 ms, no STUN |
| Symmetric NAT | 189 ms | 248 ms, no STUN |
| Cone NAT, server behind a firewall | 202 ms, punched | 2nd attempt, after STUN |
| Symmetric NAT, server behind a firewall | 2nd attempt, port range | 2nd attempt, STUN and port range |
| STUN blocked | 192 ms | fails only if the server is also firewalled |
| TCP blocked | 198 ms | not run |
| UDP blocked | each STUN server asked once, then 2 packets in 20 s | each STUN server asked once |

- UDP unblocked after 15 s: noticed within 10 s, direct connection 0.4 s later.
- Address changed: everything forgotten, direct connection 0.5 s later.
- An old client with the new server works as before.
- 8 parallel 20 MB files at 2% loss arrived intact. After aborted downloads the traffic stops (14 packets in 6 s).

Real, to a temporary server on oracle: mirai (open) 75 ms; Frankfurt (1:1 NAT, and symmetric NAT made with iptables) 0.8 s. The
deployed production server works through the HTTP way, also in 0.8 s. Real STUN list: 3 answers after 22 ms and 7 requests.

mirai -> oracle, 4 downloads at once, two runs each:

| | Without direct | With direct |
| --- | --- | --- |
| Down | 34-37 MB/s | 60-75 MB/s |
| Up (one 60 MB upload) | 10.9 MB/s | 12.4-12.7 MB/s |

## Limits

- Once MPRoam has fallen back to Reliable (nothing but HTTP worked) it does not return to MZRoam/streams before the next connect.
- An old client, or a server without bit 10, still loses the streams of a failed direct connection.
- Another Wi-Fi that gives the same private address is not seen as another network.
- While only the direct connection is left, the roam session is not renewed; that happens when the direct one ends too.
- `UDP blocked` was tested with packet filters, not yet on a network that really blocks it.
- Not tested: Android, a WireGuard client, a network that really changes under a running phone.

Deployed 2026-12-14 as `artifacts/server_20261214_direct.tgz` to la, ionos, oracle, oracle-de2 and mirai (`mozvpn` and
`mozvpn_socks`), rollback `<dir>.bak-20261214-direct`. h-tk was offline. All five were checked with the new client.

`MOZ_MPROAM_DIRECT=0` turns it off (tests). `MOZ_CLI_STUN` takes a comma-separated list or `@file`.

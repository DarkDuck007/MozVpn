# Power, CPU and recovery (2026-12-23)

Asked for: MozVPN emptied a phone's battery in one night, used 5-10% CPU on an older Linux machine whether it did anything or
not, stayed stuck after the computer had slept, and Reliable (also inside MPRoam) did not come back when UDP did.

State: built and tested here, client and server. Server deployed 2026-12-23 to la, ionos and oracle; mirai staged, oracle-de2 and h-tk were down. App not released. Works with the servers that are running now, but
the phone's battery only gets the full benefit from a server with capability bit 11 (see "Standby").

## Causes and changes

| Problem | Cause | Change |
| --- | --- | --- |
| CPU while idle | LiteNet and the relays woke up every 1-15 ms, on every thread; interfaces were scanned every second | They sleep until something is due (`NetManager.WaitForWork`); scans only when the kernel reports a change (`LinuxNetworkChanges`); `ConnectionActivity` slows maintenance after 5 s without program data |
| CPU during downloads | Every packet woke a thread-pool thread just to pass 1.4 KB to the local program | Written directly (`MozLiteNetReliableConnection.TryWriteNow`), queued only when the program is slow |
| Battery | A packet at least every 1-5 s: the radio never rests. The window was never told that it was hidden. "Use cellular beside Wi-Fi" kept the modem on | Standby (below); `OnStart`/`OnStop`; the metered network is let go in standby |
| Stuck after sleep | The new session needed a DNS lookup, which went into the dead tunnel; MZRoam and MPRoam could not renew a session at all | `HostResolver` remembers addresses; `MozManager.RenewRoamSessionAsync`; sleep is noticed with `RealTime` |
| UDP does not come back | "UDP is blocked" was remembered for the network without an end, and the test for it went through the tunnel | It expires (`UdpNetworkState`), and the test is bound to the interface |
| Memory | Log text of up to 512 KB copied for every line; an array for every packet received | Lines are shown together every 0.5 s; rented buffers |

## Standby

The screen is off (`StandbyWatcher`, Android) and there was little traffic for 20 s. Then:

- the server is asked to ping every 180 s when stream connections carry the session, every 25 s over UDP (a NAT forgets UDP
  sooner), and to be patient; the phone only answers, and pings its stream connections at the same moment;
- MPRoam keeps one stream connection for each direction, no UDP, no rotation; open streams of the direct UDP connection move into
  the roam session without a reset;
- everything that arrives is delivered at once. More than 64 KB/s ends standby, and so does the screen;
- the first data after 10 s of silence is followed by a ping on every connection. Without an answer after 2.5 s a second
  connection is opened beside it. When a connection has died the ping interval is halved for this network (at least 25 s);
- every 15 min an inexact alarm checks the connection if nothing was heard for 4 min.

## Results

Bench: private network namespaces, 40 ms each way. Released = v1.4 / the server that is running now.

Phone in standby (radio wake-ups are what counts: each one costs about 10 s of radio power):

| | Released | New client + new server | New client + old server |
| --- | --- | --- | --- |
| MPRoam | never a 2 s pause | 39/h, half of them the three notifications | about 720/h (its 5 s ping) |
| Reliable | 800-950/h | 167/h, of them 144 the server's ping every 25 s | not measured |
| Notifications | 41-42 ms | 41-44 ms | |

Measured over 560 s with three notifications. A request in standby takes as long as one with the screen on (0.25 s). The client
pings only when the server's pings stop (`NetManager.PingOnlyWhenNotPinged`); its own timer had cost one more wake-up per 70 s.

Android emulator (API 34, forced deep Doze, screen off): nothing sent on its own account in 40 s windows, pushes through the VPN
arrived, requests after waking took as long as before. All connections forgotten by a NAT without a word: found and replaced
4 s after the next data (12 s before the last change), also with the screen off.

Linux desktop app, connected over MPRoam, native builds:

| | v1.4 | New |
| --- | --- | --- |
| Window visible | 50 ms/s, 1976 wake-ups/s | 4 ms/s, 34 wake-ups/s |
| Minimised | 51 ms/s, 1948 wake-ups/s | 5 ms/s, 32 wake-ups/s |

Under load (100 Mbit/s): throughput and latency unchanged; CPU for a download, client: Reliable about 60 -> 17 ms per MB. At
2 Gbit/s, 5 ms: same throughput, half the client CPU. Allocations per MB downloaded: Reliable 1.26 -> 0.29 MB, MPRoam 1.77 -> 0.98.
Content of 3.5 GB in 1388 parallel transfers (slow readers, aborts, 1% loss) compared byte by byte: no error.

Recovery, network namespaces (released -> new): session lost, Reliable 34.2 -> 4.8 s, with the tunnel never -> 6.4 s; MPRoam with
the tunnel never -> 0.4 s; MZRoam never -> 0.3 s. UDP blocked for 80 s: Reliable 22.6 -> 5.5 s, with the tunnel never -> 0.6 s.

Real suspend to RAM in a VM (qemu, kernel 7.3.9, S3 with `rtcwake`), tunnel on, a download open while it falls asleep, the
network back 4 s after waking. Time from then until a request through the tunnel works:

| | v1.4 | New (two runs) |
| --- | --- | --- |
| Reliable, asleep 12-13 s | 0.2 s | 0.2 s, 0.2 s |
| Reliable, asleep 75 s | stuck (45 s watched, and still after another sleep) | 1.3 s, 0.6 s |
| MPRoam, asleep 12-13 s | 0.2 s | 0.4 s, 0.4 s |
| MPRoam, asleep 75 s | stuck (45 s watched, and still after another sleep) | 0.4 s, 1.3 s |

So only a sleep that outlives the server's session is the problem in v1.4; it came back from the short one. v1.4: one run each.

Scripts: [bench/](bench/), the suspend VM in [bench/suspend-vm/](bench/suspend-vm/). They expect the published client and server
beside them (`cli*`, `server*`) and need no root.

## Limits and open points

- The battery itself was not measured: no phone was attached. The numbers are packets and wake-ups.
- The arm64 release build compiles, but has not run on any device. The emulator ran the x64 debug build of the same code.
- Not tested: suspend on Windows; a phone's real mobile network (its NAT may forget sooner than 180 s; the interval then adapts).
- Reliable alone wakes the radio every 25 s. MPRoam is the better choice for a phone's battery.
- The server's own SOCKS hop has the same pattern the client had (a thread-pool thread for each small write; uploads cost the
  server about 50 ms per MB). Worth a look on the small servers.
- A program that closes its sending side before the answer arrives gets no answer through Moz (also in all older versions).

# MPRoam: ideas to keep for later

Not part of the first milestones, but the code should not make them hard. Each item says what the current
code already does to keep the door open.

## 1. Many front-end IPs and domains for WebSocket routes (Cloudflare fan-out)

Each WebSocket connection can go to a different Cloudflare edge IP, under the same domain or different
domains, all reaching the same WebSocket server. A blocked or throttled edge IP then only costs one
connection, and per-IP throttling is spread out.

Requirements this places on the client:

- The address that is dialled, the TLS SNI and the HTTP `Host` header are three independent settings.
  An endpoint can be "dial 104.16.x.y:80, send `Host: a.example.com`" or "dial 172.64.x.y:443, SNI
  `b.example.net`, `Host: b.example.net`".
- One route set holds many endpoints; connections are spread across them, and an endpoint that keeps
  failing is backed off on its own without affecting the others.
- Later: pick edge IPs from a scanned list (there is a `CFScan` project in this repository) and rotate them.

Already in place: `MPRoamEndpoint` has separate `ConnectHost`, `Port`, `HostHeader`, `Sni` and `Path`, and the
client writes its own HTTP upgrade request (no `ClientWebSocket`), so any combination can be sent.

## 2. Prefer plain HTTP over HTTPS

HTTPS costs ~2 extra points of overhead when each packet is its own TLS record (see [OVERHEAD.md](OVERHEAD.md)),
plus CPU on both ends. LiteNet traffic is not encrypted by Moz, so plain `ws://` exposes the payload framing to
the path; that is accepted for most deployments. Keep both: `ws://` is the default, `wss://` is available, and
writers coalesce several frames per write so that WSS does not pay one TLS record per packet.

## 3. Half-duplex virtual connections (separate upload and download HTTP requests)

A "virtual connection" made of two HTTP requests: one long download (server streams a response body) and one
long upload (client streams a request body, or a series of POSTs), possibly to different domains or edge IPs.
Each looks like an ordinary download or upload to the path, and works where WebSocket upgrades are blocked or
where a CDN buffers one direction.

Design notes:

- Both halves carry the same session binding (the Hello). The server pairs them by a per-virtual-connection
  ID carried in the Hello or in the URL.
- Responses must not be buffered by the CDN: chunked transfer encoding, no `Content-Length`, padding at the
  start if the CDN waits for a first chunk.
- Uploads through CDNs are often buffered until the request completes; the upload half may need to be a
  series of short POST requests instead of one streamed body.

Already in place: the client channel has separate read and write sides (`IStreamRouteChannel`), and the pool
schedules "a place to write" and "a place frames arrive from" without assuming they are the same socket.

## 4. Rotating server-side TCP ports

Like MZRoam's UDP windows: the server listens on seed-derived TCP ports per time bucket, and route
connections move between them. MPRoam's connection rotation (open a replacement, drain the old one) is the
client half of this; the server half is a listener window like `MZRoamServerService.ReconcileWindow`.

## 5. MTU-aligned chunking of proxied streams

Today a proxied socket is read in 4094-byte chunks, each becoming one 4096-byte Moz message that LiteNet
splits into 3 fragments (1432 + 1432 + 1262 bytes). Reading into a larger buffer and cutting it into messages of
`peer.GetMaxSinglePacketSize(ReliableOrdered) - 2` bytes, each with its own connection ID, means:

- every packet is full-size and there are no fragment headers: ~4% fewer packets and ~0.4% fewer bytes;
- no fragment reassembly on the receiver (less CPU);
- fewer read syscalls with the larger buffer.

It is wire compatible (the receiver does not care how big a message is), so the server alone improves every
existing client's downloads. Query the size per send: LiteNet raises the MTU during the first seconds.
Do **not** raise the LiteNet MTU above the UDP path MTU instead (see OVERHEAD.md).

## 6. Congestion control aware of route changes

- Reset the congestion model and RACK state when the session moves between route classes (UDP and TCP
  paths have different RTTs and capacities), as QUIC does on connection migration.
- RACK's reorder window is min(minRTT, sRTT)/4. Aggregating routes with different delays under one LiteNet
  peer needs a per-route reorder allowance, or aggregation limited to routes of the same class.
- Raise the minimum retransmission timeout while traffic runs on a TCP route: a TCP route never loses
  packets, it only delays them, so a timer resend is almost always a duplicate.

## 7. Suppressing LiteNet resends on reliable routes

LiteNet's channel and sequence number are in its plaintext 4-byte header. The relay can drop a timer
resend of a packet that a live, progressing TCP connection already accepted. Only while that connection
is making progress: if it dies, the resend is the only copy.

## 8. Several interfaces

Bind route connections and UDP sockets to different interfaces (`SO_BINDTODEVICE` on Linux, local address
binding elsewhere), one path per interface, as FORCESPEED does. Android exposes per-network sockets
(`Network.bindSocket`).

## 9. Authenticating route attachment

A stream route attaches to a session by presenting the session's MZRoam Hello (HMAC with the seed, bucket
within the skew window). That is the same trust level MZRoam's UDP data packets have today (masked session
ID only), but a captured Hello can be replayed within the skew window to attach an extra route. A later
version should bind attachment to the connection key the server returned (HMAC over a server challenge).

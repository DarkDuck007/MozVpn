# Traffic through the SOCKS port, and what programs notice. argv: seconds, drop time, return time (relative to start)
import asyncio,sys,time,struct,os
V=os.environ.get('V')
T,A,R=map(float,sys.argv[1:4]); t0=time.time(); now=lambda:time.time()-t0
async def dial(kind,ph=None):
    r,w=await asyncio.open_connection('127.0.0.1',26075)
    w.write(b'\5\1\0'); await r.readexactly(2); ph is None or ph.append(now()); w.write(b'\5\1\0\1'+bytes([127,0,0,1])+struct.pack('>H',8001))
    a=await r.readexactly(4); await r.readexactly({1:6,4:18}.get(a[3]) or (await r.readexactly(1))[0]+2)
    ph is None or ph.append(now())
    if a[1]: raise OSError('socks %d'%a[1])
    w.write(kind); return r,w
gaps={'echo':[], 'down':[]}; resets={'echo':[], 'down':[]}; new=[]; fails=[]; rtt=[]
async def stream(kind,i):
    await asyncio.sleep(i*.05)
    while now()<T:
        try:
            r,w=await dial(b'E' if kind=='echo' else b'D'); last=now()
            while now()<T:
                if kind=='echo': s=now(); w.write(b'ping'); await r.readexactly(4); rtt.append((s,now()-s)); await asyncio.sleep(.05)
                elif not await r.read(65536): raise OSError('eof')
                n=now()
                if n-last>.4: gaps[kind].append((last,n-last))
                last=n
            w.close()
        except (OSError,asyncio.IncompleteReadError) as e:
            resets[kind].append(now()); gaps[kind].append((last,now()-last)); await asyncio.sleep(.05)
async def one():
    s=now(); ph_=[]
    try:
        r,w=await dial(b'E',ph_); w.write(b'x'); await asyncio.wait_for(r.readexactly(1),15); w.close(); V and now()-s>1 and print(f'    new at {s-A:.1f}: greeting {ph_[0]-s:.1f}, connect {ph_[1]-ph_[0]:.1f}, data {now()-ph_[1]:.1f}'); new.append((s,now()-s))
    except (OSError,asyncio.IncompleteReadError,asyncio.TimeoutError) as e: fails.append((s,now()-s))
async def main():
    ts=[asyncio.create_task(stream('echo',i)) for i in range(8)]+[asyncio.create_task(stream('down',i)) for i in range(6)]
    while now()<T: ts.append(asyncio.create_task(one())); await asyncio.sleep(.1)
    await asyncio.wait(ts,timeout=16)
    med=lambda l: sorted(l)[len(l)//2]*1000 if l else 0
    ph=lambda t:'before' if t<A else 'down' if t<R else 'after'
    for k in gaps:
        for p in ('before','down','after'):
            g=[x for x in gaps[k] if ph(x[0]+x[1])==p]; q=[x for x in resets[k] if ph(x)==p]
            if g or q: print(f"  {k}: {p}: {len(q)} reset(s)"+(f" from {min(q)-(A if p=='down' else R):.1f} s to {max(q)-(A if p=='down' else R):.1f} s after" if q and p!='before' else '')+f", {len(g)} gap(s), longest {max([x[1] for x in g] or [0]):.1f} s")
    print('  echo ms (median) '+', '.join(f"{p} {med([x[1] for x in rtt if ph(x[0])==p]):.0f}" for p in ('before','down','after')))
    for p in ('before','down','after'):
        n=[x for x in new if ph(x[0])==p]; f=[x for x in fails if ph(x[0])==p]; slow=[x for x in n if x[1]>1]
        print(f"  new connections {p}: {len(n)} ok, {len(f)} failed, {len(slow)} over 1 s, slowest {max([x[1] for x in n] or [0]):.1f} s, median {med([x[1] for x in n]):.0f} ms")
asyncio.run(main())

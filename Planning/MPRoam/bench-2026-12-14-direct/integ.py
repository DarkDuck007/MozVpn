# 8 streams echo a counter at ~2 MB/s each; every byte is compared. argv: seconds
import asyncio,sys,time,struct
T=float(sys.argv[1]); t0=time.time(); now=lambda:time.time()-t0
async def st(i):
    r,w=await asyncio.open_connection('127.0.0.1',26075)
    w.write(b'\5\1\0'); await r.readexactly(2); w.write(b'\5\1\0\1'+bytes([127,0,0,1])+struct.pack('>H',8001))
    a=await r.readexactly(4); await r.readexactly(6 if a[3]==1 else 18); w.write(b'E'); n=0; gap=0
    async def up():
        k=0
        while now()<T:
            w.write(b''.join(struct.pack('>IQ',i,j) for j in range(k,k+3400))); k+=3400; await w.drain(); await asyncio.sleep(.02)
        return k
    u=asyncio.create_task(up()); last=now()
    try:
        while True:
            if u.done() and n>=u.result(): return f'stream {i}: ok {n*12/1e6:.0f} MB, longest gap {gap:.1f} s'
            d=await asyncio.wait_for(r.readexactly(12*200),25)
            for j in range(200):
                if d[j*12:j*12+12]!=struct.pack('>IQ',i,n): return f'stream {i}: WRONG at {n}'
                n+=1
            gap=max(gap,now()-last); last=now()
    except Exception as e: return f'stream {i}: {e!r} at {n} after {now():.1f} s'
async def main(): print('\n'.join(await asyncio.gather(*[st(i) for i in range(8)])))
asyncio.run(main())

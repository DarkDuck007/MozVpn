# 127.0.0.1:8001. First byte: E = echo every byte; D = 1 MB/s for ever (20 KB each 20 ms)
import asyncio
async def h(r,w):
    try:
        k=await r.readexactly(1)
        if k==b'E':
            while (d:=await r.read(4096)): w.write(d); await w.drain()
        else:
            t=asyncio.get_running_loop().time()
            while True:
                w.write(b'x'*20000); await w.drain(); t+=.02
                await asyncio.sleep(max(0,t-asyncio.get_running_loop().time()))
    except (OSError,asyncio.IncompleteReadError): pass
    finally: w.close()
async def main():
    s=await asyncio.start_server(h,'127.0.0.1',8001); await s.serve_forever()
asyncio.run(main())

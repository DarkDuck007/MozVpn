import sys,time
t=time.time()
for l in sys.stdin: print(f"{time.time()-t:7.2f} {l}",end='',flush=True)

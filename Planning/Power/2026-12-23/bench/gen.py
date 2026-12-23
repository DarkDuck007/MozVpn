# HTTP on :8000 of the server namespace. GET = endless zeros; POST = read and discard.
import socketserver,http.server
class H(http.server.BaseHTTPRequestHandler):
    def do_GET(s):
        if s.path=='/hi': s.send_response(200); s.send_header('Content-Length','2'); s.end_headers(); s.wfile.write(b'hi'); return
        s.send_response(200); s.end_headers(); b=b'\0'*65536
        try:
            while True: s.wfile.write(b)
        except OSError: pass
    def do_POST(s):
        n=int(s.headers.get('Content-Length',0))
        while n>0:
            d=s.rfile.read(min(n,65536))
            if not d: break
            n-=len(d)
        
        try: s.send_response(200); s.end_headers(); s.wfile.write(b'ok')
        except OSError: pass
    def log_message(s,*a): pass
class T(socketserver.ThreadingMixIn,http.server.HTTPServer): daemon_threads=True
import sys
T((sys.argv[1] if len(sys.argv)>1 else '127.0.0.1',8000),H).serve_forever()

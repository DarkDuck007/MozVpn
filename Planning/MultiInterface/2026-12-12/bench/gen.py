# HTTP on :8000 of the server namespace. GET = endless zeros; POST = read and discard.
import socketserver,http.server
class H(http.server.BaseHTTPRequestHandler):
    def do_GET(s):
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
        s.send_response(200); s.end_headers(); s.wfile.write(b'ok')
    def log_message(s,*a): pass
class T(socketserver.ThreadingMixIn,http.server.HTTPServer): daemon_threads=True
T(('127.0.0.1',8000),H).serve_forever()

# SPDX-License-Identifier: BUSL-1.1
# Runs samples/helios-cache/helios-cache.js in a headless Chrome of its own (a temporary profile, never anyone's own browser) against a tiny local web server of its own
# (port 5393 by default, never Helios), and checks what the unit tests can only read as text: the boot list is not asked for when the page says the build has none, the
# "starting" progress and "started" messages reach the page that frames the app, and with little room left (a faked browser estimate) reads still give the right bytes, nothing
# is kept and the page is told once. Needs Python 3 with websocket-client (pip install websocket-client) and Chrome.
#   python scripts/check-helper.py [--port 5393] [--chrome "<path to chrome.exe>"]
import argparse, json, os, shutil, subprocess, sys, threading, time, urllib.parse, urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import websocket

ap = argparse.ArgumentParser()
ap.add_argument('--port', type=int, default=5393)
ap.add_argument('--debug-port', type=int, default=9347)
ap.add_argument('--chrome', default=r'C:\Program Files (x86)\Google\Chrome\Application\chrome.exe')
a = ap.parse_args()
ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')
HELPER = open(os.path.join(ROOT, 'samples', 'helios-cache', 'helios-cache.js'), 'rb').read()
OUT = os.path.join(os.environ.get('TEMP', '.'), 'helper-check')
shutil.rmtree(OUT, ignore_errors=True); os.makedirs(OUT)
SIZE = 6 * 1024 * 1024 + 12345
DATA = bytes(((i * 7) + (i >> 8)) % 251 for i in range(SIZE))      # byte k is ((k*7)+(k>>8)) % 251
hits = {'boot': 0}

def page(head='', body=''):
    return ('<!doctype html><html><head><meta charset="utf-8">' + head + '</head><body>' + body + '</body></html>').encode()

class H(BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'
    def log_message(self, *args): pass
    def send(self, code, body=b'', ctype='text/html', extra=None):
        self.send_response(code); self.send_header('Content-Type', ctype); self.send_header('Content-Length', str(len(body)))
        self.send_header('Cross-Origin-Opener-Policy', 'same-origin'); self.send_header('Cross-Origin-Embedder-Policy', 'require-corp'); self.send_header('Cross-Origin-Resource-Policy', 'same-origin')
        for k, v in (extra or {}).items(): self.send_header(k, v)
        self.end_headers()
        if self.command != 'HEAD': self.wfile.write(body)
    def do_GET(self):
        u = urllib.parse.urlparse(self.path); q = urllib.parse.parse_qs(u.query); p = u.path
        if p == '/parent.html':   # stands in for the Launch page: frames the app and writes down what the helper tells it
            return self.send(200, page(body='<script>window.__msgs=[];addEventListener("message",e=>{if(e.data&&e.data.helios===1)window.__msgs.push(e.data)});</script><iframe id=f src="/app/index.html?%s" width=300 height=100></iframe>' % u.query))
        if p == '/app/index.html':
            pre = ''
            if 'noboot' in q: pre += '<script>self.__heliosNoBoot=1</script>'
            if 'lowroom' in q: pre += '<script>navigator.storage.estimate=async()=>({usage:900e6,quota:1000e6})</script>'
            return self.send(200, page(pre))
        if p == '/app/helios-cache.js': return self.send(200, HELPER, 'text/javascript')
        if p == '/app/boot.json': hits['boot'] += 1; return self.send(404)
        if p == '/app/big.bin':
            if 'helios-block' in q: return self.send(400)                   # a host without block answers: the helper uses ranges
            rng = self.headers.get('Range')
            if rng:
                x, y = rng.replace('bytes=', '').split('-'); x = int(x); y = min(int(y or SIZE - 1), SIZE - 1)
                return self.send(206, DATA[x:y + 1], 'application/octet-stream', {'ETag': '"big-1"', 'Content-Range': 'bytes %d-%d/%d' % (x, y, SIZE), 'Accept-Ranges': 'bytes'})
            return self.send(200, DATA, 'application/octet-stream', {'ETag': '"big-1"', 'Accept-Ranges': 'bytes'})
        self.send(404)

class Server(ThreadingHTTPServer):
    request_queue_size = 256
    def handle_error(self, request, client_address): pass     # a browser dropping a connection it no longer needs is not an error here

srv = Server(('127.0.0.1', a.port), H); threading.Thread(target=srv.serve_forever, daemon=True).start()
BASE = f'http://127.0.0.1:{a.port}'
chrome = subprocess.Popen([a.chrome, '--headless=new', f'--remote-debugging-port={a.debug_port}', '--user-data-dir=' + os.path.join(OUT, 'profile'),
                           '--no-first-run', '--no-default-browser-check', 'about:blank'], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
ws = None
for _ in range(60):
    time.sleep(0.5)
    try: ws = websocket.create_connection(json.load(urllib.request.urlopen(urllib.request.Request(f'http://127.0.0.1:{a.debug_port}/json/new?about:blank', method='PUT')))['webSocketDebuggerUrl']); break
    except Exception: pass
if not ws: print('Chrome did not open its debugging port'); chrome.kill(); sys.exit(1)
_id = [0]
def cdp(method, params=None):
    _id[0] += 1; me = _id[0]; ws.send(json.dumps({'id': me, 'method': method, 'params': params or {}}))
    while True:
        m = json.loads(ws.recv())
        if m.get('id') == me:
            if 'error' in m: raise RuntimeError(m['error'])
            return m['result']
def ev(expr):
    ws.settimeout(60)
    r = cdp('Runtime.evaluate', {'expression': expr, 'awaitPromise': True, 'returnByValue': True})
    if 'exceptionDetails' in r: raise RuntimeError(r['exceptionDetails'].get('exception', {}).get('description', r['exceptionDetails']))
    return r['result'].get('value')
def nav(url): cdp('Page.enable'); cdp('Page.navigate', {'url': url}); time.sleep(1.5)
def inframe(js):   # runs in the app's page, which is a frame of the parent page (same origin)
    res = ev('(async()=>{const w=document.getElementById("f").contentWindow;return await w.eval(%s)})()' % json.dumps('(async()=>{try{' + js + '}catch(e){return {__error:String(e&&e.stack||e)}}})()'))
    if isinstance(res, dict) and '__error' in res: raise RuntimeError('page error: ' + res['__error'][:600])
    return res

ok = True
def check(name, cond, detail=''):
    global ok; ok &= bool(cond); print(('PASS ' if cond else 'FAIL ') + name + ('  ' + str(detail) if detail != '' else ''))

LET_GO = "const ch=new BroadcastChannel('helios-cache-release'); ch.postMessage('release'); await new Promise(r=>setTimeout(r,500)); ch.close(); "   # what the Launch page's Clear asks of the worker
def wipe():
    nav(BASE + '/parent.html?x=wipe')
    inframe(LET_GO + 'localStorage.clear(); try{const r=await navigator.storage.getDirectory(); await r.removeEntry("helios-cache",{recursive:true});}catch(e){}; for(const k of await caches.keys()) await caches.delete(k); return 1')
KEPT = '''let kept=0; try{const d=await (await navigator.storage.getDirectory()).getDirectoryHandle("helios-cache"); for await (const [n,h] of d.entries()){ if(h.kind==="file"){ kept += (await h.getFile()).size } }}catch(e){}'''
BYTES = 'let bad=0; for(let i=0;i<out.length;i++){const k=100000+i; if(out[i]!==(((k*7)+(k>>8))%251)) bad++}'

# 1. boot.json: asked for without the flag, not asked for with it
wipe(); hits['boot'] = 0
nav(BASE + '/parent.html?a=1'); inframe('const HC=(await import("/app/helios-cache.js")).HeliosCache; window.c=new HC({blockSize:65536}); await new Promise(r=>setTimeout(r,800)); return 1')
check('boot.json is asked for when the page does not say there is none', hits['boot'] == 1, hits['boot'])
hits['boot'] = 0
nav(BASE + '/parent.html?noboot=1'); inframe('const HC=(await import("/app/helios-cache.js")).HeliosCache; window.c=new HC({blockSize:65536}); await new Promise(r=>setTimeout(r,800)); return 1')
check('boot.json is NOT asked for when the page says the build has none', hits['boot'] == 0, hits['boot'])

# 2. right bytes, a saved start-up list, then progress and "started" on the next launch
wipe(); nav(BASE + '/parent.html?b=1')
r = inframe('const HC=(await import("/app/helios-cache.js")).HeliosCache; const c=new HC({blockSize:65536, bootSeconds:600}); window.c=c; const out=await c.read("big.bin",100000,300000); ' + BYTES
            + ' await c.read("big.bin",2000000,500000); await c.booted(); return {bad, list: localStorage.getItem("helios-boot")!==null}')
check('reads are the right bytes and the start-up list is saved', r['bad'] == 0 and r['list'], r)
inframe(LET_GO + 'const r=await navigator.storage.getDirectory(); await r.removeEntry("helios-cache",{recursive:true}); return 1')   # forget what was kept; the saved list stays
nav(BASE + '/parent.html?b=2')
inframe('const HC=(await import("/app/helios-cache.js")).HeliosCache; window.c=new HC({blockSize:65536, bootSeconds:600}); await new Promise(r=>setTimeout(r,3000)); return 1')
msgs = ev('window.__msgs'); starts = [m for m in msgs if m['type'] == 'starting']; ends = [m for m in msgs if m['type'] == 'started']
check('"starting" progress arrives from nothing to everything', len(starts) >= 2 and starts[0]['done'] == 0 and starts[-1]['done'] == starts[-1]['total'] and all(x['done'] <= y['done'] for x, y in zip(starts, starts[1:])),
      [(m['done'], m['total'], m['bytes'], m['totalBytes']) for m in starts][:6])
check('"started" arrives once fetching ahead is over', len(ends) == 1)

# 3. with little room (the browser's estimate faked): right bytes, nothing kept, the page told once; with room, blocks are kept
wipe(); nav(BASE + '/parent.html?lowroom=1')
r = inframe('const HC=(await import("/app/helios-cache.js")).HeliosCache; const c=new HC({blockSize:65536, boot:false}); const out=await c.read("big.bin",100000,300000); ' + BYTES
            + ' await c.read("big.bin",100000,300000); ' + KEPT + ' let cached=0; for(const k of await caches.keys()){ cached += (await (await caches.open(k)).keys()).length } return {bad, kept, cached}')
check('with little room: right bytes, and nothing kept', r['bad'] == 0 and r['cached'] == 0 and r['kept'] < 65536, r)
low = [m for m in ev('window.__msgs') if m['type'] == 'low-room']
check('with little room: the page is told once, with what is left', len(low) == 1 and 0 < low[0]['room'] < 256 * 1024 * 1024, low)
nav(BASE + '/parent.html?plenty=1')
r = inframe('const HC=(await import("/app/helios-cache.js")).HeliosCache; const c=new HC({blockSize:65536, boot:false}); await c.read("big.bin",100000,300000); ' + KEPT + ' return {kept}')
check('with room: blocks are kept', r['kept'] >= 65536 * 4, r)

print('ALL PASS' if ok else 'SOME FAILED')
chrome.kill(); srv.shutdown(); sys.exit(0 if ok else 1)

# SPDX-License-Identifier: BUSL-1.1
# Checks the Launch page's "getting ready" progress and low-room warning in a headless Chrome of its own (a temporary profile) against a throwaway Helios made by
# scripts/throwaway-host.ps1 (never the real one): it signs in with the throwaway's generated credentials, opens Helios Check on the Launch page and sends the messages the
# helper (samples/helios-cache/helios-cache.js) sends, from inside the app's frame, then reads the bar and the Status tab. Needs Python 3 with websocket-client and Chrome.
#   pwsh scripts/throwaway-host.ps1 -Name progress            (build first; it prints the process id to stop it by)
#   python scripts/check-launch-progress.py data/throwaway/progress [--base http://localhost:5391]
import argparse, json, os, shutil, subprocess, sys, threading, time, urllib.request
import websocket

ap = argparse.ArgumentParser()
ap.add_argument('host_dir')
ap.add_argument('--base', default='http://localhost:5391')
ap.add_argument('--debug-port', type=int, default=9348)
ap.add_argument('--chrome', default=r'C:\Program Files (x86)\Google\Chrome\Application\chrome.exe')
a = ap.parse_args()
BASE = a.base
creds = dict(l.split(':', 1) for l in open(os.path.join(a.host_dir, 'sign-in.txt')).read().splitlines() if ':' in l)
USER, PASSWORD = creds['user name'].strip(), creds['password'].strip()
OUT = os.path.join(os.environ.get('TEMP', '.'), 'launch-check'); shutil.rmtree(OUT, ignore_errors=True); os.makedirs(OUT)
chrome = subprocess.Popen([a.chrome, '--headless=new', f'--remote-debugging-port={a.debug_port}', '--user-data-dir=' + os.path.join(OUT, 'profile'),
                           '--no-first-run', '--no-default-browser-check', '--window-size=1400,1000', 'about:blank'], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
ws_url = None
for _ in range(60):
    time.sleep(0.5)
    try: ws_url = json.load(urllib.request.urlopen(urllib.request.Request(f'http://127.0.0.1:{a.debug_port}/json/new?about:blank', method='PUT')))['webSocketDebuggerUrl']; break
    except Exception: pass
if not ws_url: print('Chrome did not open its debugging port'); chrome.kill(); sys.exit(1)
ws = websocket.create_connection(ws_url, max_size=None, suppress_origin=True)
lock, cond = threading.Lock(), threading.Condition()
SESSIONS = set(); replies, events, nid = {}, [], [0]   # frames Chrome keeps in a process of their own (the app's frame) are attached as sessions
def reader():
    while True:
        try: m = json.loads(ws.recv())
        except Exception: return
        with cond:
            if 'id' in m: replies[m['id']] = m
            else: events.append(m)
            cond.notify_all()
        if m.get('method') == 'Target.attachedToTarget': SESSIONS.add(m['params']['sessionId'])
        if m.get('method') == 'Target.detachedFromTarget': SESSIONS.discard(m['params'].get('sessionId'))
threading.Thread(target=reader, daemon=True).start()
def send(method, params=None, timeout=30, session=None):
    with lock: nid[0] += 1; i = nid[0]
    msg = {'id': i, 'method': method, 'params': params or {}}
    if session: msg['sessionId'] = session
    ws.send(json.dumps(msg)); end = time.time() + timeout
    with cond:
        while i not in replies:
            if end - time.time() <= 0: raise TimeoutError(method)
            cond.wait(end - time.time())
        r = replies.pop(i)
    if 'error' in r: raise RuntimeError(r['error'])
    return r.get('result', {})
def js(expr, session=None):
    r = send('Runtime.evaluate', {'expression': expr, 'awaitPromise': True, 'returnByValue': True}, 30, session)
    return 'JS ERROR ' + str(r['exceptionDetails'].get('exception', {}).get('description')) if 'exceptionDetails' in r else r['result'].get('value')
def wait_load(t=20):
    end = time.time() + t
    while time.time() < end:
        with cond:
            if any(e.get('method') == 'Page.loadEventFired' for e in events): events.clear(); time.sleep(0.8); return
            cond.wait(0.3)
def nav(path):
    with cond: events.clear()
    send('Page.navigate', {'url': BASE + path}); wait_load()

for m in ('Page.enable', 'Runtime.enable'): send(m)
send('Target.setAutoAttach', {'autoAttach': True, 'waitForDebuggerOnStart': False, 'flatten': True})
nav('/Login')
with cond: events.clear()
js(f"document.getElementById('Input_UserName').value={json.dumps(USER)}; document.getElementById('Input_Password').value={json.dumps(PASSWORD)}; document.querySelector('form').submit();"); wait_load()
nav('/Player?appId=1')
with cond: events.clear()
js("(document.querySelector('#main a.hit, main a.hit') || document.querySelector('form.hit button')).click()"); wait_load()
time.sleep(6)
app = None
for sid in list(SESSIONS):
    try: href = send('Runtime.evaluate', {'expression': 'location.href', 'returnByValue': True}, 5, sid)['result'].get('value', '')
    except Exception: continue
    if '/t/' in href: app = sid; break
if not app: print('the app frame was not found'); chrome.kill(); sys.exit(1)

ok = True
def check(name, cond_, detail=''):
    global ok; ok &= bool(cond_); print(('PASS ' if cond_ else 'FAIL ') + name + ('  ' + str(detail)[:240] if detail != '' else ''))
def say(msg, wait=0.4):   # from inside the app's frame, as the helper does; the Status tab is redrawn once a second, so rows are read after 1.3 s
    send('Runtime.evaluate', {'expression': 'parent.postMessage(%s,"*")' % json.dumps(dict(helios=1, **msg)), 'returnByValue': True}, 30, app); time.sleep(wait)
def bar(): return js("document.getElementById('dock-text').textContent") or ''
def status(): return js("[...document.querySelectorAll('#status-rows tr')].map(r=>r.textContent.trim()).join(' | ')") or ''
MB = 1048576

say({'type': 'starting', 'done': 1, 'total': 4, 'bytes': 100 * MB, 'totalBytes': 400 * MB})
check('progress shows in the bar', 'getting ready 25% (100 MB of 400 MB)' in bar(), bar())
for bad in ({'done': 5, 'total': 4, 'bytes': 1, 'totalBytes': 2}, {'done': 1, 'total': 0, 'bytes': 1, 'totalBytes': 2}, {'done': 1, 'total': 4, 'bytes': 9, 'totalBytes': 2}, {'done': -1, 'total': 4, 'bytes': 1, 'totalBytes': 2},
            {'done': 1, 'total': 4, 'bytes': 1, 'totalBytes': 1e15}, {'done': 'x', 'total': 4, 'bytes': 1, 'totalBytes': 2}):
    say(dict(type='starting', **bad))
check('nonsense numbers are ignored (the last good progress stays)', 'getting ready 25%' in bar(), bar())
say({'type': 'starting', 'done': 4, 'total': 4, 'bytes': 400 * MB, 'totalBytes': 400 * MB})
check('progress at the end goes away', 'getting ready' not in bar(), bar())
say({'type': 'starting', 'done': 2, 'total': 4, 'bytes': 200 * MB, 'totalBytes': 400 * MB}); say({'type': 'started'})
check('"started" clears it', 'getting ready' not in bar(), bar())

js("document.getElementById('dock-toggle').click()"); js("document.getElementById('tab-btn-status').click()")
say({'type': 'storage', 'usage': 900 * 1000000, 'quota': 1000 * 1000000, 'persisted': False, 'kept': 0}, 1.3)
s = status()
check("low room (100 MB left by the browser's estimate) is said in the Status tab", 'Room left on this device' in s and 'About 95 MB left' in s, s[s.find('Browser storage'):][:420])
say({'type': 'storage', 'usage': 100 * 1000000, 'quota': 50000 * 1000000, 'persisted': False, 'kept': 0}, 1.3)
s = status()
check('plenty of room says nothing', 'Room left on this device' not in s, s[s.find('Browser storage'):][:420])
say({'type': 'low-room', 'room': 40 * 1000000}, 1.3)
check("the helper's low-room message adds that it stopped keeping downloads", 'Room left on this device' in status() and 'stopped keeping downloads' in status(), status()[-300:])
print('ALL PASS' if ok else 'SOME FAILED')
chrome.kill(); sys.exit(0 if ok else 1)

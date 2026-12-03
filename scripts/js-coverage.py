# SPDX-License-Identifier: BUSL-1.1
# JavaScript coverage of Helios's own page scripts (src/Helios.Host/wwwroot/js), measured in a headless Chrome of its own (a temporary profile, never
# anyone's own browser) against a throwaway Helios made by scripts/throwaway-host.ps1. Signs in with the throwaway's generated credentials (read from its file, never printed), walks every page that
# carries a script and uses it the way a person would, takes Chrome's precise (block) coverage before each page change, and reports per file.
#   python scripts/js-coverage.py <throwaway dir> <out dir> [--base http://localhost:5391] [--big "<folder of a bundle whose check takes over 2 s>"]
# Needs Python 3 with websocket-client (pip install websocket-client) and Chrome. What it does not reach (failure branches) is listed at the end.
import json, os, re, shutil, subprocess, sys, threading, time, urllib.request
import websocket

import argparse
ap = argparse.ArgumentParser()
ap.add_argument('host_dir'); ap.add_argument('out')
ap.add_argument('--base', default='http://localhost:5391')
ap.add_argument('--big', default=None)
ap.add_argument('--chrome', default=r'C:\Program Files (x86)\Google\Chrome\Application\chrome.exe')
ap.add_argument('--port', type=int, default=9335)
a = ap.parse_args()
HOST_DIR, OUT, BASE = a.host_dir, a.out, a.base
JS_DIR = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'src', 'Helios.Host', 'wwwroot', 'js')
creds = dict(l.split(':', 1) for l in open(os.path.join(HOST_DIR, 'sign-in.txt')).read().splitlines() if ':' in l)
USER, PASSWORD = creds['user name'].strip(), creds['password'].strip()
os.makedirs(OUT, exist_ok=True)
PROFILE = os.path.join(OUT, 'chrome-profile')
shutil.rmtree(PROFILE, ignore_errors=True)
PORT = a.port
chrome = subprocess.Popen([a.chrome, '--headless=new', f'--remote-debugging-port={PORT}',
                           f'--user-data-dir={PROFILE}', '--no-first-run', '--no-default-browser-check', '--window-size=1400,1000', 'about:blank'],
                          stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

ws_url = None
for _ in range(60):
    time.sleep(0.5)
    try:
        req = urllib.request.Request(f'http://127.0.0.1:{PORT}/json/new?about:blank', method='PUT')
        ws_url = json.load(urllib.request.urlopen(req))['webSocketDebuggerUrl']; break
    except Exception:
        pass
if not ws_url:
    print('Chrome did not open its debugging port'); chrome.kill(); sys.exit(1)

ws = websocket.create_connection(ws_url, max_size=None, suppress_origin=True)
lock, cond = threading.Lock(), threading.Condition()
SESSIONS = set()   # frames on other addresses (the app frame, the storage page), attached so a test can run code inside them
replies, events, next_id = {}, [], [0]

def reader():
    while True:
        try: msg = json.loads(ws.recv())
        except Exception: return
        with cond:
            if 'id' in msg: replies[msg['id']] = msg
            else: events.append(msg)
            cond.notify_all()
        if msg.get('method') == 'Target.attachedToTarget': SESSIONS.add(msg['params']['sessionId'])
        if msg.get('method') == 'Target.detachedFromTarget': SESSIONS.discard(msg['params'].get('sessionId'))
        if msg.get('method') == 'Page.javascriptDialogOpening':   # a confirm() from data-confirm: answer Cancel, so nothing is submitted
            threading.Thread(target=lambda: send('Page.handleJavaScriptDialog', {'accept': False}), daemon=True).start()
threading.Thread(target=reader, daemon=True).start()

def send(method, params=None, timeout=30, session=None):
    with lock:
        next_id[0] += 1; i = next_id[0]
    msg = {'id': i, 'method': method, 'params': params or {}}
    if session: msg['sessionId'] = session
    ws.send(json.dumps(msg))
    end = time.time() + timeout
    with cond:
        while i not in replies:
            left = end - time.time()
            if left <= 0: raise TimeoutError(method)
            cond.wait(left)
        r = replies.pop(i)
    if 'error' in r: raise RuntimeError(f"{method}: {r['error']}")
    return r.get('result', {})

def js(expr, timeout=20):
    r = send('Runtime.evaluate', {'expression': expr, 'awaitPromise': True, 'returnByValue': True, 'userGesture': True}, timeout)
    if 'exceptionDetails' in r: return 'JS ERROR: ' + json.dumps(r['exceptionDetails'].get('exception', {}).get('description', r['exceptionDetails'].get('text')))[:300]
    return r.get('result', {}).get('value')

COV = {}   # url -> {offset: covered?} merged over snapshots

def snapshot():
    r = send('Profiler.takePreciseCoverage')
    for s in r['result']:
        url = s['url'].split('?')[0]
        if '/js/' not in url: continue
        paint = {}
        for f in s['functions']:
            for rg in f['ranges']:                       # outer ranges come first, inner ones overwrite: the innermost count wins
                for o in range(rg['startOffset'], rg['endOffset']):
                    paint[o] = rg['count'] > 0
        merged = COV.setdefault(url, {})
        for o, c in paint.items():
            merged[o] = merged.get(o, False) or c

def wait_load(timeout=20):
    end = time.time() + timeout
    while time.time() < end:
        with cond:
            for e in events:
                if e.get('method') == 'Page.loadEventFired':
                    events.clear(); time.sleep(0.6); return True
            cond.wait(0.3)
    return False

def nav(path):
    snapshot()
    with cond: events.clear()
    send('Page.navigate', {'url': BASE + path})
    wait_load()

def click(selector):
    return js(f"(() => {{ const e = document.querySelector({json.dumps(selector)}); if (!e) return 'missing'; e.click(); return 'ok'; }})()")

def click_text(text, scope='document'):
    return js(f"(() => {{ const b = [...{scope}.querySelectorAll('button,a')].find(x => x.textContent.trim() === {json.dumps(text)} && x.offsetParent !== null); if (!b) return 'missing'; b.click(); return 'ok'; }})()")

def submit_and_wait(expr):
    snapshot()
    with cond: events.clear()
    js(expr); wait_load()

SEED = "(async () => { const root = await navigator.storage.getDirectory(); const put = async (dir, name, n) => { const d = await root.getDirectoryHandle(dir, { create: true }); const f = await d.getFileHandle(name, { create: true }); const w = await f.createWritable(); await w.write(new Uint8Array(n)); await w.close(); }; await put('helios-cache', 'seed', 3000000); await put('app-own', 'save', 1000000); localStorage.setItem('save', 'x'); const e = await navigator.storage.estimate(); return e.usage; })()"

def seed():
    """Puts something in the app's own storage, so the Clear and Erase rows have something to act on: blocks in the helper's folder
    (Clear removes them), a file of the app's own (only Erase removes it) and a localStorage key. It runs inside the hidden storage page of
    the open Settings panel, so it lands in the same partition the app's frame uses under the portal (Chrome keeps a frame's storage per top-level site)."""
    for _ in range(30):
        for sid in list(SESSIONS):
            try:
                href = send('Runtime.evaluate', {'expression': 'location.href', 'returnByValue': True}, 5, sid).get('result', {}).get('value', '')
            except Exception:
                continue
            if '/helios-storage' in href:
                r = send('Runtime.evaluate', {'expression': SEED, 'awaitPromise': True, 'returnByValue': True}, 20, sid)
                return r.get('result', {}).get('value', r.get('exceptionDetails', {}).get('text'))
        time.sleep(0.5)
    return 'no storage frame found'

def nav_abs(url):
    snapshot()
    with cond: events.clear()
    send('Page.navigate', {'url': url})
    wait_load()

def step(name, f):
    try:
        r = f(); print(f'  {name}: {r if r is not None else "done"}', flush=True)
    except Exception as e:
        print(f'  {name}: FAILED {e}', flush=True)

for m in ('Page.enable', 'Runtime.enable', 'Profiler.enable'): send(m)
send('Target.setAutoAttach', {'autoAttach': True, 'waitForDebuggerOnStart': False, 'flatten': True})
send('Profiler.startPreciseCoverage', {'callCount': True, 'detailed': True})

print('walking the pages', flush=True)
# 1. sign in
nav('/Login')
submit_and_wait(f"document.getElementById('Input_UserName').value={json.dumps(USER)}; document.getElementById('Input_Password').value={json.dumps(PASSWORD)}; document.querySelector('form').submit();")
step('signed in', lambda: js("location.pathname"))

# 2. the Library: categories and search
nav('/')
step('library tabs', lambda: [click(f".tab[data-f='{f}']") for f in ('App', 'Game', 'all')])
step('library search', lambda: js("(() => { const q = document.getElementById('q'); for (const v of ['zzz', 'check', '']) { q.value = v; q.dispatchEvent(new Event('input')); } return document.getElementById('empty').hidden; })()"))

# 3. Users: the add dialog, generate, copy, cancel
nav('/Admin/Users')
step('users dialog', lambda: [click('#add'), click('#gen'), click('#copy'), click('#add-cancel')])
step('users remove dialog', lambda: [click('[data-remove]'), click('#del-cancel')])

# 4. site.js: a confirm that is cancelled, a copy button, an auto-submitting select
nav('/Admin/Library')
step('confirm cancelled', lambda: js("(() => { const f = document.querySelector('form[data-confirm]'); if (!f) return 'none'; f.requestSubmit(); return 'asked'; })()"))
nav('/Admin/Secure')
step('copy button', lambda: click('button[data-copy]'))
nav('/Admin/Audit')
step('auto-submit select', lambda: js("(() => { const s = document.querySelector('select[data-autosubmit]'); return s ? 'found' : 'none'; })()"))
submit_and_wait("(() => { const s = document.querySelector('select[data-autosubmit]'); if (s) { s.selectedIndex = (s.selectedIndex + 1) % s.options.length; s.dispatchEvent(new Event('change', { bubbles: true })); } })()")

# 5. Now playing, Settings before the app was ever opened (no address of its own yet: "Nothing stored yet")
nav('/Player?appId=1#settings-1')
time.sleep(1.5)
step('storage before first open', lambda: js("document.querySelector('[data-role=store-total]').textContent"))
def settings_clicks():
    out = []
    for v in ('wide', 'full', 'normal', 'wide'):
        out.append(js(f"(() => {{ const r = document.querySelector('#settings-1 input[data-role=start][value={v}]'); r.checked = true; r.dispatchEvent(new Event('change')); return 'ok'; }})()"))
    out += [click('#settings-1 [data-act=start-default]'), click('#settings-1 [data-act=start-reset]')]
    out.append(js("(() => { const p = document.getElementById('settings-1'); const any = p.querySelector('[data-role=limit-any]'); any.checked = false; any.dispatchEvent(new Event('change')); const r = p.querySelector('[data-role=limit-range]'); r.value = '45'; r.dispatchEvent(new Event('input')); r.dispatchEvent(new Event('change')); return 'ok'; })()"))
    out += [click('#settings-1 [data-act=limit-default]'), click('#settings-1 [data-act=limit-reset]')]
    out.append(js("(() => { const r = document.querySelector('#settings-1 input[data-role=start][value=full]'); r.checked = true; r.dispatchEvent(new Event('change')); return 'full'; })()"))
    return out
step('settings: start and limit', settings_clicks)
step('close settings', lambda: js("location.hash = ''; 'ok'"))
time.sleep(0.5)

nav('/Player?appId=1')
# 6. Open the app (Launch): it starts in Full screen (the button over the app), then Details, tabs, the frame limit, Wide, copy, the storage rows
submit_and_wait("(document.querySelector('#main a.hit, main a.hit') || document.querySelector('form.hit button')).click()")
step('launch page', lambda: js("location.pathname"))
time.sleep(9)
def launch_clicks():
    out = [click('#press-full'), click('#dock-toggle')]
    for t in ('status', 'help', 'app', 'status'):
        out.append(click(f'#tab-btn-{t}'))
    out.append(js("(() => { const a = document.getElementById('fps-any'); a.checked = false; a.dispatchEvent(new Event('change')); const r = document.getElementById('fps-range'); r.value = '50'; r.dispatchEvent(new Event('input')); r.dispatchEvent(new Event('change')); a.checked = true; a.dispatchEvent(new Event('change')); return 'ok'; })()"))
    out += [click('#fps-default'), click('#fps-reset'), click('#btn-wide'), click('#btn-wide'), click('#btn-fullscreen'), click('#btn-copy')]
    time.sleep(11)                                           # the storage report arrives every ten seconds
    out.append(js("document.getElementById('dock-text').textContent"))
    out += [click_text('Ask the browser to keep it'), click_text('Clear'), click_text('Erase everything'), click_text('Cancel'), click_text('Erase everything')]
    time.sleep(2)
    snapshot()                                               # Erase restarts the page: keep what this page ran first
    out.append(click_text('Yes, erase everything'))
    time.sleep(5)                                            # erased, then the app restarts
    out.append(js("document.getElementById('dock-text').textContent"))
    snapshot()
    out.append(click('#btn-restart'))
    time.sleep(6)
    return out
step('launch interactions', launch_clicks)

# 7. Settings again, now that the app has its own address: the rows come from the hidden storage page
nav('/Player?appId=1#settings-1')
time.sleep(3)
step('seed app storage', seed)
step('reopen panel', lambda: js("location.hash = ''; setTimeout(() => location.hash = '#settings-1', 300); 'ok'"))
time.sleep(4)
def storage_clicks():
    out = [js("document.querySelector('#settings-1 [data-role=store-total]').textContent")]
    P = "document.getElementById('settings-1')"
    out += [click_text('Erase everything', P), click_text('Cancel', P), click_text('Ask the browser to keep it', P),
            click_text('Clear', P), click_text('Cancel', P), click_text('Clear', P), click_text('Yes, clear it', P)]
    time.sleep(2)
    out.append(js("document.querySelector('#settings-1 [data-role=store-kept]').textContent"))
    time.sleep(1)
    out += [click_text('Erase everything', "document.getElementById('settings-1')"), click_text('Yes, erase everything', "document.getElementById('settings-1')")]
    time.sleep(3)
    out.append(js("document.querySelector('#settings-1 [data-role=store-total]').textContent"))
    out.append(js("location.hash = ''; 'closed'"))
    time.sleep(1)
    out.append(js("location.hash = '#settings-1'; 'reopened'"))
    time.sleep(3)
    return out
step('settings storage rows', storage_clicks)

# 7a. Seed again and open the app once more: the Launch page's own Clear and Erase rows now have something to act on
nav('/Player?appId=1#settings-1')
time.sleep(3)
step('seed app storage again', seed)
step('close panel', lambda: js("location.hash = ''; 'ok'"))
time.sleep(1)
submit_and_wait("(document.querySelector('main a.hit') || document.querySelector('form.hit button')).click()")
time.sleep(12)
def launch_rows():
    out = [js("document.getElementById('dock-text').textContent"), click('#dock-toggle'), click('#tab-btn-status')]
    out += [click_text('Clear')]
    time.sleep(2)
    out += [click_text('Erase everything'), click_text('Cancel')]
    time.sleep(11)
    out.append(js("document.getElementById('dock-text').textContent"))
    snapshot()
    return out
step('launch rows with data', launch_rows)

# 7b. Adding an app whose check takes more than two seconds shows the progress bar (check-progress.js), which carries on by itself
if a.big:
    nav('/Admin/Library/Add')
    folder = json.dumps(a.big.replace(chr(92), '/'))
    submit_and_wait("(() => { const f = document.querySelector('[name=FolderPath]').form; const set = (n, v) => { const e = f.querySelector('[name=' + n + ']'); if (e) { if (e.type === 'checkbox') e.checked = true; else e.value = v; } };"
                    " set('Name', 'Big Check'); set('FolderPath', " + folder + "); set('UseAppFolder', 'true'); set('Operator', 'true');"
                    " const b = [...f.querySelectorAll('button[type=submit],button:not([type])')].pop(); if (b) b.click(); else f.submit(); })()")
    step('add page', lambda: js("document.getElementById('checking') ? 'checking shown' : location.href"))
    time.sleep(12)
    step('after the check', lambda: js("document.getElementById('checking') ? 'still checking' : (document.body.innerText.match(/Build found in the app folder/) ? 'build found' : location.pathname)"))

# 8. The device check page and the rest
nav('/Check'); time.sleep(6)
step('device check', lambda: js("document.getElementById('check-verdict').textContent"))
for p in ('/Help', '/Settings', '/Admin'):
    nav(p)

snapshot()
send('Profiler.stopPreciseCoverage')
try: chrome.kill()
except Exception: pass

# ---------------------------------------------------------------- report
print('\nfile                    lines (code)  covered  partly  not run   chars covered')
total = [0, 0, 0, 0, 0]
detail = []
files = sorted(os.listdir(JS_DIR))
for name in files:
    src = open(os.path.join(JS_DIR, name), encoding='utf-8').read()
    url = next((u for u in COV if u.endswith('/js/' + name)), None)
    cov = COV.get(url, {})
    served = urllib.request.urlopen(BASE + '/js/' + name).read().decode('utf-8')
    if served.replace('\r\n', '\n') != src.replace('\r\n', '\n'):
        print(f'  ({name}: the served copy differs from the source; offsets are taken from the served copy)')
    text = served
    lines, off = [], 0
    for ln, line in enumerate(text.split('\n'), 1):
        lines.append((ln, off, line)); off += len(line) + 1
    c_lines = p_lines = n_lines = code = 0
    chars_c = chars_t = 0
    missed = []
    for ln, start, line in lines:
        s = line.strip()
        if not s or s.startswith('//') or s in ('{', '}', '});', '})();', '(() => {', '(function () {', "'use strict';"): continue
        code += 1
        flags = [cov.get(start + i) for i, ch in enumerate(line) if not ch.isspace()]
        known = [f for f in flags if f is not None]
        chars_t += len(flags); chars_c += sum(1 for f in flags if f)
        if not url or (known and not any(known)): n_lines += 1; missed.append(ln)
        elif known and not all(known): p_lines += 1
        else: c_lines += 1
    print(f'  {name:22} {code:5}   {c_lines:7} {p_lines:7} {n_lines:7}   {100*chars_c/max(1,chars_t):6.1f}%' + ('' if url else '   (never loaded)'))
    for i, v in enumerate((code, c_lines, p_lines, n_lines, chars_c)): total[i] += v
    total.append(0)
    # group missed lines into ranges
    rngs, a = [], None
    for ln in missed:
        if a and ln == a[1] + 1: a[1] = ln
        else:
            a = [ln, ln]; rngs.append(a)
    if rngs: detail.append(f'  {name}: not run: ' + ', '.join(f'{x}' if x == y else f'{x}-{y}' for x, y in rngs))
print(f'  {"TOTAL":22} {total[0]:5}   {total[1]:7} {total[2]:7} {total[3]:7}   lines fully run {100*total[1]/total[0]:.1f}%, run at least in part {100*(total[1]+total[2])/total[0]:.1f}%')
print('\nlines not run at all:')
print('\n'.join(detail))

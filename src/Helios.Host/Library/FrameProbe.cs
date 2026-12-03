// SPDX-License-Identifier: BUSL-1.1
using System.Text;
using System.Text.RegularExpressions;

namespace Helios.Host.Library;

/// <summary>
/// Lets the Launch page show what a person is actually getting, whether or not the app says anything: the frames they see and the browser storage the app uses. The page around the app can't look inside its
/// frame (a different origin), so Helios puts one small script at the top of the app's entry page as it is served: it counts how many times the app asks the
/// browser to draw a frame and posts that number to the Launch page once a second. The approved files on disk are not touched (the fingerprint is
/// unchanged); only this one response differs, and only by that script. If the page can't be changed safely (not UTF-8, no head or html tag, very large),
/// it is served exactly as it is and the Launch page falls back to what it can measure itself.
/// </summary>
public static partial class FrameProbe
{
    public const int MaxPageBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Plain text, no quotes needing care. Two jobs, each in its own try: count the app's own animation-frame requests (and, when the person has chosen a frame limit, hold them to it:
    /// the app's frame callback is simply not called on the frames that are too soon, so an app that draws from <c>requestAnimationFrame</c> draws at most that often; one that
    /// times itself another way is not limited), and report how much browser storage the app's address
    /// uses (<c>navigator.storage.estimate()</c>, which only code on that address can see), how much of it Helios itself kept (only the Cache Storage stores whose name starts with <c>helios-</c>, counted by reading them, plus the <c>helios-cache</c> folder of the Origin Private File System; the app's own caches are its own data) and whether the browser has promised to keep it. It posts numbers to the portal frame
    /// only. The things it listens for, both only from the portal frame and ignored from anywhere else: a <c>persist</c> request (the Keep button), which asks the browser to keep
    /// this address's storage, and an <c>fps-limit</c> number (0, or a whole number from 30 to 120). Nothing is read from the page. Where the browser offers it (Chrome and Edge, on a
    /// cross-origin isolated page, which app pages are), it also reports how much memory the whole app uses on this device (<c>performance.measureUserAgentSpecificMemory()</c>:
    /// WebAssembly memory, JavaScript and workers together), one measurement at a time, 15 seconds apart.
    /// The Launch page's Clear button sends a <c>clear-kept</c> request, which removes every Cache Storage store whose name starts with <c>helios-</c> and the <c>helios-cache</c> folder of the Origin Private File System (after asking the helper's worker to let go of its files) and the helper's list of what starting needs (<c>helios-boot</c> in localStorage) (what this file's keep script and
    /// <c>helios-cache.js</c> make, never an app's own), entry by entry first: deleting a store by name leaves its space counted while the page still holds the store.
    /// The Launch page's Erase everything button (after its own two-step confirmation) sends <c>clear-all</c>, which removes everything stored for this address: the helper's files first (the worker lets go), then IndexedDB databases, every Cache Storage store, service worker registrations, everything in the Origin Private File System, localStorage and sessionStorage. Saved games and settings go with it, which is why the person is asked first. It answers <c>cleared-all</c> with how many parts failed or stayed blocked by an open connection.
    /// The Settings panel's Erase button for an app's own data sends <c>clear-data</c>: the same, except that what this file's keep script and <c>helios-cache.js</c> made (Cache Storage stores and IndexedDB databases starting with <c>helios-</c>, the <c>helios-cache</c> folder of the Origin Private File System, the <c>helios-boot</c> key) stays, so the cache is kept and only what the app stored for itself goes. It answers <c>cleared-data</c>.
    /// </summary>
    private const string FramesPart =
        "try{if(typeof w.requestAnimationFrame==='function'){var raf=w.requestAnimationFrame,caf=w.cancelAnimationFrame,n=0,t=performance.now(),lim=0,due=-1,lastTs=-1,lastOk=true,seq=0,live={};" +
        "var ok=function(ts){if(ts===lastTs)return lastOk;lastTs=ts;if(lim<=0){due=-1;return lastOk=true;}var step=1000/lim;if(due<0||ts-due>step){due=ts+step;return lastOk=true;}if(ts>=due-1.5){due+=step;return lastOk=true;}return lastOk=false;};" +
        "w.requestAnimationFrame=function(cb){var id=++seq;var tick=function(ts){if(!live[id])return;if(!ok(ts)){live[id]=raf.call(w,tick);return;}delete live[id];n++;return cb(ts);};live[id]=raf.call(w,tick);return id;};" +
        "w.cancelAnimationFrame=function(id){var r=live[id];delete live[id];if(r!==undefined&&caf)caf.call(w,r);};" +
        "w.addEventListener('message',function(e){var d=e.data;if(e.source!==parent||!d||d.helios!==1||d.type!=='fps-limit')return;var v=Number(d.value);if(v===0||(v>=30&&v<=120&&v===Math.floor(v))){lim=v;due=-1;}});" +
        "parent.postMessage({helios:1,type:'probe'},'*');" +
        "setInterval(function(){var now=performance.now(),dt=now-t;if(dt<500)return;var f=n*1000/dt;n=0;t=now;" +
        "if(document.visibilityState==='visible')parent.postMessage({helios:1,type:'frames',fps:Math.round(f*10)/10,limit:lim},'*');},1000);}}catch(e){}";

    private const string StoragePart =
        "try{var st=navigator.storage;if(st&&st.estimate){var opfs=function(){if(!st.getDirectory)return Promise.resolve(0);return st.getDirectory().then(function(r){return r.getDirectoryHandle('helios-cache');}).then(function(d){var n=0,it=d.values(),next=function(){return it.next().then(function(x){if(x.done)return n;return x.value.getFile().then(function(f){n+=f.size;return next();});});};return next();}).catch(function(){return 0;});};" +
        "var seenCaches=-1,seenKept=0;var heliosCaches=function(total){if(!w.caches)return Promise.resolve(0);if(total===seenCaches)return Promise.resolve(seenKept);return w.caches.keys().then(function(ks){return Promise.all(ks.filter(function(k){return k.indexOf('helios-')===0;}).map(function(k){return w.caches.open(k).then(function(c){return c.keys().then(function(rq){return Promise.all(rq.map(function(q){return c.match(q).then(function(p){if(!p||!p.body)return 0;var rd=p.body.getReader(),n=0,pump=function(){return rd.read().then(function(x){if(x.done)return n;n+=x.value.length;return pump();});};return pump();});}));}).then(function(a){return a.reduce(function(x,y){return x+y;},0);});});})).then(function(a){seenCaches=total;seenKept=a.reduce(function(x,y){return x+y;},0);return seenKept;});}).catch(function(){return 0;});};" +
        "var report=function(){Promise.all([st.estimate(),st.persisted?st.persisted():null,opfs()]).then(function(r){var total=(r[0].usageDetails&&r[0].usageDetails.caches)||0;return heliosCaches(total).then(function(hc){" +
        "parent.postMessage({helios:1,type:'storage',usage:r[0].usage||0,quota:r[0].quota||0,persisted:r[1],kept:hc+r[2]},'*');});}).catch(function(){});};" +
        "report();setInterval(report,10000);" +
        "w.addEventListener('message',function(e){if(e.source!==parent||!e.data||e.data.helios!==1||e.data.type!=='persist'||!st.persist)return;" +
        "st.persist().then(function(ok){parent.postMessage({helios:1,type:'persist',granted:!!ok},'*');report();}).catch(function(){});});" +
        "var release=function(){return new Promise(function(res){var ch=null;try{ch=new BroadcastChannel('helios-cache-release');}catch(e){}if(!ch)return res();var t=setTimeout(function(){ch.close();res();},800);ch.onmessage=function(m){if(m.data==='released'){clearTimeout(t);ch.close();res();}};ch.postMessage('release');});};" +
        "var removeOpfs=function(){if(!st.getDirectory)return Promise.resolve();return st.getDirectory().then(function(r){return r.removeEntry('helios-cache',{recursive:true});}).catch(function(e){if(!e||e.name!=='NotFoundError')throw e;});};" +
        "w.addEventListener('message',function(e){if(e.source!==parent||!e.data||e.data.helios!==1||e.data.type!=='clear-kept'||!w.caches)return;" +
        "w.caches.keys().then(function(ks){return Promise.all(ks.filter(function(k){return k.indexOf('helios-')===0;}).map(function(k){return w.caches.open(k).then(function(c){return c.keys().then(function(rs){return Promise.all(rs.map(function(r){return c.delete(r);}));});}).then(function(){return w.caches.delete(k);});}));}).then(release).then(removeOpfs).then(function(){try{w.localStorage.removeItem('helios-boot');}catch(e){}parent.postMessage({helios:1,type:'cleared'},'*');report();}).catch(function(){parent.postMessage({helios:1,type:'cleared',failed:true},'*');});});" +
        "w.addEventListener('message',function(e){if(e.source!==parent||!e.data||e.data.helios!==1||e.data.type!=='clear-all')return;var failed=0,blocked=0,soft=function(f){return Promise.resolve().then(f).catch(function(){failed++;});};" +
        "var idb=function(){if(!w.indexedDB||!w.indexedDB.databases)return;return w.indexedDB.databases().then(function(ds){return Promise.all(ds.map(function(d){return new Promise(function(res){var r=w.indexedDB.deleteDatabase(d.name),tm=setTimeout(function(){blocked++;res();},2500);r.onsuccess=r.onerror=function(){clearTimeout(tm);res();};});}));});};" +
        "var cs=function(){if(!w.caches)return;return w.caches.keys().then(function(ks){return Promise.all(ks.map(function(k){return w.caches.delete(k);}));});};" +
        "var sws=function(){if(!navigator.serviceWorker)return;return navigator.serviceWorker.getRegistrations().then(function(rs){return Promise.all(rs.map(function(r){return r.unregister();}));});};" +
        "var opfsAll=function(){if(!st.getDirectory)return;return st.getDirectory().then(function(r){var names=[],it=r.keys(),next=function(){return it.next().then(function(x){if(x.done)return;names.push(x.value);return next();});};return next().then(function(){return Promise.all(names.map(function(n){return soft(function(){return r.removeEntry(n,{recursive:true});});}));});});};" +
        "release().then(function(){return Promise.all([soft(idb),soft(cs),soft(sws),soft(opfsAll)]);}).then(function(){try{w.localStorage.clear();w.sessionStorage.clear();}catch(x){failed++;}parent.postMessage({helios:1,type:'cleared-all',failed:failed,blocked:blocked},'*');report();}).catch(function(){parent.postMessage({helios:1,type:'cleared-all',failed:1,blocked:0},'*');});});" +
        "w.addEventListener('message',function(e){if(e.source!==parent||!e.data||e.data.helios!==1||e.data.type!=='clear-data')return;var failed=0,blocked=0,soft=function(f){return Promise.resolve().then(f).catch(function(){failed++;});};" +
        "var idb=function(){if(!w.indexedDB||!w.indexedDB.databases)return;return w.indexedDB.databases().then(function(ds){return Promise.all(ds.filter(function(d){return String(d.name).indexOf('helios-')!==0;}).map(function(d){return new Promise(function(res){var r=w.indexedDB.deleteDatabase(d.name),tm=setTimeout(function(){blocked++;res();},2500);r.onsuccess=r.onerror=function(){clearTimeout(tm);res();};});}));});};" +
        "var cs=function(){if(!w.caches)return;return w.caches.keys().then(function(ks){return Promise.all(ks.filter(function(k){return k.indexOf('helios-')!==0;}).map(function(k){return w.caches.delete(k);}));});};" +
        "var sws=function(){if(!navigator.serviceWorker)return;return navigator.serviceWorker.getRegistrations().then(function(rs){return Promise.all(rs.map(function(r){return r.unregister();}));});};" +
        "var opfsApp=function(){if(!st.getDirectory)return;return st.getDirectory().then(function(r){var names=[],it=r.keys(),next=function(){return it.next().then(function(x){if(x.done)return;if(x.value!=='helios-cache')names.push(x.value);return next();});};return next().then(function(){return Promise.all(names.map(function(n){return soft(function(){return r.removeEntry(n,{recursive:true});});}));});});};" +
        "Promise.all([soft(idb),soft(cs),soft(sws),soft(opfsApp)]).then(function(){try{var boot=w.localStorage.getItem('helios-boot');w.localStorage.clear();if(boot!==null)w.localStorage.setItem('helios-boot',boot);w.sessionStorage.clear();}catch(x){failed++;}parent.postMessage({helios:1,type:'cleared-data',failed:failed,blocked:blocked},'*');report();}).catch(function(){parent.postMessage({helios:1,type:'cleared-data',failed:1,blocked:0},'*');});});" +
        "}}catch(e){}";

    private const string MemoryPart =
        "try{if(w.crossOriginIsolated&&typeof performance.measureUserAgentSpecificMemory==='function'){var again=function(){setTimeout(mem,15000);};" +
        "var mem=function(){performance.measureUserAgentSpecificMemory().then(function(r){parent.postMessage({helios:1,type:'memory',bytes:r.bytes||0},'*');again();},again);};mem();}}catch(e){}";

    /// <summary>The whole probe (frames, storage, memory), put at the top of the app's entry page. What it does is described on <see cref="FramesPart"/>.</summary>
    public const string Script =
        "<script>(function(){var w=window;if(w.__heliosFrames)return;w.__heliosFrames=1;" + FramesPart + StoragePart + MemoryPart + "})();</script>";

    /// <summary>
    /// The page served for the Settings panel in the Library (plan W14), on the app's own address, with none of the app's code: only the storage half of <see cref="Script"/>
    /// (report what this address keeps, Clear, Erase everything, ask the browser to keep it). It answers the portal frame that embeds it and nobody else. It is reached only with
    /// a settings token (see <see cref="LaunchTokens.IssueSettings"/>) and never starts the app.
    /// </summary>
    public const string StorageScript = "<script>(function(){var w=window;" + StoragePart + "})();</script>";

    public static byte[] StoragePage() => new UTF8Encoding(false).GetBytes("<!doctype html><meta charset=\"utf-8\"><title>Helios storage</title>" + StorageScript);

    /// <summary>
    /// For an app with its own approved build only: keeps the app's own WebAssembly download on this device, so opening the app again does not download it again.
    /// Every launch has an address of its own (the token in it), so the browser's own cache never recognizes last time's file, and Chrome keeps no file over some tens
    /// of megabytes in it anyway. The script wraps <c>fetch</c> for a same-origin GET of a <c>.wasm</c> file with no range (what an engine's loader does), answers it from
    /// Cache Storage when this build's copy is there, and otherwise lets the request go out as usual and stores a copy of a whole, successful answer. The name of the
    /// store holds the app and its build fingerprint, so a changed build never sees an old copy (and the old copies are removed); the entry is the file's path inside
    /// the app. Anything unexpected (no Cache Storage, which is so on a page that is not on a secure address; a failed read; a store that is full) means the request
    /// goes out as usual. The app is not told and gets the same bytes either way. The first part of the name is the app, the second the build; <c>@KEY@</c> is replaced
    /// by <c>app-fingerprint</c> after it has been checked to be only digits, hexadecimal letters and one dash.
    /// </summary>
    public const string KeepScript =
        "<script>(function(){try{var w=window,K='@KEY@',cs=w.caches;if(!cs||w.__heliosKeep||typeof w.fetch!=='function'||typeof Response!=='function')return;w.__heliosKeep=1;" +
        "var name='helios-wasm-'+K,stale='helios-wasm-'+K.split('-')[0]+'-',orig=w.fetch,opened=null,MIN=524288;" +
        "var open=function(){if(!opened)opened=cs.open(name).then(function(c){cs.keys().then(function(ks){ks.forEach(function(k){if(k!==name&&k.indexOf(stale)===0)cs.delete(k);});}).catch(function(){});return c;});return opened;};" +
        "w.fetch=function(input,init){var plain=function(){return orig.call(w,input,init);};try{" +
        "var req=typeof Request==='function'&&input instanceof Request?input:null,url=new URL(req?req.url:String(input),location.href),method=String((init&&init.method)||(req&&req.method)||'GET').toUpperCase();" +
        "var h=new Headers((init&&init.headers)||(req&&req.headers)||undefined),parts=url.pathname.split('/'),file=parts.slice(3).join('/');" +
        "if(method!=='GET'||url.origin!==location.origin||url.pathname.slice(-5).toLowerCase()!=='.wasm'||parts[1]!=='t'||!file||h.has('range')||(init&&init.signal))return plain();" +
        "var key='/'+file;" +
        "return open().then(function(c){return c.match(key).then(function(hit){return{c:c,hit:hit};});}).catch(function(){return null;}).then(function(s){" +
        "if(s&&s.hit&&s.hit.body)return new Response(s.hit.body,{status:200,headers:{'Content-Type':'application/wasm'}});" +
        "return plain().then(function(r){var len=Number(r.headers.get('content-length')||0);" +
        "if(s&&r.status===200&&len>=MIN&&!r.headers.has('content-range')){try{s.c.put(key,r.clone()).catch(function(){});}catch(e){}}return r;});});" +
        "}catch(e){return plain();}};}catch(e){}})();</script>";

    /// <summary>Added instead of <see cref="KeepScript"/> when an admin has switched keeping downloads in browsers off: it only sets a flag.</summary>
    public const string KeepOffScript = "<script>self.__heliosKeepOff=1;</script>";

    /// <summary>Tells a helper such as helios-cache.js that the build ships no <c>boot.json</c> next to this page, so it need not ask for one (an app without one would get a 404 at every launch).</summary>
    public const string NoBootListScript = "<script>self.__heliosNoBoot=1;</script>";

    [GeneratedRegex(@"^[0-9]{1,9}-[0-9a-f]{64}$")]
    private static partial Regex KeepKeyShape();

    [GeneratedRegex(@"<head(\s[^>]*)?>", RegexOptions.IgnoreCase)]
    private static partial Regex HeadTag();

    [GeneratedRegex(@"<html(\s[^>]*)?>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTag();

    /// <summary>
    /// The page with the script right after its head (or html) tag, or null if it should be served unchanged. With <paramref name="keepKey"/> (the app's id, a dash and its
    /// approved build's fingerprint) the script that keeps the WebAssembly download on the device comes after it; a key of any other shape is ignored. With <paramref name="keepOff"/> a flag that says nothing is to be kept comes instead.
    /// </summary>
    public static byte[]? Inject(byte[] page, string? keepKey = null, bool keepOff = false, bool noBootList = false, IReadOnlyList<string>? arguments = null)
    {
        if (page.Length == 0 || page.Length > MaxPageBytes) return null;

        string text;
        try { text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(page); }
        catch (DecoderFallbackException) { return null; }
        if (text.Contains("__heliosFrames", StringComparison.Ordinal)) return null;

        var match = HeadTag().Match(text);
        if (!match.Success) match = HtmlTag().Match(text);
        if (!match.Success) return null;

        var at = match.Index + match.Length;
        // GetString keeps a leading byte-order mark as a character, so encoding the text again gives the same bytes plus the script.
        // With keeping switched off for the whole host, nothing is kept and a flag tells a helper such as helios-cache.js not to keep anything either.
        var scripts = keepOff ? Script + KeepOffScript
            : keepKey is not null && KeepKeyShape().IsMatch(keepKey) ? Script + KeepScript.Replace("@KEY@", keepKey, StringComparison.Ordinal) : Script;
        if (noBootList) scripts += NoBootListScript;
        // The start-up arguments the build carries, for the app's page to hand to its engine. Written as JSON with the default encoder, which escapes < > & and quotes, so a value is only ever text.
        if (arguments is { Count: > 0 }) scripts += "<script>self.__heliosArgs=" + System.Text.Json.JsonSerializer.Serialize(arguments) + ";</script>";
        return new UTF8Encoding(false).GetBytes(string.Concat(text.AsSpan(0, at), scripts, text.AsSpan(at)));
    }
}

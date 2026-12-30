/* חלון "אחת שאלתי": האובייקט Otzaria לתוסף. מימוש עצמאי לפי התיעוד הציבורי של ה-API לתוספים. HOST מוגדר לפניו (PluginHost.Start) */
if (location.host !== HOST || window !== window.top) return;
var port = window.chrome.webview, n = 0, wait = new Map(), streams = new Map(), subs = {}, boot = null, opened = null;
function css(t) { var r = document.documentElement; if (!r || !t) return; Object.keys(t.colorScheme).forEach(function (k) { r.style.setProperty('--color-' + k.replace(/[A-Z]/g, function (c) { return '-' + c.toLowerCase(); }), t.colorScheme[k]); }); r.style.setProperty('--font-ui', "'" + t.typography.uiFont + "', sans-serif"); r.style.setProperty('--font-main', "'" + t.typography.fontFamily + "', 'David', serif"); r.dataset.theme = t.mode; }
function fire(topic, data) { (subs[topic] || []).slice().forEach(function (f) { try { f(data); } catch (e) { console.error(e); } }); }
function toast(m) { var d = document.createElement('div'); d.textContent = m.text; d.setAttribute('role', 'status'); d.style.cssText = 'position:fixed;z-index:2147483647;bottom:24px;left:50%;transform:translateX(-50%);max-width:80vw;padding:10px 18px;border-radius:8px;font:15px Segoe UI,sans-serif;direction:rtl;cursor:pointer;background:' + (m.error ? '#8C1D18' : '#372F28') + ';color:#FBEFE3;box-shadow:0 4px 16px #0006'; d.onclick = function () { d.remove(); if (m.payload) fire('ui.messageClicked', { payload: m.payload }); }; (document.body || document.documentElement).appendChild(d); setTimeout(function () { d.remove(); }, 6000); }
port.addEventListener('message', function (e) {
  var m = e.data, w; if (!m) return;
  if (m.t === 'r') { w = wait.get(m.id); wait.delete(m.id); if (w) w(m.ok ? { success: true, data: m.data === undefined ? null : m.data } : { success: false, error: m.error }); }
  else if (m.t === 's' || m.t === 'sx') { w = streams.get(m.id); if (w) w(m); }
  else if (m.t === 'toast') toast(m);
  else if (m.t === 'e') { if (m.topic === 'plugin.boot') { boot = m.data; css(m.data.theme); window.__achatBooted = true; } if (m.topic === 'plugin.page_opened') opened = m.data; fire(m.topic, m.data); }
});
function stream(p) {
  var id = ++n, q = [], pull = null, end = false, err = null; streams.set(id, function (m) { if (m.t === 'sx') { end = true; err = m.error || null; streams.delete(id); } else q.push(m.item); if (pull) { var f = pull; pull = null; f(); } });
  port.postMessage({ t: 'stream', id: id, p: JSON.parse(JSON.stringify(p || {})) });
  var it = { next: function () { return new Promise(function (res, rej) { (function go() { if (q.length) return res({ value: q.shift(), done: false }); if (end) { if (err) { var x = new Error(err.message); x.code = err.code; x.error = err; err = null; return rej(x); } return res({ value: undefined, done: true }); } pull = go; })(); }); }, return: function () { if (!end) port.postMessage({ t: 'cancel', id: id }); streams.delete(id); end = true; return Promise.resolve({ value: undefined, done: true }); } };
  it[Symbol.asyncIterator] = function () { return it; }; return it;
}
var api = {
  call: function (m, p) { if (m === 'network.fetchStream') return stream(p); return new Promise(function (res) { var id = ++n; wait.set(id, res); port.postMessage({ t: 'call', id: id, m: String(m), p: JSON.parse(JSON.stringify(p || {})) }); }); },
  // מי שנרשם אחרי האתחול מקבל אותו מיד
  on: function (t, f) { (subs[t] = subs[t] || []).push(f); if (t === 'plugin.boot' && boot) setTimeout(function () { f(boot); }, 0); if (t === 'plugin.page_opened' && opened) setTimeout(function () { f(opened); }, 0); return function () { api.off(t, f); }; },
  off: function (t, f) { subs[t] = (subs[t] || []).filter(function (x) { return x !== f; }); }
};
Object.defineProperty(window, 'Otzaria', { value: api, writable: false, configurable: false });
window.addEventListener('DOMContentLoaded', function () { port.postMessage({ t: 'ready' }); });

// בדיקת החיבור של ״הגדרות מערכת״ ושל פתיחת תיקייה מחיפוש ב״סייר קבצים״: node tools/test-link.js
const path = require('path'), { chromium } = require('playwright'), root = 'file://' + path.resolve(__dirname, '..');
let bad = 0; const t = (n, v, x) => { if (!v) bad++; console.log((v ? 'ok   ' : 'FAIL ') + n + (v ? '' : ' ' + JSON.stringify(x))); };
function stub() {
  const S = {}, B = window.__B = { up: true, limit: 0, boot: 'a', started: '2026-12-31T00:00:00Z', events: [], calls: [] }, ok = d => ({ success: true, data: d }), H = window.__H = {};
  window.Otzaria = { on: (e, f) => (H[e] = H[e] || []).push(f), off() {}, call: (m, p) => {
    if (m !== 'network.fetchStream') { if (m === 'storage.get') return Promise.resolve(ok(p.key in S ? S[p.key] : p.key === 'bridgeToken' ? 'x'.repeat(40) : null)); if (m === 'storage.set') S[p.key] = p.value; return Promise.resolve(ok(true)); }
    const u = new URL(p.url), b = p.body ? JSON.parse(p.body) : {}; B.calls.push(u.port + u.pathname);
    if (B.limit > 0) { B.limit--; return Promise.resolve({ success: false, error: { code: 'error.rate_limited', message: 'x' } }); }
    return (async function* () { if (!B.up || u.port !== '47917') throw new Error('Connection refused, errno = 1225');
      let d = {}; if (u.pathname === '/health') d = { name: 'otzaria-bridge', version: '1.0.21', port: 47917, paired: true, boot: B.boot, started: B.started, kioskActive: false };
      if (u.pathname === '/diag/events') d = { boot: B.boot, started: B.started, events: B.events, busy: [] };
      if (u.pathname === '/diag/list') d = { items: [] };
      if (u.pathname === '/fs/roots') d = { drives: [{ name: 'C:', path: 'C:\\' }], known: [] };
      if (u.pathname === '/fs/list') d = { path: b.path, parent: 'C:\\', entries: b.path === 'C:\\a\\יעד' ? [{ name: 'בפנים.txt', path: 'C:\\a\\יעד\\בפנים.txt', type: 'file' }] : [{ name: 'a', path: 'C:\\a', type: 'dir' }] };
      yield { type: 'response', ok: true, status: 200 };
      if (u.pathname === '/fs/search') { yield { type: 'data', body: JSON.stringify({ type: 'hit', name: 'יעד', path: 'C:\\a\\יעד', entryType: 'dir' }) + '\n' + JSON.stringify({ type: 'done', scanned: 3, hits: 1 }) + '\n' }; return; }
      yield { type: 'data', body: JSON.stringify({ ok: true, data: d }) }; })(); } };
}
(async () => {
  const b = await chromium.launch({ executablePath: process.env.CHROME || '/usr/bin/google-chrome' }), errs = [];
  const open = async (dir, q) => { const p = await (await b.newContext({ viewport: { width: 1200, height: 900 } })).newPage(); p.on('pageerror', e => errs.push(dir + ': ' + e.message)); await p.clock.install({ time: new Date('2026-12-31T09:00:00Z') }); await p.addInitScript(stub); await p.goto(root + '/' + dir + '/index.html' + (q || '')); await p.evaluate(() => (__H['plugin.boot'] || []).forEach(f => f({}))); await p.clock.runFor(4000); await p.waitForTimeout(200); return p; };
  let p = await open('system-settings', '#about'); const off = () => p.evaluate(() => { const e = document.getElementById('ro-banner'); return !!e && !e.hidden; });
  t('מחובר בהתחלה', !(await off())); t('יומן החיבור ריק', /לא נרשמו ניתוקים|No disconnections/.test(await p.textContent('#content')), (await p.textContent('#content')).slice(0, 900));
  await p.evaluate(() => { __B.limit = 2; __B.r = SS.bridge.call('/sys/x', {}).then(() => 'ok', e => e.code); }); await p.clock.runFor(2000); t('מגבלת קצב: מנסים שוב, בלי ניתוק', (await p.evaluate(() => __B.r)) === 'ok' && !(await off()) && !(await p.evaluate(() => SS.link.pending())));
  await p.evaluate(() => { __B.up = false; SS.bridge.call('/kiosk/status', {}).catch(() => {}); }); await p.clock.runFor(6000); await p.waitForTimeout(100); t('שש שניות: עוד לא ״מנותק״', !(await off()));
  await p.evaluate(() => { __B.up = true; __B.events = [{ t: new Date(Date.now() - 5000).toISOString().slice(0, 19) + 'Z', k: 'slow', d: '/sys/bluetooth/devices 9000' }]; }); await p.clock.runFor(8000); await p.waitForTimeout(100);
  let l = await p.evaluate(() => SS.link.list()); t('עומס: הסיבה לפי יומן הגשר', l.length === 1 && l[0].why[0] === 'busy' && !l[0].shown && /עמוס בחיפוש מכשירי Bluetooth/.test(await p.evaluate(() => SS.link.text(SS.link.list()[0].why))), l);
  await p.evaluate(() => { __B.up = false; SS.bridge.call('/kiosk/status', {}).catch(() => {}); }); for (let i = 0; i < 8; i++) { await p.clock.runFor(4000); await p.waitForTimeout(40); } t('כשלים לאורך זמן: מנותק', await off());
  await p.evaluate(() => { __B.up = true; __B.boot = 'b'; const z = new Date(Date.now()).toISOString().slice(0, 19) + 'Z'; __B.started = z; __B.events = [{ t: z, k: 'killed', d: '' }, { t: z, k: 'start', d: '' }]; }); await p.clock.runFor(14000); await p.waitForTimeout(200); l = await p.evaluate(() => SS.link.list()); t('עלה מחדש: הסיבה', l.length === 2 && l[0].why[0] === 'crash' && l[0].shown, l); t('חזר לעבוד', !(await off()));
  t('גשר ישן: לא ידוע', await p.evaluate(() => SS.link.cause({ t: 1, back: 2 }, null)[0] === 'unknown')); t('בלי ראיות: לא ידוע', await p.evaluate(() => SS.link.cause({ t: Date.now(), back: Date.now() }, { started: '2020-01-01T00:00:00Z', boot: 'x', events: [], busy: [] }, 'x')[0] === 'unknown')); t('הדיווח בלי פרטים', /cause=crash/.test(await p.evaluate(() => SS.link.report())));
  p = await open('file-explorer'); await p.evaluate(() => { document.getElementById('fx-search').value = 'יעד'; document.getElementById('fx-search').dispatchEvent(new Event('input', { bubbles: true })); }); await p.clock.runFor(3000); await p.waitForTimeout(200);
  t('נמצאה תיקייה בחיפוש', /יעד/.test(await p.textContent('#fx-list')), await p.textContent('#fx-list')); await p.dblclick('#fx-list .fx-row'); await p.clock.runFor(1500); await p.waitForTimeout(200); t('#500: התיקייה נפתחה', /בפנים\.txt/.test(await p.textContent('#fx-list')), await p.textContent('#fx-list'));
  t('אין שגיאות', !errs.length, errs); await b.close(); console.log(bad ? bad + ' נכשלו' : 'הכול עבר'); process.exit(bad ? 1 : 0);
})().catch(e => { console.error(e); process.exit(2); });

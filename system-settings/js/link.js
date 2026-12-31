/* link.js - החיבור לגשר: מתי הוא באמת נותק, ולמה (4.3.0).
   עד 4.2.0 כשל אחד הספיק כדי להתחיל בדיקת ניתוק של כמה שניות, וגם עומס רגעי או מגבלת הקצב של אוצריא הוצגו כ״מנותק״.
   עכשיו: ״מנותק״ מוצג רק אחרי לפחות ארבעה כשלים שנמשכו 20 שניות. כל ניתוק נרשם, ומוצלב עם יומן הגשר (/diag/events, מ־1.0.21).
   נשמר בזיכרון התוסף בלבד (ss.link), בלי פרטים אישיים: שעה, נתיב הבקשה, משך, סוג הכשל והסיבה. */
(function () {
  'use strict';
  var SS = (window.SS = window.SS || {}), KEY = 'ss.link', MAX = 40, MIN_FAILS = 4, MIN_MS = 20000;
  var KIND = { timeout: 'הבקשה חיכתה ולא קיבלה תשובה', refused: 'החיבור נדחה', limit: 'אוצריא הגבילה את קצב הבקשות', transport: 'שגיאת תקשורת', bad_response: 'תשובה לא תקינה' };
  var NAMES = [[/^\/sys\/bluetooth|^\/phone\/devices/, 'חיפוש מכשירי Bluetooth'], [/^\/kiosk\//, 'בדיקת מצב הנעילה'], [/^\/rec\//, 'הקלטה'], [/^\/phone\//, 'הטלפון'], [/^\/fs\//, 'קבצים'], [/^\/sys\/wifi/, 'רשתות Wi-Fi'], [/^\/sys\/energy/, 'הגדרות החשמל'], [/^\/sys\/printers/, 'מדפסות'], [/^\/sys\/update/, 'עדכון'], [/^\/ocr|^\/pdf/, 'PDF וזיהוי טקסט']];
  function load() { try { return JSON.parse(localStorage.getItem(KEY) || '[]') || []; } catch (e) { return []; } }
  function save(l) { try { localStorage.setItem(KEY, JSON.stringify(l.slice(0, MAX))); } catch (e) { /* כלום */ } }
  function iso(ms) { return new Date(ms).toISOString().slice(0, 19) + 'Z'; }
  function what(path) { var n = NAMES.filter(function (x) { return x[0].test(path || ''); })[0]; return n ? n[1] : path || ''; }

  var cur = null, lastBoot = '', L = SS.link = {};
  /* סוג הכשל לפי מה שאוצריא החזירה */
  L.kind = function (code, msg) {
    var s = String(code || '') + ' ' + String(msg || '');
    if (/rate_limited|too_many/i.test(s)) return 'limit';
    if (/timeout|timed out/i.test(s)) return 'timeout';
    if (/refused|1225|10061|errno = 111/i.test(s)) return 'refused';
    return 'transport';
  };
  /* כשל אחד: { path, ms, kind }. מחזיר true כשצריך להתחיל לבדוק את החיבור */
  L.fail = function (f) { if (f.kind === 'limit') return false; if (!cur) { cur = { t: Date.now(), path: f.path, ms: f.ms, kind: f.kind, n: 0 }; } cur.n++; return true; };
  /* האם כבר מותר לומר ״מנותק״ */
  L.isDown = function (now) { return !!cur && cur.n >= MIN_FAILS && (now || Date.now()) - cur.t >= MIN_MS; };
  L.pending = function () { return !!cur; };

  /* הסיבה, רק לפי ראיות. d = תשובת /diag/events, או null בגשר ישן */
  L.cause = function (o, d, boot) {
    if (!d || !d.events) return ['unknown', ''];
    var a = iso(o.t - (o.ms || 0) - 2000), z = iso(o.back + 1000), ev = d.events.filter(function (e) { return e.t >= a && e.t <= z; }), has = function (k) { return ev.some(function (e) { return e.k === k; }); };
    var again = d.started >= a || boot && d.boot && boot !== d.boot;
    if (again) return has('update') ? ['update', ''] : has('crash') || has('killed') ? ['crash', ''] : has('stop') ? ['closed', ''] : ['restart', ''];
    var slow = ev.filter(function (e) { return e.k === 'slow'; }).map(function (e) { var p = e.d.split(' '); return [p[0], +p[1] || 0]; }).sort(function (x, y) { return y[1] - x[1]; })[0] || (d.busy || []).map(function (b) { return [b.path, b.ms]; }).sort(function (x, y) { return y[1] - x[1]; })[0];
    if (slow) return ['busy', slow[0]];
    return ['unknown', ''];
  };
  L.text = function (c) { return { update: 'הגשר התעדכן ועלה מחדש', crash: 'הגשר נפל ועלה מחדש', closed: 'הגשר נסגר, ואחר כך הופעל שוב', restart: 'הגשר עלה מחדש', busy: 'הגשר היה עמוס ב' + what(c[1]), down: 'הגשר אינו פועל', unknown: 'לא ידוע' }[c[0]] || 'לא ידוע'; };

  /* הגשר ענה. h = /health. ניתוק שהסתיים נרשם עם הסיבה */
  L.ok = async function (h, call) {
    var boot = lastBoot, o = cur; if (h && h.boot) lastBoot = h.boot; if (!o) return null; cur = null; o.back = Date.now(); o.shown = !!o.shown;
    if (o.n < 2 && !(boot && h && h.boot && boot !== h.boot)) return null; /* כשל בודד שלא חזר: לא ניתוק */
    var d = null; try { d = await call('/diag/events', { since: iso(o.t - 120000) }, { timeoutMs: 8000 }); } catch (e) { d = null; }
    o.why = L.cause(o, d, boot); o.old = !d; var l = load(); l.unshift(o); save(l); return o;
  };
  L.shown = function () { if (cur) cur.shown = true; };
  L.list = load;
  L.clear = function () { save([]); };
  /* לדיווח: שורה לכל ניתוק */
  L.report = function () { return load().slice(0, 12).map(function (o) { return iso(o.t) + ' ' + (o.path || '') + ' ' + o.kind + ' ' + Math.round((o.ms || 0) / 100) / 10 + 's fails=' + o.n + ' back=' + Math.round((o.back - o.t) / 1000) + 's cause=' + o.why.join(':') + (o.old ? ' (old bridge)' : ''); }).join('\n'); };
  L.html = function (ui) {
    var l = load(); return '<div class="card"><div class="card-title-row"><div class="card-title">יומן החיבור</div>' + (l.length ? '<button class="btn btn-text" data-act="link-clear">ניקוי</button>' : '') + '</div>' + (l.length ? '<ul class="list">' + l.slice(0, 12).map(function (o) { var d = new Date(o.t); return '<li class="list-item"><span class="li-text"><b>' + ui.esc(L.text(o.why)) + '</b><span class="muted small"><bdi>' + ui.esc(d.toLocaleDateString('he-IL') + ' ' + d.toTimeString().slice(0, 5)) + '</bdi> · ' + ui.esc(KIND[o.kind] || '') + ' · חזר אחרי <bdi>' + Math.max(1, Math.round((o.back - o.t) / 1000)) + '</bdi> שניות</span></span></li>'; }).join('') + '</ul>' : '<p class="muted">לא נרשמו ניתוקים.</p>') + '<p class="muted small">הסיבה נקבעת לפי יומן הגשר, מגרסה 1.0.21. כשאין הוכחה כתוב ״לא ידוע״.</p></div>';
  };
})();

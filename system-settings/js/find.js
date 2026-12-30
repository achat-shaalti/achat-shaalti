/* find.js — חיפוש בתוך ההגדרות עצמן (#481): לא רק שמות הטאבים, אלא כל כותרת, מתג, כפתור ורשימה שבתוכם.
   הטאבים נטענים לפי הצורך, ורק אחרי שמתחילים לחפש; מחפשים במה שמוצג בהם בפועל, ולכן החיפוש תמיד מעודכן.
   מוצא גם בלי אותיות שימוש, בלי גרשיים ואותיות סופיות, עם שגיאת הקלדה קלה, ולפי מילים קרובות. */
(function () {
  'use strict';
  var SS = window.SS || {}, ui = SS.ui, warmed = {}, queue = null, onStep = null;
  var SEL = '.card-title,h3,h4,label,summary,button,b,.row-title,.field-label,.health-text b,option,[role=switch]';
  var SYN = [['קול', 'שמע', 'ווליום', 'עוצמה', 'רמקול', 'אוזניות', 'מיקרופון', 'השתקה'], ['אינטרנט', 'רשת', 'ווייפיי', 'וויפי', 'אלחוטי', 'wifi', 'wi-fi', 'חיבור'], ['בלוטוס', 'בלוטות', 'bluetooth', 'צימוד'], ['מסך', 'תצוגה', 'בהירות', 'רזולוציה', 'צג', 'תאורה'], ['לילה', 'כהה', 'חשוך', 'אור לילה'], ['סיסמה', 'קוד', 'סיסמא', 'נעילה', 'חסימה', 'קיוסק'], ['שינה', 'סוללה', 'חשמל', 'תרדמת', 'אנרגיה', 'כיבוי'], ['מדפסת', 'הדפסה', 'סורק'], ['שעון', 'זמן', 'תאריך', 'שעה', 'אזור זמן'], ['מקלדת', 'שפה', 'קיצורים', 'מקשים'], ['עכבר', 'סמן', 'משטח מגע', 'גלילה'], ['גיבוי', 'שחזור', 'ייצוא', 'ייבוא'], ['דיסק', 'אחסון', 'usb', 'החסן נייד', 'כונן'], ['שומר מסך', 'מנוחה', 'זמני היום'], ['עדכון', 'גרסה', 'שדרוג']];
  function norm(s) { return String(s || '').toLowerCase().replace(/[\u0591-\u05C7״׳"'`.,:;!?()\[\]{}\u200e\u200f]/g, '').replace(/[ךםןףץ]/g, function (c) { return { 'ך': 'כ', 'ם': 'מ', 'ן': 'נ', 'ף': 'פ', 'ץ': 'צ' }[c]; }).replace(/[-–—_/\\]+/g, ' ').replace(/\s+/g, ' ').trim(); }
  function stem(w) { return w.length > 3 ? w.replace(/^[הובלמשכ](?=.{3})/, '') : w; }
  function near(a, b) { // הבדל של אות אחת
    if (a.length < 4 || Math.abs(a.length - b.length) > 1) return false; var i = 0, j = 0, d = 0;
    while (i < a.length && j < b.length) { if (a[i] === b[j]) { i++; j++; continue; } if (++d > 1) return false; if (a.length > b.length) i++; else if (a.length < b.length) j++; else { i++; j++; } } return d + (a.length - i) + (b.length - j) <= 1;
  }
  var syn = SYN.map(function (g) { return g.map(norm); });
  function word(w, hay, words) {
    if (hay.indexOf(w) >= 0) return words.indexOf(w) >= 0 ? 4 : 3; var s = stem(w); if (s.length > 2 && hay.indexOf(s) >= 0) return 2.5;
    if (words.some(function (x) { return near(w, x) || near(s, stem(x)); })) return 1.5;
    return syn.some(function (g) { return g.some(function (x) { return x === w || stem(x) === s; }) && g.some(function (x) { return words.indexOf(x) >= 0 || x.indexOf(' ') > 0 && hay.indexOf(x) >= 0; }); }) ? 1 : 0;
  }
  // 0 = לא מתאים. כל מילה בחיפוש צריכה להתאים
  function match(q, text) { var hay = norm(text), words = hay.split(' '), t = 0, l = norm(q).split(' ').filter(Boolean); if (!l.length) return 0; for (var i = 0; i < l.length; i++) { var x = word(l[i], hay, words); if (!x) return 0; t += x; } return t / l.length + (hay.indexOf(norm(q)) === 0 ? 1 : 0); }
  function text(e) { return ((e.getAttribute('aria-label') || '') || e.textContent || e.title || '').replace(/\s+/g, ' ').trim(); }
  function sections() { return (SS.sections || []).filter(function (s) { return !SS.sectionVisible || SS.sectionVisible(s.id); }); }
  function where(e, body) { var c = e.closest('.card,section,details'), t = c && body.contains(c) && c.querySelector('.card-title,h3,summary'); return t && t !== e && !t.contains(e) ? text(t) : ''; }
  function search(q, max) {
    var out = [], seen = {}; sections().forEach(function (s) {
      if (!warmed[s.id]) return; var v = SS.viewOf(s.id); if (!v) return;
      v.body.querySelectorAll(SEL).forEach(function (e) {
        var hid = e.closest('[hidden]'); if (hid && v.body.contains(hid)) return; var t = text(e); if (t.length < 2 || t.length > 110) return; var w = where(e, v.body), z = match(q, t), k = s.id + '|' + t; if (!z) { z = match(q, t + ' ' + w + ' ' + s.title); if (!z || match(q, w + ' ' + s.title)) return; z -= .8; } if (seen[k]) return; seen[k] = 1;
        out.push({ score: z, id: s.id, text: t, where: s.title + (w ? ' › ' + w : ''), icon: s.icon });
      });
    });
    return out.sort(function (a, b) { return b.score - a.score || a.text.length - b.text.length; }).slice(0, max || 20);
  }
  // טעינת הטאבים ברקע, אחד אחרי השני, ורענון התוצאות אחרי כל אחד
  function warm(cb) {
    if (cb) onStep = cb; if (queue) return; queue = sections().filter(function (s) { return !warmed[s.id]; }); if (!queue.length) { queue = null; return; }
    (async function () { while (queue.length) { var s = queue.shift(), v = SS.viewOf(s.id); if (v) await Promise.race([v.loading, new Promise(function (r) { setTimeout(r, 4000); })]); warmed[s.id] = 1; step(); } queue = null; step(); })();
  }
  function step() { var q = document.getElementById('nav-q'); if (q && q.value.trim().length > 1 && SS.refreshNav) SS.refreshNav(); if (onStep) try { onStep(); } catch (e) { onStep = null; } }
  function go(d) {
    if (!d) return; SS.show(d.id); var v = SS.viewOf(d.id), n = 0; (function look() {
      var e = Array.prototype.filter.call(v.body.querySelectorAll(SEL), function (x) { return text(x) === d.text; })[0]; if (!e) { if (++n < 12) setTimeout(look, 250); return; }
      var c = e.closest('.k-off'), b = c && v.body.querySelector('[data-ktab-btn="' + c.dataset.ktab + '"]'); if (b) b.click(); for (var p = e.closest('details'); p; p = p.parentElement && p.parentElement.closest('details')) p.open = true;
      setTimeout(function () { var t = e.tagName === 'OPTION' ? e.closest('select') : e; t.scrollIntoView({ block: 'center', behavior: 'smooth' }); var f = t.closest('label,.row,.setting,.health-row') || t; f.classList.add('find-hit'); setTimeout(function () { f.classList.remove('find-hit'); }, 2600); var i = t.matches('button,select,input') ? t : t.querySelector('input,select,button'); if (i) try { i.focus({ preventScroll: true }); } catch (x) {} }, 60);
    })();
  }
  SS.find = { match: match, search: search, warm: warm, go: go, busy: function () { return !!queue; }, norm: norm };
})();

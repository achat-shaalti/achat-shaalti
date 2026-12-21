/* נעילה בסיסמה בפתיחה. הסיסמה נשמרת כגיבוב (SHA-256 עם מלח) באחסון המקומי של התוסף, לא כטקסט.
   שכחתם? ״איפוס״ מוחק את הדואר השמור במחשב הזה ואת הסיסמה (החשבון עצמו לא נפגע). */
(function () {
  'use strict';
  var K = 'mx-lock', ov = null;
  function hex(buf) { return Array.prototype.map.call(new Uint8Array(buf), function (b) { return ('0' + b.toString(16)).slice(-2); }).join(''); }
  function hash(pw, salt) { return crypto.subtle.digest('SHA-256', new TextEncoder().encode(salt + '|' + pw)).then(hex); }
  function get() { try { return JSON.parse(localStorage.getItem(K) || 'null'); } catch (e) { return null; } }
  function css() {
    var s = document.createElement('style');
    s.textContent = '#mxLock{position:fixed;inset:0;z-index:2147483000;background:var(--color-surface,#fff);display:flex;align-items:center;justify-content:center;font-family:inherit}' +
      '#mxLock form{display:flex;flex-direction:column;gap:.6em;min-width:16em;max-width:22em;padding:1.4em;border:1px solid var(--color-outline-variant,#ccc);border-radius:var(--radius-md,6px);background:var(--color-surface-container-low,#fafafa)}' +
      '#mxLock h2{margin:0 0 .2em;font-size:1.15em}#mxLock input{font:inherit;padding:.45em .6em;border:1px solid var(--color-outline,#999);border-radius:var(--radius-sm,4px)}' +
      '#mxLock button{font:inherit;padding:.45em .8em;border-radius:var(--radius-sm,4px);border:1px solid var(--color-primary,#555);background:var(--color-primary,#555);color:var(--color-on-primary,#fff);cursor:pointer}' +
      '#mxLock .mx-l2{background:none;color:var(--color-primary,#555);border:0;text-decoration:underline;font-size:.85em}#mxLock .mx-err{color:var(--color-error,#b00);font-size:.9em;min-height:1.2em;margin:0}';
    document.head.appendChild(s);
  }
  function show() {
    var st = get(), first = !st;
    ov = document.createElement('div'); ov.id = 'mxLock';
    ov.innerHTML = '<form autocomplete="off"><h2>' + (first ? 'בחירת סיסמה' : 'נעול') + '</h2>' +
      (first ? '<p style="margin:0">בחרו סיסמה פשוטה שתידרש בכל פתיחה.</p>' : '') +
      '<input type="password" id="mxPw" placeholder="סיסמה" required>' + (first ? '<input type="password" id="mxPw2" placeholder="שוב, לאימות" required>' : '') +
      '<p class="mx-err" id="mxErr"></p><button type="submit">' + (first ? 'שמירה וכניסה' : 'כניסה') + '</button>' +
      (first ? '' : '<button type="button" class="mx-l2" id="mxReset">שכחתי — איפוס (מוחק את הדואר השמור במחשב הזה)</button>') + '</form>';
    document.body.appendChild(ov);
    var f = ov.querySelector('form'), err = ov.querySelector('#mxErr'); ov.querySelector('#mxPw').focus();
    f.addEventListener('submit', function (e) {
      e.preventDefault();
      var pw = ov.querySelector('#mxPw').value;
      if (first) {
        if (pw.length < 3) { err.textContent = 'לפחות 3 תווים'; return; }
        if (pw !== ov.querySelector('#mxPw2').value) { err.textContent = 'הסיסמאות אינן זהות'; return; }
        var salt = Math.random().toString(36).slice(2);
        hash(pw, salt).then(function (h) { localStorage.setItem(K, JSON.stringify({ s: salt, h: h })); ov.remove(); });
      } else hash(pw, st.s).then(function (h) { if (h === st.h) ov.remove(); else { err.textContent = 'סיסמה שגויה'; ov.querySelector('#mxPw').select(); } });
    });
    var r = ov.querySelector('#mxReset');
    if (r) r.addEventListener('click', function () {
      if (!window.confirm('האיפוס מוחק מהמחשב הזה את הדואר השמור ואת הסיסמה. להמשיך?')) return;
      try { indexedDB.deleteDatabase('mx-mail'); } catch (e) {}
      localStorage.removeItem(K); ov.remove(); show();
    });
  }
  window.MXLock = { reset: function () { localStorage.removeItem(K); } };
  function start() { css(); show(); }
  if (document.body) start(); else document.addEventListener('DOMContentLoaded', start);
})();

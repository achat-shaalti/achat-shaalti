/* נעילה בסיסמה קבועה בכל פתיחה. הסיסמה נבדקת מול גיבוב (SHA-256), לא נשמרת כטקסט. */
(function () {
  'use strict';
  var H = '03ac674216f3e15c761ee1a5e255f067953623c8b388b4459e13f978d7c846f4';
  function hex(buf) { return Array.prototype.map.call(new Uint8Array(buf), function (b) { return ('0' + b.toString(16)).slice(-2); }).join(''); }
  function css() {
    var s = document.createElement('style');
    s.textContent = '#mxLock{position:fixed;inset:0;z-index:2147483000;background:var(--color-surface,#fff);display:flex;align-items:center;justify-content:center;font-family:inherit}' +
      '#mxLock form{display:flex;flex-direction:column;gap:.6em;min-width:16em;padding:1.4em;border:1px solid var(--color-outline-variant,#ccc);border-radius:var(--radius-md,6px);background:var(--color-surface-container-low,#fafafa)}' +
      '#mxLock h2{margin:0;font-size:1.15em}#mxLock input{font:inherit;padding:.45em .6em;border:1px solid var(--color-outline,#999);border-radius:var(--radius-sm,4px)}' +
      '#mxLock button{font:inherit;padding:.45em .8em;border-radius:var(--radius-sm,4px);border:1px solid var(--color-primary,#555);background:var(--color-primary,#555);color:var(--color-on-primary,#fff);cursor:pointer}' +
      '#mxLock .mx-err{color:var(--color-error,#b00);font-size:.9em;min-height:1.2em;margin:0}';
    document.head.appendChild(s);
  }
  function show() {
    var ov = document.createElement('div'); ov.id = 'mxLock';
    ov.innerHTML = '<form autocomplete="off"><h2>נעול</h2><input type="password" id="mxPw" placeholder="סיסמה" required><p class="mx-err" id="mxErr"></p><button type="submit">כניסה</button></form>';
    document.body.appendChild(ov);
    var pw = ov.querySelector('#mxPw'), err = ov.querySelector('#mxErr'); pw.focus();
    ov.querySelector('form').addEventListener('submit', function (e) {
      e.preventDefault();
      crypto.subtle.digest('SHA-256', new TextEncoder().encode(pw.value)).then(function (b) {
        if (hex(b) === H) ov.remove(); else { err.textContent = 'סיסמה שגויה'; pw.select(); }
      });
    });
  }
  function start() { try { localStorage.removeItem('mx-lock'); } catch (e) {} css(); show(); }
  if (document.body) start(); else document.addEventListener('DOMContentLoaded', start);
})();

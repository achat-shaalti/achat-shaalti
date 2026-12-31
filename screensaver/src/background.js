/* שומר מסך – מנוע רקע – חד בדרא – v2.4.0
   2.3.2: בקשת פתיחה נרשמת ב-ss_req; הדף מתעלם מפתיחה משוחזרת (#446).
   2.1.0: זמן חוסר פעילות של Windows דרך הגשר (הקלדה וגלילה בכל מקום), ובסיום חוזרים לכרטיסייה שהייתה פעילה.
   פעילות נקבעת לפי אירועי הקורא וגם לפי שינוי במצב הקורא (ספר, מיקום, כרטיסיות).
   שומר המסך נפתח רק אחרי הזמן שהוגדר ללא שום שינוי, ואם הוגדר – רק כשספר פתוח. */
(function(){
'use strict';
var D={enabled:true,idleMin:2,runMin:10,onlyInBook:true,quiet:false,quietFrom:'12:00',quietTo:'13:30'};
var LANG='he';
function normLang(l){l=String(l||'').toLowerCase();return /^en/.test(l)?'en':'he'}
async function detectLang(p){
  try{var pref=localStorage.getItem('ss.lang');if(pref==='en'||pref==='he'){LANG=pref;return}}catch(e){}
  var l=p&&p.app&&(p.app.language||p.app.locale);
  if(!l){try{var r=await call('app.getLocale',{}),d=r&&(r.data||r);l=d&&(d.locale||d.languageCode||d.language||d)}catch(e){}}
  if(l)LANG=normLang(l);
}
function tr(h,e){return LANG==='en'?e:h}
function inQuiet(s){if(!s.quiet)return false;var n=new Date(),t=('0'+n.getHours()).slice(-2)+':'+('0'+n.getMinutes()).slice(-2),f=s.quietFrom,u=s.quietTo;return f<=u?(t>=f&&t<u):(t>=f||t<u)}
var last=Date.now(),shownAt=0,sig='',lastEn=null,GRACE=10000,TICK=5000;
function call(m,p){try{return Otzaria.call(m,p||{})}catch(e){return Promise.resolve({success:false})}}
async function get(k){try{var r=await call('storage.get',{key:k});return(r&&r.success)?r.data:null}catch(e){return null}}
var BP=[47917,47918,47919,47920,47921],bport=null;
async function sysIdle(){   /* זמן מאז ההקשה/תנועת העכבר האחרונה במחשב, מהגשר "אחת שאלתי" (אם מותקן) */
  var ports=bport?[bport]:BP;
  for(var i=0;i<ports.length;i++){try{var c=new AbortController(),t=setTimeout(function(){c.abort()},1500);
    var r=await fetch('http://127.0.0.1:'+ports[i]+'/health',{headers:{'X-Otzaria-Bridge':'1'},signal:c.signal});clearTimeout(t);
    var j=await r.json(),d=j&&(j.data||j);if(d&&d.name==='otzaria-bridge'){bport=ports[i];return typeof d.idleMs==='number'?d.idleMs:null}}catch(e){}}
  bport=null;return null;
}
function bump(){var n=Date.now();if(shownAt&&n-shownAt<GRACE)return;last=n}
['reader.current_ref_changed','reader.current_book_changed','reader.sectionContentChanged','reader.selection_changed','navigation.changed','workspace.changed','settings.changed','reader.toolbar_item_clicked'].forEach(function(e){try{Otzaria.on(e,bump)}catch(x){}});
async function poll(){
  var r=await call('reader.getCurrentState');if(!(r&&r.success&&r.data))return null;var d=r.data;
  var s=JSON.stringify([d.currentId,d.currentBookId,d.currentIndex,d.currentRef,(d.openTabs||[]).map(function(t){return[t.id,t.toolId,t.index,t.currentRef,t.isSelf]})]);
  if(sig&&s!==sig)bump();sig=s;return d;
}
async function tick(){
  try{
    var st=Object.assign({},D,(await get('settings'))||{}),en=await get('ss_enabled');if(typeof en==='boolean')st.enabled=en;
    if(lastEn!==null&&lastEn!==st.enabled)call('notifications.showInApp',{message:st.enabled?tr('שומר המסך הופעל','Screensaver turned on'):tr('שומר המסך כובה','Screensaver turned off'),type:st.enabled?'success':'info'});
    lastEn=st.enabled;
    var d=await poll();if(!st.enabled)return;
    var dis=(await get('ss_dismiss'))||0;if(shownAt&&dis>shownAt){shownAt=0;last=Date.now()}
    if(shownAt)return;
    if(inQuiet(st))return;
    var si=await sysIdle();if(si!=null&&si<st.idleMin*60000){last=Math.max(last,Date.now()-si);return}
    if(Date.now()-Math.max(last,dis)<st.idleMin*60000)return;
    if(st.onlyInBook&&!(d&&d.currentType))return;   /* באמצע חיפוש/כלי אחר – לא מפריעים */
    /* 2.3.1 (#436): הכרטיסייה הפעילה נשמרת לפי המזהה בלבד. עד עכשיו נדרשה גם התאמה של המקום בספר,
       וכשהיא נכשלה לא נשמר כלום, ובסגירה אוצריא עברה לכרטיסייה השכנה. גיבוי: לפי המיקום ברשימה */
    var ret=null;if(d&&d.openTabs){var tb=d.openTabs;for(var i=0;i<tb.length;i++){if(!tb[i].isSelf&&tb[i].id!=null&&tb[i].id===d.currentId){ret={i:i,id:tb[i].id};break}}
      if(!ret&&typeof d.currentIndex==='number'&&tb[d.currentIndex]&&!tb[d.currentIndex].isSelf)ret={i:d.currentIndex,id:tb[d.currentIndex].id}}
    await call('storage.set',{key:'ss_return',value:ret});
    shownAt=Date.now();await call('storage.set',{key:'ss_req',value:shownAt});   /* 2.3.2 (#446) */
    var r=await call('plugin.openSelf',{param:{screensaver:true}});
    if(!(r&&r.success&&r.data)){shownAt=0;last=Date.now()}
  }catch(e){}
}
async function tbState(){var en=await get('ss_enabled'),on=(en!==false);return{title:on?tr('שומר מסך פעיל – לחצו לכיבוי','Screensaver active – click to turn off'):tr('שומר מסך כבוי – לחצו להדלקה','Screensaver off – click to turn on'),icon:on?'weather_moon_24_filled':'weather_moon_24_regular'}}
async function reg(){var s=await tbState();await call('reader.addToolbarItem',{id:'ss-toggle',title:s.title,icon:s.icon})}
async function toggle(){
  var en=await get('ss_enabled');await call('storage.set',{key:'ss_enabled',value:(en===false)});
  var s=await tbState();await call('reader.updateToolbarItem',{id:'ss-toggle',patch:{title:s.title,icon:s.icon}});last=Date.now();tick();
}
try{Otzaria.on('reader.toolbar_item_clicked',function(d){if(d&&d.itemId==='ss-toggle')toggle()})}catch(e){}
Otzaria.on('plugin.boot',function(p){last=Date.now();detectLang(p).then(reg);setInterval(tick,TICK)});
})();

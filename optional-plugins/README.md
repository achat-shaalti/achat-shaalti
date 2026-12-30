# התוספים שנארזים בגשר

הרשימה: `bundled.json`. כל תוסף מוצמד ל־commit או לקובץ בשחרור עם SHA-256. הקבצים עצמם אינם בריפו: `tools/bundle-plugins.py` מביא אותם בזמן הבנייה.

- **לפני כל שחרור:** `python3 tools/bundle-plugins.py --update`, ו־commit של `bundled.json`.
- **בנייה מקומית:** `python3 tools/bundle-plugins.py`.

מה עושים איתם:

- **חלון ״אחת שאלתי״** (`bridge/Home`) פורס את כולם, ומתקין גרסה חדשה כשיש. אפשר להסיר כל אחד.
- **באוצריא** מוצעים רק ״שומר מסך״ ו״אברך״, לפי תיבות הסימון (`--with-screensaver`, `--with-avrech`). לפני ההתקנה הגשר מביא את הגרסה האחרונה מ־GitHub (`Installer.RefreshOptional`); בלי אינטרנט מותקן העותק שנארז.

תוספים גדולים (״עינים למקרא״, ״ספריית PDF+OCR״) ו״מצב קריאה״ אינם נארזים. החלון מוריד אותם בפתיחה הראשונה. הרשימה המלאה: `bridge/Home/HomeCatalog.cs`.

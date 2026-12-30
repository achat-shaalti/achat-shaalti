# רישוי — אחת שאלתי

- **ברירת מחדל (מהגרסה שאחרי 3.7.0):** PolyForm Noncommercial 1.0.0. הקוד פתוח לשימוש אישי ולא-מסחרי.
- **גרסאות עד 3.7.0:** MIT.
- **קוד של תורמים חיצוניים שנכנס תחת MIT לפני המעבר:** נשאר תחת MIT.
  - YairDaniel11: ה-PRs עד #53, וענף n-advanced-build עד הקומיט שמוזג ל-next (02ecea3).
  - arye000001-boop: מנוע ה-OCR הישיר (bridge/OneOcrApi.cs, bridge/SnipApi.cs ונלווים).
- **תרומות חדשות מהמעבר והלאה:** מתקבלות תחת PolyForm Noncommercial (הרישיון הנכנס זהה לרישיון היוצא).
- **צד שלישי:** pdf.js (Apache-2.0), jszip (MIT/GPL), Zmanim/KosherJava (LGPL-2.1). כל אחד נשאר תחת הרישיון שלו.
- **OCR:** קבצי המנוע של Microsoft (oneocr.dll, onnxruntime.dll, oneocr.onemodel) נטענים ממערכת ההפעלה ואינם מופצים עם התוכנה.

## 1.0.17 — חלון ״אחת שאלתי״
- **Microsoft.Web.WebView2** (NuGet), רישיון BSD-3-Clause של Microsoft. המנוע עצמו הוא רכיב של Windows ואינו נארז.
- **אוצריא:** הגרסה הנוכחית ברישיון Personal Use 1.0, שאינו מתיר להשתמש בקוד במוצר שמופץ. לכן לא הועתק ממנה קוד: `bridge/Home` נכתב מאפס לפי התיעוד הציבורי לתוספים.


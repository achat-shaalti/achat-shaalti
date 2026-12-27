# תוספים מוצעים

תוספים של חד בדרא שאינם חלק מ"אחת שאלתי", ומוצעים בהתקנה (לא חובה):

- `otzaria-screensaver.otzplugin` — **שומר מסך** 2.0.1 (קובץ מוכן, כמו בחנות של חד בדרא; המקור בענף `screensaver`). חייב להיות גבוה מ-2.0.0 שהופץ ב-v1.0.8.
- `otzaria-avrech.otzplugin` — **אברך** 0.11.0 (מתוך [Hadabadra/Prayer-pointA](https://github.com/Hadabadra/Prayer-pointA/releases/tag/kollel-latest)). תיבת הסימון שלו כבויה בהתחלה (`--with-avrech`).

איך זה עובד: הגשר מטמיע את הקבצים כמשאב `optional.*`, פורס אותם ל-`%LOCALAPPDATA%\OtzariaBridge\plugins\optional`,
ומתקין אותם באוצריא רק אם המשתמש בחר: במתקין — תיבת הסימון "להתקין גם את התוסף שומר מסך" (`--with-screensaver`);
בהתקנה ידנית (`--install`) — שאלה כן/לא. "התקן/עדכן את התוספים" במגש לא נוגע בתיקייה הזו.

לעדכון: להחליף את הקובץ כאן בגרסה החדשה ולדחוף ל-next.

תוסף מוצע חדש: מוסיפים שורה ל-`OptionalPlugins` ב-`bridge/Installer.cs`, ומשימה ב-`installer/OtzariaBridge.iss` (`OptionalArgs`).

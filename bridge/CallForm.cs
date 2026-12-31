using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace OtzariaBridge;

/// <summary>
/// חלונית השיחה (עיצוב חדש ב-1.0.22): מעל כל התוכנות, בלי לקחת את המיקוד מהתוכנה שעובדים בה. נגררת, מתכווצת לשורה אחת, וזוכרת את המקום.
/// מי מתקשר ומה ההקשר שלו (מ"אברך"), כפתורים עגולים, המתנה עם קול, הערה תוך כדי שיחה, הקלטה, ובקשה להזכיר לחזור.
/// רק שורת ההערה מקבלת מיקוד, וגם זה רק כשלוחצים עליה.
/// </summary>
internal sealed class CallForm : Form
{
    /// <summary>כפתור עגול עם סמל ושם מתחתיו</summary>
    internal sealed class Round : Control
    {
        public enum Look { Plain, Good, Bad, On }
        private readonly string _glyph; private readonly Look _look; private bool _over, _down; private readonly bool _slash;
        public Round(string glyph, string text, Look look, Action click, bool slash = false)
        {
            _glyph = glyph; _look = look; _slash = slash; Text = AccessibleName = text; AccessibleRole = AccessibleRole.PushButton; TabStop = false; Cursor = Cursors.Hand;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            SetStyle(ControlStyles.Selectable, false); BackColor = Color.Transparent; Click += (_, _) => click();
        }
        protected override void OnMouseEnter(EventArgs e) { _over = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _over = _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            float k = DeviceDpi / 96f; int d = (int)(44 * k); var c = new RectangleF((Width - d) / 2f, 1, d, d);
            Color back = _look switch { Look.Good => Green, Look.Bad => Red, Look.On => UiStyle.Gold, _ => Color.White };
            if (_down) back = ControlPaint.Dark(back, 0.02f); else if (_over) back = _look == Look.Plain ? Color.FromArgb(247, 240, 224) : ControlPaint.Light(back, 0.25f);
            using (var b = new SolidBrush(back)) g.FillEllipse(b, c);
            if (_look == Look.Plain) using (var p = new Pen(UiStyle.Line, Math.Max(1, k))) g.DrawEllipse(p, c);
            Color ink = _look == Look.Plain ? UiStyle.GoldText : Color.White;
            using (var f = new Font(Icons, 18 * k, GraphicsUnit.Pixel)) using (var b = new SolidBrush(ink)) using (var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) g.DrawString(_glyph, f, b, new RectangleF(c.X, c.Y + k, c.Width, c.Height), sf);
            if (_slash) using (var p = new Pen(ink, 2 * k)) g.DrawLine(p, c.X + 13 * k, c.Y + 13 * k, c.Right - 13 * k, c.Bottom - 13 * k);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(0, d + (int)(4 * k), Width, Height - d - (int)(4 * k)), Ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | (Lang.En ? 0 : TextFormatFlags.RightToLeft));
        }
    }

    /// <summary>עיגול עם ראשי התיבות של השם. בלי שם: סמל של טלפון</summary>
    private sealed class Avatar : Control
    {
        public Avatar() { SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; g.Clear(UiStyle.Page); float k = DeviceDpi / 96f;
            using (var b = new SolidBrush(Color.FromArgb(243, 229, 196))) g.FillEllipse(b, 0, 0, Width - 1, Height - 1);
            bool has = Text.Length > 0; using var f = has ? new Font("Segoe UI", 15 * k, FontStyle.Bold, GraphicsUnit.Pixel) : new Font(Icons, 19 * k, GraphicsUnit.Pixel);
            using var ink = new SolidBrush(UiStyle.GoldText); using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(has ? Text : "\uE717", f, ink, new RectangleF(0, k, Width, Height), sf);
        }
    }

    private static readonly Color Green = Color.FromArgb(46, 125, 72), Red = Color.FromArgb(178, 48, 42), Ink = Color.FromArgb(58, 48, 32);
    private static string _icons;
    private static string Icons => _icons ??= FontFamily.Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

    private static CallForm _f;
    private static string _hidden = ""; // השיחה שהמשתמש הסתיר
    private static (string File, string Number, string Name) _rec; // הקלטה שהתחילה מהחלונית
    private readonly Avatar _av = new();
    private readonly Label _who = Lbl(Ink), _state = Lbl(Color.FromArgb(110, 98, 78)), _info = Lbl(Ink);
    private readonly Label _small = Lbl(UiStyle.GoldText), _close = Lbl(UiStyle.GoldText);
    private readonly TextBox _note = new() { BorderStyle = BorderStyle.FixedSingle, MaxLength = 600, BackColor = Color.White };
    private readonly List<Control> _btns = new();
    private string _key = "", _number = "", _name = "", _later = ""; private bool _more, _busy; private Point _drag;
    private static bool Mini { get => Config.Get("phone.popup.mini", false); set { Config.Set("phone.popup.mini", value); Config.Save(); } }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= 0x08000000 | 0x00000080 | 0x00000008; p.ClassStyle |= 0x20000; return p; } } // NOACTIVATE, TOOLWINDOW, TOPMOST, וצל
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); try { int round = 2; DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { } }

    private static Label Lbl(Color c) => new() { AutoSize = false, AutoEllipsis = true, UseMnemonic = false, ForeColor = c, BackColor = Color.Transparent, TextAlign = ContentAlignment.MiddleLeft };

    internal CallForm()
    {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.None; DoubleBuffered = true;
        BackColor = UiStyle.Page; AccessibleName = Text = Lang.T("שיחה", "Call"); RightToLeft = Lang.En ? RightToLeft.No : RightToLeft.Yes;
        _small.TextAlign = _close.TextAlign = ContentAlignment.MiddleCenter; _small.Cursor = _close.Cursor = Cursors.Hand; _close.Text = "\uE8BB"; _small.AutoEllipsis = _close.AutoEllipsis = false;
        _close.AccessibleName = Lang.T("הסתרה. השיחה נמשכת", "Hide. The call goes on"); _small.AccessibleName = Lang.T("הקטנה או הגדלה", "Shrink or expand");
        _small.Click += (_, _) => { Mini = !Mini; Redraw(); }; _close.Click += (_, _) => { SaveNote(); _hidden = Id(PhoneLine.State()); Hide(); };
        _note.PlaceholderText = Lang.T("הערה לשיחה", "Note on this call"); _note.AccessibleName = _note.PlaceholderText;
        // החלון אינו מקבל מיקוד בלחיצה, ולכן מבקשים אותו כאן במפורש, רק בשביל הכתיבה
        _note.MouseDown += (_, _) => { Activate(); _note.Focus(); };
        _note.KeyDown += (_, e) => { if (e.KeyCode != Keys.Enter) return; e.SuppressKeyPress = true; SaveNote(); _note.PlaceholderText = Lang.T("ההערה נשמרה. אפשר להוסיף עוד", "Saved. You can add more"); };
        _info.Paint += (_, e) => { using var p = new Pen(UiStyle.Line); e.Graphics.DrawRectangle(p, 0, 0, _info.Width - 1, _info.Height - 1); }; _info.BackColor = Color.White;
        Controls.AddRange(new Control[] { _av, _who, _state, _small, _close, _info, _note });
        foreach (Control c in new Control[] { this, _av, _who, _state, _info })
        {
            c.MouseDown += (_, e) => _drag = e.Location;
            c.MouseMove += (_, e) => { if (e.Button == MouseButtons.Left) Location = new Point(Location.X + e.X - _drag.X, Location.Y + e.Y - _drag.Y); };
            c.MouseUp += (_, _) => { Config.Set("phone.popup.x", Left); Config.Set("phone.popup.y", Top); Config.Save(); };
        }
        Paint += (_, e) => { using var p = new Pen(UiStyle.Gold); e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1); };
    }

    private void Put()
    {
        var a = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea;
        var p = new Point(Config.Get("phone.popup.x", a.Right - Width - 16), Config.Get("phone.popup.y", a.Bottom - Height - 16));
        // מסך שנותק: חוזרים למסך הראשי. חלונית שגדלה ויצאה מהמסך: נכנסת חזרה
        var scr = Screen.AllScreens.FirstOrDefault(s => s.WorkingArea.Contains(new Rectangle(p, new Size(60, 30))));
        if (scr == null) p = new Point(a.Right - Width - 16, a.Bottom - Height - 16);
        else { var w = scr.WorkingArea; p = new Point(Math.Max(w.Left, Math.Min(p.X, w.Right - Width)), Math.Max(w.Top, Math.Min(p.Y, w.Bottom - Height))); }
        Location = p;
    }

    private static string Id(PhoneLine.Snapshot c) => c.Number + "|" + c.Direction;
    public static void Reveal() { _hidden = ""; }

    /// <summary>נקרא כל שנייה. null = אין שיחה</summary>
    public static void Update(PhoneLine.Snapshot c, bool show)
    {
        if (c == null || c.Call.Length == 0) { _hidden = ""; RecDone(); }
        if (_f == null && !show) return;
        Tray.Invoke(() =>
        {
            if (!show || _hidden == Id(c))
            {
                if (_f is { IsDisposed: false }) { if (c == null || c.Call.Length == 0) { _f.SaveNote(); _f._more = false; _f._later = ""; _f._key = ""; } if (_f.Visible) _f.Hide(); }
                return;
            }
            if (_f == null || _f.IsDisposed) _f = new CallForm();
            var w = PhoneWatch.Who(c.Number);
            _f.Draw(c, w.Name, w.Sub, w.Note, PhoneAuto.Handling, HoldSound.Kind, PhoneWatch.InQuiet());
            if (!_f.Visible) { _f.Put(); _f.Show(); }
        });
    }

    private void Redraw() { _key = ""; var c = PhoneLine.State(); if (c.Call.Length == 0) return; var w = PhoneWatch.Who(c.Number); Draw(c, w.Name, w.Sub, w.Note, PhoneAuto.Handling, HoldSound.Kind, PhoneWatch.InQuiet()); if (Visible) Put(); }

    /// <summary>ראשי תיבות: האות הראשונה של שתי המילים הראשונות</summary>
    internal static string Initials(string name) => string.Concat((name ?? "").Split(new[] { ' ', '-', '.' }, StringSplitOptions.RemoveEmptyEntries).Where(w => char.IsLetter(w[0])).Take(2).Select(w => w[0]));
    private static string Time(int s) => (s >= 3600 ? s / 3600 + ":" + (s / 60 % 60).ToString("00") : (s / 60).ToString()) + ":" + (s % 60).ToString("00");

    internal void Draw(PhoneLine.Snapshot c, string name, string sub, string last, bool auto, string hold, bool seder)
    {
        if (_number != c.Number) { SaveNote(); _later = ""; }
        _number = c.Number; _name = name;
        bool inc = c.Call == "Incoming", live = c.Call is "Talking" or "Held", rec = _rec.File != null && _rec.File == Recorder.Current;
        _who.Text = name.Length > 0 ? name : c.Number.Length > 0 ? c.Number : Lang.T("מספר חסוי", "Private number");
        string where = c.OnPc ? Lang.T("הקול במחשב", "Sound on the computer") : Lang.T("הקול בטלפון", "Sound on the phone");
        _state.Text = auto ? Lang.T("המחשב עונה, והמתקשר שומע הודעה", "The computer is answering now")
            : hold.Length > 0 ? Time(c.Seconds) + "  ·  " + HoldName(hold)
            : inc ? (sub.Length > 0 ? sub : Lang.T("שיחה נכנסת", "Incoming call")) : c.Call == "Dialing" ? Lang.T("מחייג", "Dialing") : c.Call == "Held" ? Lang.T("בהמתנה", "On hold")
            : Time(c.Seconds) + "  ·  " + (c.Muted ? Lang.T("מושתק", "Muted") : where) + (rec ? "  ·  " + Lang.T("מקליט", "Recording") : "");
        string info = _later.Length > 0 ? _later : last.Length > 0 && (inc || c.Call == "Dialing") ? Lang.T("בשיחה הקודמת: ", "Last time: ") + last : "";
        string key = string.Join("|", c.Call, c.Muted, c.OnPc, auto, Mini, hold, rec, _more, info, _who.Text, seder, HoldSound.HasFile, _busy, DeviceDpi); if (key == _key) return; _key = key;

        SuspendLayout();
        foreach (var x in _btns) { Controls.Remove(x); x.Dispose(); } _btns.Clear();
        float k = DeviceDpi / 96f; int S(double v) => (int)Math.Round(v * k); int W = S(340), pad = S(16), y;
        Font F(float px, FontStyle st = FontStyle.Regular, string fam = "Segoe UI") => new(fam, px * k, st, GraphicsUnit.Pixel);
        void Set(Control x, int l, int t, int w, int h) => x.SetBounds(Lang.En ? l : W - l - w, t, w, h); // l נמדד מתחילת השורה, לפי כיוון השפה
        _small.Font = _close.Font = F(11, FontStyle.Regular, Icons); _small.Text = Mini ? "\uE70E" : "\uE70D"; _state.Font = F(12.5f); _info.Font = F(13); _note.Font = F(14); _av.Text = Initials(name);
        Round Add(string glyph, string he, string en, Round.Look look, Action f, int l, int t, int w, bool slash = false) { var b = new Round(glyph, Lang.T(he, en), look, f, slash) { Font = F(12) }; Set(b, l, t, w, S(66)); Controls.Add(b); _btns.Add(b); return b; }

        var row = new List<(string G, string He, string En, Round.Look Look, Action F, bool Slash)>();
        void R(string g, string he, string en, Action f, Round.Look look = Round.Look.Plain, bool slash = false) => row.Add((g, he, en, look, f, slash));
        const string Phone = "\uE717", HangUp = "\uE778";
        if (auto) { R(Phone, "לענות", "Take it", PhoneAuto.Take, Round.Look.Good); R(HangUp, "ניתוק", "Hang up", () => Do("end"), Round.Look.Bad); }
        else if (inc)
        {
            R(Phone, "מענה", "Answer", () => { PhoneLine.Own(); Do("answer"); }, Round.Look.Good); R("\uE8BD", "הודעה", "Message", Leave);
            R("\uE823", seder ? "אחרי הסדר" : "בעוד שעה", seder ? "After seder" : "In an hour", () => { Later(); Do("end"); }); R(HangUp, "דחייה", "Decline", () => Do("end"), Round.Look.Bad);
        }
        else if (hold.Length > 0 || c.Call == "Held")
        {
            R(Phone, "חזרה לשיחה", "Resume", () => Act(async () => { if (HoldSound.On) await HoldSound.Stop(); else await Cmd("resume held"); }), Round.Look.Good);
            if (hold.Length > 0) { if (hold != "music") R("\uE8D6", "מוזיקה", "Music", () => Hold("music")); if (hold != "learn") R("\uE82D", "אני לומד", "I'm learning", () => Hold("learn")); if (hold != "file" && HoldSound.HasFile) R("\uE8A5", "הקובץ שלי", "My file", () => Hold("file")); }
            R(HangUp, "ניתוק", "Hang up", () => Do("end"), Round.Look.Bad);
        }
        else if (live)
        {
            R("\uE720", c.Muted ? "ביטול" : "השתקה", c.Muted ? "Unmute" : "Mute", () => Do(c.Muted ? "unmute" : "mute"), c.Muted ? Round.Look.On : Round.Look.Plain, true);
            R("\uE769", "המתנה", "Hold", () => Hold(HoldSound.Default)); R("\uE7C8", rec ? "עצירה" : "הקלטה", rec ? "Stop" : "Record", () => Rec(rec, c.OnPc), rec ? Round.Look.On : Round.Look.Plain);
            R("\uE712", "עוד", "More", () => { _more = !_more; Redraw(); }, _more ? Round.Look.On : Round.Look.Plain); R(HangUp, "ניתוק", "Hang up", () => Do("end"), Round.Look.Bad);
        }
        else R(HangUp, "ניתוק", "Hang up", () => Do("end"), Round.Look.Bad);

        bool mini = Mini;
        // לא שואלים את Visible: כל עוד החלונית עצמה לא הוצגה הוא תמיד false
        bool hasInfo = !mini && info.Length > 0, hasNote = !mini && live && !auto; _av.Visible = !mini; _info.Visible = hasInfo; _note.Visible = hasNote;
        if (mini)
        {
            // שורה אחת: שם, מצב, והפעולה הראשונה והאחרונה, כדי שאפשר לענות ולנתק בלי להגדיל
            var two = row.Count > 1 && (inc || auto || hold.Length > 0 || c.Call == "Held") ? new[] { row[0], row[^1] } : new[] { row[^1] };
            int bw = S(46), right = W - S(8) - S(26) * 2 - two.Length * bw; _who.Font = F(14, FontStyle.Bold); Set(_who, S(12), S(6), right - S(16), S(22)); Set(_state, S(12), S(28), right - S(16), S(20));
            for (int i = 0; i < two.Length; i++) { var q = two[i]; Add(q.G, q.He, q.En, q.Look, q.F, right + i * bw, S(5), bw, q.Slash).Height = S(47); }
            Set(_small, W - S(8) - S(52), S(15), S(26), S(26)); Set(_close, W - S(8) - S(26), S(15), S(26), S(26)); y = S(56);
        }
        else
        {
            _who.Font = F(17, FontStyle.Bold); Set(_av, pad, S(14), S(44), S(44)); Set(_who, pad + S(54), S(12), W - pad * 2 - S(54) - S(50), S(26)); Set(_state, pad + S(54), S(38), W - pad * 2 - S(54), S(20));
            Set(_small, W - S(10) - S(52), S(10), S(26), S(26)); Set(_close, W - S(10) - S(26), S(10), S(26), S(26)); y = S(68);
            if (hasInfo) { _info.Text = info; int h = Math.Min(S(62), TextRenderer.MeasureText(info, _info.Font, new Size(W - pad * 2 - S(20), 0), TextFormatFlags.WordBreak).Height + S(14)); _info.Padding = new Padding(S(8), 0, S(8), 0); Set(_info, pad, y, W - pad * 2, h); y += h + S(10); }
            if (hasNote) { Set(_note, pad, y, W - pad * 2, S(26)); y += _note.Height + S(12); }
            void Line() { int w = (W - S(16)) / Math.Max(4, row.Count), l = (W - w * row.Count) / 2; for (int i = 0; i < row.Count; i++) { var q = row[i]; Add(q.G, q.He, q.En, q.Look, q.F, l + i * w, y, w, q.Slash); } y += S(70); row.Clear(); }
            Line();
            if (_more && live && !auto && hold.Length == 0 && c.Call == "Talking")
            {
                R("\uE8D6", "מוזיקה", "Music", () => Hold("music")); R("\uE82D", "אני לומד", "I'm learning", () => Hold("learn")); if (HoldSound.HasFile) R("\uE8A5", "הקובץ שלי", "My file", () => Hold("file")); R("\uE74F", "המתנה בשקט", "Silent hold", () => Hold("off")); Line();
                R(c.OnPc ? "\uE8EA" : "\uE7F5", c.OnPc ? "קול לטלפון" : "קול למחשב", c.OnPc ? "To phone" : "Sound here", () => Do(c.OnPc ? "tophone" : "topc")); R("\uE823", seder ? "אחרי הסדר" : "בעוד שעה", seder ? "After seder" : "In an hour", Later);
                R("\uE82D", "לאברך", "Avrech", AppsApi.OpenAvrech); R("\uE713", "אחת שאלתי", "Settings", () => { try { HomeFiles.Open(); } catch (Exception ex) { Config.Log("home open: " + ex.Message); } }); Line();
            }
            y += S(6);
        }
        ClientSize = new Size(W, y); ResumeLayout(); Invalidate(true); if (Visible) Put();
    }

    private static string HoldName(string k) => k switch { "learn" => Lang.T("ממתין ושומע שאתם לומדים", "Waiting, hears that you are learning"), "file" => Lang.T("ממתין ושומע את הקובץ שלכם", "Waiting, hears your file"), _ => Lang.T("ממתין ושומע מוזיקה", "Waiting, hears music") };

    // ---------- הפעולות ----------

    private void SaveNote() { string t = _note.Text.Trim(); _note.Text = ""; if (t.Length > 0) PhoneInbox.Add("note", _number, _name, t); }

    private void Later()
    {
        var (at, seder) = PhoneInbox.When(PhoneWatch.QuietHours, (long)(DateTime.UtcNow - DateTime.UnixEpoch).TotalMinutes);
        PhoneInbox.Add("later", _number, _name, "", at);
        string t = DateTime.UnixEpoch.AddMinutes(at).ToLocalTime().ToString("HH:mm");
        _later = Lang.T((seder ? "נזכיר לחזור אחרי הסדר, ב־" : "נזכיר לחזור ב־") + t, "Reminder to call back at " + t); _key = "";
        if (PhoneLine.State().Call == "Incoming") Tray.Notify(Program.AppName, _later, ToolTipIcon.Info);
    }

    private void Leave() => Act(async () => { await PhoneAuto.Consent(); PhoneAuto.Now(""); });
    private void Hold(string kind) => Act(async () =>
    {
        if (kind == "off") { await Cmd("park"); return; }
        try { await HoldSound.Start(kind); }
        catch (BridgeException ex) when (ex.Code is "no_voice" or "no_file") { Tray.Notify(Program.AppName, ex.Message); await HoldSound.Start("music"); }
    });

    private void Rec(bool stop, bool onPc) => Act(async () =>
    {
        if (stop) { RecWatch.Stop("popup"); RecDone(); return; }
        string number = _number, name = _name;
        // ההקלטה קולטת את מה שנשמע במחשב
        if (!onPc) { PhoneLine.Own(); await Cmd("topc"); }
        await ChavrutaApi.RecordCall(name.Length > 0 ? name : number); _rec = (Recorder.Current, number, name);
    });
    /// <summary>הקלטה שהתחילה מכאן והסתיימה: נמסרת ל"אברך" דרך התיבה</summary>
    private static void RecDone()
    {
        var r = _rec; if (r.File == null || r.File == Recorder.Current) return; _rec = default;
        int sec = 0; try { sec = (int)((new FileInfo(r.File).Length - 44) / (Recorder.Rate * 2)); } catch (IOException) { }
        if (sec > 1) PhoneInbox.Add("rec", r.Number, r.Name, "", 0, r.File, sec);
    }

    private void Act(Func<Task> f)
    {
        if (_busy) return; _busy = true;
        SafeTask.Run(async () =>
        {
            try { await f(); }
            catch (BridgeException ex) { Tray.Notify(Program.AppName, ex.Message); }
            finally { _busy = false; Tray.Invoke(() => { if (!IsDisposed && Visible) Redraw(); }); }
        }, "call-form");
    }
    private static async Task Cmd(string cmd) { if (await PhoneLine.Ask(cmd, cmd.Split(' ')[0], 15) != "Succeeded") Tray.Notify(Program.AppName, Lang.T("הטלפון לא ביצע את הפעולה", "The phone did not do that")); }
    private void Do(string cmd) => Act(() => Cmd(cmd));
}

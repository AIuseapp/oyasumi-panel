// おやすみパネル: 画面を消し、RGBを消し、PCをスリープさせない。キーボードで復帰。
// ビルド: build.ps1 (Windows 標準の .NET Framework 4.x の csc.exe を使用)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Threading;
using System.Windows.Forms;

namespace Oyasumi
{
    static class Program
    {
        public const string SleepEventName = @"Local\Oyasumi_EnterNight";
        const string MutexName = @"Local\Oyasumi_SingleInstance";

        [STAThread]
        // .NET 4.6.2 以降なら、260文字を超える場所名も読めるようにする（古い仕組みだと例外になる）
        static void AllowLongPaths()
        {
            try
            {
                var t = Type.GetType("System.AppContext");
                var m = t == null ? null : t.GetMethod("SetSwitch", new[] { typeof(string), typeof(bool) });
                if (m == null) return;
                m.Invoke(null, new object[] { "Switch.System.IO.UseLegacyPathHandling", false });
                m.Invoke(null, new object[] { "Switch.System.IO.BlockLongPaths", false });
            }
            catch { }
        }

        static void Main(string[] args)
        {
            AllowLongPaths();
            bool wantNight = false;
            foreach (var a in args)
            {
                var s = a.ToLowerInvariant();
                if (s == "/sleep" || s == "--sleep" || s == "/night" || s == "--night") wantNight = true;
            }

            bool created;
            using (var mutex = new Mutex(true, MutexName, out created))
            {
                if (!created)
                {
                    // 既に起動中: /sleep なら起動中のパネルに「おやすみ」を伝えて終わる (Stream Deck 用)
                    if (wantNight)
                    {
                        try { using (var ev = EventWaitHandle.OpenExisting(SleepEventName)) ev.Set(); } catch { }
                    }
                    return;
                }
                Native.SetProcessDPIAware();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new PanelForm(wantNight));
            }
        }
    }

    // ---------------------------------------------------------------- パネル
    class PanelForm : Form
    {
        readonly NightController night;
        readonly Label status;
        readonly WorkBoardView board;
        readonly RgbBar rgb;
        readonly LinksBar links;
        readonly Label memoLabel;
        readonly TextBox memo;
        readonly System.Windows.Forms.Timer memoSave;
        readonly PhoneView phones;
        readonly NotifyIcon tray;
        readonly Label updBtn;
        readonly System.Windows.Forms.Timer updTimer;
        string latestVersion;
        bool updating, updatePending;
        bool AutoUpdate { get { return !Store.Exists("no_auto_update.txt"); } }
        bool trayTipShown;
        readonly System.Windows.Forms.Timer boardTimer;
        int boardBusy;
        readonly RoundButton sleepButton;
        readonly string settingsPath;
        Point dragStart;
        bool dragging;
        EventWaitHandle sleepEvent;
        Thread sleepEventThread;
        volatile bool closing;

        public PanelForm(bool startInNight)
        {
            settingsPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.txt");

            Text = "おやすみパネル";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(28, 30, 36);
            ForeColor = Color.FromArgb(230, 232, 238);
            Font = new Font("Yu Gothic UI", 10f);
            ClientSize = new Size(320, 132);
            DoubleBuffered = true;

            var title = new Label
            {
                Text = "おやすみパネル",
                Font = new Font("Yu Gothic UI", 9f),
                ForeColor = Color.FromArgb(150, 155, 170),
                AutoSize = false,
                Location = new Point(14, 8),
                Size = new Size(200, 20),
            };
            var minBtn = new Label
            {
                Text = "—", Font = new Font("Yu Gothic UI", 9f, FontStyle.Bold), ForeColor = Color.FromArgb(150, 155, 170),
                TextAlign = ContentAlignment.MiddleCenter, Location = new Point(282, 4), Size = new Size(28, 24), Cursor = Cursors.Hand,
            };
            minBtn.MouseEnter += (s, e) => minBtn.ForeColor = Color.White;
            minBtn.MouseLeave += (s, e) => minBtn.ForeColor = Color.FromArgb(150, 155, 170);
            minBtn.Click += (s, e) => HideToTray();
            new ToolTip().SetToolTip(minBtn, "小さくする（タスクバー右下の ☾ アイコンから戻せます）");
            Controls.Add(minBtn);

            // 新しい版があるときだけ出る「更新」ボタン
            updBtn = new Label
            {
                Text = "↑ 更新", Font = new Font("Yu Gothic UI", 8.5f, FontStyle.Bold), ForeColor = Color.Black, BackColor = Color.FromArgb(245, 197, 24),
                TextAlign = ContentAlignment.MiddleCenter, Location = new Point(222, 7), Size = new Size(56, 20), Cursor = Cursors.Hand, Visible = false,
            };
            updBtn.Click += (s, e) => StartUpdate(true);
            Controls.Add(updBtn);
            updBtn.BringToFront();
            updTimer = new System.Windows.Forms.Timer { Interval = 6 * 60 * 60 * 1000 };
            updTimer.Tick += (s, e) => CheckUpdateAsync(false);
            updTimer.Start();
            sleepButton = new RoundButton
            {
                Text = "☾  おやすみ",
                Location = new Point(14, 32),
                Size = new Size(292, 52),
                Font = new Font("Yu Gothic UI", 13f, FontStyle.Bold),
            };
            status = new Label
            {
                Text = "準備中…",
                Font = new Font("Yu Gothic UI", 8.5f),
                ForeColor = Color.FromArgb(150, 155, 170),
                AutoSize = false,
                Location = new Point(14, 92),
                Size = new Size(292, 34),
            };
            Controls.Add(title);
            Controls.Add(sleepButton);
            Controls.Add(status);

            // RGB の操作欄
            rgb = new RgbBar { Location = new Point(14, 130), Width = 292 };
            LoadRgb();
            var ord = Store.Lines("rgb_order.txt");
            if (ord.Count > 0 && Array.IndexOf(RgbManager.Orders, ord[0].Trim()) >= 0) RgbManager.Order = ord[0].Trim();
            rgb.ColorChosen += c => RgbAsync("色を変えています…", () => { RgbManager.SetColor(c); return "RGB: 色を変えました"; });
            rgb.RainbowChosen += () => RgbAsync("虹色に戻しています…", () => RgbManager.SetRainbow() ? "RGB: 虹色に戻しました" : "RGB: 虹色のモードが見つかりません");
            rgb.OffChosen += () => RgbAsync("消しています…", () => { RgbManager.TurnOff(); return "RGB: 消しました"; });
            Controls.Add(rgb);

            // リンク欄
            links = new LinksBar { Location = new Point(14, 192), MaximumSize = new Size(292, 0), MinimumSize = new Size(292, 0) };
            links.Changed += Relayout;
            links.SizeChanged += (s, e) => Relayout();
            Controls.Add(links);

            // メモ欄 (打つと自動で保存)
            memoLabel = new Label { Text = "メモ（自動で保存）", Font = new Font("Yu Gothic UI", 8.5f), ForeColor = Color.FromArgb(150, 155, 170), AutoSize = false, Size = new Size(292, 16), Location = new Point(14, 230) };
            memo = new TextBox
            {
                Multiline = true, ScrollBars = ScrollBars.Vertical, AcceptsReturn = true, WordWrap = true,
                BackColor = Color.FromArgb(38, 41, 50), ForeColor = Color.FromArgb(230, 232, 238), BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Yu Gothic UI", 9.5f), Location = new Point(14, 248), Size = new Size(292, 84),
            };
            try
            {
                var mp = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "memo.txt");
                if (File.Exists(mp)) memo.Text = File.ReadAllText(mp, Encoding.UTF8);
            }
            catch { }
            memoSave = new System.Windows.Forms.Timer { Interval = 1000 };
            memoSave.Tick += (s, e) => { memoSave.Stop(); SaveMemo(); };
            memo.TextChanged += (s, e) => { memoSave.Stop(); memoSave.Start(); };
            Controls.Add(memoLabel);
            Controls.Add(memo);

            // 旧PCにつないだ収集用スマホの様子
            phones = new PhoneView { Location = new Point(14, 340), Width = 292 };
            phones.HeightChanged += Relayout;
            Controls.Add(phones);

            // AIの作業状況 (【状態】行の一覧)
            board = new WorkBoardView { Location = new Point(14, 230), Width = 292 };
            board.HeightChanged += Relayout;
            board.RefreshRequested += RefreshBoardAsync;
            Controls.Add(board);
            Relayout();
            boardTimer = new System.Windows.Forms.Timer { Interval = 60000 };
            boardTimer.Tick += (s, e) => RefreshBoardAsync();
            boardTimer.Start();

            var menu = new ContextMenuStrip();
            menu.Items.Add("おやすみ", null, (s, e) => StartNight());
            menu.Items.Add("小さくする", null, (s, e) => HideToTray());
            menu.Items.Add("RGBの接続を確認", null, (s, e) => CheckRgbAsync());
            var orderMenu = new ToolStripMenuItem("RGBの色の並び（色がずれるとき）");
            foreach (var o in RgbManager.Orders)
            {
                var item = new ToolStripMenuItem(o + (o == "RGB" ? "（ふつう）" : o == "GRB" ? "（赤と緑が逆のとき）" : "")) { Tag = o };
                item.Click += (s, e) =>
                {
                    RgbManager.Order = (string)((ToolStripMenuItem)s).Tag;
                    Store.Save("rgb_order.txt", new[] { RgbManager.Order });
                    if (rgb.Mode == "color") rgb.ApplyAgain();
                };
                orderMenu.DropDownItems.Add(item);
            }
            orderMenu.DropDownOpening += (s, e) => { foreach (ToolStripMenuItem it in orderMenu.DropDownItems) it.Checked = (string)it.Tag == RgbManager.Order; };
            menu.Items.Add(orderMenu);
            menu.Items.Add("作業状況を今すぐ更新", null, (s, e) => RefreshBoardAsync());
            menu.Items.Add("Claudeを開く", null, (s, e) => WorkBoardView.OpenClaude());
            menu.Items.Add("このPCの全チャットに状態の行を書かせる…", null, (s, e) => StatusRule.AskAndAdd());
            var autoStart = new ToolStripMenuItem("PC起動時に自動で出す");
            autoStart.Click += (s, e) => AutoStart.Set(!AutoStart.IsOn());
            menu.Items.Add(autoStart);
            menu.Items.Add("更新を確認する（いまの版 " + Updater.Version + "）", null, (s, e) => CheckUpdateAsync(true));
            var autoUpd = new ToolStripMenuItem("新しい版が出たら自動で更新する");
            autoUpd.Click += (s, e) =>
            {
                if (AutoUpdate) Store.Save("no_auto_update.txt", new[] { "off" });
                else try { File.Delete(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "no_auto_update.txt")); } catch { }
            };
            menu.Opening += (s, e) => autoUpd.Checked = AutoUpdate;
            menu.Items.Add(autoUpd);
            menu.Opening += (s, e) => autoStart.Checked = AutoStart.IsOn();
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("終了", null, (s, e) => Close());
            ContextMenuStrip = menu;
            foreach (Control c in Controls) c.ContextMenuStrip = menu;
            board.ContextMenuStrip = null; board.PanelMenu = menu;   // 一覧は行ごとのメニューを出す
            memo.ContextMenuStrip = null;                            // メモ欄はふつうのコピー・貼り付けメニュー
            links.ContextMenuStrip = menu;

            // タスクバー右下のアイコン (小さくしたときの戻り口)
            var trayMenu = new ContextMenuStrip();
            trayMenu.Items.Add("パネルを表示", null, (s, e) => ShowFromTray());
            trayMenu.Items.Add("おやすみ", null, (s, e) => StartNight());
            trayMenu.Items.Add("Claudeを開く", null, (s, e) => WorkBoardView.OpenClaude());
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add("終了", null, (s, e) => Close());
            Icon appIcon = null;
            try { appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            if (appIcon != null) Icon = appIcon;
            tray = new NotifyIcon { Icon = appIcon ?? SystemIcons.Application, Text = "おやすみパネル", ContextMenuStrip = trayMenu, Visible = true };
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) { if (Visible) HideToTray(); else ShowFromTray(); } };
            // ドラッグで移動 (ボタン以外の場所)
            foreach (Control c in new Control[] { this, title, status })
            {
                c.MouseDown += OnDragDown;
                c.MouseMove += OnDragMove;
                c.MouseUp += OnDragUp;
            }

            night = new NightController(this);
            night.StatusChanged += msg => SetStatus(msg);
            // 夜のあいだに見つかった更新は、戻ってから少し待って入れる
            night.Exited += () =>
            {
                if (!updatePending) return;
                updatePending = false;
                var t = new System.Windows.Forms.Timer { Interval = 60000 };
                t.Tick += (s2, e2) => { t.Stop(); t.Dispose(); CheckUpdateAsync(false); };
                t.Start();
            };
            sleepButton.Click += (s, e) => StartNight();

            LoadPosition();

            // Stream Deck などから「Oyasumi.exe /sleep」で呼ばれたとき用
            sleepEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Program.SleepEventName);
            sleepEventThread = new Thread(() =>
            {
                while (!closing)
                {
                    if (sleepEvent.WaitOne(500) && !closing)
                        BeginInvoke((Action)StartNight);
                }
            }) { IsBackground = true };
            sleepEventThread.Start();

            Shown += (s, e) =>
            {
                Native.SetWindowPos(Handle, Native.HWND_BOTTOM, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                if (startInNight) StartNight(); else CheckRgbAsync();
                RefreshBoardAsync();
                var t = new System.Windows.Forms.Timer { Interval = 15000 };
                t.Tick += (s2, e2) => { t.Stop(); t.Dispose(); CheckUpdateAsync(false); };
                t.Start();
            };
        }

        // 新しい版があるか見る。manual = メニューから押したとき (無ければ「最新です」と出す)
        void CheckUpdateAsync(bool manual)
        {
            if (manual) SetStatus("更新を確認しています…");
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string latest = null, err = null;
                try { latest = Updater.CheckLatest(); } catch (Exception ex) { err = ex.Message; }
                if (IsDisposed || closing) return;
                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        latestVersion = latest;
                        updBtn.Visible = latest != null;
                        if (latest != null && !manual && AutoUpdate)
                        {
                            if (night.IsActive) { updatePending = true; return; }   // 夜が明けてから入れる
                            try { tray.ShowBalloonTip(4000, "おやすみパネル", "新しい版 " + latest + " に自動で更新します。", ToolTipIcon.Info); } catch { }
                            StartUpdate(false);
                            return;
                        }
                        if (latest != null) SetStatus("新しい版 " + latest + " があります（右上の「↑ 更新」）");
                        else if (manual) SetStatus(err != null ? "更新を確認できません (" + err + ")" : "最新の版です（" + Updater.Version + "）");
                        if (manual && latest != null) StartUpdate(true);
                    }));
                }
                catch { }
            });
        }

        void StartUpdate(bool ask)
        {
            if (updating) return;
            if (night.IsActive) { SetStatus("夜モード中は更新しません"); return; }
            if (ask && MessageBox.Show(this, "新しい版" + (latestVersion != null ? " " + latestVersion : "") + " に更新します。\nパネルがいったん閉じて、数秒で新しい版が出ます。", "おやすみパネル", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
            updating = true;
            SetStatus("更新しています… パネルが一度閉じます");
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var p = Updater.Start();
                    p.WaitForExit(120000);   // 成功すればこの間にこのパネルは閉じられる
                    SetStatus(p.HasExited && p.ExitCode != 0 ? "更新に失敗しました（%TEMP%\\oyasumi-install.log に記録）" : "更新の途中です…");
                }
                catch (Exception ex) { SetStatus("更新できませんでした (" + ex.Message + ")"); }
                updating = false;
            });
        }

        void Relayout()
        {
            if (rgb == null || links == null || board == null || memo == null || phones == null) return;
            int y = 130;
            rgb.Top = y; y = rgb.Bottom + 6;
            links.Top = y; y = links.Bottom + 2;
            memoLabel.Top = y; y = memoLabel.Bottom + 2;
            memo.Top = y; y = memo.Bottom + 8;
            phones.Top = y; y = phones.Bottom + 2;
            board.Top = y;
            ClientSize = new Size(ClientSize.Width, board.Bottom + 10);
            Invalidate();
        }

        void SaveMemo()
        {
            try { File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "memo.txt"), memo.Text, new UTF8Encoding(true)); } catch { }
        }

        void HideToTray()
        {
            Hide();
            if (!trayTipShown)
            {
                trayTipShown = true;
                try { tray.ShowBalloonTip(3000, "おやすみパネル", "ここ（☾ のアイコン）を押すと戻ります。", ToolTipIcon.Info); } catch { }
            }
        }

        void ShowFromTray()
        {
            Show();
            Native.SetWindowPos(Handle, Native.HWND_BOTTOM, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        void RgbAsync(string doing, Func<string> work)
        {
            SaveRgb();
            if (night.IsActive) { SetStatus("夜モード中は色を変えません"); return; }
            SetStatus(doing);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string msg;
                try { msg = work(); }
                catch (Exception ex) { msg = "RGB: 変えられませんでした (" + ex.Message + ")"; }
                SetStatus(msg);
            });
        }

        void LoadRgb()
        {
            var l = Store.Lines("rgb.txt");
            try
            {
                if (l.Count >= 3)
                {
                    rgb.Mode = l[0];
                    rgb.BaseColor = Color.FromArgb(int.Parse(l[1]) | unchecked((int)0xFF000000));
                    rgb.Brightness = Math.Max(10, Math.Min(100, int.Parse(l[2])));
                }
            }
            catch { }
        }

        void SaveRgb()
        {
            Store.Save("rgb.txt", new[] { rgb.Mode, (rgb.BaseColor.ToArgb() & 0xFFFFFF).ToString(), rgb.Brightness.ToString() });
        }

        void RefreshBoardAsync()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                PhoneStatus.Result pr;
                try { pr = PhoneStatus.Read(); } catch (Exception ex) { pr = new PhoneStatus.Result { Note = "スマホの様子を読めません (" + ex.Message + ")" }; }
                if (IsDisposed || closing) return;
                try { BeginInvoke((Action)(() => phones.SetData(pr))); } catch { }
            });
            if (Interlocked.Exchange(ref boardBusy, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                WorkBoard.Result r;
                try { r = WorkBoard.Collect(); }
                catch (Exception ex) { r = new WorkBoard.Result(); r.Note = "作業状況を読めません (" + ex.Message + ")"; }
                finally { Interlocked.Exchange(ref boardBusy, 0); }
                if (IsDisposed || closing) return;
                try { BeginInvoke((Action)(() => board.SetData(r))); } catch { }
            });
        }

        void StartNight()
        {
            if (night.IsActive) return;
            night.Enter();
        }

        void CheckRgbAsync()
        {
            SetStatus("RGBを確認中…");
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string msg;
                try
                {
                    int n = RgbManager.CountControllers();
                    msg = n > 0 ? "待機中 ・ RGB: " + n + "台つながっています" : "待機中 ・ RGB: 機器が見つかりません";
                }
                catch (Exception ex) { msg = "待機中 ・ RGB: 接続できません (" + ex.Message + ")"; }
                SetStatus(msg);
            });
        }

        public void SetStatus(string msg)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { try { BeginInvoke((Action<string>)SetStatus, msg); } catch { } return; }
            status.Text = msg;
        }

        // デスクトップに張り付ける: 常に一番奥に置き、タスクバーや Alt+Tab に出さない
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_WINDOWPOSCHANGING)
            {
                var wp = (Native.WINDOWPOS)Marshal.PtrToStructure(m.LParam, typeof(Native.WINDOWPOS));
                wp.hwndInsertAfter = Native.HWND_BOTTOM;
                wp.flags &= ~Native.SWP_NOZORDER;
                Marshal.StructureToPtr(wp, m.LParam, false);
            }
            else if (m.Msg == Native.WM_POWERBROADCAST && night != null)
            {
                night.OnPowerBroadcast(m.WParam, m.LParam);
            }
            else if (m.Msg == Native.WM_MOUSEACTIVATE && memo != null && memo.RectangleToScreen(memo.ClientRectangle).Contains(Cursor.Position))
            {
                // メモ欄だけは文字を打てるようにパネルを選べる状態にする
                m.Result = (IntPtr)1; // MA_ACTIVATE
                return;
            }
            else if (m.Msg == Native.WM_MOUSEACTIVATE)
            {
                // クリックしても前面に出さない
                m.Result = (IntPtr)Native.MA_NOACTIVATE;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            var g = Native.GUID_CONSOLE_DISPLAY_STATE;
            Native.RegisterPowerSettingNotification(Handle, ref g, Native.DEVICE_NOTIFY_WINDOW_HANDLE);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var pen = new Pen(Color.FromArgb(55, 58, 68)))
                e.Graphics.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            closing = true;
            boardTimer.Stop();
            memoSave.Stop(); SaveMemo();
            tray.Visible = false;
            tray.Dispose();
            if (night.IsActive) night.Exit();
            night.Dispose();
            SavePosition();
            base.OnFormClosing(e);
        }

        void OnDragDown(object s, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            dragging = true;
            dragStart = Cursor.Position;
            dragStart.Offset(-Left, -Top);
        }
        void OnDragMove(object s, MouseEventArgs e)
        {
            if (!dragging) return;
            var p = Cursor.Position;
            Location = new Point(p.X - dragStart.X, p.Y - dragStart.Y);
        }
        void OnDragUp(object s, MouseEventArgs e)
        {
            if (!dragging) return;
            dragging = false;
            SavePosition();
        }

        void LoadPosition()
        {
            var wa = Screen.PrimaryScreen.WorkingArea;
            var pos = new Point(wa.Right - Width - 24, wa.Top + 24);
            try
            {
                if (File.Exists(settingsPath))
                {
                    var parts = File.ReadAllText(settingsPath).Trim().Split(',');
                    var p = new Point(int.Parse(parts[0]), int.Parse(parts[1]));
                    foreach (var sc in Screen.AllScreens)
                        if (sc.WorkingArea.Contains(new Rectangle(p, Size))) { pos = p; break; }
                }
            }
            catch { }
            Location = pos;
        }

        void SavePosition()
        {
            try { File.WriteAllText(settingsPath, Left + "," + Top); } catch { }
        }
    }

    // ログイン時の自動起動 (HKCU\...\Run に登録。管理者権限は不要)
    static class AutoStart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string Name = "OyasumiPanel";
        static string Command { get { return "\"" + Application.ExecutablePath + "\""; } }

        public static bool IsOn()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && string.Equals(k.GetValue(Name) as string, Command, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        public static void Set(bool on)
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue(Name, Command);
                    else if (k.GetValue(Name) != null) k.DeleteValue(Name);
                }
            }
            catch (Exception ex) { MessageBox.Show("自動起動の設定に失敗しました: " + ex.Message, "おやすみパネル"); }
        }
    }

    class RoundButton : Button
    {
        bool hover, down;
        public RoundButton()
        {
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Cursor = Cursors.Hand;
        }
        protected override bool ShowFocusCues { get { return false; } }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : BackColor);
            var fill = down ? Color.FromArgb(58, 64, 120) : hover ? Color.FromArgb(78, 86, 156) : Color.FromArgb(68, 75, 140);
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = new GraphicsPath())
            {
                int d = 14;
                path.AddArc(r.X, r.Y, d, d, 180, 90);
                path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                using (var b = new SolidBrush(fill)) g.FillPath(b, path);
            }
            TextRenderer.DrawText(g, Text, Font, r, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    // ---------------------------------------------------------------- 自動更新 (GitHub から最新版を取ってきて入れ替える)
    static class Updater
    {
        public const string Version = "2026.12.16.5";   // 新しい版を出すたびに上げる (version.txt と同じにする)
        const string RawBase = "https://raw.githubusercontent.com/AIuseapp/oyasumi-panel/main/";
        static readonly string[] Files = { "Oyasumi.cs", "install.ps1", "uninstall.ps1", "Oyasumi.ico" };

        static System.Net.WebClient Client()
        {
            System.Net.ServicePointManager.SecurityProtocol |= (System.Net.SecurityProtocolType)3072; // TLS 1.2
            var wc = new System.Net.WebClient();
            wc.Headers[System.Net.HttpRequestHeader.UserAgent] = "OyasumiPanel";
            wc.Headers[System.Net.HttpRequestHeader.CacheControl] = "no-cache";
            return wc;
        }

        static string Bust() { return "?t=" + DateTime.UtcNow.Ticks; }

        // 新しい版があればその版の番号、無ければ null
        public static string CheckLatest()
        {
            using (var wc = Client())
            {
                var latest = Encoding.UTF8.GetString(wc.DownloadData(RawBase + "version.txt" + Bust())).Trim().TrimStart('﻿');
                Version a, b;
                if (System.Version.TryParse(latest, out a) && System.Version.TryParse(Version, out b) && a > b) return latest;
                return null;
            }
        }

        // 最新版を %TEMP%\oyasumi-update に落として install.ps1 を実行する (成功するとこのパネルは閉じられ、新しい版が起動する)
        public static Process Start()
        {
            var dir = Path.Combine(Path.GetTempPath(), "oyasumi-update");
            Directory.CreateDirectory(dir);
            using (var wc = Client())
                foreach (var f in Files)
                {
                    var data = wc.DownloadData(RawBase + f + Bust());
                    if (data.Length == 0) throw new Exception(f + " が空でした");
                    File.WriteAllBytes(Path.Combine(dir, f), data);
                }
            var psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + Path.Combine(dir, "install.ps1") + "\"")
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = dir };
            return Process.Start(psi);
        }
    }

    // ---------------------------------------------------------------- 保存先 (exe と同じフォルダ)
    static class Store
    {
        static string PathOf(string name) { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name); }

        public static List<string> Lines(string name)
        {
            var r = new List<string>();
            try { if (File.Exists(PathOf(name))) foreach (var l in File.ReadAllLines(PathOf(name), Encoding.UTF8)) if (l.Trim().Length > 0) r.Add(l); } catch { }
            return r;
        }
        public static void Save(string name, IEnumerable<string> lines)
        {
            try { File.WriteAllLines(PathOf(name), new List<string>(lines).ToArray(), new UTF8Encoding(true)); } catch { }
        }
        public static bool Exists(string name) { return File.Exists(PathOf(name)); }
    }

    // ---------------------------------------------------------------- RGB の操作欄
    // 1段目: 色見本 + 虹 + 消す + その他の色 / 2段目: 明るさ
    class RgbBar : Control
    {
        public static readonly Color[] Swatches =
        {
            Color.FromArgb(255, 255, 255), Color.FromArgb(255, 40, 40), Color.FromArgb(255, 120, 0), Color.FromArgb(255, 210, 0),
            Color.FromArgb(40, 220, 80), Color.FromArgb(0, 200, 255), Color.FromArgb(40, 80, 255), Color.FromArgb(170, 60, 255), Color.FromArgb(255, 70, 180),
        };
        const int Sw = 22, Gap = 6, Row2 = 34;
        public Color BaseColor { get; set; }
        public int Brightness { get; set; }   // 10〜100
        public string Mode { get; set; }      // "color" / "rainbow" / "off"
        public event Action<Color> ColorChosen;   // 明るさを掛けたあとの色
        public event Action RainbowChosen, OffChosen;
        bool draggingBar;
        readonly System.Windows.Forms.Timer debounce = new System.Windows.Forms.Timer { Interval = 250 };

        public RgbBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.FromArgb(28, 30, 36);
            Height = 56;
            BaseColor = Color.White; Brightness = 100; Mode = "";
            debounce.Tick += (s, e) => { debounce.Stop(); FireColor(); };
            var tip = new ToolTip();
            tip.SetToolTip(this, "色を押すとケースファンとマザーボードがその色になります。下のバーで明るさ。");
        }

        public Color Effective
        {
            get
            {
                double f = Brightness / 100.0;
                return Color.FromArgb((int)(BaseColor.R * f), (int)(BaseColor.G * f), (int)(BaseColor.B * f));
            }
        }
        public void ApplyAgain() { FireColor(); }
        void FireColor() { Mode = "color"; Invalidate(); if (ColorChosen != null) ColorChosen(Effective); }

        Rectangle SwRect(int i) { return new Rectangle(i * (Sw + Gap), 2, Sw, Sw); }
        Rectangle ChipRect(int k) // 0=虹 1=消す (2段目の右) / 2=その他の色 (1段目の最後)
        {
            if (k == 2) return SwRect(Swatches.Length);
            if (k == 0) return new Rectangle(Width - 92, Row2 - 1, 42, Sw);
            return new Rectangle(Width - 46, Row2 - 1, 46, Sw);
        }
        Rectangle BarRect { get { return new Rectangle(44, Row2 + 6, Width - 44 - 136, 8); } }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(BackColor);
            var sub = Color.FromArgb(150, 155, 170);
            for (int i = 0; i < Swatches.Length; i++)
            {
                var r = SwRect(i);
                using (var b = new SolidBrush(Swatches[i])) g.FillEllipse(b, r);
                if (Mode == "color" && Swatches[i].ToArgb() == BaseColor.ToArgb())
                    using (var p = new Pen(Color.White, 2)) g.DrawEllipse(p, Rectangle.Inflate(r, 2, 2));
            }
            string[] chips = { "虹", "消す", "＋" };
            string[] modes = { "rainbow", "off", "custom" };
            using (var small = new Font("Yu Gothic UI", 8.5f))
            {
                for (int k = 0; k < 3; k++)
                {
                    var r = ChipRect(k);
                    bool on = Mode == modes[k] || (k == 2 && Mode == "color" && Array.FindIndex(Swatches, c => c.ToArgb() == BaseColor.ToArgb()) < 0);
                    if (k == 0)
                        using (var lg = new LinearGradientBrush(r, Color.Red, Color.Blue, 0f))
                        {
                            var cb = new ColorBlend { Colors = new[] { Color.FromArgb(200, 255, 60, 60), Color.FromArgb(200, 255, 220, 0), Color.FromArgb(200, 40, 220, 80), Color.FromArgb(200, 40, 120, 255), Color.FromArgb(200, 200, 60, 255) }, Positions = new[] { 0f, .25f, .5f, .75f, 1f } };
                            lg.InterpolationColors = cb; g.FillRectangle(lg, r);
                        }
                    else if (k == 2)
                        using (var b = new SolidBrush(on ? BaseColor : Color.FromArgb(48, 52, 64))) g.FillEllipse(b, r);
                    else
                        using (var b = new SolidBrush(Color.FromArgb(48, 52, 64))) g.FillRectangle(b, r);
                    if (on) using (var p = new Pen(Color.White, 2)) { if (k == 2) g.DrawEllipse(p, Rectangle.Inflate(r, 2, 2)); else g.DrawRectangle(p, r); }
                    var txt = k == 2 && on && BaseColor.GetBrightness() > .6f ? Color.Black : Color.White;
                    TextRenderer.DrawText(g, chips[k], small, r, txt, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }
                TextRenderer.DrawText(g, "明るさ", small, new Point(0, Row2), sub);
                var br = BarRect;
                using (var b = new SolidBrush(Color.FromArgb(48, 52, 64))) g.FillRectangle(b, br);
                int fill = (int)(br.Width * Brightness / 100.0);
                using (var b = new SolidBrush(Color.FromArgb(110, 120, 200))) g.FillRectangle(b, br.X, br.Y, fill, br.Height);
                using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, br.X + fill - 7, br.Y - 3, 14, 14);
                TextRenderer.DrawText(g, Brightness + "%", small, new Point(br.Right + 8, Row2), sub);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            for (int i = 0; i < Swatches.Length; i++)
                if (Rectangle.Inflate(SwRect(i), 2, 2).Contains(e.Location)) { BaseColor = Swatches[i]; FireColor(); return; }
            if (ChipRect(0).Contains(e.Location)) { Mode = "rainbow"; Invalidate(); if (RainbowChosen != null) RainbowChosen(); return; }
            if (ChipRect(1).Contains(e.Location)) { Mode = "off"; Invalidate(); if (OffChosen != null) OffChosen(); return; }
            if (Rectangle.Inflate(ChipRect(2), 2, 2).Contains(e.Location))
            {
                using (var dlg = new ColorDialog { Color = BaseColor, FullOpen = true })
                    if (dlg.ShowDialog(FindForm()) == DialogResult.OK) { BaseColor = dlg.Color; FireColor(); }
                return;
            }
            var hit = BarRect; hit.Inflate(8, 8);
            if (hit.Contains(e.Location)) { draggingBar = true; Capture = true; SetBrightnessAt(e.X); }
        }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (draggingBar) SetBrightnessAt(e.X); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); if (draggingBar) { draggingBar = false; Capture = false; debounce.Stop(); FireColor(); } }

        void SetBrightnessAt(int x)
        {
            var br = BarRect;
            int v = (int)Math.Round((x - br.X) * 100.0 / br.Width);
            v = Math.Max(10, Math.Min(100, v));
            if (v == Brightness) return;
            Brightness = v; Invalidate();
            if (Mode == "color") { debounce.Stop(); debounce.Start(); }
        }
    }

    // ---------------------------------------------------------------- リンク欄 (押すとページやフォルダを開く)
    class LinksBar : FlowLayoutPanel
    {
        public class Link { public string Name, Target; }
        public readonly List<Link> Links = new List<Link>();
        public event Action Changed;
        const string FileName = "links.txt";

        public LinksBar()
        {
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            WrapContents = true;
            Padding = Padding.Empty;
            Margin = Padding.Empty;
            BackColor = Color.FromArgb(28, 30, 36);
            AllowDrop = true;
            DragEnter += (s, e) => e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.Text) ? DragDropEffects.Link : DragDropEffects.None;
            DragDrop += OnDrop;
            Load();
            Rebuild();
        }

        void Load()
        {
            if (!Store.Exists(FileName))
            {
                Links.Add(new Link { Name = "Claude", Target = "https://claude.ai/code" });
                Links.Add(new Link { Name = "インストールページ", Target = "https://claude.ai/artifact/WwEXEztYp1TGADfPuotjLA" });
                return;
            }
            foreach (var l in Store.Lines(FileName))
            {
                var t = l.Split('\t');
                if (t.Length >= 2) Links.Add(new Link { Name = t[0], Target = t[1] });
            }
        }
        void Save()
        {
            var lines = new List<string>();
            foreach (var l in Links) lines.Add(l.Name.Replace("\t", " ") + "\t" + l.Target);
            Store.Save(FileName, lines);
        }

        public void Rebuild()
        {
            SuspendLayout();
            foreach (Control c in Controls) c.Dispose();
            Controls.Clear();
            foreach (var l in Links) Controls.Add(MakeButton(l));
            var add = MakeChip("＋", Color.FromArgb(48, 52, 64));
            add.Click += (s, e) => AddDialog(null, null);
            new ToolTip().SetToolTip(add, "リンクを追加（ページのURLやファイルをここにドラッグしても追加できます）");
            Controls.Add(add);
            ResumeLayout();
            if (Changed != null) Changed();
        }

        Label MakeChip(string text, Color back)
        {
            return new Label
            {
                Text = text, AutoSize = true, Padding = new Padding(8, 3, 8, 4), Margin = new Padding(0, 0, 6, 6),
                BackColor = back, ForeColor = Color.White, Font = new Font("Yu Gothic UI", 9f), Cursor = Cursors.Hand,
            };
        }

        Label MakeButton(Link l)
        {
            var b = MakeChip(l.Name, Color.FromArgb(60, 66, 110));
            b.Click += (s, e) => { if (((MouseEventArgs)e).Button == MouseButtons.Left) Open(l.Target); };
            var m = new ContextMenuStrip();
            m.Items.Add("開く", null, (s, e) => Open(l.Target));
            m.Items.Add("名前・行き先を変える", null, (s, e) => AddDialog(l.Name, l.Target, l));
            m.Items.Add("左へ移動", null, (s, e) => MoveLink(l, -1));
            m.Items.Add("右へ移動", null, (s, e) => MoveLink(l, 1));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("このリンクを削除", null, (s, e) => { Links.Remove(l); Save(); Rebuild(); });
            b.ContextMenuStrip = m;
            new ToolTip().SetToolTip(b, l.Target + "\n（右クリックで変更・削除）");
            return b;
        }

        void MoveLink(Link l, int d)
        {
            int i = Links.IndexOf(l), j = i + d;
            if (j < 0 || j >= Links.Count) return;
            Links[i] = Links[j]; Links[j] = l; Save(); Rebuild();
        }

        public static void Open(string target)
        {
            if (target.TrimEnd('/').Equals("https://claude.ai/code", StringComparison.OrdinalIgnoreCase)) { WorkBoardView.OpenClaude(); return; }
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show("開けませんでした: " + target + "\n" + ex.Message, "おやすみパネル"); }
        }

        void OnDrop(object s, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                foreach (var f in (string[])e.Data.GetData(DataFormats.FileDrop))
                    Links.Add(new Link { Name = Path.GetFileNameWithoutExtension(f), Target = f });
            }
            else
            {
                var t = ((string)e.Data.GetData(DataFormats.Text) ?? "").Trim();
                if (t.Length == 0) return;
                string name = t;
                try { name = new Uri(t).Host; } catch { }
                AddDialog(name, t); return;
            }
            Save(); Rebuild();
        }

        void AddDialog(string name, string target, Link existing = null)
        {
            using (var f = new Form
            {
                Text = existing == null ? "リンクを追加" : "リンクを変更", FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterScreen, ClientSize = new Size(380, 150), MaximizeBox = false, MinimizeBox = false,
                Font = new Font("Yu Gothic UI", 10f), TopMost = true,
            })
            {
                var l1 = new Label { Text = "名前", Location = new Point(12, 14), AutoSize = true };
                var t1 = new TextBox { Text = name ?? "", Location = new Point(80, 10), Width = 288 };
                var l2 = new Label { Text = "行き先", Location = new Point(12, 50), AutoSize = true };
                var t2 = new TextBox { Text = target ?? "https://", Location = new Point(80, 46), Width = 288 };
                var hint = new Label { Text = "ページのURL、フォルダ、ファイル、どれでもOK", Location = new Point(80, 74), AutoSize = true, ForeColor = Color.Gray };
                var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Location = new Point(206, 108), Width = 76 };
                var cancel = new Button { Text = "やめる", DialogResult = DialogResult.Cancel, Location = new Point(292, 108), Width = 76 };
                f.Controls.AddRange(new Control[] { l1, t1, l2, t2, hint, ok, cancel });
                f.AcceptButton = ok; f.CancelButton = cancel;
                if (f.ShowDialog() != DialogResult.OK) return;
                var n = t1.Text.Trim(); var tg = t2.Text.Trim();
                if (tg.Length == 0 || tg == "https://") return;
                if (n.Length == 0) n = tg;
                if (existing != null) { existing.Name = n; existing.Target = tg; }
                else Links.Add(new Link { Name = n, Target = tg });
                Save(); Rebuild();
            }
        }
    }

    // ---------------------------------------------------------------- 収集用スマホの様子
    // 旧PCの status_board.py が OneDrive\作業状況\スマホ状況.json に書くものを読む (作業状況.html と同じフォルダ)。形式:
    // {"updated":"2026-12-14T11:00:00+09:00","phones":[{"name":"AQUOS","level":"ok|warn|ng","state":"収集中","detail":"11:58 最後の記録"}]}
    static class PhoneStatus
    {
        public class Phone { public string Name, Level, State, Detail; }
        public class Result { public List<Phone> Phones = new List<Phone>(); public string Note; }
        public const string FileName = "スマホ状況.json";

        public static Result Read()
        {
            var r = new Result();
            var html = WorkBoard.FindOldPcFile();
            var file = html != null ? Path.Combine(Path.GetDirectoryName(html), FileName) : null;
            if (file == null || !File.Exists(file)) { r.Note = "スマホ: 旧PCからの知らせがまだありません"; return r; }
            string text;
            using (var f = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8))
                text = f.ReadToEnd();
            var o = new JavaScriptSerializer().DeserializeObject(text) as Dictionary<string, object>;
            if (o == null) { r.Note = "スマホ: 知らせの形式が読めません"; return r; }
            object arr;
            if (o.TryGetValue("phones", out arr) && arr is object[])
                foreach (var x in (object[])arr)
                {
                    var d = x as Dictionary<string, object>;
                    if (d == null) continue;
                    r.Phones.Add(new Phone { Name = S(d, "name") ?? "スマホ", Level = S(d, "level") ?? "", State = S(d, "state") ?? "", Detail = S(d, "detail") ?? "" });
                }
            // 旧PCが書くのをやめていないか (止まっていたら、中身は古い)
            DateTime upd;
            var u = S(o, "updated");
            var age = u != null && DateTime.TryParse(u, null, System.Globalization.DateTimeStyles.RoundtripKind, out upd)
                ? DateTime.Now - upd.ToLocalTime() : DateTime.Now - File.GetLastWriteTime(file);
            if (age.TotalMinutes > 10) r.Note = "スマホの知らせが" + (int)age.TotalMinutes + "分前で止まっています（旧PCを確認）";
            return r;
        }

        static string S(Dictionary<string, object> d, string k) { object v; return d.TryGetValue(k, out v) && v != null ? v.ToString() : null; }
    }

    class PhoneView : Control
    {
        PhoneStatus.Result data;
        public event Action HeightChanged;
        const int RowH = 20, HeadH = 20;

        public PhoneView()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.FromArgb(28, 30, 36);
            Height = HeadH + 18;
        }

        public void SetData(PhoneStatus.Result r)
        {
            data = r;
            int h = HeadH + r.Phones.Count * RowH + (r.Note != null ? 18 : 0) + 2;
            if (h != Height) { Height = h; if (HeightChanged != null) HeightChanged(); }
            Invalidate();
        }

        static Color LevelColor(string level)
        {
            switch ((level ?? "").ToLowerInvariant())
            {
                case "ok": return WorkBoard.Green;
                case "warn": return WorkBoard.Yellow;
                case "ng": return WorkBoard.Red;
                default: return WorkBoard.Gray;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(BackColor);
            var sub = Color.FromArgb(150, 155, 170);
            using (var pen = new Pen(Color.FromArgb(55, 58, 68))) g.DrawLine(pen, 0, 2, Width, 2);
            using (var small = new Font("Yu Gothic UI", 8.5f))
            using (var bold = new Font("Yu Gothic UI", 9.5f, FontStyle.Bold))
            {
                TextRenderer.DrawText(g, "収集用スマホ（旧PC）", small, new Point(0, 4), sub);
                if (data == null) return;
                int y = HeadH;
                foreach (var p in data.Phones)
                {
                    var c = LevelColor(p.Level);
                    using (var b = new SolidBrush(c)) g.FillEllipse(b, 10, y + 5, 10, 10);
                    TextRenderer.DrawText(g, p.Name, bold, new Point(26, y), ForeColor);
                    int nx = 26 + TextRenderer.MeasureText(p.Name, bold).Width + 4;
                    var stSize = TextRenderer.MeasureText(p.State, small);
                    TextRenderer.DrawText(g, p.State, small, new Point(nx, y + 2), c);
                    TextRenderer.DrawText(g, p.Detail, small, new Rectangle(nx + stSize.Width + 4, y + 2, Width - nx - stSize.Width - 4, 18), sub, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                    y += RowH;
                }
                if (data.Note != null) TextRenderer.DrawText(g, data.Note, small, new Rectangle(0, y, Width, 18), data.Phones.Count > 0 ? WorkBoard.Yellow : sub, TextFormatFlags.EndEllipsis);
            }
        }
    }

    // ---------------------------------------------------------------- AIの作業状況
    // 各チャットが返事の最後に書く「【状態】作業中｜担当: 競馬｜進捗 3/5｜説明」の行だけを読む (AIは使わない)。
    //  - このPCのチャット: %USERPROFILE%\.claude\projects\*\*.jsonl を直接読む
    //  - 旧PCのチャット: 旧PCの予約作業 ClaudeStatusBoard が OneDrive\作業状況\作業状況.html に2分ごとに書くものを読む
    // 色: 作業中/動いている = 赤、返事待ち = 黄、完了 = 緑、状態行なし = 灰
    // このPCの Claude Code 共通ルール (%USERPROFILE%\.claude\CLAUDE.md) に「返事の最後に【状態】行を書く」を足す。
    // ここに書くと、これから作るチャットも含めて、このPCの全チャットに効く。
    static class StatusRule
    {
        public const string Text =
            "\r\n## 作業状況の報告（おやすみパネル用）\r\n" +
            "- 返事の最後に必ず次の1行を書く（おやすみパネルがこの行を読んで色分けする）:\r\n" +
            "  【状態】作業中｜担当: このチャットの担当｜進捗 3/5｜短い説明\r\n" +
            "- 状態は 作業中（まだ続けて作業する）／返事待ち（返事や確認を待っている）／完了（頼まれたことが終わった）のどれか1つ。進捗は省略してよい。\r\n";

        public static void AskAndAdd()
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
            var file = Path.Combine(dir, "CLAUDE.md");
            try
            {
                var cur = File.Exists(file) ? File.ReadAllText(file, Encoding.UTF8) : "";
                if (cur.Contains("【状態】"))
                {
                    MessageBox.Show("もう書いてあります。\n" + file, "おやすみパネル");
                    return;
                }
                var ok = MessageBox.Show(
                    "このPCの Claude の共通ルールに、次の決まりを書き足します。\n" +
                    "これから作るチャットも含めて、このPCの全チャットに効きます。\n\n" + Text.Trim() + "\n\n書き足す場所: " + file,
                    "おやすみパネル", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
                if (ok != DialogResult.OK) return;
                Directory.CreateDirectory(dir);
                File.WriteAllText(file, cur + (cur.Length > 0 && !cur.EndsWith("\n") ? "\r\n" : "") + Text, new UTF8Encoding(false));
                MessageBox.Show("書き足しました。これから始めるチャットから効きます（いま開いているチャットは、開き直すと効きます）。", "おやすみパネル");
            }
            catch (Exception ex) { MessageBox.Show("書き足せませんでした: " + ex.Message, "おやすみパネル"); }
        }
    }

    static class WorkBoard
    {
        public class Row
        {
            public string Name, Shown, Label, Desc, Meta, Source;
            public Color Color;
            public int Rank;
            public DateTime Updated;
        }
        public class Result
        {
            public List<Row> Rows = new List<Row>();
            public string Note;
        }

        public static readonly Color Red = Color.FromArgb(229, 72, 77);
        public static readonly Color Yellow = Color.FromArgb(245, 197, 24);
        public static readonly Color Green = Color.FromArgb(48, 164, 108);
        public static readonly Color Gray = Color.FromArgb(139, 155, 176);
        const int Days = 3;
        static readonly Regex Pat = new Regex(@"【状態】\s*(作業中|返事待ち|完了)\s*(?:[｜|]\s*(進捗[^｜|\n]*))?\s*(?:[｜|]\s*([^\n]*))?");

        public static Color ColorOf(string shown)
        {
            switch (shown)
            {
                case "作業中": case "動いている": case "バックグラウンドで作業中": return Red;
                case "返事待ち": return Yellow;
                case "完了": return Green;
                default: return Gray;
            }
        }
        static int RankOf(string shown) { return shown == "作業中" || shown == "動いている" || shown == "バックグラウンドで作業中" ? 0 : shown == "返事待ち" ? 1 : shown == "完了" ? 2 : 3; }

        public static Result Collect()
        {
            var r = new Result();
            var notes = new List<string>();
            try { ReadLocal(r.Rows, notes); } catch (Exception ex) { notes.Add("このPC: " + ex.Message); }
            try { var n = ReadOldPc(r.Rows); if (n != null) notes.Add(n); } catch (Exception ex) { notes.Add("旧PC: " + ex.Message); }
            // 同じ名前のチャットが何行もあるとき (予約作業が回るたびに新しいチャットができる等) は、いちばん新しい1行だけ残す
            var newest = new Dictionary<string, Row>();
            foreach (var row in r.Rows)
            {
                var k = row.Source + "|" + row.Name;
                Row cur;
                if (!newest.TryGetValue(k, out cur) || row.Updated > cur.Updated) newest[k] = row;
            }
            r.Rows = new List<Row>(newest.Values);
            r.Rows.Sort((a, b) => a.Rank != b.Rank ? a.Rank.CompareTo(b.Rank) : b.Updated.CompareTo(a.Updated));
            if (notes.Count > 0) r.Note = string.Join(" / ", notes.ToArray());
            return r;
        }

        // ---- このPCのチャット
        static void ReadLocal(List<Row> rows, List<string> notes)
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");
            if (!Directory.Exists(root)) return;
            // 長い場所名（260文字超）でも読めるよう、Windowsでは \\?\ を付けて開く
            if (Path.DirectorySeparatorChar == '\\' && !root.StartsWith(@"\\?\")) root = @"\\?\" + root;
            var now = DateTime.Now;
            int failed = 0; string firstErr = null;
            string[] dirs;
            try { dirs = Directory.GetDirectories(root); } catch (Exception ex) { notes.Add("このPC: " + ex.Message); return; }
            foreach (var dir in dirs)
            {
                string[] files;
                try { files = Directory.GetFiles(dir, "*.jsonl"); }
                catch (Exception ex) { failed++; if (firstErr == null) firstErr = ex.Message; continue; }
                foreach (var path in files)
                {
                    try
                    {
                        var mt = File.GetLastWriteTime(path);
                        if ((now - mt).TotalDays >= Days) continue;
                        var row = ScanJsonl(path, mt, now);
                        if (row != null) rows.Add(row);
                    }
                    catch (Exception ex) { failed++; if (firstErr == null) firstErr = ex.Message; }
                }
            }
            if (failed > 0) notes.Add("このPC: " + failed + "件 読めなかった（" + firstErr + "）");
        }

        static Row ScanJsonl(string path, DateTime mt, DateTime now)
        {
            var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var lines = TailLines(path, 600000);
            string title = null;
            bool active = false;   // 最後のやりとりが「返事の途中」（ツール実行中・考え中）か
            string[] status = null; // state, prog, desc, ts
            bool lastKindFound = false;
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                var line = lines[i];
                bool wantStatus = status == null && line.Contains("【状態】");
                bool wantTitle = title == null && line.Contains("-title\"");
                bool wantKind = !lastKindFound && (line.Contains("\"type\":\"assistant\"") || line.Contains("\"type\":\"user\""));
                if (!wantStatus && !wantTitle && !wantKind) continue;
                Dictionary<string, object> o;
                try { o = js.DeserializeObject(line) as Dictionary<string, object>; } catch { continue; }
                if (o == null) continue;
                var type = Str(o, "type");
                if (wantTitle && (type == "custom-title" || type == "ai-title"))
                    title = Str(o, "customTitle") ?? Str(o, "aiTitle");
                if (o.ContainsKey("isSidechain") && o["isSidechain"] is bool && (bool)o["isSidechain"]) continue;
                if (type != "assistant" && type != "user") continue;
                var msg = o.ContainsKey("message") ? o["message"] as Dictionary<string, object> : null;
                var content = msg != null && msg.ContainsKey("content") ? msg["content"] as object[] : null;
                if (wantKind && !(o.ContainsKey("isMeta") && o["isMeta"] is bool && (bool)o["isMeta"]))
                {
                    // Claude の画面で「○○中…」と出ている間は、最後の返事が end_turn で終わっていない
                    if (type == "assistant") { var sr = msg != null ? Str(msg, "stop_reason") : null; active = sr != "end_turn" && sr != "stop_sequence"; }
                    else active = !line.Contains("[Request interrupted") && !line.Contains("<local-command-stdout>") && !line.Contains("<command-name>");   // 送った直後・ツールの結果が返った直後
                    lastKindFound = true;
                }
                if (wantStatus && type == "assistant" && content != null)
                {
                    for (int k = content.Length - 1; k >= 0 && status == null; k--)
                    {
                        var d = content[k] as Dictionary<string, object>;
                        if (d == null || Str(d, "type") != "text") continue;
                        var ms = Pat.Matches(Str(d, "text") ?? "");
                        if (ms.Count == 0) continue;
                        var m = ms[ms.Count - 1];
                        status = new[] { m.Groups[1].Value, m.Groups[2].Value.Trim(), m.Groups[3].Value.Trim(), Str(o, "timestamp") };
                    }
                }
                if (status != null && title != null && lastKindFound) break;
            }
            if (title == null) title = FindTitleNearTop(path, js);
            if (status == null && title == null && !active) return null;
            var fileId = Path.GetFileNameWithoutExtension(path);
            var name = title ?? (fileId.Length > 8 ? fileId.Substring(0, 8) : fileId);
            // 途中のまま30分以上記録が増えていなければ、閉じられたものとみなす
            bool working = active && (now - mt).TotalMinutes < 30;
            bool background = !working && (now - mt).TotalHours < 6 && CountBackground(lines) > 0;
            if (name.StartsWith("【") && status == null && !working && !background) return null;
            var state = status != null ? status[0] : "不明";
            var shown = working ? "作業中" : background ? "バックグラウンドで作業中" : state;
            var meta = new StringBuilder();
            if (status != null && status[1].Length > 0) meta.Append(status[1]).Append("　");
            if (status != null && status[3] != null) meta.Append("報告 ").Append(FmtTs(status[3])).Append("／");
            meta.Append("最終更新 ").Append(mt.ToString("MM/dd HH:mm"));
            return new Row
            {
                Name = name, Shown = shown, Source = "このPC",
                Label = shown == state ? shown : shown + "（最後の報告: " + state + "）",
                Desc = status != null ? status[2] : working ? "作業中（状態の行はまだない）" : "状態の行がまだない",
                Meta = meta.ToString(), Color = ColorOf(shown), Rank = RankOf(shown), Updated = mt,
            };
        }

        // 裏で動かしている作業（バックグラウンドのコマンドやサブエージェント）のうち、終わりの知らせがまだ来ていない数
        static int CountBackground(List<string> lines)
        {
            int pending = 0;
            foreach (var line in lines)
            {
                if (line.Contains("\"isSidechain\":true")) continue;
                if (line.Contains("\"type\":\"assistant\""))
                {
                    // 裏で動かすコマンド
                    pending += Count(line, "\"name\":\"Bash\"") > 0 ? Count(line, "\"run_in_background\":true") : 0;
                }
                else if (line.Contains("\"type\":\"user\""))
                {
                    // サブエージェントは、結果が「async_launched」（裏で開始）のときだけ数える。
                    // その場で終わったもの（status=completed）は数えない（12/16 旧PCで見つけた誤り: 4時間前のチャットが赤になった）
                    pending += Count(line, "\"status\":\"async_launched\"");
                    pending = Math.Max(0, pending - Count(line, "<task-notification>"));
                }
            }
            return pending;
        }
        static int Count(string s, string w)
        {
            int n = 0, i = 0;
            while ((i = s.IndexOf(w, i, StringComparison.Ordinal)) >= 0) { n++; i += w.Length; }
            return n;
        }

        static string FindTitleNearTop(string path, JavaScriptSerializer js)
        {
            try
            {
                using (var f = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8))
                {
                    string line; int i = 0;
                    while ((line = f.ReadLine()) != null && i++ < 400)
                    {
                        if (!line.Contains("-title\"")) continue;
                        try
                        {
                            var o = js.DeserializeObject(line) as Dictionary<string, object>;
                            if (o != null) { var t = Str(o, "customTitle") ?? Str(o, "aiTitle"); if (t != null) return t; }
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return null;
        }

        static List<string> TailLines(string path, int nbytes)
        {
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long size = f.Length;
                f.Seek(Math.Max(0, size - nbytes), SeekOrigin.Begin);
                var buf = new byte[size - f.Position];
                int read = 0, n;
                while (read < buf.Length && (n = f.Read(buf, read, buf.Length - read)) > 0) read += n;
                var lines = new List<string>(Encoding.UTF8.GetString(buf, 0, read).Split('\n'));
                if (size > nbytes && lines.Count > 0) lines.RemoveAt(0); // 途中から読んだ最初の行は捨てる
                return lines;
            }
        }

        static string Str(Dictionary<string, object> o, string key)
        {
            object v; return o.TryGetValue(key, out v) ? v as string : null;
        }

        static string FmtTs(string ts)
        {
            DateTime t;
            if (DateTime.TryParse(ts, null, System.Globalization.DateTimeStyles.RoundtripKind, out t))
                return t.ToLocalTime().ToString("MM/dd HH:mm");
            return "";
        }

        // ---- 旧PCのチャット (OneDrive 経由の HTML)
        static readonly Regex CardPat = new Regex(
            "<div class=\"c\" style=\"border-left-color:(#[0-9a-fA-F]{6})\"><div class=\"h\"><span class=\"dot\"[^>]*></span><b>(.*?)</b><span class=\"st\">(.*?)</span></div><div class=\"d\">(.*?)</div><div class=\"m\">(.*?)</div></div>",
            RegexOptions.Singleline);
        static readonly Regex UpdatedPat = new Regex(@"最終更新 (\d\d)/(\d\d) (\d\d):(\d\d)");

        static string ReadOldPc(List<Row> rows)
        {
            var file = FindOldPcFile();
            if (file == null) return "旧PCの作業状況ファイルが見つかりません";
            var age = DateTime.Now - File.GetLastWriteTime(file);
            string html;
            using (var f = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8))
                html = f.ReadToEnd();
            foreach (Match m in CardPat.Matches(html))
            {
                var label = Decode(m.Groups[3].Value);
                var shown = label.Split('（')[0];
                var meta = Decode(m.Groups[5].Value);
                var upd = DateTime.MinValue;
                var um = UpdatedPat.Match(meta);
                if (um.Success)
                {
                    try
                    {
                        var now = DateTime.Now;
                        upd = new DateTime(now.Year, int.Parse(um.Groups[1].Value), int.Parse(um.Groups[2].Value), int.Parse(um.Groups[3].Value), int.Parse(um.Groups[4].Value), 0);
                        if (upd > now.AddDays(1)) upd = upd.AddYears(-1);
                    }
                    catch { }
                }
                rows.Add(new Row
                {
                    Name = Decode(m.Groups[2].Value), Shown = shown, Label = label, Source = "旧PC",
                    Desc = Decode(m.Groups[4].Value), Meta = meta,
                    Color = ColorTranslator.FromHtml(m.Groups[1].Value), Rank = RankOf(shown), Updated = upd,
                });
            }
            if (age.TotalMinutes > 10) return "旧PCの作業状況が" + (int)age.TotalMinutes + "分更新されていません";
            return null;
        }

        // 探す順: exe と同じフォルダの board_path.txt に書いた場所 → OneDrive\作業状況 (共有フォルダのショートカットも可)
        internal static string FindOldPcFile()
        {
            var cands = new List<string>();
            try
            {
                var cfg = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "board_path.txt");
                if (File.Exists(cfg))
                {
                    var p = File.ReadAllText(cfg, Encoding.UTF8).Trim().Trim('"');
                    if (p.Length > 0) cands.Add(Directory.Exists(p) ? Path.Combine(p, "作業状況.html") : p);
                }
            }
            catch { }
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var od in new[] { Environment.GetEnvironmentVariable("OneDrive"), Environment.GetEnvironmentVariable("OneDriveConsumer"), Path.Combine(home, "OneDrive") })
                if (!string.IsNullOrEmpty(od)) cands.Add(Path.Combine(od, "作業状況", "作業状況.html"));
            foreach (var c in cands)
                try { if (File.Exists(c)) return c; } catch { }
            return null;
        }

        static string Decode(string s) { return System.Net.WebUtility.HtmlDecode(s); }
    }

    // 作業状況の一覧 (パネルの下半分)
    class WorkBoardView : Control
    {
        const int MaxRows = 8, RowH = 40, HeadH = 26;
        WorkBoard.Result data, raw;
        DateTime refreshedAt;
        bool refreshing;
        int pulse;                                   // 作業中の行の点滅
        int hoverRow = -1;
        readonly System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer { Interval = 500 };
        public event Action RefreshRequested;
        Rectangle RefreshRect { get { return new Rectangle(Width - 64, 2, 64, 20); } }
        readonly ToolTip tip = new ToolTip();
        readonly HashSet<string> hidden = new HashSet<string>(Store.Lines("hidden.txt"));
        public ContextMenuStrip PanelMenu;
        static string Key(WorkBoard.Row r) { return r.Source + "|" + r.Name; }
        public event Action HeightChanged;

        public WorkBoardView()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.FromArgb(28, 30, 36);
            Height = HeadH + 4;
            Cursor = Cursors.Hand;
            anim.Tick += (s, e) =>
            {
                pulse = (pulse + 1) % 4;
                if (refreshing) Invalidate(RefreshRect);
            };
            anim.Start();
        }

        public void MarkRefreshing() { refreshing = true; Invalidate(RefreshRect); }

        // 行にマウスを乗せると、そのチャットの説明が出る
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int i = RowAt(e.Y);
            if (i == hoverRow) return;
            hoverRow = i;
            if (i >= 0)
            {
                var r = data.Rows[i];
                tip.SetToolTip(this, r.Name + "（" + r.Source + "）\n" + r.Label + "\n" + r.Desc + "\n" + r.Meta + "\n\nクリックで Claude を開く");
            }
            else tip.SetToolTip(this, RefreshRect.Contains(e.Location) ? "作業状況を今すぐ読み直す（前回 " + refreshedAt.ToString("H:mm:ss") + "）" : "");
            Invalidate();
        }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hoverRow = -1; Invalidate(); }

        // 行をクリック → Claude のアプリを前に出す (起動していなければブラウザで Claude Code を開く)
        int RowAt(int y)
        {
            if (data == null || y < HeadH) return -1;
            int i = (y - HeadH) / RowH;
            return i < Math.Min(MaxRows, data.Rows.Count) ? i : -1;
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button == MouseButtons.Left && RefreshRect.Contains(e.Location))
            {
                MarkRefreshing();
                if (RefreshRequested != null) RefreshRequested();
                return;
            }
            int i = RowAt(e.Y);
            if (e.Button == MouseButtons.Left && i >= 0) { OpenClaude(); return; }
            if (e.Button != MouseButtons.Right) return;
            var m = new ContextMenuStrip();
            if (i >= 0)
            {
                var row = data.Rows[i];
                m.Items.Add("Claudeを開く", null, (s, ev) => OpenClaude());
                m.Items.Add("「" + row.Name + "」を一覧から隠す", null, (s, ev) => { hidden.Add(Key(row)); SaveHidden(); });
            }
            var restore = new ToolStripMenuItem("隠した行を全部戻す (" + hidden.Count + "件)") { Enabled = hidden.Count > 0 };
            restore.Click += (s, ev) => { hidden.Clear(); SaveHidden(); };
            m.Items.Add(restore);
            if (PanelMenu != null)
            {
                m.Items.Add(new ToolStripSeparator());
                m.Items.Add("パネルのメニュー…", null, (s, ev) => PanelMenu.Show(Cursor.Position));
            }
            m.Show(this, e.Location);
        }

        void SaveHidden()
        {
            Store.Save("hidden.txt", hidden);
            if (raw != null) SetData(raw);
        }

        public static void OpenClaude()
        {
            foreach (var p in Process.GetProcessesByName("claude"))
            {
                var h = p.MainWindowHandle;
                if (h == IntPtr.Zero) continue;
                if (Native.IsIconic(h)) Native.ShowWindow(h, Native.SW_RESTORE);
                Native.SetForegroundWindow(h);
                return;
            }
            try { Process.Start(new ProcessStartInfo("https://claude.ai/code") { UseShellExecute = true }); } catch { }
        }

        public void SetData(WorkBoard.Result all)
        {
            raw = all;
            var r = new WorkBoard.Result { Note = all.Note };
            foreach (var row in all.Rows) if (!hidden.Contains(Key(row))) r.Rows.Add(row);
            data = r;
            refreshedAt = DateTime.Now;
            refreshing = false;
            hoverRow = -1;
            int shown = Math.Min(MaxRows, r.Rows.Count);
            int h = HeadH + shown * RowH + (r.Note != null ? 18 : 0) + (r.Rows.Count > MaxRows ? 16 : 0) + 4;
            if (h != Height) { Height = h; if (HeightChanged != null) HeightChanged(); }
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(BackColor);
            var sub = Color.FromArgb(150, 155, 170);
            using (var pen = new Pen(Color.FromArgb(55, 58, 68))) g.DrawLine(pen, 0, 2, Width, 2);
            using (var small = new Font("Yu Gothic UI", 8.5f))
            using (var bold = new Font("Yu Gothic UI", 9.5f, FontStyle.Bold))
            using (var norm = new Font("Yu Gothic UI", 9f))
            {
                if (data == null)
                {
                    TextRenderer.DrawText(g, "AIの作業状況: 読み込み中…", small, new Point(0, 6), sub);
                    return;
                }
                int red = 0, yellow = 0, green = 0;
                foreach (var r in data.Rows) { if (r.Rank == 0) red++; else if (r.Rank == 1) yellow++; else if (r.Rank == 2) green++; }
                int x = 0;
                x += Draw(g, "AIの作業状況　", small, x, 6, sub);
                x += Draw(g, "● " + red + "  ", small, x, 6, WorkBoard.Red);
                x += Draw(g, "● " + yellow + "  ", small, x, 6, WorkBoard.Yellow);
                x += Draw(g, "● " + green + "  ", small, x, 6, WorkBoard.Green);
                Draw(g, refreshedAt.ToString("H:mm"), small, x, 6, sub);

                // 右上の「⟳ 更新」ボタン
                var rr = RefreshRect;
                using (var b = new SolidBrush(Color.FromArgb(60, 66, 110))) g.FillRectangle(b, rr);
                var spin = new[] { "◐", "◓", "◑", "◒" };
                TextRenderer.DrawText(g, refreshing ? spin[pulse] + " 読込中" : "⟳ 更新", small, rr, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

                int y = HeadH;
                for (int i = 0; i < Math.Min(MaxRows, data.Rows.Count); i++, y += RowH)
                {
                    var r = data.Rows[i];
                    if (i == hoverRow) using (var hb = new SolidBrush(Color.FromArgb(40, 44, 56))) g.FillRectangle(hb, 0, y, Width, RowH - 2);
                    using (var b = new SolidBrush(r.Color))
                    {
                        g.FillRectangle(b, 0, y + 2, 4, RowH - 6);
                        g.FillEllipse(b, 10, y + 6, 10, 10);
                    }
                    var stTxt = r.Label + (r.Source == "旧PC" ? " ・旧PC" : "");
                    var stSize = TextRenderer.MeasureText(stTxt, small);
                    TextRenderer.DrawText(g, stTxt, small, new Rectangle(Width - stSize.Width, y + 2, stSize.Width, 18), r.Color, TextFormatFlags.Right);
                    TextRenderer.DrawText(g, r.Name, bold, new Rectangle(26, y + 1, Width - 30 - stSize.Width, 20), ForeColor, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                    TextRenderer.DrawText(g, r.Desc, norm, new Rectangle(26, y + 19, Width - 26, 18), sub, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }
                if (data.Rows.Count > MaxRows) { TextRenderer.DrawText(g, "ほか " + (data.Rows.Count - MaxRows) + "件（右クリックで不要な行を隠せます）", small, new Point(0, y), sub); y += 16; }
                if (data.Rows.Count == 0 && data.Note == null) TextRenderer.DrawText(g, hidden.Count > 0 ? "表示する行なし（右クリックで隠した行を戻せます）" : "直近3日の記録なし", small, new Point(0, y), sub);
                if (data.Note != null) TextRenderer.DrawText(g, data.Note, small, new Rectangle(0, y, Width, 18), WorkBoard.Yellow, TextFormatFlags.EndEllipsis);
            }
        }

        static int Draw(Graphics g, string s, Font f, int x, int y, Color c)
        {
            TextRenderer.DrawText(g, s, f, new Point(x, y), c, TextFormatFlags.NoPadding);
            return TextRenderer.MeasureText(g, s, f, Size.Empty, TextFormatFlags.NoPadding).Width;
        }
    }

    // ---------------------------------------------------------------- 夜モード
    class NightController : IDisposable
    {
        readonly Form owner;
        public event Action<string> StatusChanged;
        public event Action Exited;
        public bool IsActive { get; private set; }

        IntPtr kbHook = IntPtr.Zero, mouseHook = IntPtr.Zero;
        readonly Native.LowLevelProc kbProc, mouseProc;
        long lastMouseTick;      // 最後にマウス入力を見た時刻
        long ignoreDisplayUntil; // 自分で画面を消した直後はディスプレイ状態の通知を無視
        RgbManager.Snapshot rgbSnapshot;
        readonly object rgbLock = new object();
        System.Windows.Forms.Timer offTimer;

        public NightController(Form owner)
        {
            this.owner = owner;
            kbProc = KeyboardHook;
            mouseProc = MouseHook;
        }

        void Status(string s) { var h = StatusChanged; if (h != null) h(s); }

        public void Enter()
        {
            IsActive = true;
            Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED);
            Status("おやすみ中 ・ キーボードのキーで戻ります");

            // RGBを消す (別スレッド)
            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (rgbLock)
                {
                    try
                    {
                        rgbSnapshot = RgbManager.TurnOff();
                        if (!IsActive) { RgbManager.Restore(rgbSnapshot); rgbSnapshot = null; }
                    }
                    catch (Exception ex) { Status("おやすみ中 ・ RGBは消せませんでした (" + ex.Message + ")"); }
                }
            });

            // ボタンを離した直後のマウス操作で画面が戻らないよう、少し待ってからフックと消灯
            offTimer = new System.Windows.Forms.Timer { Interval = 1200 };
            offTimer.Tick += (s, e) =>
            {
                offTimer.Stop(); offTimer.Dispose(); offTimer = null;
                if (!IsActive) return;
                InstallHooks();
                MonitorOff();
            };
            offTimer.Start();
        }

        public void Exit()
        {
            if (!IsActive) return;
            IsActive = false;
            if (offTimer != null) { offTimer.Stop(); offTimer.Dispose(); offTimer = null; }
            RemoveHooks();
            Native.SetThreadExecutionState(Native.ES_CONTINUOUS);
            MonitorOn();
            Status("おかえりなさい ・ 元に戻しています…");
            if (Exited != null) Exited();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (rgbLock)
                {
                    try
                    {
                        if (rgbSnapshot != null) RgbManager.Restore(rgbSnapshot);
                        rgbSnapshot = null;
                        Status("待機中 ・ 元に戻しました (" + DateTime.Now.ToString("H:mm") + ")");
                    }
                    catch (Exception ex) { Status("待機中 ・ RGBを戻せませんでした (" + ex.Message + ")"); }
                }
            });
        }

        void MonitorOff()
        {
            ignoreDisplayUntil = Environment.TickCount + 3000;
            Native.PostMessage(Native.HWND_BROADCAST, Native.WM_SYSCOMMAND, (IntPtr)Native.SC_MONITORPOWER, (IntPtr)2);
        }

        void MonitorOn()
        {
            Native.PostMessage(Native.HWND_BROADCAST, Native.WM_SYSCOMMAND, (IntPtr)Native.SC_MONITORPOWER, (IntPtr)(-1));
            // 一部の環境では上だけでは点かないため、ゼロ移動の入力も送る
            var input = new Native.INPUT { type = 0 };
            input.mi.dwFlags = Native.MOUSEEVENTF_MOVE;
            Native.SendInput(1, new[] { input }, Marshal.SizeOf(typeof(Native.INPUT)));
        }

        // ディスプレイの状態が変わったときの通知
        public void OnPowerBroadcast(IntPtr wParam, IntPtr lParam)
        {
            if (!IsActive || wParam.ToInt32() != Native.PBT_POWERSETTINGCHANGE || lParam == IntPtr.Zero) return;
            var ps = (Native.POWERBROADCAST_SETTING)Marshal.PtrToStructure(lParam, typeof(Native.POWERBROADCAST_SETTING));
            if (ps.PowerSetting != Native.GUID_CONSOLE_DISPLAY_STATE) return;
            int state = Marshal.ReadInt32(lParam, 20); // 0=off, 1=on, 2=dimmed
            if (state != 1) return;
            if (Environment.TickCount < ignoreDisplayUntil) return;

            if (Environment.TickCount - lastMouseTick < 3000)
            {
                // マウスで画面がついた → すぐ消し直す
                MonitorOff();
            }
            else
            {
                // 原因不明で画面がついた (ロック画面や Ctrl+Alt+Del など) → 閉じ込めないよう夜モードを解除
                Exit();
            }
        }

        void InstallHooks()
        {
            var mod = Native.GetModuleHandle(null);
            if (kbHook == IntPtr.Zero) kbHook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, kbProc, mod, 0);
            if (mouseHook == IntPtr.Zero) mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, mouseProc, mod, 0);
        }

        void RemoveHooks()
        {
            if (kbHook != IntPtr.Zero) { Native.UnhookWindowsHookEx(kbHook); kbHook = IntPtr.Zero; }
            if (mouseHook != IntPtr.Zero) { Native.UnhookWindowsHookEx(mouseHook); mouseHook = IntPtr.Zero; }
        }

        bool exitQueued;
        IntPtr KeyboardHook(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && IsActive)
            {
                int msg = wParam.ToInt32();
                if ((msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN) && !exitQueued)
                {
                    exitQueued = true;
                    owner.BeginInvoke((Action)(() => { exitQueued = false; Exit(); }));
                }
                return (IntPtr)1; // 起こすためのキーは他のアプリに渡さない
            }
            return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        IntPtr MouseHook(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && IsActive)
            {
                lastMouseTick = Environment.TickCount;
                return (IntPtr)1; // 夜の間のマウス操作 (誤クリック) は無視
            }
            return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        public void Dispose()
        {
            RemoveHooks();
        }
    }

    // ---------------------------------------------------------------- OpenRGB
    static class RgbManager
    {
        const string Host = "127.0.0.1";
        const int Port = 6742;
        static readonly string[] OpenRgbPaths =
        {
            @"C:\Program Files\OpenRGB\OpenRGB.exe",
            @"C:\Program Files (x86)\OpenRGB\OpenRGB.exe",
        };

        public class Snapshot
        {
            public List<KeyValuePair<int, byte[]>> Modes = new List<KeyValuePair<int, byte[]>>(); // (コントローラ番号, 元のモードのデータ)
            public List<int> ModeIndexes = new List<int>();
        }

        static OrgbClient Connect()
        {
            try { return new OrgbClient(Host, Port); }
            catch (SocketException) { }

            // OpenRGB のサーバーが動いていなければ起動する
            string exe = null;
            foreach (var p in OpenRgbPaths) if (File.Exists(p)) { exe = p; break; }
            if (exe == null) throw new Exception("OpenRGBが見つかりません");
            Process.Start(new ProcessStartInfo(exe, "--server --startminimized") { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) });
            var until = DateTime.Now.AddSeconds(25);
            while (DateTime.Now < until)
            {
                Thread.Sleep(1000);
                try
                {
                    var c = new OrgbClient(Host, Port);
                    if (c.ControllerCount() > 0) return c;
                    c.Dispose();
                }
                catch (SocketException) { }
            }
            throw new Exception("OpenRGBのサーバーが起動しません");
        }

        public static int CountControllers()
        {
            using (var c = Connect()) return c.ControllerCount();
        }

        public static Snapshot TurnOff()
        {
            var snap = new Snapshot();
            using (var c = Connect())
            {
                int n = c.ControllerCount();
                for (int i = 0; i < n; i++)
                {
                    var info = c.GetController(i);
                    int off = info.ModeNames.FindIndex(m => m.Equals("Off", StringComparison.OrdinalIgnoreCase));
                    if (info.ActiveMode >= 0 && info.ActiveMode < info.ModeData.Count)
                    {
                        snap.Modes.Add(new KeyValuePair<int, byte[]>(i, info.ModeData[info.ActiveMode]));
                        snap.ModeIndexes.Add(info.ActiveMode);
                    }
                    // 黒で塗る: Static モードの色を黒に (確実に暗くなる)。無ければ Off モード、それも無ければ Direct で黒
                    int st = FindMode(info, StaticNames);
                    if (st >= 0 && info.ModeColorCount[st] >= 1) c.UpdateMode(i, st, WithColor(info, st, Color.Black));
                    else if (off >= 0) c.UpdateMode(i, off, info.ModeData[off]);
                    else c.SetAllLedsBlack(i, info);
                }
            }
            return snap;
        }

        static readonly string[] StaticNames = { "Static" };
        static readonly string[] RainbowNames = { "Rainbow", "Rainbow Wave", "Spectrum Cycle", "Color Wave", "Spectrum" };

        static int FindMode(ControllerInfo info, string[] names)
        {
            foreach (var n in names)
            {
                int i = info.ModeNames.FindIndex(m => m.Equals(n, StringComparison.OrdinalIgnoreCase));
                if (i >= 0) return i;
            }
            return -1;
        }

        // ファンが受け取る色の順番 (RGB / GRB など)。ファンによっては赤と緑が入れ替わるため
        public static readonly string[] Orders = { "RGB", "GRB", "BRG", "RBG", "GBR", "BGR" };
        public static string Order = "RGB";

        static Color Reorder(Color c)
        {
            // Order[i] = ファンが i 番目の値を何色として読むか → i 番目にはその色の値を送る
            int[] want = new int[3];
            for (int i = 0; i < 3; i++) want[i] = Order[i] == 'R' ? c.R : Order[i] == 'G' ? c.G : c.B;
            return Color.FromArgb(want[0], want[1], want[2]);
        }

        // モードのデータの「モード固有の色」をすべて c に書き換えたコピーを作る
        static byte[] WithColor(ControllerInfo info, int mode, Color c)
        {
            var raw = (byte[])info.ModeData[mode].Clone();
            Buffer.BlockCopy(BitConverter.GetBytes(2u), 0, raw, info.ModeColorModeOffset[mode], 4); // MODE_COLORS_MODE_SPECIFIC
            int k = info.ModeColorCount[mode];
            for (int j = 0; j < k; j++)
            {
                int o = raw.Length - 4 * (k - j);
                raw[o] = c.R; raw[o + 1] = c.G; raw[o + 2] = c.B; raw[o + 3] = 0;
            }
            return raw;
        }

        // 全部を1色にする: 「Static」モードの色を書き換える。無ければ Direct で全LEDを塗る
        public static void SetColor(Color c)
        {
            c = Reorder(c);
            using (var cl = Connect())
            {
                int n = cl.ControllerCount();
                for (int i = 0; i < n; i++)
                {
                    var info = cl.GetController(i);
                    int st = FindMode(info, StaticNames);
                    if (st >= 0 && info.ModeColorCount[st] >= 1) cl.UpdateMode(i, st, WithColor(info, st, c));
                    else cl.SetAllLeds(i, info, c);
                }
            }
        }

        // 買ったときの虹色に戻す
        public static bool SetRainbow()
        {
            bool any = false;
            using (var cl = Connect())
            {
                int n = cl.ControllerCount();
                for (int i = 0; i < n; i++)
                {
                    var info = cl.GetController(i);
                    int r = FindMode(info, RainbowNames);
                    if (r >= 0) { cl.UpdateMode(i, r, info.ModeData[r]); any = true; }
                }
            }
            return any;
        }

        public static void Restore(Snapshot snap)
        {
            if (snap == null) return;
            using (var c = Connect())
            {
                for (int k = 0; k < snap.Modes.Count; k++)
                    c.UpdateMode(snap.Modes[k].Key, snap.ModeIndexes[k], snap.Modes[k].Value);
            }
        }
    }

    class ControllerInfo
    {
        public string Name;
        public int ActiveMode;
        public List<string> ModeNames = new List<string>();
        public List<byte[]> ModeData = new List<byte[]>();
        public List<int> ModeColorCount = new List<int>();   // モード固有の色の数
        public List<int> ModeColorModeOffset = new List<int>(); // raw 内の color_mode の位置
        public int LedCount;
        public int DirectMode = -1;
    }

    // OpenRGB SDK (ネットワーク) の最小限のクライアント
    class OrgbClient : IDisposable
    {
        const uint REQUEST_CONTROLLER_COUNT = 0;
        const uint REQUEST_CONTROLLER_DATA = 1;
        const uint REQUEST_PROTOCOL_VERSION = 40;
        const uint SET_CLIENT_NAME = 50;
        const uint RGBCONTROLLER_UPDATELEDS = 1050;
        const uint RGBCONTROLLER_UPDATEMODE = 1101;
        const uint ClientProtocol = 4;

        readonly TcpClient tcp;
        readonly NetworkStream stream;
        readonly uint protocol;

        public OrgbClient(string host, int port)
        {
            tcp = new TcpClient();
            var ar = tcp.BeginConnect(host, port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(2000) || !tcp.Connected)
            {
                tcp.Close();
                throw new SocketException(10061);
            }
            tcp.EndConnect(ar);
            stream = tcp.GetStream();
            stream.ReadTimeout = 5000;
            stream.WriteTimeout = 5000;
            Send(0, REQUEST_PROTOCOL_VERSION, BitConverter.GetBytes(ClientProtocol));
            uint server = BitConverter.ToUInt32(Receive(REQUEST_PROTOCOL_VERSION), 0);
            protocol = Math.Min(server, ClientProtocol);
            Send(0, SET_CLIENT_NAME, Encoding.ASCII.GetBytes("Oyasumi Panel\0"));
        }

        public int ControllerCount()
        {
            Send(0, REQUEST_CONTROLLER_COUNT, new byte[0]);
            return (int)BitConverter.ToUInt32(Receive(REQUEST_CONTROLLER_COUNT), 0);
        }

        public ControllerInfo GetController(int index)
        {
            Send((uint)index, REQUEST_CONTROLLER_DATA, BitConverter.GetBytes(protocol));
            var d = Receive(REQUEST_CONTROLLER_DATA);
            var info = new ControllerInfo();
            int p = 4;           // data_size
            p += 4;              // type
            info.Name = ReadString(d, ref p);
            if (protocol >= 1) ReadString(d, ref p); // vendor
            ReadString(d, ref p); // description
            ReadString(d, ref p); // version
            ReadString(d, ref p); // serial
            ReadString(d, ref p); // location
            int numModes = BitConverter.ToUInt16(d, p); p += 2;
            info.ActiveMode = BitConverter.ToInt32(d, p); p += 4;
            for (int m = 0; m < numModes; m++)
            {
                int start = p;
                string name = ReadString(d, ref p);
                p += 4 + 4 + 4 + 4;               // value, flags, speed_min, speed_max
                if (protocol >= 3) p += 4 + 4;    // brightness_min, brightness_max
                p += 4 + 4;                       // colors_min, colors_max
                p += 4;                           // speed
                if (protocol >= 3) p += 4;        // brightness
                p += 4;                           // direction
                int colorModeOff = p - start; p += 4; // color_mode
                int numColors = BitConverter.ToUInt16(d, p); p += 2 + 4 * numColors;
                var raw = new byte[p - start];
                Buffer.BlockCopy(d, start, raw, 0, raw.Length);
                info.ModeNames.Add(name);
                info.ModeData.Add(raw);
                info.ModeColorCount.Add(numColors);
                info.ModeColorModeOffset.Add(colorModeOff);
                if (name.Equals("Direct", StringComparison.OrdinalIgnoreCase)) info.DirectMode = m;
            }
            // zones を飛ばして LED 数を読む
            int numZones = BitConverter.ToUInt16(d, p); p += 2;
            for (int z = 0; z < numZones; z++)
            {
                ReadString(d, ref p);
                p += 4 + 4 + 4 + 4;             // type, leds_min, leds_max, leds_count
                int matrixLen = BitConverter.ToUInt16(d, p); p += 2 + matrixLen;
                if (protocol >= 4)
                {
                    int numSegments = BitConverter.ToUInt16(d, p); p += 2;
                    for (int s = 0; s < numSegments; s++) { ReadString(d, ref p); p += 4 + 4 + 4; }
                }
            }
            info.LedCount = BitConverter.ToUInt16(d, p);
            return info;
        }

        public void UpdateMode(int controller, int modeIndex, byte[] modeData)
        {
            var payload = new byte[8 + modeData.Length];
            Buffer.BlockCopy(BitConverter.GetBytes((uint)payload.Length), 0, payload, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(modeIndex), 0, payload, 4, 4);
            Buffer.BlockCopy(modeData, 0, payload, 8, modeData.Length);
            Send((uint)controller, RGBCONTROLLER_UPDATEMODE, payload);
        }

        public void SetAllLedsBlack(int controller, ControllerInfo info) { SetAllLeds(controller, info, Color.Black); }

        public void SetAllLeds(int controller, ControllerInfo info, Color c)
        {
            if (info.DirectMode >= 0) UpdateMode(controller, info.DirectMode, info.ModeData[info.DirectMode]);
            int n = info.LedCount;
            var payload = new byte[4 + 2 + 4 * n];
            Buffer.BlockCopy(BitConverter.GetBytes((uint)payload.Length), 0, payload, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes((ushort)n), 0, payload, 4, 2);
            for (int i = 0; i < n; i++) { payload[6 + 4 * i] = c.R; payload[7 + 4 * i] = c.G; payload[8 + 4 * i] = c.B; }
            Send((uint)controller, RGBCONTROLLER_UPDATELEDS, payload);
        }

        static string ReadString(byte[] d, ref int p)
        {
            int len = BitConverter.ToUInt16(d, p); p += 2;
            string s = len > 0 ? Encoding.UTF8.GetString(d, p, Math.Max(len - 1, 0)) : "";
            p += len;
            return s;
        }

        void Send(uint dev, uint id, byte[] data)
        {
            var buf = new byte[16 + data.Length];
            Encoding.ASCII.GetBytes("ORGB").CopyTo(buf, 0);
            BitConverter.GetBytes(dev).CopyTo(buf, 4);
            BitConverter.GetBytes(id).CopyTo(buf, 8);
            BitConverter.GetBytes((uint)data.Length).CopyTo(buf, 12);
            data.CopyTo(buf, 16);
            stream.Write(buf, 0, buf.Length);
        }

        byte[] Receive(uint expectedId)
        {
            while (true)
            {
                var h = ReadExact(16);
                uint id = BitConverter.ToUInt32(h, 8);
                uint len = BitConverter.ToUInt32(h, 12);
                var body = len > 0 ? ReadExact((int)len) : new byte[0];
                if (id == expectedId) return body;
                // それ以外 (機器リスト更新の通知など) は読み捨てる
            }
        }

        byte[] ReadExact(int n)
        {
            var buf = new byte[n];
            int o = 0;
            while (o < n)
            {
                int r = stream.Read(buf, o, n - o);
                if (r <= 0) throw new IOException("OpenRGBとの接続が切れました");
                o += r;
            }
            return buf;
        }

        public void Dispose()
        {
            try { stream.Flush(); Thread.Sleep(100); } catch { }
            tcp.Close();
        }
    }

    // ---------------------------------------------------------------- Win32
    static class Native
    {
        public const int WS_EX_TOOLWINDOW = 0x80;
        public const int WM_WINDOWPOSCHANGING = 0x46;
        public const int WM_MOUSEACTIVATE = 0x21;
        public const int MA_NOACTIVATE = 3;
        public const int WM_SYSCOMMAND = 0x112;
        public const int SC_MONITORPOWER = 0xF170;
        public const int WM_POWERBROADCAST = 0x218;
        public const int PBT_POWERSETTINGCHANGE = 0x8013;
        public const int DEVICE_NOTIFY_WINDOW_HANDLE = 0;
        public const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
        public const int WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104;
        public const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x1;
        public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;
        public const uint MOUSEEVENTF_MOVE = 0x1;
        public static readonly IntPtr HWND_BOTTOM = (IntPtr)1;
        public static readonly IntPtr HWND_BROADCAST = (IntPtr)0xFFFF;
        public static Guid GUID_CONSOLE_DISPLAY_STATE = new Guid("6fe69556-704a-47a0-8f24-c28d936fda47");

        public delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct POWERBROADCAST_SETTING { public Guid PowerSetting; public uint DataLength; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT { public uint type; public MOUSEINPUT mi; }

        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelProc fn, IntPtr hMod, uint threadId);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] public static extern uint SendInput(uint n, INPUT[] inputs, int size);
        [DllImport("user32.dll")] public static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid PowerSettingGuid, int Flags);
        [DllImport("kernel32.dll")] public static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint flags);
        public const int SW_RESTORE = 9;
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    }
}

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MuseClient
{
    public class MainForm : Form
    {
        // ---------------- account profiles ----------------
        // One WebView2 user-data folder per account, so each account keeps its
        // own Muse sign-in. The original profile folder (%LOCALAPPDATA%\Muse\
        // WebView2) is registered as the first account and is never moved or
        // reset. New accounts live under %LOCALAPPDATA%\Muse\Profiles\<id>.
        // The list (and the UI theme) is stored in
        // %LOCALAPPDATA%\Muse\accounts.json.

        // Layout (v1.4.0, WorkBuddy-style): the window's client area is the
        // theme's page background; the sidebar is a FLOATING CARD on it
        // (margins on all sides, ~15px radius, soft shadow) carrying the
        // Muse logo + wordmark, a search box, nav rows (new chat,
        // appearance) and the account chip pinned to the card's bottom;
        // both popovers open upward/side from their rows. The right side
        // has a slim title strip (drag area + caption buttons) that merges
        // into the background above the WebView2. Plans A/B/C from the
        // design review are three switchable shell themes; theme B also
        // darkens the page, A/C blend the page background via injected CSS
        // (see ApplyPageTheme).

        // Custom chrome (borderless window, integrated title strip) follows
        // the Windows 11 Fluent title-bar model: 46px-wide caption buttons
        // with 10px glyphs, close hover #E81123, system-handled 8px radius.
        private const bool UseCustomChrome = true;
        private const int SidebarPanelWidth = 282;
        private const int StripHeight = 38;

        private sealed class AccountEntry
        {
            public string name { get; set; }
            public string folder { get; set; }
        }

        private sealed class AccountsConfig
        {
            public List<AccountEntry> accounts { get; set; } = new List<AccountEntry>();
            public int lastUsed { get; set; }
            public string theme { get; set; }
        }

        private static string MuseDir
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Muse");
            }
        }

        private static string ConfigPath
        {
            get { return Path.Combine(MuseDir, "accounts.json"); }
        }

        private static string LegacyProfileDir
        {
            get { return Path.Combine(MuseDir, "WebView2"); }
        }

        private static string VersionText
        {
            get
            {
                try
                {
                    object[] attrs = typeof(MainForm).Assembly.GetCustomAttributes(
                        typeof(AssemblyInformationalVersionAttribute), false);
                    if (attrs.Length > 0)
                    {
                        string v = ((AssemblyInformationalVersionAttribute)attrs[0]).InformationalVersion;
                        if (!string.IsNullOrEmpty(v))
                        {
                            int plus = v.IndexOf('+');
                            if (plus >= 0) v = v.Substring(0, plus);
                            return v;
                        }
                    }
                }
                catch
                {
                }
                return "1.4.3";
            }
        }

        private AccountsConfig _config;
        private int _currentIndex = -1;
        private bool _switching;
        private string _themeId = "A";
        private ThemeDef _theme = Themes.A;
        private AccountPanelForm _accountPanel;
        private DateTime _panelShownAt = DateTime.MinValue;
        private AccountPanelForm _themePanel;
        private bool _accountOpen;
        private bool _themeOpen;
        private DateTime _chipSuppressUntil = DateTime.MinValue;
        private DateTime _accountRowSuppressUntil = DateTime.MinValue;
        private DateTime _appearanceSuppressUntil = DateTime.MinValue;
        private bool _lastMaximized;
        private bool _historyBusy;
        private bool _historyInitialCloseDone;
        private bool _historyPending;
        private bool _historyFallback = true;
        private bool _historyGotTitles;
        private int _historyAutoRetry;
        private int _historySchedGen;

        // TEMP DIAG hook (v1.4.1 page-recon builds only; the final build
        // ships with DiagEnabled = false). When enabled, JS dropped into
        // C:\Users\78352\v141\diag\script.js runs in the page and its
        // return value lands in result.txt next to it.
        private const bool DiagEnabled = false;
        private System.Windows.Forms.Timer _diagTimer;
        private DateTime _diagLastWrite = DateTime.MinValue;

        private readonly SidebarPanel _sidebar;
        private readonly TitleStripPanel _titleStrip;
        private readonly Panel _rightPanel;
        private readonly Panel _webHost;
        private WebView2 _webView;

        private AccountChip Chip { get { return _sidebar.Chip; } }
        private AppearanceButton AppearanceBtn { get { return _sidebar.Appearance; } }
        private NavRowButton NewChatBtn { get { return _sidebar.NewChat; } }
        private SearchBoxControl SearchBoxCtl { get { return _sidebar.Search; } }

        public MainForm()
        {
            Text = "Muse";
            AutoScaleMode = AutoScaleMode.Dpi;
            Width = 1200;
            Height = 800;
            MinimumSize = new Size(780, 540);
            StartPosition = FormStartPosition.CenterScreen;
            if (UseCustomChrome)
            {
                FormBorderStyle = FormBorderStyle.None;
            }

            string iconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "muse.ico");
            if (File.Exists(iconPath))
            {
                Icon = new Icon(iconPath);
            }

            // Floating sidebar card: wordmark, search, nav rows, account
            // chip. Positioned by LayoutShell (not docked).
            _sidebar = new SidebarPanel { Width = SidebarPanelWidth };
            Chip.Click += AccountChip_Click;
            AppearanceBtn.Click += AppearanceButton_Click;
            NewChatBtn.Click += NewChatButton_Click;
            SearchBoxCtl.Click += SearchBox_Click;
            _sidebar.SearchNav.Click += SearchBox_Click;
            _sidebar.AccountRow.Click += AccountRow_Click;
            foreach (NavRowButton row in _sidebar.Sections)
            {
                row.Click += SectionButton_Click;
            }
            _sidebar.History.ItemClicked += HistoryItem_Click;
            _sidebar.History.HeaderClicked += () => RefreshHistoryAsync();

            // Right side: slim title strip over the web host. The web host
            // keeps a resize rim (right/bottom) while not maximized.
            _titleStrip = new TitleStripPanel(UseCustomChrome)
            {
                Dock = DockStyle.Top,
                Height = StripHeight
            };

            _webHost = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.White,
                Padding = UseCustomChrome ? new Padding(0, 0, 4, 4) : Padding.Empty
            };
            if (UseCustomChrome)
            {
                _webHost.MouseDown += WebHost_MouseDown;
                _webHost.MouseMove += WebHost_MouseMove;
            }

            _rightPanel = new Panel();
            _rightPanel.Controls.Add(_webHost);
            _rightPanel.Controls.Add(_titleStrip);

            Controls.Add(_rightPanel);
            Controls.Add(_sidebar);
            LayoutShell();
            UiArt.Scale = DpiScale;
            _sidebar.LayoutScale = DpiScale;
            DpiChanged += (sender, args) =>
            {
                UiArt.Scale = DpiScale;
                _sidebar.LayoutScale = DpiScale;
                LayoutShell();
            };

            // The form's own background shows in the gaps around the card;
            // dragging there moves the window, edges resize it.
            MouseDown += ShellBack_MouseDown;
            MouseMove += ShellBack_MouseMove;

            LoadConfig();
            ApplyTheme(_config.theme, false);
            UpdateAccountButton();

            Deactivate += (sender, args) =>
            {
                // Showing one of our own popover panels activates it, which
                // deactivates this form — that must not close the panel that
                // was just opened. Form.ActiveForm is not a reliable signal
                // here (it still reports this form while the panel's
                // activation is in flight), so use the show timestamp.
                if (DateTime.UtcNow - _panelShownAt < TimeSpan.FromMilliseconds(750)) return;
                CloseAllPanels();
            };
            Move += (sender, args) => CloseAllPanels();

            if (DiagEnabled)
            {
                _diagTimer = new System.Windows.Forms.Timer { Interval = 1500 };
                _diagTimer.Tick += DiagTimer_Tick;
                _diagTimer.Start();
            }

            Shown += async (sender, args) =>
            {
                try
                {
                    int start = _config.lastUsed;
                    if (start < 0 || start >= _config.accounts.Count) start = 0;
                    await SwitchToAsync(start);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "启动失败：" + ex.Message, "Muse",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };
        }

        // ---------------- custom chrome plumbing ----------------

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (UseCustomChrome)
            {
                NativeWindow.ApplyDwmFrame(this, true);
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            CloseAllPanels();
            LayoutShell();
            if (!UseCustomChrome || _webHost == null) return;
            bool max = WindowState == FormWindowState.Maximized;
            _webHost.Padding = max ? Padding.Empty : new Padding(0, 0, 4, 4);
            if (max != _lastMaximized)
            {
                _lastMaximized = max;
                NativeWindow.ApplyDwmFrame(this, !max);
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (_accountPanel != null)
            {
                try { _accountPanel.Dispose(); } catch { }
                _accountPanel = null;
            }
            if (_themePanel != null)
            {
                try { _themePanel.Dispose(); } catch { }
                _themePanel = null;
            }
            base.OnFormClosed(e);
        }

        // Keep a maximized borderless window inside the working area
        // (otherwise it would cover the taskbar).
        protected override void WndProc(ref Message m)
        {
            if (UseCustomChrome && m.Msg == 0x0024) // WM_GETMINMAXINFO
            {
                base.WndProc(ref m);
                var mmi = (NativeWindow.MINMAXINFO)Marshal.PtrToStructure(
                    m.LParam, typeof(NativeWindow.MINMAXINFO));
                Screen scr = Screen.FromHandle(Handle);
                Rectangle wa = scr.WorkingArea;
                Rectangle mon = scr.Bounds;
                mmi.ptMaxPosition.X = wa.Left - mon.Left;
                mmi.ptMaxPosition.Y = wa.Top - mon.Top;
                mmi.ptMaxSize.X = wa.Width;
                mmi.ptMaxSize.Y = wa.Height;
                Marshal.StructureToPtr(mmi, m.LParam, false);
                return;
            }
            base.WndProc(ref m);
        }

        private void WebHost_MouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (WindowState == FormWindowState.Maximized) return;
            Point fp = PointToClient(_webHost.PointToScreen(e.Location));
            int ht = NativeWindow.EdgeHit(this, fp);
            if (ht != 0) NativeWindow.BeginDrag(this, ht);
        }

        private void WebHost_MouseMove(object sender, MouseEventArgs e)
        {
            if (WindowState == FormWindowState.Maximized)
            {
                _webHost.Cursor = Cursors.Default;
                return;
            }
            Point fp = PointToClient(_webHost.PointToScreen(e.Location));
            _webHost.Cursor = NativeWindow.CursorForHit(NativeWindow.EdgeHit(this, fp));
        }

        // Floating-card layout: the sidebar card floats on the form's
        // background with margins on all sides; the right panel (title
        // strip + web host) fills the remaining space edge to edge.
        private float DpiScale { get { return DeviceDpi / 96f; } }

        private int LS(double v) { return (int)Math.Round(v * DpiScale); }

        private void LayoutShell()
        {
            if (_sidebar == null || _rightPanel == null) return;
            // Sidebar card width follows the window (spec: the mockup's
            // card is ~23% of the window width), clamped to [264, 360]
            // logical px; the panel is the card plus 18px of shadow room.
            double clientLogicalW = ClientSize.Width / (double)DpiScale;
            int cardLogical = (int)Math.Round(clientLogicalW * 0.23);
            if (cardLogical < 264) cardLogical = 264;
            if (cardLogical > 360) cardLogical = 360;
            int panelLogical = cardLogical + 18;
            _sidebar.SetBounds(LS(6), LS(6), LS(panelLogical),
                Math.Max(LS(220), ClientSize.Height - LS(12)));
            int rx = LS(6) + LS(panelLogical) + LS(4);
            _rightPanel.SetBounds(rx, 0,
                Math.Max(120, ClientSize.Width - rx), ClientSize.Height);
        }

        private void ShellBack_MouseDown(object sender, MouseEventArgs e)
        {
            if (!UseCustomChrome || e.Button != MouseButtons.Left) return;
            if (WindowState != FormWindowState.Maximized)
            {
                int ht = NativeWindow.EdgeHit(this, e.Location);
                if (ht != 0)
                {
                    NativeWindow.BeginDrag(this, ht);
                    return;
                }
            }
            if (e.Clicks == 2)
            {
                WindowState = WindowState == FormWindowState.Maximized
                    ? FormWindowState.Normal
                    : FormWindowState.Maximized;
                return;
            }
            if (WindowState == FormWindowState.Maximized) return;
            NativeWindow.BeginDrag(this, NativeWindow.HTCAPTION);
        }

        private void ShellBack_MouseMove(object sender, MouseEventArgs e)
        {
            if (!UseCustomChrome) return;
            Cursor = NativeWindow.CursorForHit(NativeWindow.EdgeHit(this, e.Location));
        }

        // ---------------- config ----------------

        private void LoadConfig()
        {
            AccountsConfig cfg = null;
            try
            {
                if (File.Exists(ConfigPath))
                {
                    string json = File.ReadAllText(ConfigPath, Encoding.UTF8);
                    cfg = JsonSerializer.Deserialize<AccountsConfig>(json);
                }
            }
            catch
            {
                cfg = null;
            }

            if (cfg == null || cfg.accounts == null || cfg.accounts.Count == 0)
            {
                cfg = new AccountsConfig();
                cfg.accounts.Add(new AccountEntry
                {
                    name = "账号1",
                    folder = LegacyProfileDir
                });
                cfg.lastUsed = 0;
                cfg.theme = "A";
                _config = cfg;
                SaveConfig();
                return;
            }

            foreach (AccountEntry a in cfg.accounts)
            {
                if (string.IsNullOrEmpty(a.name)) a.name = "账号";
                if (string.IsNullOrEmpty(a.folder)) a.folder = LegacyProfileDir;
            }
            if (cfg.lastUsed < 0 || cfg.lastUsed >= cfg.accounts.Count) cfg.lastUsed = 0;
            cfg.theme = Themes.Normalize(cfg.theme);
            _config = cfg;
        }

        private void SaveConfig()
        {
            try
            {
                Directory.CreateDirectory(MuseDir);
                var opts = new JsonSerializerOptions { WriteIndented = true };
                string json = JsonSerializer.Serialize(_config, opts);
                File.WriteAllText(ConfigPath, json, new UTF8Encoding(false));
            }
            catch
            {
                // In-memory state stays correct for this session even if the
                // config file cannot be written.
            }
        }

        private async void DiagTimer_Tick(object sender, EventArgs e)
        {
            string dir = @"C:\Users\78352\v141\diag";
            try
            {
                string sp = Path.Combine(dir, "script.js");
                if (!File.Exists(sp)) return;
                DateTime wt = File.GetLastWriteTimeUtc(sp);
                if (wt == _diagLastWrite) return;
                var wv = _webView;
                if (wv == null || wv.CoreWebView2 == null) return; // retry next tick
                _diagLastWrite = wt;
                string script = File.ReadAllText(sp);
                string raw = await wv.CoreWebView2.ExecuteScriptAsync(script);
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "result.txt"),
                    wt.ToString("o") + "\n" + (raw ?? "null"));
            }
            catch (Exception ex)
            {
                try
                {
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "result.txt"),
                        "ERROR " + ex.Message);
                }
                catch { }
            }
        }

        // ---------------- themes ----------------

        private void ApplyTheme(string id, bool save)
        {
            _themeId = Themes.Normalize(id);
            _theme = Themes.Get(_themeId);
            if (_config != null) _config.theme = _themeId;

            BackColor = _theme.PageBg;
            _sidebar.Theme = _theme;
            AppearanceBtn.ThemeName = _theme.DisplayName;
            _titleStrip.Theme = _theme;
            _webHost.BackColor = _theme.PageBg;
            if (save) SaveConfig();
            Invalidate(true);
            ApplyPageTheme();
        }

        // ---------------- web page theme (the shell reaches the page) ----------------
        // An injected <style id="muse-theme-style"> blends the muse.ai page
        // with the shell: theme B darkens it (hand-tuned palette), themes
        // A/C tint its background to the shell's page color and float the
        // composer card. CSS only (plus a class-tagging pass for the
        // composer card) — page interaction is untouched. Re-applied on
        // NavigationCompleted and whenever the theme changes.

        // CSS injected per theme. All three share the same structure:
        // blend the page background with the shell, hide the page's own
        // dock (its functions moved into our sidebar), purple user
        // bubbles + send button, and float the composer as a big capsule.
        private const string LightCssA = @"html,body{background-color:#e9e9f0 !important}body>div:first-of-type,main{background-color:#e9e9f0 !important}div[class*=""bg-bg-primary""]{background-color:#e9e9f0 !important}.muse-dockcol{display:none !important}[class*=""bg-chat-user-bubble""]{background-color:#6c5ce7 !important;color:#ffffff !important}[class*=""bg-chat-user-bubble""] *{color:#ffffff !important}[class*=""hatch-agent-bubble-bg""]{background-color:#ffffff !important;box-shadow:0 1px 3px rgba(25,25,50,.07) !important}.muse-composer-card{border-radius:28px !important;max-width:1100px !important;margin-left:auto !important;margin-right:auto !important;min-height:68px !important;background-color:#ffffff !important;box-shadow:0 12px 32px rgba(25,25,50,.13),0 2px 6px rgba(25,25,50,.06) !important}.muse-send-btn{background-color:#6c5ce7 !important;color:#ffffff !important;width:40px !important;height:40px !important;border-radius:50% !important;flex:none !important;display:flex !important;align-items:center !important;justify-content:center !important;padding:0 !important}.muse-send-btn svg{color:#ffffff !important}.muse-bg-tint{background-color:#e9e9f0 !important}.muse-composer-wrap{max-width:1100px !important}::-webkit-scrollbar{width:10px;height:10px}::-webkit-scrollbar-thumb{background-color:#c9c9cf !important;border-radius:5px}::-webkit-scrollbar-track{background-color:transparent !important}";

        private const string LightCssC = @"html,body{background-color:#e9eef5 !important}body>div:first-of-type,main{background-color:#e9eef5 !important}div[class*=""bg-bg-primary""]{background-color:#e9eef5 !important}.muse-dockcol{display:none !important}[class*=""bg-chat-user-bubble""]{background-color:#6c5ce7 !important;color:#ffffff !important}[class*=""bg-chat-user-bubble""] *{color:#ffffff !important}[class*=""hatch-agent-bubble-bg""]{background-color:#ffffff !important;box-shadow:0 1px 3px rgba(25,40,80,.08) !important}.muse-composer-card{border-radius:28px !important;max-width:1100px !important;margin-left:auto !important;margin-right:auto !important;min-height:68px !important;background-color:#ffffff !important;box-shadow:0 12px 32px rgba(25,40,80,.13),0 2px 6px rgba(25,40,80,.06) !important}.muse-send-btn{background-color:#6c5ce7 !important;color:#ffffff !important;width:40px !important;height:40px !important;border-radius:50% !important;flex:none !important;display:flex !important;align-items:center !important;justify-content:center !important;padding:0 !important}.muse-send-btn svg{color:#ffffff !important}.muse-bg-tint{background-color:#e9eef5 !important}.muse-composer-wrap{max-width:1100px !important}::-webkit-scrollbar{width:10px;height:10px}::-webkit-scrollbar-thumb{background-color:#bfc9d8 !important;border-radius:5px}::-webkit-scrollbar-track{background-color:transparent !important}";

        private const string DarkCss = @":root{color-scheme:dark !important}html,body{background-color:#17181c !important}body{color:#ececf1 !important}div,section,article,aside,header,footer,main,nav,form,fieldset,ul,ol,li,table,thead,tbody,tr,td,th,figure,figcaption,details,summary,[role=""dialog""],[role=""menu""],[role=""tooltip""],[role=""listbox""],[role=""option""]{background-color:#1e1f24 !important}span,p,a,li,td,th,label,strong,em,small,time,h1,h2,h3,h4,h5,h6,div,section,article{color:#ececf1 !important}a{color:#a8c0ff !important}button,input,textarea,select,[role=""button""]{background-color:#26272e !important;color:#ececf1 !important;border-color:#3a3b44 !important}input::placeholder,textarea::placeholder{color:#8a8f98 !important}pre,code{background-color:#26272e !important;color:#e6e6eb !important}svg{color:#c9cad1 !important}*{border-color:#3a3b44 !important;box-shadow:none !important}::selection{background-color:#3d5a99 !important;color:#ffffff !important}::-webkit-scrollbar{width:10px;height:10px}::-webkit-scrollbar-thumb{background-color:#3f4048 !important;border-radius:5px}::-webkit-scrollbar-track{background-color:transparent !important}.muse-dockcol{display:none !important}[class*=""bg-chat-user-bubble""]{background-color:#6c5ce7 !important;color:#ffffff !important}[class*=""bg-chat-user-bubble""] *{color:#ffffff !important}.muse-composer-card{background-color:#26272e !important;border-radius:28px !important;max-width:1100px !important;margin-left:auto !important;margin-right:auto !important;min-height:68px !important}.muse-send-btn{background-color:#6c5ce7 !important;color:#ffffff !important;width:40px !important;height:40px !important;border-radius:50% !important;flex:none !important;display:flex !important;align-items:center !important;justify-content:center !important;padding:0 !important}.muse-send-btn svg{color:#ffffff !important}.muse-composer-wrap{max-width:1100px !important}";

        // Tagging pass (all themes): collapse the dock's layout inset,
        // tag the dock root, the composer card and the send button so the
        // stylesheet can reach them. A MutationObserver re-tags after the
        // app re-renders (installed once per document).
        private const string TaggerJs = @"function __lab(el){var t='';if(el.getAttribute){t=el.getAttribute('aria-label')||el.getAttribute('title')||'';}if(!t)t=el.textContent||'';return t.replace(/\s+/g,' ').trim();}function __tagAll(){try{var divs=document.querySelectorAll('div');for(var i=0;i<divs.length;i++){var cn=divs[i].className;if(typeof cn==='string'&&cn.indexOf('start-0')>=0&&cn.indexOf('bottom-0')>=0&&cn.indexOf('z-[')>=0){var rw=divs[i].getBoundingClientRect().width;document.documentElement.style.setProperty('--hatch-shell-nav-inset',(rw>100?Math.round(rw-72):0)+'px');var inner=divs[i].querySelector(':scope>div');if(inner){var ch=inner.children;for(var c=0;c<ch.length;c++){var cr=ch[c].getBoundingClientRect();if(cr.width>50&&cr.width<90&&cr.left<4){ch[c].classList.add('muse-dockcol');break;}}}break;}}var eds=document.querySelectorAll('textarea,[contenteditable=""true""]');for(var j=0;j<eds.length;j++){var ed=eds[j];var r=ed.getBoundingClientRect();if(r.width<200||r.bottom<window.innerHeight*0.55)continue;var n=ed,card=null;for(var k=0;k<7&&n;k++){n=n.parentElement;if(!n)break;var nr=n.getBoundingClientRect();var cs=getComputedStyle(n);if(nr.width>280&&parseFloat(cs.borderTopLeftRadius)>4){card=n;break;}}if(card){card.classList.add('muse-composer-card');var btns=card.querySelectorAll('button');for(var b=0;b<btns.length;b++){var bl=__lab(btns[b]);if(bl.indexOf('发送')>=0||/send/i.test(bl)){btns[b].classList.add('muse-send-btn');}}var wn=card;for(var w2=0;w2<9&&wn;w2++){wn=wn.parentElement;if(!wn)break;var wc=wn.className;if(typeof wc==='string'&&wc.indexOf('max-w-3xl')>=0){wn.classList.add('muse-composer-wrap');break;}}}break;}var tint=document.querySelectorAll('div,main,section,aside,header');for(var t2=0;t2<tint.length;t2++){var te=tint[t2];var tr2=te.getBoundingClientRect();if(tr2.width>=window.innerWidth*0.6&&tr2.height>=window.innerHeight*0.6){var tb=getComputedStyle(te).backgroundColor;if(tb&&tb!=='rgba(0, 0, 0, 0)'&&tb!=='transparent'){te.classList.add('muse-bg-tint');}}}}catch(e){}}window.__museTagAll=__tagAll;__tagAll();if(!window.__museTagObs){window.__museTagObs=1;var __pend=false;new MutationObserver(function(){if(__pend)return;__pend=true;setTimeout(function(){__pend=false;if(window.__museTagAll)window.__museTagAll();},300);}).observe(document.documentElement,{childList:true,subtree:true});}";

        private static string BuildPageScript(string css)
        {
            return "(function(){var id='muse-theme-style';var old=document.getElementById(id);"
                + "if(old)old.remove();var s=document.createElement('style');s.id=id;"
                + "s.textContent='" + css + "';"
                + "(document.head||document.documentElement).appendChild(s);"
                + TaggerJs + "})();";
        }

        private async void ApplyPageTheme()
        {
            try
            {
                var wv = _webView;
                if (wv == null || wv.CoreWebView2 == null) return;
                string css = _themeId == "B" ? DarkCss
                    : _themeId == "C" ? LightCssC
                    : LightCssA;
                await wv.CoreWebView2.ExecuteScriptAsync(BuildPageScript(css));
            }
            catch
            {
                // Page not ready or navigating; NavigationCompleted retries.
            }
        }

        // ---------------- sidebar actions wired into the page ----------------
        // How "new conversation" works in the muse.ai app (found by live
        // recon of the page's controls): there is no global new-chat
        // button. A fresh conversation is a new SIDE CHAT — the chat
        // header's title button opens a "chat & side chats" panel that
        // contains a "新旁聊" (new side chat) button. So: if that button
        // is already visible click it; otherwise open the panel first and
        // click it in a second pass. Last-resort fallback: reload the app
        // root (lands on the main chat).
        private const string NewChatScript = @"(function(){function vis(el){if(!el)return false;var r=el.getBoundingClientRect();var st=getComputedStyle(el);return r.width>0&&r.height>0&&st.display!=='none'&&st.visibility!=='hidden';}function lab(el){var t='';if(el.getAttribute){t=el.getAttribute('aria-label')||el.getAttribute('title')||'';}if(!t)t=el.textContent||'';return t.replace(/\s+/g,' ').trim();}var els=document.querySelectorAll('button,[role=""button""],a');function find(pred){for(var i=0;i<els.length;i++){var el=els[i];if(!vis(el))continue;if(pred(lab(el)))return el;}return null;}var nb=find(function(t){return t==='新旁聊'||/新旁聊|new side chat/i.test(t);});if(nb){nb.click();return 'clicked:new-side-chat';}var hdr=find(function(t){return t.indexOf('打开聊天和旁聊')>=0;});if(hdr){hdr.click();return 'opened-panel';}return 'none';})()";

        private const string NewChatFollowScript = @"(function(){function vis(el){if(!el)return false;var r=el.getBoundingClientRect();var st=getComputedStyle(el);return r.width>0&&r.height>0&&st.display!=='none'&&st.visibility!=='hidden';}function lab(el){var t='';if(el.getAttribute){t=el.getAttribute('aria-label')||el.getAttribute('title')||'';}if(!t)t=el.textContent||'';return t.replace(/\s+/g,' ').trim();}var els=document.querySelectorAll('button,[role=""button""],a');for(var i=0;i<els.length;i++){var el=els[i];if(!vis(el))continue;var t=lab(el);if(t==='新旁聊'||/新旁聊|new side chat/i.test(t)){el.click();return 'clicked:new-side-chat';}}return 'none';})()";

        private async Task<string> ExecPageScript(string script)
        {
            try
            {
                var wv = _webView;
                if (wv == null || wv.CoreWebView2 == null) return "";
                string raw = await wv.CoreWebView2.ExecuteScriptAsync(script);
                try { return JsonSerializer.Deserialize<string>(raw) ?? ""; }
                catch { return ""; }
            }
            catch
            {
                return "";
            }
        }

        private async void NewChatButton_Click(object sender, EventArgs e)
        {
            CloseAllPanels();
            var wv = _webView;
            if (wv == null || wv.CoreWebView2 == null) return;
            string r1 = await ExecPageScript(NewChatScript);
            if (r1.StartsWith("clicked"))
            {
                await Task.Delay(700);
                ApplyPageTheme();
                DelayedHistoryRefresh();
                return;
            }
            if (r1 == "opened-panel")
            {
                await Task.Delay(600);
                string probe = await ExecPageScript(HistoryProbeScript);
                if (probe != "open")
                {
                    await ToggleChatPanelCdpAsync();
                    await Task.Delay(900);
                }
                string r2 = await ExecPageScript(NewChatFollowScript);
                if (r2.StartsWith("clicked"))
                {
                    await Task.Delay(700);
                    ApplyPageTheme();
                    DelayedHistoryRefresh();
                    return;
                }
            }
            // Last resort: reload the app root (the main chat).
            try { wv.Source = new Uri("https://muse.ai"); }
            catch { }
        }

        // Search box: focus the page's own search input; typing then
        // happens in the page itself. The input only exists while the
        // page's search UI is open, so if it is absent we first click the
        // page rail's "搜索" button and focus the input in a second pass.
        private const string FocusSearchScript = @"(function(){function vis(el){if(!el)return false;var r=el.getBoundingClientRect();var st=getComputedStyle(el);return r.width>0&&r.height>0&&st.display!=='none'&&st.visibility!=='hidden';}function findInput(){var inp=document.querySelector('input[placeholder*=""搜索""],input[aria-label*=""搜索""],input[type=""search""]');if(inp&&vis(inp))return inp;var all=document.querySelectorAll('input,textarea');for(var i=0;i<all.length;i++){var p=all[i].getAttribute('placeholder')||'';if((p.indexOf('搜索')>=0||/search/i.test(p))&&vis(all[i]))return all[i];}return null;}var inp=findInput();if(inp){inp.focus();try{inp.select();}catch(e){}return 'ok';}function lab(el){var t='';if(el.getAttribute){t=el.getAttribute('aria-label')||el.getAttribute('title')||'';}if(!t)t=el.textContent||'';return t.replace(/\s+/g,' ').trim();}var els=document.querySelectorAll('button,[role=""button""],a');for(var j=0;j<els.length;j++){var el=els[j];if(!vis(el))continue;if(lab(el)==='搜索'||/search/i.test(lab(el))){el.click();return 'opened';}}return 'none';})()";

        private const string FocusSearchFollowScript = @"(function(){function vis(el){if(!el)return false;var r=el.getBoundingClientRect();var st=getComputedStyle(el);return r.width>0&&r.height>0&&st.display!=='none'&&st.visibility!=='hidden';}var inp=document.querySelector('input[placeholder*=""搜索""],input[aria-label*=""搜索""],input[type=""search""]');if(!inp||!vis(inp)){var all=document.querySelectorAll('input,textarea');inp=null;for(var i=0;i<all.length;i++){var p=all[i].getAttribute('placeholder')||'';if((p.indexOf('搜索')>=0||/search/i.test(p))&&vis(all[i])){inp=all[i];break;}}}if(inp){inp.focus();try{inp.select();}catch(e){}return 'ok';}return 'none';})()";

        private async void SearchBox_Click(object sender, EventArgs e)
        {
            CloseAllPanels();
            var wv = _webView;
            if (wv == null || wv.CoreWebView2 == null) return;
            try
            {
                wv.Focus();
                string r = await ExecPageScript(FocusSearchScript);
                if (r == "opened")
                {
                    await Task.Delay(800);
                    await ExecPageScript(FocusSearchFollowScript);
                }
            }
            catch
            {
                // Page not ready; the box simply does nothing this time.
            }
        }


        // ---------------- sidebar sections + history (v1.4.1) ----------------
        // The page's own dock is hidden by CSS; our sidebar rows click its
        // controls in the page. JS .click() alone does not switch views
        // for the app's rows — a full pointer/mouse event sequence does
        // (verified live). Anchors are the exception: they need .click().

        private const string LabJs = @"function __lab(el){var t='';if(el.getAttribute){t=el.getAttribute('aria-label')||el.getAttribute('title')||'';}if(!t)t=el.textContent||'';return t.replace(/\s+/g,' ').trim();}";
        private const string VisJs = @"function __vis(el){if(!el)return false;var r=el.getBoundingClientRect();var st=getComputedStyle(el);return r.width>0&&r.height>0&&st.display!=='none'&&st.visibility!=='hidden';}";
        private const string FireJs = @"function __fire(el){var r=el.getBoundingClientRect();var cx=r.left+r.width/2,cy=r.top+r.height/2;var o={bubbles:true,cancelable:true,clientX:cx,clientY:cy,button:0};el.dispatchEvent(new PointerEvent('pointerdown',o));el.dispatchEvent(new MouseEvent('mousedown',o));el.dispatchEvent(new PointerEvent('pointerup',o));el.dispatchEvent(new MouseEvent('mouseup',o));el.dispatchEvent(new MouseEvent('click',o));}";

        private static string RailClickScript(string label)
        {
            string esc = label.Replace("\\", "\\\\").Replace("'", "\\'");
            return "(function(){" + LabJs + VisJs + FireJs
                + "var all=document.querySelectorAll('div');var dock=null;"
                + "for(var i=0;i<all.length;i++){var cn=all[i].className;"
                + "if(typeof cn==='string'&&cn.indexOf('start-0')>=0&&cn.indexOf('bottom-0')>=0&&cn.indexOf('z-[')>=0){dock=all[i];break;}}"
                + "var scope=dock?dock.querySelectorAll('a,button,div,[role=\"button\"]'):document.querySelectorAll('a,button,div,[role=\"button\"]');"
                + "var pick=null,firstDiv=null;"
                + "for(var j=0;j<scope.length;j++){var el=scope[j];var lt=__lab(el);"
                + "if(lt!=='" + esc + "'&&lt.indexOf('" + esc + "，')!==0&&lt.indexOf('" + esc + ",')!==0)continue;"
                + "if(el.tagName==='A'){pick=el;break;}"
                + "if(!firstDiv)firstDiv=el;}"
                + "var el2=pick||firstDiv;if(!el2)return 'none';"
                + "if(el2.tagName==='A'){el2.click();}else{__fire(el2);}"
                + "return 'clicked';})()";
        }

        private async void SectionButton_Click(object sender, EventArgs e)
        {
            CloseAllPanels();
            var btn = sender as NavRowButton;
            if (btn == null) return;
            string label = btn.Tag as string ?? btn.Label;
            if (label == "搜索")
            {
                SearchBox_Click(sender, e);
                return;
            }
            string r = await ExecPageScript(RailClickScript(label));
            if (r == "clicked")
            {
                await Task.Delay(600);
                ApplyPageTheme();
            }
        }

        private const string HistoryProbeScript = "(function(){" + LabJs + VisJs
            + "var rows=document.querySelectorAll('[class*=\"group/nav-row\"]');"
            + "for(var i=0;i<rows.length;i++){if(__vis(rows[i]))return 'open';}"
            + "var bs=document.querySelectorAll('button');"
            + "for(var j=0;j<bs.length;j++){if(__vis(bs[j])&&__lab(bs[j])==='新旁聊')return 'open';}"
            + "return 'closed';})()";

        private const string HistoryOpenScript = "(function(){" + LabJs + VisJs + FireJs
            + "var els=document.querySelectorAll('button,[role=\"button\"],a');"
            + "for(var i=0;i<els.length;i++){if(__vis(els[i])&&__lab(els[i]).indexOf('打开聊天和旁聊')>=0){__fire(els[i]);return 'opened';}}"
            + "return 'none';})()";

        // Opening the panel goes through CDP Input.dispatchMouseEvent
        // (trusted events at the header button's rect — reachable while
        // the panel is closed). Coordinate clicks cannot CLOSE it: the
        // open panel covers the button (see PanelCloseScript below).
        private const string HeaderRectScript = "(function(){" + LabJs + VisJs
            + "var els=document.querySelectorAll('button,[role=\"button\"],a');"
            + "for(var i=0;i<els.length;i++){if(__vis(els[i])&&__lab(els[i]).indexOf('打开聊天和旁聊')>=0){"
            + "var r=els[i].getBoundingClientRect();"
            + "return JSON.stringify({x:Math.round(r.left+r.width/2),y:Math.round(r.top+r.height/2)});}}"
            + "return '';})()";

        private async Task<bool> ToggleChatPanelCdpAsync()
        {
            var wv = _webView;
            if (wv == null || wv.CoreWebView2 == null) return false;
            string rect = await ExecPageScript(HeaderRectScript);
            if (string.IsNullOrEmpty(rect)) return false;
            double x, y;
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(rect))
                {
                    x = doc.RootElement.GetProperty("x").GetDouble();
                    y = doc.RootElement.GetProperty("y").GetDouble();
                }
            }
            catch { return false; }
            try
            {
                string press = "{\"type\":\"mousePressed\",\"x\":" + x.ToString("0", System.Globalization.CultureInfo.InvariantCulture)
                    + ",\"y\":" + y.ToString("0", System.Globalization.CultureInfo.InvariantCulture)
                    + ",\"button\":\"left\",\"clickCount\":1}";
                string release = press.Replace("mousePressed", "mouseReleased");
                await wv.CoreWebView2.CallDevToolsProtocolMethodAsync(
                    "Input.dispatchMouseEvent", press);
                await Task.Delay(60);
                await wv.CoreWebView2.CallDevToolsProtocolMethodAsync(
                    "Input.dispatchMouseEvent", release);
                return true;
            }
            catch { return false; }
        }

        private async Task<string> ToggleChatPanelAsync()
        {
            if (await ToggleChatPanelCdpAsync()) return "opened";
            return await ExecPageScript(HistoryOpenScript);
        }

        // Closing the OPEN panel is a different problem from opening it
        // (v1.4.3 recon): the open panel OVERLAYS the header toggle
        // button, so every coordinate-based click — synthetic __fire
        // events and even CDP Input.dispatchMouseEvent at the button's
        // own rect — lands on the panel, not the button, and nothing
        // toggles. A direct el.click() bypasses hit-testing and DOES
        // toggle it (verified live via the diag channel: visible nav
        // rows 3 -> 0). So the close path tries el.click() first and
        // keeps the CDP toggle as the fallback.
        private const string PanelCloseScript = "(function(){" + LabJs + VisJs
            + "var els=document.querySelectorAll('button,[role=\"button\"],a');"
            + "for(var i=0;i<els.length;i++){if(__vis(els[i])&&__lab(els[i]).indexOf('打开聊天和旁聊')>=0){els[i].click();return 'clicked';}}"
            + "return 'none';})()";

        private const string HistoryExtractScript = "(function(){" + VisJs
            + "var rows=document.querySelectorAll('[class*=\"group/nav-row\"]');var out=[];"
            + "for(var i=0;i<rows.length;i++){if(!__vis(rows[i]))continue;"
            + "var inner=rows[i].querySelector('[class*=\"min-w-0\"]');"
            + "var t=inner?(inner.textContent||'').replace(/\\s+/g,' ').trim():'';"
            + "if(!t){t=(rows[i].textContent||'').replace(/\\s+/g,' ').trim().replace(/(\\d+\\s*(m|h|d|w|min)|刚刚)$/,'').trim();}"
            + "if(t.length>4&&t.slice(-4)==='未读更新')t=t.slice(0,-4);"
            + "if(t&&out.indexOf(t)<0)out.push(t);}"
            + "return JSON.stringify(out);})()";

        private static string HistoryClickScript(string title)
        {
            string lit = JsonSerializer.Serialize(title);
            return "(function(){" + VisJs + FireJs
                + "var want=" + lit + ";"
                + "if(want.length>4&&want.slice(-4)==='未读更新')want=want.slice(0,-4);"
                + "var rows=document.querySelectorAll('[class*=\"group/nav-row\"]');"
                + "for(var i=0;i<rows.length;i++){if(!__vis(rows[i]))continue;"
                + "var inner=rows[i].querySelector('[class*=\"min-w-0\"]');"
                + "var t=inner?(inner.textContent||'').replace(/\\s+/g,' ').trim():'';"
                + "if(t.length>4&&t.slice(-4)==='未读更新')t=t.slice(0,-4);"
                + "if(t===want){__fire(rows[i]);return 'clicked';}}"
                + "return 'none';})()";
        }

        // Auto history (v1.4.2): armed by every NavigationCompleted with a
        // debounce generation counter, so the sidebar list fills in on its
        // own a few seconds after launch — the v1.4.1 build only scraped
        // once per account behind a gate, and if that single early attempt
        // landed while the app was still booting, the list stayed empty
        // until the user clicked something.
        private async void ScheduleHistoryAuto(int delayMs)
        {
            int gen = ++_historySchedGen;
            try { await Task.Delay(delayMs); }
            catch { return; }
            if (gen != _historySchedGen) return;
            RefreshHistoryAsync();
        }

        // A refresh that produced no titles: if real titles are already on
        // screen, keep them (a transient failure must not wipe the list);
        // otherwise show the fallback row and, while the app may still be
        // booting, retry with backoff until the list populates itself.
        private void NoteHistoryFailure()
        {
            if (_historyGotTitles) return;
            SetHistoryFallback();
            if (_historyAutoRetry < 4)
            {
                _historyAutoRetry++;
                int delay = _historyAutoRetry == 1 ? 4000
                    : _historyAutoRetry == 2 ? 8000
                    : _historyAutoRetry == 3 ? 15000 : 25000;
                ScheduleHistoryAuto(delay);
            }
        }

        // Probe-and-toggle until the page's chat panel reports closed
        // (bounded attempts), then arm ONE delayed recheck: the app has
        // been seen restoring the panel open on its own shortly after a
        // scrape, so if it reopens within a few seconds we close it once
        // more. Deliberately NOT a standing watchdog — if the user opens
        // the panel by hand afterwards, it stays open.
        private bool _panelCloseBusy;
        private bool _panelRecheckArmed;

        private async Task EnsureChatPanelClosedAsync()
        {
            if (_panelCloseBusy) return;
            _panelCloseBusy = true;
            try
            {
                for (int i = 0; i < 4; i++)
                {
                    string p = await ExecPageScript(HistoryProbeScript);
                    if (p != "open") break;
                    // el.click() first (the only thing that reaches the
                    // covered toggle button); CDP toggle as fallback.
                    if (i % 2 == 0)
                        await ExecPageScript(PanelCloseScript);
                    else
                        await ToggleChatPanelAsync();
                    await Task.Delay(650);
                }
            }
            finally
            {
                _panelCloseBusy = false;
            }
            if (!_panelRecheckArmed)
            {
                _panelRecheckArmed = true;
                _ = RecheckPanelClosedAsync();
            }
        }

        private async Task RecheckPanelClosedAsync()
        {
            await Task.Delay(3500);
            _panelRecheckArmed = false;
            if (_historyBusy || _panelCloseBusy) return;
            string p = await ExecPageScript(HistoryProbeScript);
            if (p == "open")
            {
                await ExecPageScript(PanelCloseScript);
                await Task.Delay(650);
                string p2 = await ExecPageScript(HistoryProbeScript);
                if (p2 == "open")
                {
                    await ToggleChatPanelAsync();
                    await Task.Delay(650);
                }
            }
        }

        private async void DelayedHistoryRefresh()
        {
            await Task.Delay(1600);
            RefreshHistoryAsync();
        }

        private void SetHistoryFallback()
        {
            _historyFallback = true;
            _sidebar.SetHistory(null, true);
        }

        // Read the conversation list out of the page's chat panel. If the
        // panel is closed we open it, read, and close it again; if the
        // user already has it open we only read. Any failure degrades to
        // the single "全部对话" fallback row — titles are never invented.
        private async void RefreshHistoryAsync()
        {
            if (_historyBusy)
            {
                _historyPending = true;
                return;
            }
            var wv = _webView;
            if (wv == null || wv.CoreWebView2 == null) return;
            _historyBusy = true;
            try
            {
                bool opened = false;
                string probe = await ExecPageScript(HistoryProbeScript);
                if (probe != "open")
                {
                    string o = await ToggleChatPanelAsync();
                    if (o != "opened")
                    {
                        NoteHistoryFailure();
                        return;
                    }
                    opened = true;
                    await Task.Delay(1200);
                }
                string json = await ExecPageScript(HistoryExtractScript);
                List<string> titles = null;
                if (!string.IsNullOrEmpty(json))
                {
                    try { titles = JsonSerializer.Deserialize<List<string>>(json); }
                    catch { titles = null; }
                }
                if (titles != null && titles.Count > 0)
                {
                    _historyFallback = false;
                    _historyGotTitles = true;
                    _historyAutoRetry = 0;
                    _sidebar.SetHistory(titles, false);
                }
                else
                {
                    NoteHistoryFailure();
                }
                // v1.4.3: the panel must END CLOSED after every scrape,
                // whoever opened it. The v1.4.2 code only closed it when
                // this refresh had opened it (or on the very first
                // refresh), so a panel the app had restored open — or a
                // toggle that did not take — stayed open in the
                // acceptance screenshots. ('opened' is now informational
                // only; the close no longer depends on it.)
                await EnsureChatPanelClosedAsync();
            }
            catch
            {
                NoteHistoryFailure();
            }
            finally
            {
                _historyInitialCloseDone = true;
                _historyBusy = false;
                if (_historyPending)
                {
                    _historyPending = false;
                    RefreshHistoryAsync();
                }
            }
        }

        private async void HistoryItem_Click(string title)
        {
            CloseAllPanels();
            if (_historyFallback)
            {
                // Just open the page's own panel and leave it open.
                await ToggleChatPanelAsync();
                return;
            }
            string probe = await ExecPageScript(HistoryProbeScript);
            if (probe != "open")
            {
                string o = await ToggleChatPanelAsync();
                if (o != "opened") return;
                await Task.Delay(1100);
            }
            string r = await ExecPageScript(HistoryClickScript(title));
            if (r == "clicked")
            {
                await Task.Delay(700);
                ApplyPageTheme();
            }
        }

        // ---------------- popovers (account + appearance) ----------------

        private void UpdateAccountButton()
        {
            string name = "…";
            if (_config != null && _currentIndex >= 0 && _currentIndex < _config.accounts.Count)
            {
                name = _config.accounts[_currentIndex].name;
            }
            Chip.AccountName = name;
        }

        private void AccountChip_Click(object sender, EventArgs e)
        {
            if (_switching || _config == null) return;
            if (_accountOpen)
            {
                CloseAccountPanel();
                return;
            }
            // The click that dismissed the panel by deactivating it (the
            // mouse-down landed on this chip) must not reopen it.
            if (DateTime.UtcNow < _chipSuppressUntil)
            {
                _chipSuppressUntil = DateTime.MinValue;
                return;
            }
            OpenAccountPanel();
        }

        private void AccountRow_Click(object sender, EventArgs e)
        {
            if (_switching || _config == null) return;
            if (_accountOpen)
            {
                CloseAccountPanel();
                return;
            }
            if (DateTime.UtcNow < _accountRowSuppressUntil)
            {
                _accountRowSuppressUntil = DateTime.MinValue;
                return;
            }
            OpenAccountPanelAtRow();
        }

        // Same account popover as the chip's, but anchored at the top
        // group's account row and opening downward from it.
        private void OpenAccountPanelAtRow()
        {
            CloseThemePanel();
            if (_accountPanel != null)
            {
                try { _accountPanel.Dispose(); } catch { }
                _accountPanel = null;
            }

            var form = CreatePanel(BuildAccountRows(), LS(240));
            form.FormClosed += (s, ev) =>
            {
                _accountOpen = false;
            };
            form.Deactivate += (s, ev) =>
            {
                try
                {
                    Rectangle r = _sidebar.AccountRow.RectangleToScreen(
                        _sidebar.AccountRow.ClientRectangle);
                    if (r.Contains(Cursor.Position))
                    {
                        _accountRowSuppressUntil = DateTime.UtcNow.AddMilliseconds(400);
                    }
                }
                catch
                {
                }
                CloseAccountPanel();
            };

            Rectangle wa = Screen.FromControl(this).WorkingArea;
            Point rowOrigin = _sidebar.AccountRow.PointToScreen(new Point(0, 0));
            int x = rowOrigin.X - LS(2);
            if (x + form.Width > wa.Right - 4) x = wa.Right - form.Width - 4;
            if (x < wa.Left + 4) x = wa.Left + 4;
            int y = rowOrigin.Y + _sidebar.AccountRow.Height + LS(6);
            if (y + form.Height > wa.Bottom - 4)
            {
                y = Math.Max(wa.Top + 4, rowOrigin.Y - form.Height - LS(6));
            }
            form.Location = new Point(x, y);

            _panelShownAt = DateTime.UtcNow;
            _accountPanel = form;
            _accountOpen = true;
            form.Show(this);
        }

        private void AppearanceButton_Click(object sender, EventArgs e)
        {
            if (_themeOpen)
            {
                CloseThemePanel();
                return;
            }
            if (DateTime.UtcNow < _appearanceSuppressUntil)
            {
                _appearanceSuppressUntil = DateTime.MinValue;
                return;
            }
            OpenThemePanel();
        }

        private List<PanelRow> BuildAccountRows()
        {
            var rows = new List<PanelRow>();
            for (int i = 0; i < _config.accounts.Count; i++)
            {
                rows.Add(new PanelRow
                {
                    Kind = PanelRowKind.Account,
                    Text = _config.accounts[i].name,
                    AccountIndex = i,
                    IsCurrent = (i == _currentIndex)
                });
            }
            rows.Add(new PanelRow { Kind = PanelRowKind.Separator });
            rows.Add(new PanelRow { Kind = PanelRowKind.Action, Text = "添加账号…", ActionId = 0 });
            rows.Add(new PanelRow { Kind = PanelRowKind.Action, Text = "重命名当前账号…", ActionId = 1 });
            rows.Add(new PanelRow
            {
                Kind = PanelRowKind.Action,
                Text = "删除当前账号…",
                ActionId = 2,
                Enabled = _config.accounts.Count > 1
            });
            rows.Add(new PanelRow { Kind = PanelRowKind.Separator });
            rows.Add(new PanelRow
            {
                Kind = PanelRowKind.Footer,
                Text = "Muse 客户端 v" + VersionText + "（自制）",
                Enabled = false
            });
            return rows;
        }

        private List<PanelRow> BuildThemeRows()
        {
            var rows = new List<PanelRow>();
            foreach (ThemeDef t in Themes.All)
            {
                rows.Add(new PanelRow
                {
                    Kind = PanelRowKind.Theme,
                    Text = t.DisplayName,
                    ThemeId = t.Id,
                    SwatchFrom = t.AvatarFrom,
                    SwatchTo = t.AvatarTo,
                    IsCurrent = (t.Id == _themeId)
                });
            }
            rows.Add(new PanelRow { Kind = PanelRowKind.Separator });
            rows.Add(new PanelRow
            {
                Kind = PanelRowKind.Footer,
                Text = "Muse 客户端 v" + VersionText + "（自制）",
                Enabled = false
            });
            return rows;
        }

        private AccountPanelForm CreatePanel(List<PanelRow> rows, int width)
        {
            var form = new AccountPanelForm();
            form.SetTheme(_theme);
            form.View.SetRows(rows);
            form.ClientSize = new Size(width, form.View.RequiredHeight);
            form.View.RowActivated += OnPanelRowActivated;
            return form;
        }

        private void OpenAccountPanel()
        {
            CloseThemePanel();
            // Dispose the previous panel only now, when a new one is about to
            // open (never dispose a popup surface from inside its own close
            // path — that was the v1.1.0 crash).
            if (_accountPanel != null)
            {
                try { _accountPanel.Dispose(); } catch { }
                _accountPanel = null;
            }

            var form = CreatePanel(BuildAccountRows(), LS(240));
            form.FormClosed += (s, ev) =>
            {
                _accountOpen = false;
                Chip.MenuOpen = false;
            };
            form.Deactivate += (s, ev) =>
            {
                try
                {
                    Rectangle r = Chip.RectangleToScreen(Chip.ClientRectangle);
                    if (r.Contains(Cursor.Position))
                    {
                        _chipSuppressUntil = DateTime.UtcNow.AddMilliseconds(400);
                    }
                }
                catch
                {
                }
                CloseAccountPanel();
            };

            // The popover opens UPWARD from the chip at the bottom of the
            // sidebar card, aligned with the card's left edge.
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            Point formOrigin = PointToScreen(new Point(0, 0));
            int x = formOrigin.X + LS(15);
            if (x + form.Width > wa.Right - 4) x = wa.Right - form.Width - 4;
            if (x < wa.Left + 4) x = wa.Left + 4;
            int chipTop = Chip.PointToScreen(new Point(0, 0)).Y;
            int y = chipTop - form.Height - LS(6);
            if (y < wa.Top + 4)
            {
                int chipBottom = Chip.PointToScreen(new Point(0, Chip.Height)).Y;
                y = Math.Min(wa.Bottom - form.Height - 4, chipBottom + LS(6));
            }
            form.Location = new Point(x, y);

            _panelShownAt = DateTime.UtcNow;
            _accountPanel = form;
            _accountOpen = true;
            Chip.MenuOpen = true;
            form.Show(this);
        }

        private void OpenThemePanel()
        {
            CloseAccountPanel();
            if (_themePanel != null)
            {
                try { _themePanel.Dispose(); } catch { }
                _themePanel = null;
            }

            var form = CreatePanel(BuildThemeRows(), LS(240));
            form.FormClosed += (s, ev) =>
            {
                _themeOpen = false;
                AppearanceBtn.MenuOpen = false;
            };
            form.Deactivate += (s, ev) =>
            {
                try
                {
                    Rectangle r = AppearanceBtn.RectangleToScreen(AppearanceBtn.ClientRectangle);
                    if (r.Contains(Cursor.Position))
                    {
                        _appearanceSuppressUntil = DateTime.UtcNow.AddMilliseconds(400);
                    }
                }
                catch
                {
                }
                CloseThemePanel();
            };

            // Opens below the appearance row; flips above it when the
            // window is too short. Aligned with the card's left edge.
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            Point formOrigin = PointToScreen(new Point(0, 0));
            int x = formOrigin.X + LS(15);
            if (x + form.Width > wa.Right - 4) x = wa.Right - form.Width - 4;
            if (x < wa.Left + 4) x = wa.Left + 4;
            int btnBottom = AppearanceBtn.PointToScreen(new Point(0, AppearanceBtn.Height)).Y;
            int y = btnBottom + LS(6);
            if (y + form.Height > wa.Bottom - 4)
            {
                int btnTop = AppearanceBtn.PointToScreen(new Point(0, 0)).Y;
                y = Math.Max(wa.Top + 4, btnTop - form.Height - LS(6));
            }
            form.Location = new Point(x, y);

            _panelShownAt = DateTime.UtcNow;
            _themePanel = form;
            _themeOpen = true;
            AppearanceBtn.MenuOpen = true;
            form.Show(this);
        }

        private void CloseAccountPanel()
        {
            if (!_accountOpen || _accountPanel == null) return;
            try { _accountPanel.Close(); }
            catch { }
            _accountOpen = false;
            Chip.MenuOpen = false;
        }

        private void CloseThemePanel()
        {
            if (!_themeOpen || _themePanel == null) return;
            try { _themePanel.Close(); }
            catch { }
            _themeOpen = false;
            AppearanceBtn.MenuOpen = false;
        }

        private void CloseAllPanels()
        {
            CloseAccountPanel();
            CloseThemePanel();
        }

        private void OnPanelRowActivated(PanelRow row)
        {
            if (row.Kind == PanelRowKind.Account)
            {
                CloseAccountPanel();
                _ = SwitchToAsync(row.AccountIndex);
            }
            else if (row.Kind == PanelRowKind.Theme)
            {
                CloseThemePanel();
                ApplyTheme(row.ThemeId, true);
            }
            else if (row.Kind == PanelRowKind.Action)
            {
                CloseAccountPanel();
                if (row.ActionId == 0) _ = AddAccountAsync();
                else if (row.ActionId == 1) RenameCurrent();
                else if (row.ActionId == 2) _ = DeleteCurrentAsync();
            }
        }

        // ---------------- switching ----------------

        private async Task SwitchToAsync(int index)
        {
            if (_config == null) return;
            if (index < 0 || index >= _config.accounts.Count) return;
            if (_switching) return;
            if (index == _currentIndex && _webView != null) return;

            _switching = true;
            Chip.Enabled = false;
            _historyGotTitles = false;
            _historyAutoRetry = 0;
            _historySchedGen++;
            int previous = _currentIndex;
            try
            {
                AccountEntry entry = _config.accounts[index];

                if (_webView != null)
                {
                    _webHost.Controls.Remove(_webView);
                    _webView.Dispose();
                    _webView = null;
                }

                Directory.CreateDirectory(entry.folder);

                var wv = new WebView2 { Dock = DockStyle.Fill };
                CoreWebView2Environment env =
                    await CoreWebView2Environment.CreateAsync(null, entry.folder, null);
                await wv.EnsureCoreWebView2Async(env);
                wv.CoreWebView2.NavigationCompleted += (snd, ev) =>
                {
                    ApplyPageTheme();
                    ScheduleHistoryAuto(2800);
                };
                _webHost.Controls.Add(wv);
                _webView = wv;
                _currentIndex = index;
                UpdateAccountButton();
                wv.Source = new Uri("https://muse.ai");

                _config.lastUsed = index;
                SaveConfig();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "切换账号失败：" + ex.Message, "Muse",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                if (_webView == null && previous >= 0 && previous != index)
                {
                    _switching = false;
                    await SwitchToAsync(previous);
                }
            }
            finally
            {
                _switching = false;
                Chip.Enabled = true;
                UpdateAccountButton();
            }
        }

        private string NextAccountName()
        {
            int max = 0;
            foreach (AccountEntry a in _config.accounts)
            {
                string n = a.name ?? "";
                if (n.StartsWith("账号"))
                {
                    int v;
                    if (int.TryParse(n.Substring(2), out v) && v > max) max = v;
                }
            }
            return "账号" + (max + 1);
        }

        private async Task AddAccountAsync()
        {
            try
            {
                string id = "p" + Guid.NewGuid().ToString("N").Substring(0, 8);
                string folder = Path.Combine(MuseDir, "Profiles", id);
                Directory.CreateDirectory(folder);
                _config.accounts.Add(new AccountEntry
                {
                    name = NextAccountName(),
                    folder = folder
                });
                SaveConfig();
                await SwitchToAsync(_config.accounts.Count - 1);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "添加账号失败：" + ex.Message, "Muse",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void RenameCurrent()
        {
            if (_config == null || _currentIndex < 0) return;
            string cur = _config.accounts[_currentIndex].name;
            string input = PromptText("重命名账号", "请输入新的账号名称：", cur);
            if (input == null) return;
            input = input.Trim();
            if (input.Length == 0 || input == cur) return;
            _config.accounts[_currentIndex].name = input;
            SaveConfig();
            UpdateAccountButton();
        }

        private async Task DeleteCurrentAsync()
        {
            try
            {
                if (_config == null || _config.accounts.Count <= 1 || _currentIndex < 0) return;

                AccountEntry victim = _config.accounts[_currentIndex];
                DialogResult r = MessageBox.Show(this,
                    "确定要删除账号「" + victim.name + "」吗？\n该账号的登录信息将被清除，此操作不可恢复。",
                    "删除账号", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (r != DialogResult.Yes) return;

                int delIndex = _currentIndex;
                int target = delIndex == 0 ? 1 : 0;
                AccountEntry targetEntry = _config.accounts[target];

                // Switch away first: a profile folder that WebView2 is using
                // cannot be deleted.
                await SwitchToAsync(target);
                if (_currentIndex == delIndex) return; // switch failed; abort

                _config.accounts.RemoveAt(delIndex);
                _currentIndex = _config.accounts.IndexOf(targetEntry);
                if (_currentIndex < 0) _currentIndex = 0;
                _config.lastUsed = _currentIndex;
                SaveConfig();
                UpdateAccountButton();

                bool removed = false;
                for (int i = 0; i < 10 && !removed; i++)
                {
                    try
                    {
                        if (Directory.Exists(victim.folder))
                        {
                            Directory.Delete(victim.folder, true);
                        }
                        removed = !Directory.Exists(victim.folder);
                    }
                    catch
                    {
                        await Task.Delay(300);
                    }
                }
                if (!removed)
                {
                    MessageBox.Show(this,
                        "账号已从列表中删除，但其数据文件夹未能完全清除：\n" + victim.folder,
                        "Muse", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "删除账号失败：" + ex.Message, "Muse",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // ---------------- small input dialog ----------------

        private string PromptText(string title, string label, string initial)
        {
            using (var f = new Form())
            {
                f.Text = title;
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = FormStartPosition.CenterParent;
                f.ClientSize = new Size(320, 118);
                f.MinimizeBox = false;
                f.MaximizeBox = false;
                f.ShowInTaskbar = false;
                f.Font = new Font("Microsoft YaHei UI", 9F);

                var lbl = new Label { Left = 12, Top = 10, Width = 296, Height = 20, Text = label };
                var tb = new TextBox { Left = 12, Top = 34, Width = 296, Text = initial };
                var ok = new Button
                {
                    Text = "确定",
                    Left = 152,
                    Top = 72,
                    Width = 75,
                    Height = 28,
                    DialogResult = DialogResult.OK
                };
                var cancel = new Button
                {
                    Text = "取消",
                    Left = 233,
                    Top = 72,
                    Width = 75,
                    Height = 28,
                    DialogResult = DialogResult.Cancel
                };
                f.Controls.Add(lbl);
                f.Controls.Add(tb);
                f.Controls.Add(ok);
                f.Controls.Add(cancel);
                f.AcceptButton = ok;
                f.CancelButton = cancel;
                tb.SelectAll();
                return f.ShowDialog(this) == DialogResult.OK ? tb.Text : null;
            }
        }
    }

    // ---------------- shell themes (plans A / B / C) ----------------
    // A theme recolors the client shell: sidebar, title strip, popovers,
    // chips. Theme B additionally injects a dark stylesheet into the web
    // page (see ApplyPageTheme in MainForm).

    internal sealed class ThemeDef
    {
        public string Id;
        public string DisplayName;
        public Color SidebarBg;
        public Color PageBg;          // window background around the card (v1.4.0)
        public Color CardBg;          // floating sidebar card fill (v1.4.0)
        public Color StripBg;
        public Color Text;
        public Color Muted;
        public Color Hairline;
        public Color AvatarFrom;
        public Color AvatarTo;
        public Color PopoverBg;
        public Color PopoverBorder;   // Color.Empty = no drawn border
        public Color Hover;
        public Color Pressed;
        public Color NavPill;         // persistent pill behind the highlighted nav row (v1.4.1)
        public Color Accent;          // checks + (theme C) current-row tint
        public bool TintCurrent;      // tint the current row with Accent
        public Color CaptionHover;
        public Color CaptionPressed;
    }

    internal static class Themes
    {
        public static readonly ThemeDef A = new ThemeDef
        {
            Id = "A",
            DisplayName = "浅色极简",
            SidebarBg = Color.FromArgb(255, 255, 255),
            PageBg = Color.FromArgb(233, 233, 240),
            CardBg = Color.FromArgb(255, 255, 255),
            StripBg = Color.FromArgb(255, 255, 255),
            Text = Color.FromArgb(31, 35, 40),
            Muted = Color.FromArgb(138, 143, 152),
            Hairline = Color.FromArgb(228, 228, 231),
            AvatarFrom = Color.FromArgb(79, 124, 255),
            AvatarTo = Color.FromArgb(139, 92, 246),
            PopoverBg = Color.FromArgb(255, 255, 255),
            PopoverBorder = Color.Empty,
            Hover = Color.FromArgb(236, 236, 241),
            Pressed = Color.FromArgb(224, 224, 230),
            Accent = Color.FromArgb(31, 35, 40),
            NavPill = Color.FromArgb(228, 225, 249),
            TintCurrent = false,
            CaptionHover = Color.FromArgb(242, 242, 242),
            CaptionPressed = Color.FromArgb(235, 235, 235)
        };

        public static readonly ThemeDef B = new ThemeDef
        {
            Id = "B",
            DisplayName = "深色高级",
            SidebarBg = Color.FromArgb(30, 31, 36),
            PageBg = Color.FromArgb(20, 21, 25),
            CardBg = Color.FromArgb(30, 31, 36),
            StripBg = Color.FromArgb(23, 24, 28),
            Text = Color.FromArgb(242, 242, 243),
            Muted = Color.FromArgb(155, 160, 166),
            Hairline = Color.FromArgb(46, 47, 54),
            AvatarFrom = Color.FromArgb(255, 138, 61),
            AvatarTo = Color.FromArgb(255, 77, 126),
            PopoverBg = Color.FromArgb(38, 39, 46),
            PopoverBorder = Color.FromArgb(62, 63, 72),
            Hover = Color.FromArgb(46, 47, 56),
            Pressed = Color.FromArgb(56, 58, 68),
            Accent = Color.FromArgb(242, 242, 243),
            NavPill = Color.FromArgb(64, 56, 110),
            TintCurrent = false,
            CaptionHover = Color.FromArgb(46, 47, 54),
            CaptionPressed = Color.FromArgb(58, 59, 68)
        };

        public static readonly ThemeDef C = new ThemeDef
        {
            Id = "C",
            DisplayName = "毛玻璃",
            SidebarBg = Color.FromArgb(247, 250, 255),
            PageBg = Color.FromArgb(233, 238, 245),
            CardBg = Color.FromArgb(247, 250, 255),
            StripBg = Color.FromArgb(244, 247, 251),
            Text = Color.FromArgb(27, 42, 59),
            Muted = Color.FromArgb(124, 141, 166),
            Hairline = Color.FromArgb(213, 222, 234),
            AvatarFrom = Color.FromArgb(43, 179, 163),
            AvatarTo = Color.FromArgb(47, 124, 246),
            PopoverBg = Color.FromArgb(247, 250, 255),
            PopoverBorder = Color.FromArgb(213, 222, 234),
            Hover = Color.FromArgb(225, 234, 246),
            Pressed = Color.FromArgb(210, 224, 242),
            Accent = Color.FromArgb(47, 124, 246),
            NavPill = Color.FromArgb(214, 228, 248),
            TintCurrent = true,
            CaptionHover = Color.FromArgb(225, 234, 246),
            CaptionPressed = Color.FromArgb(210, 224, 242)
        };

        public static readonly ThemeDef[] All = { A, B, C };

        public static string Normalize(string id)
        {
            return (id == "B" || id == "C") ? id : "A";
        }

        public static ThemeDef Get(string id)
        {
            if (id == "B") return B;
            if (id == "C") return C;
            return A;
        }
    }

    // ---------------- native window helpers ----------------

    internal static class NativeWindow
    {
        public const int WM_NCLBUTTONDOWN = 0x00A1;
        public const int HTCAPTION = 2;
        public const int HTLEFT = 10;
        public const int HTRIGHT = 11;
        public const int HTTOP = 12;
        public const int HTTOPLEFT = 13;
        public const int HTTOPRIGHT = 14;
        public const int HTBOTTOM = 15;
        public const int HTBOTTOMLEFT = 16;
        public const int HTBOTTOMRIGHT = 17;

        [DllImport("user32.dll")]
        public static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        public static void BeginDrag(Form form, int hitTest)
        {
            ReleaseCapture();
            SendMessage(form.Handle, WM_NCLBUTTONDOWN, (IntPtr)hitTest, IntPtr.Zero);
        }

        // Resize-zone hit test in FORM client coordinates. Returns an HT*
        // code, or 0 when the point is not on a window edge. Used by the
        // sidebar, the title strip and the web host so the whole window
        // perimeter resizes consistently.
        public static int EdgeHit(Form form, Point p)
        {
            if (form == null || form.WindowState == FormWindowState.Maximized) return 0;
            Size s = form.ClientSize;
            const int E = 5;
            const int C = 10;
            bool t = p.Y <= E;
            bool b = p.Y >= s.Height - E;
            if (t && p.X <= C) return HTTOPLEFT;
            if (t && p.X >= s.Width - C) return HTTOPRIGHT;
            if (b && p.X <= C) return HTBOTTOMLEFT;
            if (b && p.X >= s.Width - C) return HTBOTTOMRIGHT;
            if (p.X <= E) return HTLEFT;
            if (p.X >= s.Width - E) return HTRIGHT;
            if (t) return HTTOP;
            if (b) return HTBOTTOM;
            return 0;
        }

        public static Cursor CursorForHit(int ht)
        {
            switch (ht)
            {
                case HTLEFT:
                case HTRIGHT:
                    return Cursors.SizeWE;
                case HTTOP:
                case HTBOTTOM:
                    return Cursors.SizeNS;
                case HTTOPLEFT:
                case HTBOTTOMRIGHT:
                    return Cursors.SizeNWSE;
                case HTTOPRIGHT:
                case HTBOTTOMLEFT:
                    return Cursors.SizeNESW;
                default:
                    return Cursors.Default;
            }
        }

        // ---- DWM frame: rounded corners + drop shadow on borderless windows ----

        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_DONOTROUND = 1;
        private const int DWMWCP_ROUND = 2;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        [DllImport("dwmapi.dll")]
        private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

        [StructLayout(LayoutKind.Sequential)]
        private struct MARGINS
        {
            public int Left, Right, Top, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X, Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        public static void ApplyDwmFrame(Form form, bool rounded)
        {
            try
            {
                int pref = rounded ? DWMWCP_ROUND : DWMWCP_DONOTROUND;
                DwmSetWindowAttribute(form.Handle, DWMWA_WINDOW_CORNER_PREFERENCE,
                    ref pref, sizeof(int));
                var m = new MARGINS { Left = 1, Right = 1, Top = 1, Bottom = 1 };
                DwmExtendFrameIntoClientArea(form.Handle, ref m);
            }
            catch
            {
                // Older Windows without DWM corner support: stay square.
            }
        }
    }

    // ---------------- shared drawing helpers ----------------

    internal static class UiArt
    {
        // Logical->physical scale for non-control layout constants
        // (popover row heights), set by MainForm from its DeviceDpi.
        public static float Scale = 1f;

        public static Color Blend(Color c, Color to, double t)
        {
            return Color.FromArgb(
                (int)(c.R + (to.R - c.R) * t),
                (int)(c.G + (to.G - c.G) * t),
                (int)(c.B + (to.B - c.B) * t));
        }

        public static GraphicsPath RoundedRect(Rectangle rect, int radius)
        {
            var path = new GraphicsPath();
            int d = radius * 2;
            if (d > rect.Width) d = rect.Width;
            if (d > rect.Height) d = rect.Height;
            if (d <= 0)
            {
                path.AddRectangle(rect);
                return path;
            }
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static string InitialFor(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            return name.Substring(0, 1);
        }

        // Gradient disc used for avatars and theme swatches: the theme's
        // two colors, lightened toward the top-left, deepened at the
        // bottom-right.
        public static void PaintGradientDisc(Graphics g, Rectangle rect, Color from, Color to, bool dimmed)
        {
            Color light = Blend(from, Color.White, 0.14);
            Color deep = Blend(to, Color.Black, 0.05);
            if (dimmed)
            {
                light = Blend(light, Color.White, 0.45);
                deep = Blend(deep, Color.White, 0.45);
            }
            using (var brush = new LinearGradientBrush(rect, light, deep,
                LinearGradientMode.ForwardDiagonal))
            {
                g.FillEllipse(brush, rect);
            }
        }

        // Avatar: theme gradient disc with the account's initial in white.
        public static void PaintAvatar(Graphics g, Rectangle rect, string name,
            bool dimmed, Color from, Color to)
        {
            PaintGradientDisc(g, rect, from, to, dimmed);
            string initial = InitialFor(name);
            if (initial.Length > 0)
            {
                using (var font = new Font("Microsoft YaHei UI", rect.Height * 0.5f,
                    FontStyle.Regular, GraphicsUnit.Pixel))
                using (var sf = new StringFormat
                {
                    Alignment = StringAlignment.Center,
                    LineAlignment = StringAlignment.Center
                })
                {
                    g.DrawString(initial, font, Brushes.White, rect, sf);
                }
            }
        }

        public static void DrawCheck(Graphics g, float x0, float cy, Color color, float scale)
        {
            using (var pen = new Pen(color, 1.8f * scale)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            })
            {
                g.DrawLines(pen, new[]
                {
                    new PointF(x0, cy),
                    new PointF(x0 + 3.5f * scale, cy + 3.5f * scale),
                    new PointF(x0 + 10f * scale, cy - 3.5f * scale)
                });
            }
        }

        public static void DrawChevron(Graphics g, float cx, float cy, Color color, bool up)
        {
            using (var pen = new Pen(color, 1.6f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            })
            {
                if (up)
                {
                    g.DrawLines(pen, new[]
                    {
                        new PointF(cx - 4.5f, cy + 2.5f),
                        new PointF(cx, cy - 2f),
                        new PointF(cx + 4.5f, cy + 2.5f)
                    });
                }
                else
                {
                    g.DrawLines(pen, new[]
                    {
                        new PointF(cx - 4.5f, cy - 2.5f),
                        new PointF(cx, cy + 2f),
                        new PointF(cx + 4.5f, cy - 2.5f)
                    });
                }
            }
        }
    }

    // ---------------- left sidebar: floating card (v1.4.0) ----------------
    // WorkBuddy-style: the panel itself is transparent over the window's
    // page background; OnPaint draws a soft shadow + a rounded card, and
    // the children live inside the card: Muse logo + wordmark, search
    // box, nav rows (new chat, appearance), hairline, and the account
    // chip pinned to the card's bottom. Empty card area drags the window;
    // the window edges resize it.

    internal sealed class SidebarPanel : Panel
    {
        private ThemeDef _theme = Themes.A;
        private readonly Font _wordmarkFont = new Font("Microsoft YaHei UI", 24F, FontStyle.Bold);
        private readonly Font _groupFont = new Font("Microsoft YaHei UI", 10F);
        private float _scale = 1f;
        private int _histDividerY = -1;
        private bool _sectionsExpanded;

        public readonly SearchBoxControl Search;
        public readonly NavRowButton NewChat;
        public readonly NavRowButton SearchNav;
        public readonly NavRowButton AccountRow;
        public readonly NavRowButton MoreRow;
        public readonly List<NavRowButton> Sections = new List<NavRowButton>();
        public readonly AppearanceButton Appearance;
        public readonly HistoryListControl History;
        public readonly AccountChip Chip;

        // Card geometry inside the panel (panel coords). The panel is a
        // few px larger than the card on every side to hold the shadow.
        private Rectangle CardRect
        {
            get { return new Rectangle(9, 6, Math.Max(0, Width - 18), Math.Max(0, Height - 12)); }
        }

        // Page sections mirrored from the web app's dock, in dock order.
        // The 功能 group: page sections under the mockup's top group
        // (search lives in the top group as 搜索对话, so it is not
        // repeated here).
        internal static readonly string[] SectionLabels =
            { "聊天", "动态", "点子", "目标", "资源库", "设置" };
        private static readonly NavGlyph[] SectionGlyphs =
            { NavGlyph.Chat, NavGlyph.Feed, NavGlyph.Idea,
              NavGlyph.Goal, NavGlyph.Library, NavGlyph.Settings };

        public SidebarPanel()
        {
            DoubleBuffered = true;
            // ResizeRedraw (v1.4.3): without it, growing the panel only
            // repaints the newly exposed strip and BIT-BLTs the rest —
            // the centered logo (the one element whose position depends
            // on the card's full width) kept its small-window position
            // after maximizing, reading as a ~45px left shift next to a
            // full-width card. This — not a bad width measurement — was
            // the real cause of the "logo drifts left when maximized"
            // defect chased through v1.4.2/v1.4.3.
            SetStyle(ControlStyles.ResizeRedraw, true);
            BackColor = Themes.A.PageBg;
            Search = new SearchBoxControl();
            NewChat = new NavRowButton
            {
                Label = "新建对话",
                Glyph = NavGlyph.NewChat,
                Highlight = true
            };
            SearchNav = new NavRowButton
            {
                Label = "搜索对话",
                Glyph = NavGlyph.Search
            };
            AccountRow = new NavRowButton
            {
                Label = "账号",
                Glyph = NavGlyph.Account
            };
            for (int i = 0; i < SectionLabels.Length; i++)
            {
                var row = new NavRowButton
                {
                    Label = SectionLabels[i],
                    Glyph = SectionGlyphs[i],
                    Tag = SectionLabels[i]
                };
                Sections.Add(row);
                Controls.Add(row);
            }
            // The six app sections hide behind this one collapsible row
            // (spec: they must not show in the default sidebar view).
            MoreRow = new NavRowButton
            {
                Label = "更多功能",
                Glyph = NavGlyph.More,
                ExpandState = 1
            };
            MoreRow.Click += (sender, e) =>
            {
                _sectionsExpanded = !_sectionsExpanded;
                MoreRow.ExpandState = _sectionsExpanded ? 2 : 1;
                LayoutChildren();
                Invalidate();
            };
            Controls.Add(MoreRow);
            Appearance = new AppearanceButton();
            History = new HistoryListControl();
            Chip = new AccountChip();
            Controls.Add(Search);
            Controls.Add(NewChat);
            Controls.Add(SearchNav);
            Controls.Add(AccountRow);
            Controls.Add(Appearance);
            Controls.Add(History);
            Controls.Add(Chip);
            LayoutChildren();
        }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public ThemeDef Theme
        {
            get { return _theme; }
            set
            {
                _theme = value ?? Themes.A;
                BackColor = _theme.PageBg;
                Search.Theme = _theme;
                NewChat.Theme = _theme;
                SearchNav.Theme = _theme;
                AccountRow.Theme = _theme;
                MoreRow.Theme = _theme;
                foreach (NavRowButton s in Sections) s.Theme = _theme;
                Appearance.Theme = _theme;
                History.Theme = _theme;
                Chip.Theme = _theme;
                Invalidate();
            }
        }

        // Logical->physical using the layout scale MainForm feeds from
        // its DeviceDpi; all geometry below is authored in logical px.
        private int L(double v) { return (int)Math.Round(v * _scale); }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public float LayoutScale
        {
            get { return _scale; }
            set
            {
                float v = value <= 0 ? 1f : value;
                if (Math.Abs(v - _scale) < 0.001f) return;
                _scale = v;
                LayoutChildren();
                Invalidate();
            }
        }

        // Wordmark ink metrics (v1.4.3): _wmInkWidth is the width of the
        // actual glyphs of "Muse" as DrawText renders them, and
        // _wmInkLeft is the bearing between the draw origin and the
        // first ink pixel. Measured offscreen, cached per layout scale.
        private int _wmInkWidth = -1;
        private int _wmInkLeft;
        private float _wmInkScale = -1f;
        private float _wmInkDpiX;
        private float _wmInkDpiY;

        private void EnsureWordmarkInk(Graphics g)
        {
            // Keyed on scale AND the paint DC's DPI: a first paint can
            // land in a transitional DPI context during startup, and a
            // width cached from that frame must not stick for the whole
            // session (the v1.4.3 diag builds caught exactly that).
            if (_wmInkWidth >= 0 && Math.Abs(_wmInkScale - _scale) < 0.001f
                && Math.Abs(_wmInkDpiX - g.DpiX) < 0.5f
                && Math.Abs(_wmInkDpiY - g.DpiY) < 0.5f)
                return;
            _wmInkScale = _scale;
            _wmInkDpiX = g.DpiX;
            _wmInkDpiY = g.DpiY;
            _wmInkWidth = 0;
            _wmInkLeft = 0;
            try
            {
                using (var bmp = new Bitmap(900, 160))
                {
                    bmp.SetResolution(g.DpiX, g.DpiY);
                    using (var gg = Graphics.FromImage(bmp))
                    {
                        gg.Clear(Color.White);
                        TextRenderer.DrawText(gg, "Muse", _wordmarkFont,
                            new Point(20, 20), Color.Black,
                            TextFormatFlags.Left | TextFormatFlags.Top
                            | TextFormatFlags.SingleLine
                            | TextFormatFlags.NoPadding);
                    }
                    int minX = int.MaxValue, maxX = -1;
                    for (int y = 0; y < bmp.Height; y++)
                    {
                        for (int x = 0; x < bmp.Width; x++)
                        {
                            Color c = bmp.GetPixel(x, y);
                            if (c.R < 200 || c.G < 200 || c.B < 200)
                            {
                                if (x < minX) minX = x;
                                if (x > maxX) maxX = x;
                            }
                        }
                    }
                    if (maxX >= 0)
                    {
                        _wmInkLeft = minX - 20;
                        _wmInkWidth = maxX - minX + 1;
                    }
                }
            }
            catch
            {
                // Rough fallback so the layout never breaks.
                _wmInkWidth = L(88);
                _wmInkLeft = 0;
            }
        }

        private void LayoutChildren()
        {
            Rectangle card = CardRect;
            int rowX = card.X + L(12);
            int rowW = Math.Max(0, card.Width - L(24));

            // search pill under the centered logo block (the logo mark is
            // 48 tall starting at card.Y + 20 in OnPaint)
            Search.SetBounds(card.X + L(16), card.Y + L(86),
                Math.Max(0, card.Width - L(32)), L(40));

            // mockup top group: 新建对话 / 搜索对话 / 外观主题 / 账号
            int y = card.Y + L(142);
            NewChat.SetBounds(rowX, y, rowW, L(52)); y += L(56);
            SearchNav.SetBounds(rowX, y, rowW, L(52)); y += L(56);
            Appearance.SetBounds(rowX, y, rowW, L(52)); y += L(56);
            AccountRow.SetBounds(rowX, y, rowW, L(52)); y += L(52);

            // hairline, then the history list. The six app sections are
            // NOT in the default view (spec): they sit under the single
            // collapsible 更多功能 row below the history list.
            _histDividerY = y + L(10);
            int histTop = y + L(16);

            int secH = _sectionsExpanded ? L(56) * Sections.Count : 0;
            int moreY = card.Bottom - L(74) - secH - L(52);
            int histBottom = moreY - L(4);
            int histH = histBottom - histTop;
            if (histH >= L(HistoryListControl.HeaderHeight + 16))
            {
                History.Visible = true;
                History.SetBounds(rowX, histTop, rowW, histH);
            }
            else
            {
                History.Visible = false;
                History.SetBounds(rowX, histTop, rowW, 0);
            }

            MoreRow.SetBounds(rowX, moreY, rowW, L(52));
            int sy = moreY + L(56);
            foreach (NavRowButton s in Sections)
            {
                s.Visible = _sectionsExpanded;
                s.SetBounds(rowX, sy, rowW, L(52));
                sy += L(56);
            }

            Chip.SetBounds(card.X + L(8), card.Bottom - L(62),
                Math.Max(0, card.Width - L(16)), L(54));
        }

        public void SetHistory(List<string> titles, bool fallback)
        {
            History.SetItems(titles, fallback);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutChildren();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            Rectangle card = CardRect;

            // soft shadow: two layered rounded rects under the card
            var shadow1 = new Rectangle(card.X + 1, card.Y + 4, card.Width, card.Height);
            using (var path = UiArt.RoundedRect(shadow1, 16))
            using (var brush = new SolidBrush(Color.FromArgb(16, 15, 23, 42)))
            {
                g.FillPath(brush, path);
            }
            var shadow2 = new Rectangle(card.X, card.Y + 2, card.Width, card.Height);
            using (var path = UiArt.RoundedRect(shadow2, 16))
            using (var brush = new SolidBrush(Color.FromArgb(12, 15, 23, 42)))
            {
                g.FillPath(brush, path);
            }

            // the card itself
            using (var path = UiArt.RoundedRect(card, 15))
            using (var brush = new SolidBrush(_theme.CardBg))
            {
                g.FillPath(brush, path);
            }
            using (var path = UiArt.RoundedRect(
                new Rectangle(card.X, card.Y, card.Width - 1, card.Height - 1), 15))
            using (var pen = new Pen(_theme.Hairline))
            {
                g.DrawPath(pen, path);
            }

            // logo mark: gradient rounded square with a white sparkle
            // The wordmark's width is its RENDERED INK width, measured
            // offscreen with the exact DrawText call used below (v1.4.3),
            // keyed on scale + DC DPI. (The "shifts left when maximized"
            // defect itself was stale preserved paint — ResizeRedraw,
            // see the constructor — but ink truth is the safer measure:
            // a hard-coded box clipped the final "e" in v1.4.1.)
            EnsureWordmarkInk(g);
            int markSize = L(52);
            int logoGap = L(10);
            int wmWidth = _wmInkWidth;
            int logoTotal = markSize + logoGap + wmWidth;
            int logoX = card.X + Math.Max(0, (card.Width - logoTotal) / 2);
            var logoRect = new Rectangle(logoX, card.Y + L(20), markSize, markSize);
            using (var path = UiArt.RoundedRect(logoRect, L(11)))
            using (var brush = new LinearGradientBrush(logoRect,
                UiArt.Blend(_theme.AvatarFrom, Color.White, 0.10),
                UiArt.Blend(_theme.AvatarTo, Color.Black, 0.04),
                LinearGradientMode.ForwardDiagonal))
            {
                g.FillPath(brush, path);
            }
            float lx = logoRect.X + logoRect.Width / 2f;
            float ly = logoRect.Y + logoRect.Height / 2f;
            using (var brush = new SolidBrush(Color.White))
            {
                float ro = markSize * 0.27f, ri = markSize * 0.075f;
                var star = new[]
                {
                    new PointF(lx, ly - ro),
                    new PointF(lx + ri, ly - ri),
                    new PointF(lx + ro, ly),
                    new PointF(lx + ri, ly + ri),
                    new PointF(lx, ly + ro),
                    new PointF(lx - ri, ly + ri),
                    new PointF(lx - ro, ly),
                    new PointF(lx - ri, ly - ri)
                };
                g.FillPolygon(brush, star);
            }

            // wordmark next to the logo: the draw rect starts one
            // left-bearing before the ink, so the ink itself lands
            // exactly at logoRect.Right + logoGap.
            var wmRect = new Rectangle(logoRect.Right + logoGap - _wmInkLeft,
                logoRect.Y, wmWidth + _wmInkLeft + L(4), markSize);
            TextRenderer.DrawText(g, "Muse", _wordmarkFont, wmRect, _theme.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);

            // hairline between the top group and the history list
            if (_histDividerY > 0)
            {
                using (var pen = new Pen(_theme.Hairline))
                {
                    g.DrawLine(pen, card.X + L(16), _histDividerY,
                        card.Right - L(16), _histDividerY);
                }
            }

            // hairline above the account zone
            using (var pen = new Pen(_theme.Hairline))
            {
                g.DrawLine(pen, card.X + L(12), card.Bottom - L(70),
                    card.Right - L(12), card.Bottom - L(70));
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Form form = FindForm();
            if (form == null) return;
            Point fp = form.PointToClient(PointToScreen(e.Location));
            int ht = NativeWindow.EdgeHit(form, fp);
            if (ht != 0)
            {
                NativeWindow.BeginDrag(form, ht);
                return;
            }
            if (e.Clicks == 2)
            {
                form.WindowState = form.WindowState == FormWindowState.Maximized
                    ? FormWindowState.Normal
                    : FormWindowState.Maximized;
                return;
            }
            if (form.WindowState == FormWindowState.Maximized) return;
            NativeWindow.BeginDrag(form, NativeWindow.HTCAPTION);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Form form = FindForm();
            if (form == null) return;
            Point fp = form.PointToClient(PointToScreen(e.Location));
            Cursor = NativeWindow.CursorForHit(NativeWindow.EdgeHit(form, fp));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _wordmarkFont.Dispose();
                _groupFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ---------------- search box (sidebar card) ----------------
    // A WorkBuddy-style rounded search box. It is a button in disguise:
    // clicking it focuses the page's own search input (see MainForm's
    // SearchBox_Click), so it never holds text itself.

    internal sealed class SearchBoxControl : Control
    {
        private readonly Font _font = new Font("Microsoft YaHei UI", 12F);
        private ThemeDef _theme = Themes.A;
        private bool _hover;
        private bool _pressed;

        public SearchBoxControl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.UserPaint
                | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            TabStop = false;
        }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public ThemeDef Theme
        {
            get { return _theme; }
            set
            {
                _theme = value ?? Themes.A;
                Invalidate();
            }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hover = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = false;
            _pressed = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                _pressed = true;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _pressed = false;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            Color bg = _pressed ? _theme.Pressed : _theme.Hover;
            using (var path = UiArt.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1),
                (int)Math.Round(11f * (Height / 36f))))
            using (var brush = new SolidBrush(bg))
            {
                g.FillPath(brush, path);
            }

            // magnifier glyph
            float cy = Height / 2f;
            float u = Height / 36f;
            using (var pen = new Pen(_theme.Muted, 1.6f * u)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            })
            {
                g.DrawEllipse(pen, 13f * u, cy - 6.5f * u, 12f * u, 12f * u);
                g.DrawLine(pen, 22.5f * u, cy + 3.8f * u, 27.5f * u, cy + 8.8f * u);
            }

            var textRect = new Rectangle((int)(37f * u), 0,
                Math.Max(0, Width - (int)(37f * u)), Height);
            TextRenderer.DrawText(g, "搜索", _font, textRect, _theme.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _font.Dispose();
            base.Dispose(disposing);
        }
    }

    // ---------------- nav row: new chat (sidebar card) ----------------
    // Icon + label row with the WorkBuddy pill hover. Clicking starts a
    // fresh conversation in the page (see MainForm's NewChatButton_Click).

    internal enum NavGlyph
    {
        NewChat, Chat, Search, Feed, Idea, Goal, Library, Settings, Account, More
    }

    internal sealed class NavRowButton : Control
    {
        private readonly Font _font = new Font("Microsoft YaHei UI", 12F);
        private ThemeDef _theme = Themes.A;
        private string _label = "";
        private NavGlyph _glyph = NavGlyph.NewChat;
        private bool _highlight;
        private bool _hover;
        private bool _pressed;

        public NavRowButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.UserPaint
                | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            TabStop = false;
        }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public ThemeDef Theme
        {
            get { return _theme; }
            set
            {
                _theme = value ?? Themes.A;
                Invalidate();
            }
        }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string Label
        {
            get { return _label; }
            set
            {
                _label = value ?? "";
                Invalidate();
            }
        }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public NavGlyph Glyph
        {
            get { return _glyph; }
            set
            {
                _glyph = value;
                Invalidate();
            }
        }

        // Persistent soft pill (the mockup's highlighted "new chat" row).
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool Highlight
        {
            get { return _highlight; }
            set
            {
                _highlight = value;
                Invalidate();
            }
        }

        // Expand/collapse chevron at the row's right edge (the sidebar's
        // "更多功能" row): 0 = none, 1 = collapsed (down), 2 = expanded (up).
        private int _expandState;

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int ExpandState
        {
            get { return _expandState; }
            set
            {
                _expandState = value;
                Invalidate();
            }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hover = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = false;
            _pressed = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                _pressed = true;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _pressed = false;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            if (_hover || _pressed || _highlight)
            {
                Color bg = _pressed ? _theme.Pressed
                    : _hover ? _theme.Hover
                    : _theme.NavPill;
                using (var path = UiArt.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1),
                    (int)Math.Round(13f * (Height / 46f))))
                using (var brush = new SolidBrush(bg))
                {
                    g.FillPath(brush, path);
                }
            }

            // glyph: line icon at the left, drawn per kind. Painted
            // under a scale transform so the artwork (authored for a
            // 36px row) grows with the taller 46px row and the DPI.
            float cy = Height / 2f;
            float u = Height / 46f;
            using (var pen = new Pen(_theme.Text, 1.4f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            })
            {
                var state = g.Save();
                g.TranslateTransform(23f * u, cy);
                g.ScaleTransform(1.28f * u, 1.28f * u);
                DrawGlyph(g, pen, 0f, 0f);
                g.Restore(state);
            }

            var textRect = new Rectangle((int)(44f * u), 0,
                Math.Max(0, Width - (int)(44f * u)), Height);
            TextRenderer.DrawText(g, _label, _font, textRect, _theme.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);

            if (_expandState != 0)
            {
                UiArt.DrawChevron(g, Width - 20f * u, cy, _theme.Muted,
                    _expandState == 2);
            }
        }

        private void DrawGlyph(Graphics g, Pen pen, float cx, float cy)
        {
            switch (_glyph)
            {
                case NavGlyph.Chat:
                    using (var path = UiArt.RoundedRect(new Rectangle((int)cx - 8, (int)cy - 7, 17, 13), 4))
                    {
                        g.DrawPath(pen, path);
                    }
                    g.DrawLines(pen, new[]
                    {
                        new PointF(cx - 4f, cy + 5f),
                        new PointF(cx - 4f, cy + 9.5f),
                        new PointF(cx + 1f, cy + 5f)
                    });
                    break;
                case NavGlyph.Search:
                    g.DrawEllipse(pen, cx - 5.5f, cy - 8.5f, 11f, 11f);
                    g.DrawLine(pen, cx + 3.2f, cy + 0.8f, cx + 8f, cy + 5.6f);
                    break;
                case NavGlyph.Feed:
                    g.DrawLines(pen, new[]
                    {
                        new PointF(cx - 8f, cy),
                        new PointF(cx - 3.5f, cy),
                        new PointF(cx - 1f, cy - 6f),
                        new PointF(cx + 1.8f, cy + 5.5f),
                        new PointF(cx + 4f, cy),
                        new PointF(cx + 8f, cy)
                    });
                    break;
                case NavGlyph.Idea:
                    g.DrawEllipse(pen, cx - 5.5f, cy - 9f, 11f, 11f);
                    g.DrawLine(pen, cx - 3f, cy + 4.5f, cx + 3f, cy + 4.5f);
                    g.DrawLine(pen, cx - 2f, cy + 8f, cx + 2f, cy + 8f);
                    break;
                case NavGlyph.Goal:
                    g.DrawEllipse(pen, cx - 8f, cy - 8f, 16f, 16f);
                    g.DrawEllipse(pen, cx - 4f, cy - 4f, 8f, 8f);
                    using (var brush = new SolidBrush(_theme.Text))
                    {
                        g.FillEllipse(brush, cx - 1.3f, cy - 1.3f, 2.6f, 2.6f);
                    }
                    break;
                case NavGlyph.Library:
                    g.DrawRectangle(pen, cx - 7f, cy - 8.5f, 14f, 17f);
                    g.DrawLine(pen, cx - 2.5f, cy - 8.5f, cx - 2.5f, cy + 8.5f);
                    break;
                case NavGlyph.Settings:
                    g.DrawEllipse(pen, cx - 3.4f, cy - 3.4f, 6.8f, 6.8f);
                    for (int i = 0; i < 6; i++)
                    {
                        double a = i * Math.PI / 3.0;
                        float x1 = cx + (float)Math.Cos(a) * 5.6f;
                        float y1 = cy + (float)Math.Sin(a) * 5.6f;
                        float x2 = cx + (float)Math.Cos(a) * 8.6f;
                        float y2 = cy + (float)Math.Sin(a) * 8.6f;
                        g.DrawLine(pen, x1, y1, x2, y2);
                    }
                    break;
                case NavGlyph.Account:
                    g.DrawEllipse(pen, cx - 3.6f, cy - 8.8f, 7.2f, 7.2f);
                    g.DrawArc(pen, cx - 8f, cy + 0.2f, 16f, 13f, 195, 150);
                    break;
                case NavGlyph.More:
                    using (var dot = new SolidBrush(_theme.Text))
                    {
                        g.FillEllipse(dot, cx - 8f, cy - 1.8f, 3.6f, 3.6f);
                        g.FillEllipse(dot, cx - 1.8f, cy - 1.8f, 3.6f, 3.6f);
                        g.FillEllipse(dot, cx + 4.4f, cy - 1.8f, 3.6f, 3.6f);
                    }
                    break;
                default: // NewChat: bubble with a plus
                    using (var path = UiArt.RoundedRect(new Rectangle((int)cx - 8, (int)cy - 8, 17, 14), 4))
                    {
                        g.DrawPath(pen, path);
                        g.DrawLines(pen, new[]
                        {
                            new PointF(cx - 4.5f, cy + 6f),
                            new PointF(cx - 4.5f, cy + 10.5f),
                            new PointF(cx, cy + 6f)
                        });
                        g.DrawLine(pen, cx - 3.2f, cy - 1f, cx + 3.2f, cy - 1f);
                        g.DrawLine(pen, cx, cy - 4.2f, cx, cy + 2.2f);
                    }
                    break;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _font.Dispose();
            base.Dispose(disposing);
        }
    }


    // ---------------- history list (sidebar card, v1.4.1) ----------------
    // A "历史对话" header (click = refresh) over conversation title rows
    // read from the page's chat panel. Clicking a row asks MainForm to
    // click the matching row inside the page. In fallback mode it shows
    // a single "全部对话" row that opens the page's panel instead.

    internal sealed class HistoryListControl : Control
    {
        public event Action<string> ItemClicked;
        public event Action HeaderClicked;

        public const int HeaderHeight = 34;
        public const int RowHeight = 52;

        private float S { get { return DeviceDpi / 96f; } }
        private int HH { get { return (int)Math.Round(HeaderHeight * S); } }
        private int RH { get { return (int)Math.Round(RowHeight * S); } }
        public const string FallbackText = "全部对话";

        private readonly Font _headerFont = new Font("Microsoft YaHei UI", 10F);
        private readonly Font _font = new Font("Microsoft YaHei UI", 12F);
        private ThemeDef _theme = Themes.A;
        private readonly List<string> _items = new List<string>();
        private bool _fallback = true;
        private int _hover = -2;   // -1 = header, >=0 = item index
        private int _pressed = -2;

        public HistoryListControl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.UserPaint
                | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            TabStop = false;
        }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public ThemeDef Theme
        {
            get { return _theme; }
            set
            {
                _theme = value ?? Themes.A;
                Invalidate();
            }
        }

        public void SetItems(List<string> items, bool fallback)
        {
            _items.Clear();
            if (items != null) _items.AddRange(items);
            _fallback = fallback;
            _hover = -2;
            _pressed = -2;
            Invalidate();
        }

        public int VisibleRows
        {
            get { return Math.Max(0, (Height - HH) / RH); }
        }

        private int RowCount
        {
            get { return _fallback ? 1 : Math.Min(_items.Count, VisibleRows); }
        }

        private int HitAt(int y)
        {
            if (y < 0) return -2;
            if (y < HH) return -1;
            int idx = (y - HH) / RH;
            return idx < RowCount ? idx : -2;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = HitAt(e.Y);
            if (h != _hover)
            {
                _hover = h;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = -2;
            _pressed = -2;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                _pressed = HitAt(e.Y);
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            int hit = HitAt(e.Y);
            int was = _pressed;
            _pressed = -2;
            Invalidate();
            if (hit != was || hit == -2) return;
            if (hit == -1)
            {
                var h = HeaderClicked;
                if (h != null) h();
            }
            else
            {
                string title = _fallback ? FallbackText : _items[hit];
                var ic = ItemClicked;
                if (ic != null) ic(title);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            // section header
            var hdrRect = new Rectangle((int)(4 * S), 0, Math.Max(0, Width - (int)(8 * S)), HH);
            TextRenderer.DrawText(g, "历史对话", _headerFont, hdrRect, _theme.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);

            int rows = RowCount;
            for (int i = 0; i < rows; i++)
            {
                var rowRect = new Rectangle(0, HH + i * RH, Width, RH);
                if (_hover == i || _pressed == i)
                {
                    Color bg = _pressed == i ? _theme.Pressed : _theme.Hover;
                    using (var path = UiArt.RoundedRect(
                        new Rectangle(rowRect.X, rowRect.Y + 1, rowRect.Width - 1, rowRect.Height - 2),
                        (int)Math.Round(8 * S)))
                    using (var brush = new SolidBrush(bg))
                    {
                        g.FillPath(brush, path);
                    }
                }

                // mini chat glyph (transform-scaled artwork)
                float cy = rowRect.Y + rowRect.Height / 2f;
                using (var pen = new Pen(_theme.Muted, 1.3f)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                })
                {
                    var state = g.Save();
                    g.TranslateTransform(19f * S, cy);
                    g.ScaleTransform(1.45f * S, 1.45f * S);
                    using (var path = UiArt.RoundedRect(new Rectangle(-7, -6, 14, 11), 3))
                    {
                        g.DrawPath(pen, path);
                        g.DrawLines(pen, new[]
                        {
                            new PointF(-3.5f, 5f),
                            new PointF(-3.5f, 8.5f),
                            new PointF(0f, 5f)
                        });
                    }
                    g.Restore(state);
                }

                string text = _fallback ? FallbackText : _items[i];
                var textRect = new Rectangle((int)(38f * S), rowRect.Y,
                    Math.Max(0, Width - (int)(44f * S)), rowRect.Height);
                TextRenderer.DrawText(g, text, _font, textRect, _theme.Text,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                    | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis
                    | TextFormatFlags.NoPadding);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _headerFont.Dispose();
                _font.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ---------------- appearance (theme) button ----------------
    // Palette glyph + "外观" + the current theme's name; opens the theme
    // popover.

    internal sealed class AppearanceButton : Control
    {
        private readonly Font _font = new Font("Microsoft YaHei UI", 12F);
        private readonly Font _fontSmall = new Font("Microsoft YaHei UI", 9F);

        private ThemeDef _theme = Themes.A;
        private string _themeName = "";
        private bool _hover;
        private bool _pressed;
        private bool _menuOpen;

        public AppearanceButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.UserPaint
                | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            TabStop = false;
        }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public ThemeDef Theme
        {
            get { return _theme; }
            set
            {
                _theme = value ?? Themes.A;
                Invalidate();
            }
        }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string ThemeName
        {
            get { return _themeName; }
            set
            {
                _themeName = value ?? "";
                Invalidate();
            }
        }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool MenuOpen
        {
            get { return _menuOpen; }
            set
            {
                if (_menuOpen == value) return;
                _menuOpen = value;
                Invalidate();
            }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hover = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = false;
            _pressed = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                _pressed = true;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _pressed = false;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            if (_hover || _pressed || _menuOpen)
            {
                Color bg = (_pressed || _menuOpen) ? _theme.Pressed : _theme.Hover;
                using (var path = UiArt.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1),
                    (int)Math.Round(13f * (Height / 46f))))
                using (var brush = new SolidBrush(bg))
                {
                    g.FillPath(brush, path);
                }
            }

            // palette glyph: an outlined disc with four color dots
            float u = Height / 46f;
            float cx = 23f * u, cy = Height / 2f;
            using (var pen = new Pen(_theme.Text, 1.4f * u))
            {
                g.DrawEllipse(pen, cx - 8.5f * u, cy - 8.5f * u, 17f * u, 17f * u);
            }
            Color[] dots = { _theme.AvatarFrom, _theme.AvatarTo, _theme.Accent, _theme.Muted };
            float[] dx = { -3.6f, 3.6f, -3.6f, 3.6f };
            float[] dy = { -3.6f, -3.6f, 3.6f, 3.6f };
            for (int i = 0; i < 4; i++)
            {
                using (var brush = new SolidBrush(dots[i]))
                {
                    g.FillEllipse(brush, cx + dx[i] * u - 1.9f * u, cy + dy[i] * u - 1.9f * u,
                        3.8f * u, 3.8f * u);
                }
            }

            var textRect = new Rectangle((int)(44f * u), 0,
                Math.Max(0, Width - (int)(44f * u)), Height);
            TextRenderer.DrawText(g, "外观主题", _font, textRect, _theme.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);

            // The theme name is intentionally not drawn here: at the
            // narrowed sidebar width it would collide with the label.
            // The theme popover lists every theme name with a checkmark.
            UiArt.DrawChevron(g, Width - 13, cy, _theme.Muted, false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _font.Dispose();
                _fontSmall.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ---------------- account chip (sidebar bottom, plan D) ----------------
    // Full-width row: gradient avatar (28px), account name, chevron-up.
    // The account popover opens upward from here.

    internal sealed class AccountChip : Control
    {
        private readonly Font _nameFont = new Font("Microsoft YaHei UI", 11.5F, FontStyle.Bold);

        private ThemeDef _theme = Themes.A;
        private string _accountName = "";
        private bool _hover;
        private bool _pressed;
        private bool _menuOpen;

        public AccountChip()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.UserPaint
                | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            TabStop = false;
            Height = 48;
        }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public ThemeDef Theme
        {
            get { return _theme; }
            set
            {
                _theme = value ?? Themes.A;
                Invalidate();
            }
        }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string AccountName
        {
            get { return _accountName; }
            set
            {
                _accountName = value ?? "";
                Invalidate();
            }
        }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool MenuOpen
        {
            get { return _menuOpen; }
            set
            {
                if (_menuOpen == value) return;
                _menuOpen = value;
                Invalidate();
            }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hover = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = false;
            _pressed = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                _pressed = true;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _pressed = false;
            Invalidate();
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            if (Enabled && (_hover || _pressed || _menuOpen))
            {
                Color bg = (_pressed || _menuOpen) ? _theme.Pressed : _theme.Hover;
                using (var path = UiArt.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1),
                    (int)Math.Round(11f * (Height / 54f))))
                using (var brush = new SolidBrush(bg))
                {
                    g.FillPath(brush, path);
                }
            }

            float u = Height / 54f;
            int av = (int)Math.Round(34f * u);
            var avatarRect = new Rectangle((int)(10f * u), (Height - av) / 2, av, av);
            // Mockup look: a purple gradient disc with the white initial,
            // regardless of the shell theme's own avatar colors.
            UiArt.PaintAvatar(g, avatarRect, _accountName, !Enabled,
                Color.FromArgb(168, 120, 250), Color.FromArgb(108, 92, 231));

            Color nameColor = Enabled ? _theme.Text : _theme.Muted;
            var textRect = new Rectangle((int)(54f * u), 0,
                Math.Max(0, Width - (int)(54f * u) - (int)(30f * u)), Height);
            TextRenderer.DrawText(g, _accountName, _nameFont, textRect, nameColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding
                | TextFormatFlags.EndEllipsis);

            UiArt.DrawChevron(g, Width - 16, Height / 2f,
                Enabled ? _theme.Muted : _theme.Hairline, true);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _nameFont.Dispose();
            base.Dispose(disposing);
        }
    }

    // ---------------- title strip (right side, above the page) ----------------
    // Clean drag strip: no text of its own, just the caption buttons.

    internal sealed class TitleStripPanel : Panel
    {
        private ThemeDef _theme = Themes.A;
        private readonly bool _chrome;
        private readonly WindowControls _controls;

        public TitleStripPanel(bool chrome)
        {
            _chrome = chrome;
            DoubleBuffered = true;
            BackColor = Themes.A.PageBg;
            _controls = new WindowControls { Dock = DockStyle.Right, Visible = chrome };
            Controls.Add(_controls);
        }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public ThemeDef Theme
        {
            get { return _theme; }
            set
            {
                _theme = value ?? Themes.A;
                BackColor = _theme.PageBg;
                _controls.Theme = _theme;
                Invalidate();
            }
        }

        // No bottom hairline (v1.4.0): the strip merges into the window
        // background; the caption buttons sit directly on it.

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (!_chrome || e.Button != MouseButtons.Left) return;
            Form form = FindForm();
            if (form == null) return;

            if (form.WindowState != FormWindowState.Maximized)
            {
                Point fp = form.PointToClient(PointToScreen(e.Location));
                int ht = NativeWindow.EdgeHit(form, fp);
                if (ht != 0)
                {
                    NativeWindow.BeginDrag(form, ht);
                    return;
                }
            }
            if (e.Clicks == 2)
            {
                form.WindowState = form.WindowState == FormWindowState.Maximized
                    ? FormWindowState.Normal
                    : FormWindowState.Maximized;
                return;
            }
            NativeWindow.BeginDrag(form, NativeWindow.HTCAPTION);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_chrome) return;
            Form form = FindForm();
            if (form == null) return;
            Point fp = form.PointToClient(PointToScreen(e.Location));
            Cursor = NativeWindow.CursorForHit(NativeWindow.EdgeHit(form, fp));
        }
    }

    // ---------------- caption buttons (min / max / close) ----------------
    // Windows 11 metrics: 46px wide each, 10px glyphs, close hovers #E81123.

    internal sealed class WindowControls : Control
    {
        private ThemeDef _theme = Themes.A;
        private int _hover = -1;
        private int _pressed = -1;

        public WindowControls()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.UserPaint, true);
            Width = 138;
            TabStop = false;
            Cursor = Cursors.Default;
        }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public ThemeDef Theme
        {
            get { return _theme; }
            set
            {
                _theme = value ?? Themes.A;
                Invalidate();
            }
        }

        private int ButtonAt(int x)
        {
            int i = x / 46;
            return (i < 0 || i > 2) ? -1 : i;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int i = ButtonAt(e.X);
            if (i != _hover)
            {
                _hover = i;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = -1;
            _pressed = -1;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                _pressed = ButtonAt(e.X);
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int i = ButtonAt(e.X);
            int p = _pressed;
            _pressed = -1;
            Invalidate();
            if (i >= 0 && i == p) Execute(i);
        }

        private void Execute(int i)
        {
            Form form = FindForm();
            if (form == null) return;
            if (i == 0)
            {
                form.WindowState = FormWindowState.Minimized;
            }
            else if (i == 1)
            {
                form.WindowState = form.WindowState == FormWindowState.Maximized
                    ? FormWindowState.Normal
                    : FormWindowState.Maximized;
            }
            else if (i == 2)
            {
                form.Close();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Form form = FindForm();
            bool maximized = form != null && form.WindowState == FormWindowState.Maximized;

            for (int i = 0; i < 3; i++)
            {
                var rect = new Rectangle(i * 46, 0, 46, Height);
                bool hover = (_hover == i);
                bool pressed = (_pressed == i && _hover == i);

                Color bg = Color.Transparent;
                if (i == 2)
                {
                    if (pressed) bg = Color.FromArgb(199, 15, 29);
                    else if (hover) bg = Color.FromArgb(232, 17, 35);
                }
                else
                {
                    if (pressed) bg = _theme.CaptionPressed;
                    else if (hover) bg = _theme.CaptionHover;
                }
                if (bg != Color.Transparent)
                {
                    using (var brush = new SolidBrush(bg)) g.FillRectangle(brush, rect);
                }

                Color glyph = (i == 2 && (hover || pressed))
                    ? Color.White
                    : _theme.Text;
                int cx = rect.X + rect.Width / 2;
                int cy = rect.Height / 2;
                using (var pen = new Pen(glyph, 1f))
                {
                    if (i == 0)
                    {
                        g.DrawLine(pen, cx - 5, cy, cx + 5, cy);
                    }
                    else if (i == 1)
                    {
                        if (!maximized)
                        {
                            g.DrawRectangle(pen, cx - 5, cy - 5, 10, 10);
                        }
                        else
                        {
                            // restore: back square's top/right edges + front square
                            using (var fb = new SolidBrush(_theme.PageBg))
                            {
                                g.FillRectangle(fb, cx - 5, cy - 2, 10, 10);
                            }
                            g.DrawLine(pen, cx - 2, cy - 5, cx + 6, cy - 5);
                            g.DrawLine(pen, cx + 6, cy - 5, cx + 6, cy + 1);
                            g.DrawRectangle(pen, cx - 5, cy - 2, 10, 10);
                        }
                    }
                    else
                    {
                        using (var pen2 = new Pen(glyph, 1.1f))
                        {
                            g.DrawLine(pen2, cx - 5, cy - 5, cx + 5, cy + 5);
                            g.DrawLine(pen2, cx + 5, cy - 5, cx - 5, cy + 5);
                        }
                    }
                }
            }
        }
    }

    // ---------------- floating popover panel ----------------
    // One panel implementation serves both the account popover and the
    // appearance (theme) popover; it paints entirely from the active
    // theme so popovers follow the shell's colors.

    internal enum PanelRowKind
    {
        Account,
        Theme,
        Action,
        Separator,
        Footer
    }

    internal sealed class PanelRow
    {
        public PanelRowKind Kind;
        public string Text;
        public int AccountIndex;
        public int ActionId;
        public string ThemeId;
        public Color SwatchFrom;
        public Color SwatchTo;
        public bool IsCurrent;
        public bool Enabled = true;
        public Rectangle Bounds;

        public bool Clickable
        {
            get
            {
                return Enabled && (Kind == PanelRowKind.Account
                    || Kind == PanelRowKind.Theme
                    || Kind == PanelRowKind.Action);
            }
        }

        public int Height
        {
            get
            {
                int h;
                if (Kind == PanelRowKind.Account) h = 40;
                else if (Kind == PanelRowKind.Theme) h = 38;
                else if (Kind == PanelRowKind.Action) h = 34;
                else if (Kind == PanelRowKind.Footer) h = 30;
                else h = 9; // separator
                return (int)Math.Round(h * UiArt.Scale);
            }
        }
    }

    internal sealed class AccountPanelForm : Form
    {
        public readonly AccountPanelView View;

        public AccountPanelForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.White;
            View = new AccountPanelView { Dock = DockStyle.Fill };
            Controls.Add(View);
        }

        public void SetTheme(ThemeDef theme)
        {
            BackColor = theme.PopoverBg;
            View.Theme = theme;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            NativeWindow.ApplyDwmFrame(this, true);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape)
            {
                Close();
                return true;
            }
            if (keyData == Keys.Up)
            {
                View.MoveSelection(-1);
                return true;
            }
            if (keyData == Keys.Down)
            {
                View.MoveSelection(1);
                return true;
            }
            if (keyData == Keys.Enter)
            {
                View.ActivateSelection();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }

    internal sealed class AccountPanelView : Control
    {
        public event Action<PanelRow> RowActivated;

        public int RequiredHeight;

        private readonly Font _font = new Font("Microsoft YaHei UI", 11F);
        private readonly Font _fontBold = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold);
        private readonly Font _fontSmall = new Font("Microsoft YaHei UI", 8.5F);

        private ThemeDef _theme = Themes.A;
        private readonly List<PanelRow> _rows = new List<PanelRow>();
        private int _active = -1;
        private int _pressed = -1;

        public AccountPanelView()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.UserPaint, true);
            BackColor = Color.White;
            TabStop = false;
        }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public ThemeDef Theme
        {
            get { return _theme; }
            set
            {
                _theme = value ?? Themes.A;
                BackColor = _theme.PopoverBg;
                Invalidate();
            }
        }

        public void SetRows(List<PanelRow> rows)
        {
            _rows.Clear();
            _rows.AddRange(rows);
            LayoutRows();
            _active = IndexOfCurrent();
            Invalidate();
        }

        private int IndexOfCurrent()
        {
            for (int i = 0; i < _rows.Count; i++)
            {
                if ((_rows[i].Kind == PanelRowKind.Account || _rows[i].Kind == PanelRowKind.Theme)
                    && _rows[i].IsCurrent) return i;
            }
            return -1;
        }

        private void LayoutRows()
        {
            int y = 6;
            foreach (PanelRow row in _rows)
            {
                int h = row.Height;
                row.Bounds = new Rectangle(6, y, Math.Max(0, Width - 12), h);
                y += h;
            }
            RequiredHeight = y + 6;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutRows();
        }

        private int RowAt(int y)
        {
            for (int i = 0; i < _rows.Count; i++)
            {
                Rectangle b = _rows[i].Bounds;
                if (y >= b.Top && y < b.Bottom) return i;
            }
            return -1;
        }

        public void MoveSelection(int delta)
        {
            int n = _rows.Count;
            if (n == 0) return;
            int i = _active;
            for (int step = 0; step < n; step++)
            {
                i = (i + delta + n) % n;
                if (_rows[i].Clickable)
                {
                    _active = i;
                    Invalidate();
                    return;
                }
            }
        }

        public void ActivateSelection()
        {
            if (_active >= 0 && _active < _rows.Count && _rows[_active].Clickable)
            {
                Action<PanelRow> handler = RowActivated;
                if (handler != null) handler(_rows[_active]);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int i = RowAt(e.Y);
            if (i >= 0 && !_rows[i].Clickable) i = -1;
            if (i != _active)
            {
                _active = i;
                Invalidate();
            }
            Cursor = i >= 0 ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _active = -1;
            _pressed = -1;
            Cursor = Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            int i = RowAt(e.Y);
            _pressed = (i >= 0 && _rows[i].Clickable) ? i : -1;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            int i = RowAt(e.Y);
            int p = _pressed;
            _pressed = -1;
            Invalidate();
            if (i >= 0 && i == p && _rows[i].Clickable)
            {
                Action<PanelRow> handler = RowActivated;
                if (handler != null) handler(_rows[i]);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            for (int i = 0; i < _rows.Count; i++)
            {
                PanelRow row = _rows[i];
                Rectangle b = row.Bounds;

                if (row.Kind == PanelRowKind.Separator)
                {
                    int y = b.Top + b.Height / 2;
                    using (var pen = new Pen(_theme.Hairline))
                    {
                        g.DrawLine(pen, b.Left + 10, y, b.Right - 10, y);
                    }
                    continue;
                }

                // current-row tint (theme C) sits under hover feedback
                if (row.IsCurrent && _theme.TintCurrent
                    && (row.Kind == PanelRowKind.Account || row.Kind == PanelRowKind.Theme))
                {
                    var rect = new Rectangle(b.Left, b.Top + 1, b.Width, b.Height - 2);
                    using (var path = UiArt.RoundedRect(rect, 6))
                    using (var brush = new SolidBrush(UiArt.Blend(_theme.PopoverBg, _theme.Accent, 0.12)))
                    {
                        g.FillPath(brush, path);
                    }
                }

                if (row.Clickable && (i == _active || i == _pressed))
                {
                    Color fill = (i == _pressed) ? _theme.Pressed : _theme.Hover;
                    var rect = new Rectangle(b.Left, b.Top + 1, b.Width, b.Height - 2);
                    using (var path = UiArt.RoundedRect(rect, 6))
                    using (var brush = new SolidBrush(fill))
                    {
                        g.FillPath(brush, path);
                    }
                }

                if (row.Kind == PanelRowKind.Account)
                {
                    var avatarRect = new Rectangle(b.Left + 10, b.Top + (b.Height - 26) / 2, 26, 26);
                    UiArt.PaintAvatar(g, avatarRect, row.Text, false,
                        _theme.AvatarFrom, _theme.AvatarTo);
                    var textRect = new Rectangle(b.Left + 46, b.Top, b.Width - 46 - 34, b.Height);
                    TextRenderer.DrawText(g, row.Text,
                        row.IsCurrent ? _fontBold : _font,
                        textRect, _theme.Text,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                        | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding
                        | TextFormatFlags.EndEllipsis);
                    if (row.IsCurrent)
                    {
                        UiArt.DrawCheck(g, b.Right - 28, b.Top + b.Height / 2f, _theme.Accent, 1f);
                    }
                }
                else if (row.Kind == PanelRowKind.Theme)
                {
                    var swatchRect = new Rectangle(b.Left + 12, b.Top + (b.Height - 20) / 2, 20, 20);
                    UiArt.PaintGradientDisc(g, swatchRect, row.SwatchFrom, row.SwatchTo, false);
                    var textRect = new Rectangle(b.Left + 44, b.Top, b.Width - 44 - 34, b.Height);
                    TextRenderer.DrawText(g, row.Text,
                        row.IsCurrent ? _fontBold : _font,
                        textRect, _theme.Text,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                        | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding
                        | TextFormatFlags.EndEllipsis);
                    if (row.IsCurrent)
                    {
                        UiArt.DrawCheck(g, b.Right - 28, b.Top + b.Height / 2f, _theme.Accent, 1f);
                    }
                }
                else if (row.Kind == PanelRowKind.Action)
                {
                    var textRect = new Rectangle(b.Left + 46, b.Top, b.Width - 46 - 10, b.Height);
                    Color color = row.Enabled ? _theme.Text : _theme.Muted;
                    TextRenderer.DrawText(g, row.Text, _font, textRect, color,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                        | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                }
                else if (row.Kind == PanelRowKind.Footer)
                {
                    var textRect = new Rectangle(b.Left + 10, b.Top, b.Width - 20, b.Height);
                    TextRenderer.DrawText(g, row.Text, _fontSmall, textRect,
                        _theme.Muted,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                        | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                }
            }

            // faint border for dark / tinted popovers
            if (_theme.PopoverBorder != Color.Empty)
            {
                using (var pen = new Pen(_theme.PopoverBorder))
                {
                    g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _font.Dispose();
                _fontBold.Dispose();
                _fontSmall.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

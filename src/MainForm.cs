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

        // Layout (v1.3.0, "plan D"): a full-height left sidebar carries the
        // Muse wordmark at the top, an appearance (theme) button under it,
        // and the account chip pinned to the bottom; the account popover
        // opens upward from the chip. The right side has a slim title strip
        // (drag area + caption buttons) above the WebView2. Plans A/B/C from
        // the design review became three switchable shell themes; a theme
        // recolors ONLY our shell (sidebar, strip, popovers), never the page.

        // Custom chrome (borderless window, integrated title strip) follows
        // the Windows 11 Fluent title-bar model: 46px-wide caption buttons
        // with 10px glyphs, close hover #E81123, system-handled 8px radius.
        private const bool UseCustomChrome = true;
        private const int SidebarWidth = 152;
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
                return "1.3.1";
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
        private DateTime _appearanceSuppressUntil = DateTime.MinValue;
        private bool _lastMaximized;

        private readonly SidebarPanel _sidebar;
        private readonly TitleStripPanel _titleStrip;
        private readonly Panel _rightPanel;
        private readonly Panel _webHost;
        private WebView2 _webView;

        private AccountChip Chip { get { return _sidebar.Chip; } }
        private AppearanceButton AppearanceBtn { get { return _sidebar.Appearance; } }

        public MainForm()
        {
            Text = "Muse";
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

            // Left sidebar: wordmark, appearance button, account chip.
            _sidebar = new SidebarPanel
            {
                Dock = DockStyle.Left,
                Width = SidebarWidth
            };
            Chip.Click += AccountChip_Click;
            AppearanceBtn.Click += AppearanceButton_Click;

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

            _rightPanel = new Panel { Dock = DockStyle.Fill };
            _rightPanel.Controls.Add(_webHost);
            _rightPanel.Controls.Add(_titleStrip);

            Controls.Add(_rightPanel);
            Controls.Add(_sidebar);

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

        // ---------------- themes ----------------

        private void ApplyTheme(string id, bool save)
        {
            _themeId = Themes.Normalize(id);
            _theme = Themes.Get(_themeId);
            if (_config != null) _config.theme = _themeId;

            BackColor = _theme.SidebarBg;
            _sidebar.Theme = _theme;
            AppearanceBtn.ThemeName = _theme.DisplayName;
            _titleStrip.Theme = _theme;
            _webHost.BackColor = _theme.StripBg;
            if (save) SaveConfig();
            Invalidate(true);
            ApplyPageTheme();
        }

        // ---------------- web page theme (dark reaches the page) ----------------
        // Theme B also darkens the muse.ai page itself via an injected
        // <style id="muse-theme-style">; A and C remove it again. CSS only —
        // page interaction is untouched. Re-applied on NavigationCompleted
        // and whenever the theme changes.

        private const string DarkPageScript = @"(function(){var id='muse-theme-style';var old=document.getElementById(id);if(old)old.remove();var s=document.createElement('style');s.id=id;s.textContent=':root{color-scheme:dark !important}html,body{background-color:#17181c !important}body{color:#ececf1 !important}div,section,article,aside,header,footer,main,nav,form,fieldset,ul,ol,li,table,thead,tbody,tr,td,th,figure,figcaption,details,summary,[role=""dialog""],[role=""menu""],[role=""tooltip""],[role=""listbox""],[role=""option""]{background-color:#1e1f24 !important}span,p,a,li,td,th,label,strong,em,small,time,h1,h2,h3,h4,h5,h6,div,section,article{color:#ececf1 !important}a{color:#a8c0ff !important}button,input,textarea,select,[role=""button""]{background-color:#26272e !important;color:#ececf1 !important;border-color:#3a3b44 !important}input::placeholder,textarea::placeholder{color:#8a8f98 !important}pre,code{background-color:#26272e !important;color:#e6e6eb !important}svg{color:#c9cad1 !important}*{border-color:#3a3b44 !important;box-shadow:none !important}::selection{background-color:#3d5a99 !important;color:#ffffff !important}::-webkit-scrollbar{width:10px;height:10px}::-webkit-scrollbar-thumb{background-color:#3f4048 !important;border-radius:5px}::-webkit-scrollbar-track{background-color:transparent !important}';(document.head||document.documentElement).appendChild(s);})();";

        private const string RemovePageStyleScript = @"(function(){var e=document.getElementById('muse-theme-style');if(e)e.remove();})();";

        private async void ApplyPageTheme()
        {
            try
            {
                var wv = _webView;
                if (wv == null || wv.CoreWebView2 == null) return;
                if (_themeId == "B")
                {
                    await wv.CoreWebView2.ExecuteScriptAsync(DarkPageScript);
                }
                else
                {
                    await wv.CoreWebView2.ExecuteScriptAsync(RemovePageStyleScript);
                }
            }
            catch
            {
                // Page not ready or navigating; NavigationCompleted retries.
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

            var form = CreatePanel(BuildAccountRows(), 240);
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

            // Plan D: the popover opens UPWARD from the chip at the bottom
            // of the sidebar.
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            Point formOrigin = PointToScreen(new Point(0, 0));
            int x = formOrigin.X + 8;
            if (x + form.Width > wa.Right - 4) x = wa.Right - form.Width - 4;
            if (x < wa.Left + 4) x = wa.Left + 4;
            int chipTop = Chip.PointToScreen(new Point(0, 0)).Y;
            int y = chipTop - form.Height - 6;
            if (y < wa.Top + 4)
            {
                int chipBottom = Chip.PointToScreen(new Point(0, Chip.Height)).Y;
                y = Math.Min(wa.Bottom - form.Height - 4, chipBottom + 6);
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

            var form = CreatePanel(BuildThemeRows(), 240);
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

            // Opens below the appearance button; flips above it when the
            // window is too short.
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            Point formOrigin = PointToScreen(new Point(0, 0));
            int x = formOrigin.X + 8;
            if (x + form.Width > wa.Right - 4) x = wa.Right - form.Width - 4;
            if (x < wa.Left + 4) x = wa.Left + 4;
            int btnBottom = AppearanceBtn.PointToScreen(new Point(0, AppearanceBtn.Height)).Y;
            int y = btnBottom + 6;
            if (y + form.Height > wa.Bottom - 4)
            {
                int btnTop = AppearanceBtn.PointToScreen(new Point(0, 0)).Y;
                y = Math.Max(wa.Top + 4, btnTop - form.Height - 6);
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
                wv.CoreWebView2.NavigationCompleted += (snd, ev) => ApplyPageTheme();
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
            SidebarBg = Color.FromArgb(247, 247, 248),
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
            TintCurrent = false,
            CaptionHover = Color.FromArgb(242, 242, 242),
            CaptionPressed = Color.FromArgb(235, 235, 235)
        };

        public static readonly ThemeDef B = new ThemeDef
        {
            Id = "B",
            DisplayName = "深色高级",
            SidebarBg = Color.FromArgb(30, 31, 36),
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
            TintCurrent = false,
            CaptionHover = Color.FromArgb(46, 47, 54),
            CaptionPressed = Color.FromArgb(58, 59, 68)
        };

        public static readonly ThemeDef C = new ThemeDef
        {
            Id = "C",
            DisplayName = "毛玻璃",
            SidebarBg = Color.FromArgb(237, 241, 247),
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

    // ---------------- left sidebar (plan D) ----------------
    // Wordmark at the top, the appearance button under it, and the account
    // chip pinned to the bottom. Empty sidebar area drags the window; the
    // left/bottom edges resize it.

    internal sealed class SidebarPanel : Panel
    {
        private ThemeDef _theme = Themes.A;
        private readonly Font _wordmarkFont = new Font("Microsoft YaHei UI", 13F, FontStyle.Bold);

        public readonly AppearanceButton Appearance;
        public readonly AccountChip Chip;

        public SidebarPanel()
        {
            DoubleBuffered = true;
            BackColor = Themes.A.SidebarBg;
            Appearance = new AppearanceButton();
            Chip = new AccountChip();
            Controls.Add(Appearance);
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
                BackColor = _theme.SidebarBg;
                Appearance.Theme = _theme;
                Chip.Theme = _theme;
                Invalidate();
            }
        }

        private void LayoutChildren()
        {
            Appearance.SetBounds(12, 76, Math.Max(0, Width - 24), 36);
            Chip.SetBounds(8, Height - 56, Math.Max(0, Width - 16), 48);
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
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            // wordmark
            var wmRect = new Rectangle(16, 12, Width - 24, 30);
            TextRenderer.DrawText(g, "Muse", _wordmarkFont, wmRect, _theme.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);

            // hairline above the account zone
            using (var pen = new Pen(_theme.Hairline))
            {
                g.DrawLine(pen, 12, Height - 65, Width - 12, Height - 65);
            }
            // right hairline (against the web area)
            using (var pen = new Pen(_theme.Hairline))
            {
                g.DrawLine(pen, Width - 1, 0, Width - 1, Height);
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
            if (disposing) _wordmarkFont.Dispose();
            base.Dispose(disposing);
        }
    }

    // ---------------- appearance (theme) button ----------------
    // Palette glyph + "外观" + the current theme's name; opens the theme
    // popover.

    internal sealed class AppearanceButton : Control
    {
        private readonly Font _font = new Font("Microsoft YaHei UI", 10F);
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
                using (var path = UiArt.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), 8))
                using (var brush = new SolidBrush(bg))
                {
                    g.FillPath(brush, path);
                }
            }

            // palette glyph: an outlined disc with four color dots
            float cx = 20f, cy = Height / 2f;
            using (var pen = new Pen(_theme.Text, 1.3f))
            {
                g.DrawEllipse(pen, cx - 8, cy - 8, 16, 16);
            }
            Color[] dots = { _theme.AvatarFrom, _theme.AvatarTo, _theme.Accent, _theme.Muted };
            float[] dx = { -3.4f, 3.4f, -3.4f, 3.4f };
            float[] dy = { -3.4f, -3.4f, 3.4f, 3.4f };
            for (int i = 0; i < 4; i++)
            {
                using (var brush = new SolidBrush(dots[i]))
                {
                    g.FillEllipse(brush, cx + dx[i] - 1.8f, cy + dy[i] - 1.8f, 3.6f, 3.6f);
                }
            }

            var textRect = new Rectangle(38, 0, Math.Max(0, Width - 38), Height);
            TextRenderer.DrawText(g, "外观", _font, textRect, _theme.Text,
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
        private readonly Font _nameFont = new Font("Microsoft YaHei UI", 10.5F);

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
                using (var path = UiArt.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), 10))
                using (var brush = new SolidBrush(bg))
                {
                    g.FillPath(brush, path);
                }
            }

            var avatarRect = new Rectangle(10, (Height - 28) / 2, 28, 28);
            UiArt.PaintAvatar(g, avatarRect, _accountName, !Enabled,
                _theme.AvatarFrom, _theme.AvatarTo);

            Color nameColor = Enabled ? _theme.Text : _theme.Muted;
            var textRect = new Rectangle(48, 0, Math.Max(0, Width - 48 - 30), Height);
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
            BackColor = Themes.A.StripBg;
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
                BackColor = _theme.StripBg;
                _controls.Theme = _theme;
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var pen = new Pen(_theme.Hairline))
            {
                e.Graphics.DrawLine(pen, 0, Height - 1, Width, Height - 1);
            }
        }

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
                            using (var fb = new SolidBrush(_theme.StripBg))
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
                if (Kind == PanelRowKind.Account) return 40;
                if (Kind == PanelRowKind.Theme) return 38;
                if (Kind == PanelRowKind.Action) return 34;
                if (Kind == PanelRowKind.Footer) return 30;
                return 9; // separator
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

        private readonly Font _font = new Font("Microsoft YaHei UI", 10F);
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

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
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
        // The list is stored in %LOCALAPPDATA%\Muse\accounts.json.

        private sealed class AccountEntry
        {
            public string name { get; set; }
            public string folder { get; set; }
        }

        private sealed class AccountsConfig
        {
            public List<AccountEntry> accounts { get; set; } = new List<AccountEntry>();
            public int lastUsed { get; set; }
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
                return "1.1.0";
            }
        }

        private AccountsConfig _config;
        private int _currentIndex = -1;
        private bool _switching;
        private ContextMenuStrip _accountMenu;

        private readonly Panel _topBar;
        private readonly Button _accountButton;
        private readonly Panel _webHost;
        private WebView2 _webView;

        public MainForm()
        {
            Text = "Muse";
            Width = 1200;
            Height = 800;
            StartPosition = FormStartPosition.CenterScreen;

            string iconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "muse.ico");
            if (File.Exists(iconPath))
            {
                Icon = new Icon(iconPath);
            }

            _topBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = 30,
                BackColor = Color.FromArgb(247, 247, 247)
            };

            _accountButton = new Button
            {
                AutoSize = true,
                Location = new Point(4, 3),
                Padding = new Padding(8, 2, 8, 2),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Microsoft YaHei UI", 9F),
                TextAlign = ContentAlignment.MiddleLeft,
                Cursor = Cursors.Hand,
                Text = "账号：…"
            };
            _accountButton.FlatAppearance.BorderColor = Color.FromArgb(210, 210, 210);
            _accountButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(235, 235, 235);
            _accountButton.Click += AccountButton_Click;
            _topBar.Controls.Add(_accountButton);

            var versionLabel = new Label
            {
                AutoSize = true,
                Dock = DockStyle.Right,
                Font = new Font("Microsoft YaHei UI", 8F),
                ForeColor = Color.FromArgb(150, 150, 150),
                TextAlign = ContentAlignment.MiddleRight,
                Padding = new Padding(0, 0, 8, 0),
                Text = "v" + VersionText
            };
            _topBar.Controls.Add(versionLabel);

            _webHost = new Panel { Dock = DockStyle.Fill };

            Controls.Add(_webHost);
            Controls.Add(_topBar);

            Shown += async (sender, args) =>
            {
                try
                {
                    LoadConfig();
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

        // ---------------- account menu ----------------

        private void UpdateAccountButton()
        {
            string name = "…";
            if (_config != null && _currentIndex >= 0 && _currentIndex < _config.accounts.Count)
            {
                name = _config.accounts[_currentIndex].name;
            }
            _accountButton.Text = "账号：" + name + " ▾";
        }

        private void AccountButton_Click(object sender, EventArgs e)
        {
            if (_switching || _config == null) return;

            // Dispose the previous menu only now, when a new one is about to
            // open: disposing a ContextMenuStrip in its own Closed handler
            // crashes the app (ObjectDisposedException in the modal menu
            // filter on the next mouse message).
            if (_accountMenu != null)
            {
                _accountMenu.Dispose();
                _accountMenu = null;
            }

            var menu = new ContextMenuStrip();
            _accountMenu = menu;
            menu.Font = new Font("Microsoft YaHei UI", 9F);

            for (int i = 0; i < _config.accounts.Count; i++)
            {
                int idx = i;
                var item = new ToolStripMenuItem(_config.accounts[i].name)
                {
                    Checked = (i == _currentIndex)
                };
                item.Click += async (s, ev) => { await SwitchToAsync(idx); };
                menu.Items.Add(item);
            }

            menu.Items.Add(new ToolStripSeparator());

            var addItem = new ToolStripMenuItem("添加账号…");
            addItem.Click += async (s, ev) => { await AddAccountAsync(); };
            menu.Items.Add(addItem);

            var renameItem = new ToolStripMenuItem("重命名当前账号…");
            renameItem.Click += (s, ev) => RenameCurrent();
            menu.Items.Add(renameItem);

            var deleteItem = new ToolStripMenuItem("删除当前账号…");
            deleteItem.Enabled = _config.accounts.Count > 1;
            deleteItem.Click += async (s, ev) => { await DeleteCurrentAsync(); };
            menu.Items.Add(deleteItem);

            menu.Items.Add(new ToolStripSeparator());
            var versionItem = new ToolStripMenuItem("Muse 客户端 v" + VersionText + "（自制）")
            {
                Enabled = false
            };
            menu.Items.Add(versionItem);

            menu.Show(_accountButton, new Point(0, _accountButton.Height));
        }

        // ---------------- switching ----------------

        private async Task SwitchToAsync(int index)
        {
            if (_config == null) return;
            if (index < 0 || index >= _config.accounts.Count) return;
            if (_switching) return;
            if (index == _currentIndex && _webView != null) return;

            _switching = true;
            _accountButton.Enabled = false;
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
                _accountButton.Enabled = true;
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
}

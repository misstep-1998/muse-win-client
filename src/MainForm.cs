using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MuseClient
{
    public class MainForm : Form
    {
        private readonly WebView2 _webView;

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

            _webView = new WebView2 { Dock = DockStyle.Fill };
            Controls.Add(_webView);

            Shown += async (sender, args) =>
            {
                string userData = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Muse", "WebView2");
                Directory.CreateDirectory(userData);

                CoreWebView2Environment env =
                    await CoreWebView2Environment.CreateAsync(null, userData, null);
                await _webView.EnsureCoreWebView2Async(env);
                _webView.Source = new Uri("https://muse.ai");
            };
        }
    }
}

using System;
using System.Threading;
using System.Windows.Forms;

namespace MuseClient
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            bool createdNew;
            using (var mutex = new Mutex(true, "MuseClientSingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    // Already running: exit quietly, the existing window is the client.
                    return;
                }

                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                var form = new MainForm();

                // Built-in desktop-control agent (ported from muse-agent.ps1):
                // starts with the client, listens on 127.0.0.1:8765 only.
                var agent = new AgentServer(form);
                agent.Start();

                Application.Run(form);

                agent.Stop();
            }
        }
    }
}

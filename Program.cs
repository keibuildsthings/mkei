using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace MKei
{
    internal static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--selfcheck")
            {
                SourcePipeline.SelfCheck(); // Trace.Assert fails loudly if the mapping or EQ bypass breaks
                MicEffects.SelfCheck();     // mic chain passthrough, volume, RNNoise loads + framing, echo
                Theme.SelfCheck();          // built-in themes parse, embedded art loads, partial themes cascade
                System.Diagnostics.Trace.Assert(MainForm.IsNewerRelease("v4.0.2", new Version(4, 0, 1, 0)) &&
                    !MainForm.IsNewerRelease("v4.0.1", new Version(4, 0, 1, 0)) &&
                    !MainForm.IsNewerRelease("v3.9.9", new Version(4, 0, 1, 0)) &&
                    !MainForm.IsNewerRelease("nightly", new Version(4, 0, 1, 0)), "update version compare");
                return 0;
            }

            // Restarted by a theme change: wait for the old copy to finish exiting first.
            int after = Array.IndexOf(args, "--after");
            if (after >= 0 && after + 1 < args.Length && int.TryParse(args[after + 1], out int oldPid))
            {
                try { System.Diagnostics.Process.GetProcessById(oldPid).WaitForExit(15000); }
                catch { } // already gone
            }

            using var mutex = new System.Threading.Mutex(true, @"Local\MKei.SingleInstance", out bool isFirstInstance);
            if (!isFirstInstance)
            {
                ActivateRunningInstance();
                return 0;
            }

            ApplicationConfiguration.Initialize();
            if (Theme.LoadSaved() is string themeError)
                MessageBox.Show(themeError, "Theme");
            try
            {
                Application.Run(new MainForm(startInTray: args.Contains("--tray")));
            }
            finally
            {
                mutex.ReleaseMutex();
            }
            return 0;
        }

        private static void ActivateRunningInstance()
        {
            IntPtr mainWindow = IntPtr.Zero;
            EnumWindows((window, _) =>
            {
                var title = new StringBuilder(256);
                GetWindowText(window, title, title.Capacity);
                if (title.ToString() != "MKei") return true;
                mainWindow = window;
                return false;
            }, IntPtr.Zero);

            if (mainWindow == IntPtr.Zero)
                return;

            ShowWindow(mainWindow, 9); // SW_RESTORE
            SetForegroundWindow(mainWindow);
        }

        private delegate bool EnumWindowsProc(IntPtr window, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr window, StringBuilder text, int maxCount);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr window, int command);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);
    }
}

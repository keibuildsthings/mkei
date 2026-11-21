using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MKei
{
    /// <summary>
    /// MKei's per-user settings under HKCU\Software\MKei. Failures are swallowed: losing a saved setting
    /// isn't worth an error dialog, and a setting that can't be read just keeps its default.
    /// </summary>
    internal static class Reg
    {
        public const string Root = @"Software\MKei";

        public static void Set(string subkey, params (string Name, object Value)[] values)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(subkey);
                foreach (var (name, value) in values)
                {
                    if (value == null) continue; // nothing to store (e.g. a plugin without controller state)
                    key.SetValue(name, value, value switch
                    {
                        int => Microsoft.Win32.RegistryValueKind.DWord,
                        byte[] => Microsoft.Win32.RegistryValueKind.Binary,
                        _ => Microsoft.Win32.RegistryValueKind.String,
                    });
                }
            }
            catch { }
        }

        public static void DeleteTree(string subkey)
        {
            try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(subkey, throwOnMissingSubKey: false); }
            catch { }
        }

        public static object? Get(string subkey, string name)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(subkey);
                return key?.GetValue(name);
            }
            catch { return null; }
        }

        public static int Int(string subkey, string name, int fallback)
        {
            try { return Convert.ToInt32(Get(subkey, name) ?? fallback); }
            catch { return fallback; }
        }
    }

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
                Vst3Plugin.SelfCheck();     // VST3 struct layouts and interface IDs match the SDK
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
            IntPtr mainWindow = FindWindow(null, "MKei");
            if (mainWindow == IntPtr.Zero)
                return;

            ShowWindow(mainWindow, 9); // SW_RESTORE
            SetForegroundWindow(mainWindow);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string? className, string windowName);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr window, int command);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);
    }
}

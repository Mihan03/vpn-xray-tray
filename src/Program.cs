using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace BssTray
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr context);

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length != 0 && args[0] == "--uninstall-cleanup")
            {
                RunUninstallCleanup();
                return 0;
            }
            if (args.Length != 0 && args[0] == "--stop-core")
            {
                StopOwnCore();
                return 0;
            }
            if (args.Length != 0 && (args[0] == "--self-test" || args[0] == "--diagnose" || args[0] == "--render"))
            {
                // Окна создаются только в --self-test и --render; --diagnose их не открывает.
                EnableDpiAwareness();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                return Diagnostics.Run(args);
            }

            using (var mutex = new Mutex(false, @"Local\BssV2rayTray.App"))
            using (var activate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\BssV2rayTray.Activate"))
            {
                bool acquired = false;
                try
                {
                    try { acquired = mutex.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
                    if (!acquired)
                    {
                        activate.Set();
                        return 0;
                    }
                    EnableDpiAwareness();
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    var store = new SettingsStore(SettingsStore.DefaultRoot);
                    // Непредвиденная ошибка: в окне короткий понятный текст, подробности только в журнале.
                    Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                    Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
                    {
                        store.Log.Error("Необработанная ошибка", e.Exception);
                        MessageBox.Show("Произошла непредвиденная ошибка. Подробности записаны в журнал: в меню значка в трее выберите «Открыть журнал».",
                            "VPN и Xray", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    };
                    AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
                    {
                        store.Log.Error("Аварийное завершение", e.ExceptionObject as Exception);
                    };
                    using (var window = new TrayWindow(store, Array.IndexOf(args, "--hidden") >= 0))
                    {
                        window.CreateControl();
                        var listener = ThreadPool.RegisterWaitForSingleObject(activate, delegate
                        {
                            if (window.IsDisposed) return;
                            try { window.BeginInvoke(new MethodInvoker(window.RestoreFromSecondLaunch)); }
                            catch (InvalidOperationException) { }
                        }, null, Timeout.Infinite, false);
                        try { Application.Run(window); }
                        finally { listener.Unregister(null); }
                    }
                    return 0;
                }
                catch (AppNotice ex)
                {
                    new SettingsStore(SettingsStore.DefaultRoot).Log.Write("Запуск не удался: " + ex.Message);
                    MessageBox.Show(ex.Message, "VPN и Xray", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
                finally
                {
                    if (acquired) mutex.ReleaseMutex();
                }
            }
        }

        // Безопасная очистка при удалении через деинсталлятор: снимает наш PAC (с возвратом бэкапа), автозапуск, остатки Chrome и наш xray.exe.
        private static void RunUninstallCleanup()
        {
            try { WindowsPac.DisableOwn(); } catch { }
            try { Autostart.Set(Autostart.RunKey, Application.ExecutablePath, false); } catch { }
            try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\Google\Chrome\NativeMessagingHosts\com.bss.v2raytray", false); } catch { }
            StopOwnCore();
        }

        private static void StopOwnCore()
        {
            try
            {
                var store = new SettingsStore(SettingsStore.DefaultRoot);
                var settings = store.Load();
                var subs = new SubscriptionStore(store.Root, false);
                string xrayPath = DirectCore.ResolveXrayPath(settings);
                using (var core = new DirectCore(System.IO.Path.Combine(store.Root, "direct-core.json")))
                {
                    if (core.TryAdoptStandalone(xrayPath, settings.EffectivePort, subs, settings))
                        core.Stop();
                }
            }
            catch { }
        }

        // Основной способ — манифест (PerMonitorV2). Если Windows его не применила, пробуем включить режим вручную.
        private static void EnableDpiAwareness()
        {
            if (Native.IsPerMonitorV2() != false) return;
            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); }
            catch (EntryPointNotFoundException) { }
            catch (DllNotFoundException) { }
        }
    }
}

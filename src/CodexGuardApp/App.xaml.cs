using System;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace CodexGuard
{
    /// <summary>
    /// WPF 应用入口，负责单实例唤醒、外部退出、自检和界面截图模式。
    /// </summary>
    public partial class App : Application
    {
        private const string MutexName = @"Local\Codex429Guard.WPF.Instance";
        private const string ShowEventName = @"Local\Codex429Guard.WPF.Show";
        private const string ExitEventName = @"Local\Codex429Guard.WPF.Exit";
        private Mutex instanceMutex;
        private EventWaitHandle showEvent;
        private EventWaitHandle exitEvent;
        private RegisteredWaitHandle showRegistration;
        private RegisteredWaitHandle exitRegistration;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            if (e.Args.Any(value => string.Equals(value, "--self-test", StringComparison.OrdinalIgnoreCase)))
            {
                Shutdown(RunSelfTest());
                return;
            }
            if (e.Args.Any(value => string.Equals(value, "--exit", StringComparison.OrdinalIgnoreCase)))
            {
                Shutdown(SignalExisting(ExitEventName) ? 0 : 1);
                return;
            }

            string screenshotPath = GetArgumentValue(e.Args, "--screenshot");
            if (!string.IsNullOrEmpty(screenshotPath))
            {
                RunScreenshot(screenshotPath);
                return;
            }

            bool createdNew;
            instanceMutex = new Mutex(true, MutexName, out createdNew);
            if (!createdNew)
            {
                SignalExisting(ShowEventName);
                Shutdown(0);
                return;
            }

            showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);
            MainWindow window = new MainWindow(false);
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            showRegistration = ThreadPool.RegisterWaitForSingleObject(
                showEvent,
                delegate { window.SafeRestoreWindow(); },
                null,
                Timeout.Infinite,
                false);
            exitRegistration = ThreadPool.RegisterWaitForSingleObject(
                exitEvent,
                delegate { window.SafeExitApplication(); },
                null,
                Timeout.Infinite,
                false);
            window.Show();
        }

        private void RunScreenshot(string path)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            MainWindow window = new MainWindow(true);
            MainWindow = window;
            window.ContentRendered += async delegate
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                try
                {
                    Matrix transform = PresentationSource.FromVisual(window).CompositionTarget.TransformToDevice;
                    int width = Math.Max(1, (int)Math.Round(window.ActualWidth * transform.M11));
                    int height = Math.Max(1, (int)Math.Round(window.ActualHeight * transform.M22));
                    RenderTargetBitmap bitmap = new RenderTargetBitmap(width, height, 96 * transform.M11, 96 * transform.M22, PixelFormats.Pbgra32);
                    bitmap.Render(window);
                    PngBitmapEncoder encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    string fullPath = Path.GetFullPath(path);
                    string directory = Path.GetDirectoryName(fullPath);
                    if (!string.IsNullOrEmpty(directory))
                        Directory.CreateDirectory(directory);
                    using (FileStream stream = File.Create(fullPath))
                        encoder.Save(stream);
                    window.ExitPreview();
                    Shutdown(0);
                }
                catch (Exception)
                {
                    window.ExitPreview();
                    Shutdown(1);
                }
            };
            window.Show();
        }

        private static int RunSelfTest()
        {
            string resultPath = Path.Combine(Path.GetTempPath(), "Codex429Guard-selftest.txt");
            try
            {
                File.WriteAllText(resultPath, SelfTest.Run(), new System.Text.UTF8Encoding(false));
                return 0;
            }
            catch (Exception exception)
            {
                File.WriteAllText(resultPath, exception.ToString(), new System.Text.UTF8Encoding(false));
                return 1;
            }
        }

        private static bool SignalExisting(string eventName)
        {
            try
            {
                using (EventWaitHandle handle = EventWaitHandle.OpenExisting(eventName))
                    return handle.Set();
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                return false;
            }
        }

        private static string GetArgumentValue(string[] args, string name)
        {
            for (int index = 0; index < args.Length - 1; index++)
            {
                if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase))
                    return args[index + 1];
            }
            return string.Empty;
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (showRegistration != null)
                showRegistration.Unregister(null);
            if (exitRegistration != null)
                exitRegistration.Unregister(null);
            if (showEvent != null)
                showEvent.Dispose();
            if (exitEvent != null)
                exitEvent.Dispose();
            if (instanceMutex != null)
            {
                try { instanceMutex.ReleaseMutex(); }
                catch (ApplicationException) { }
                instanceMutex.Dispose();
            }
            base.OnExit(e);
        }
    }
}

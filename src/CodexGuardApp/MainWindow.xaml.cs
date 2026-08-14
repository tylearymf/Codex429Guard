using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace CodexGuard
{
    internal sealed class UiLogEntry
    {
        public string Time { get; set; }
        public string Message { get; set; }
        public Brush Foreground { get; set; }
    }

    internal enum ChannelDisplayState
    {
        Untested,
        Probing,
        Available,
        Unavailable,
        Failed
    }

    /// <summary>
    /// WPF 主窗口，负责美化配置界面、实时状态、系统托盘和守护引擎生命周期。
    /// </summary>
    public partial class MainWindow : Window
    {
        private static readonly Brush MutedBrush = new SolidColorBrush(Color.FromRgb(100, 116, 139));
        private static readonly Brush SuccessBrush = new SolidColorBrush(Color.FromRgb(134, 239, 172));
        private static readonly Brush WarningBrush = new SolidColorBrush(Color.FromRgb(253, 186, 116));
        private static readonly Brush ErrorBrush = new SolidColorBrush(Color.FromRgb(252, 165, 165));
        private readonly bool previewMode;
        private readonly string configPath;
        private readonly GuardEngine engine;
        private readonly ObservableCollection<UiLogEntry> logItems;
        private GuardConfig currentConfig;
        private Forms.NotifyIcon trayIcon;
        private Drawing.Icon trayApplicationIcon;
        private Forms.ToolStripMenuItem trayShowItem;
        private Forms.ToolStripMenuItem trayStartItem;
        private Forms.ToolStripMenuItem trayStopItem;
        private Forms.ToolStripMenuItem trayExitItem;
        private GuardStatusEventArgs lastStatus;
        private ChannelDisplayState channelState;
        private int channelFound;
        private int channelTotal;
        private bool allowExit;
        private bool shutdownStarted;
        private bool trayHintShown;

        public MainWindow(bool preview)
        {
            previewMode = preview;
            configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "guard.config.json");
            engine = new GuardEngine();
            logItems = new ObservableCollection<UiLogEntry>();
            currentConfig = LoadConfigSafely();
            InitializeComponent();
            LogList.ItemsSource = logItems;
            LoadConfigIntoControls();
            InitializeTray();
            ApplyLanguage();

            engine.LogReceived += EngineOnLogReceived;
            engine.StatusChanged += EngineOnStatusChanged;
            ContentRendered += MainWindowContentRendered;
        }

        private GuardConfig LoadConfigSafely()
        {
            try
            {
                return ConfigStore.Load(configPath);
            }
            catch (Exception)
            {
                return new GuardConfig();
            }
        }

        private void LoadConfigIntoControls()
        {
            Detect429CheckBox.IsChecked = currentConfig.Detect429;
            DetectCapacityCheckBox.IsChecked = currentConfig.DetectCapacity;
            ResumeGoalCheckBox.IsChecked = currentConfig.ResumeGoalOnTrigger;
            ReplyTextBox.Text = currentConfig.ReplyText ?? "继续";
            IntervalTextBox.Text = currentConfig.RetryIntervalSeconds.ToString();
            MaxAttemptsTextBox.Text = currentConfig.MaxAttempts.ToString();
            CodexHomeTextBox.Text = currentConfig.CodexHome;
            SessionIdTextBox.Text = currentConfig.SessionId;
            MinimizeToTrayCheckBox.IsChecked = currentConfig.MinimizeToTray;
            AutoStartCheckBox.IsChecked = currentConfig.StartMonitoringOnLaunch;
            UpdateReplyCount();
        }

        private string T(string chinese, string english)
        {
            return LanguageText.Pick(currentConfig.UiLanguage, chinese, english);
        }

        private void ApplyLanguage()
        {
            currentConfig.UiLanguage = LanguageText.Normalize(currentConfig.UiLanguage);
            bool english = LanguageText.IsEnglish(currentConfig.UiLanguage);

            Title = T("Codex会话守护", "Codex Session Guard");
            TitleText.Text = Title;
            SubtitleText.Text = T(
                ".NET Framework 4.8 · WPF · 在 App 原任务内自动补发",
                ".NET Framework 4.8 · WPF · Continue the original App task");
            LanguageButton.Content = english ? "中" : "EN";
            LanguageButton.ToolTip = english ? "切换到中文" : "Switch to English";

            DetectionTitleText.Text = T("识别规则", "Detection rules");
            DetectionHintText.Text = T("只读取结构化任务完成错误", "Structured task-completion errors only");
            Detect429CheckBox.Content = T("识别 HTTP 429 / Too Many Requests", "Detect HTTP 429 / Too Many Requests");
            DetectCapacityCheckBox.Content = T(
                "识别模型容量不足（capacity / server_overloaded）",
                "Detect capacity / server_overloaded errors");
            ResumeGoalCheckBox.Content = T(
                "命中时自动恢复任务 Goal（paused / blocked）",
                "Resume paused / blocked Goal on match");

            RetryTitleText.Text = T("重试策略", "Retry policy");
            RetryHintText.Text = T("固定间隔，按任务独立计数", "Fixed interval and per-task counters");
            IntervalLabelText.Text = T("间隔（秒，最小 5）", "Interval (seconds, min 5)");
            MaxAttemptsLabelText.Text = T("最多次数（-1 = 无限）", "Max attempts (-1 = ∞)");

            ScopeTitleText.Text = T("监控范围与驻留", "Scope and tray");
            ScopeHintText.Text = T("任务 ID 留空表示监控全部任务", "Leave task ID empty to monitor all");
            CodexHomeLabelText.Text = T("Codex 数据目录", "Codex data directory");
            BrowseButton.Content = T("浏览", "Browse");
            SessionIdLabelText.Text = T("指定任务 ID（可选）", "Task ID (optional)");
            MinimizeToTrayCheckBox.Content = T(
                "最小化或关闭窗口时驻留系统托盘",
                "Keep running in the tray when hidden");
            AutoStartCheckBox.Content = T(
                "程序启动后自动开始监控",
                "Start monitoring on launch");

            ReplyTitleText.Text = T("识别后的自动回复", "Automatic reply after detection");
            ReplyHintText.Text = T(
                "Goal 恢复按左侧开关执行，再补发下方内容",
                "Restore Goal first when enabled, then send the text below");
            RuntimeTitleText.Text = T("运行状态", "Runtime status");
            RuntimeHintText.Text = T("实时日志不记录任务正文", "Live logs do not record task content");
            ProbeButton.Content = T("测试 App 通道", "Test App channel");
            PendingLabelText.Text = T("待回复", "Pending");
            NextRetryLabelText.Text = T("下次执行", "Next run");
            LastEventLabelText.Text = T("最近事件", "Last event");

            FooterHintText.Text = T(
                "关闭窗口后可在右下角系统托盘继续运行",
                "Closing the window keeps the guard in the system tray");
            SaveButton.Content = T("保存并应用", "Save & apply");
            HideToTrayButton.Content = T("最小化到托盘", "Minimize to tray");

            if (trayShowItem != null)
                trayShowItem.Text = T("打开主窗口", "Open main window");
            if (trayStartItem != null)
                trayStartItem.Text = T("开始监控", "Start monitoring");
            if (trayStopItem != null)
                trayStopItem.Text = T("停止监控", "Stop monitoring");
            if (trayExitItem != null)
                trayExitItem.Text = T("退出程序", "Exit");

            UpdateReplyCount();
            UpdateChannelStatus();
            if (lastStatus != null)
                ApplyStatus(lastStatus);
            else
            {
                StatusText.Text = T("●  已停止", "●  Stopped");
                StartStopButton.Content = T("开始监控", "Start monitoring");
                LastEventValueText.Text = T("等待事件", "Waiting");
                if (trayIcon != null)
                    trayIcon.Text = T("Codex会话守护 - 已停止", "Codex Session Guard - Stopped");
            }
        }

        private void UpdateChannelStatus()
        {
            if (ChannelStatusText == null)
                return;
            switch (channelState)
            {
                case ChannelDisplayState.Probing:
                    ChannelStatusText.Text = T("App 通道：正在探测…", "App channel: probing…");
                    break;
                case ChannelDisplayState.Available:
                    ChannelStatusText.Text = T(
                        "App 通道：可用（" + channelFound + "/" + channelTotal + " 个实例）",
                        "App channel: available (" + channelFound + "/" + channelTotal + " instances)");
                    break;
                case ChannelDisplayState.Unavailable:
                    ChannelStatusText.Text = T(
                        "App 通道：未找到，请确认 Codex App 正在运行",
                        "App channel: not found; make sure Codex App is running");
                    break;
                case ChannelDisplayState.Failed:
                    ChannelStatusText.Text = T("App 通道：探测失败", "App channel: probe failed");
                    break;
                default:
                    ChannelStatusText.Text = T("App 通道：尚未测试", "App channel: not tested");
                    break;
            }
        }

        private void Language_Click(object sender, RoutedEventArgs e)
        {
            string next = LanguageText.IsEnglish(currentConfig.UiLanguage)
                ? LanguageText.Chinese
                : LanguageText.English;
            currentConfig.UiLanguage = next;
            engine.SetUiLanguage(next);

            Exception saveError = null;
            try
            {
                GuardConfig persisted = ConfigStore.Load(configPath);
                persisted.UiLanguage = next;
                ConfigStore.Save(configPath, persisted);
            }
            catch (Exception exception)
            {
                saveError = exception;
            }

            logItems.Clear();
            ApplyLanguage();
            AppendLog(DateTime.Now, GuardLogLevel.Success,
                T("界面语言已切换为中文。", "Interface language switched to English."));
            if (saveError != null)
            {
                AppendLog(DateTime.Now, GuardLogLevel.Warning,
                    T("语言偏好保存失败：", "Failed to save the language preference: ") + saveError.Message);
            }
        }

        private void InitializeTray()
        {
            if (previewMode)
                return;

            trayStartItem = new Forms.ToolStripMenuItem(T("开始监控", "Start monitoring"));
            trayStopItem = new Forms.ToolStripMenuItem(T("停止监控", "Stop monitoring"));
            trayShowItem = new Forms.ToolStripMenuItem(T("打开主窗口", "Open main window"));
            trayExitItem = new Forms.ToolStripMenuItem(T("退出程序", "Exit"));
            trayShowItem.Font = new Drawing.Font(trayShowItem.Font, Drawing.FontStyle.Bold);
            trayShowItem.Click += delegate { Dispatcher.BeginInvoke(new Action(RestoreWindow)); };
            trayStartItem.Click += delegate { Dispatcher.BeginInvoke(new Action(async () => await StartMonitoringAsync())); };
            trayStopItem.Click += delegate { Dispatcher.BeginInvoke(new Action(async () => await engine.StopAsync())); };
            trayExitItem.Click += delegate { Dispatcher.BeginInvoke(new Action(ExitApplicationAsync)); };

            Forms.ContextMenuStrip menu = new Forms.ContextMenuStrip();
            menu.Items.Add(trayShowItem);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(trayStartItem);
            menu.Items.Add(trayStopItem);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(trayExitItem);

            try
            {
                using (Drawing.Icon extracted = Drawing.Icon.ExtractAssociatedIcon(Process.GetCurrentProcess().MainModule.FileName))
                {
                    if (extracted != null)
                        trayApplicationIcon = (Drawing.Icon)extracted.Clone();
                }
            }
            catch (Exception)
            {
                trayApplicationIcon = null;
            }
            if (trayApplicationIcon == null)
                trayApplicationIcon = (Drawing.Icon)Drawing.SystemIcons.Shield.Clone();

            trayIcon = new Forms.NotifyIcon
            {
                Icon = trayApplicationIcon,
                Text = T("Codex会话守护 - 已停止", "Codex Session Guard - Stopped"),
                Visible = true,
                ContextMenuStrip = menu
            };
            trayIcon.DoubleClick += delegate { Dispatcher.BeginInvoke(new Action(RestoreWindow)); };
            UpdateTrayMenu(false);
        }

        private async void MainWindowContentRendered(object sender, EventArgs e)
        {
            AppendLog(DateTime.Now, GuardLogLevel.Info,
                T("配置已加载。可分别启用 429 与 capacity 识别。",
                  "Configuration loaded. 429 and capacity detection can be enabled independently."));
            if (previewMode)
                return;
            if (currentConfig.StartMonitoringOnLaunch)
                await StartMonitoringAsync();
            if (currentConfig.StartMinimized)
            {
                DispatcherOperation ignored = Dispatcher.BeginInvoke(new Action(HideToTray), DispatcherPriority.ApplicationIdle);
            }
        }

        private async Task StartMonitoringAsync()
        {
            GuardConfig value;
            string error;
            if (!TryReadConfig(true, out value, out error))
            {
                ShowValidationError(error);
                return;
            }
            try
            {
                ConfigStore.Save(configPath, value);
                currentConfig = value;
                engine.Start(value);
            }
            catch (Exception exception)
            {
                ShowValidationError(T("无法启动监控：", "Unable to start monitoring: ") + exception.Message);
            }
            await Task.Yield();
        }

        private bool TryReadConfig(bool requireExistingDirectory, out GuardConfig value, out string error)
        {
            value = currentConfig.Clone();
            value.CodexHome = CodexHomeTextBox.Text.Trim();
            value.SessionId = SessionIdTextBox.Text.Trim();
            value.Detect429 = Detect429CheckBox.IsChecked == true;
            value.DetectCapacity = DetectCapacityCheckBox.IsChecked == true;
            value.ResumeGoalOnTrigger = ResumeGoalCheckBox.IsChecked == true;
            value.ReplyText = ReplyTextBox.Text.Trim();
            value.MinimizeToTray = MinimizeToTrayCheckBox.IsChecked == true;
            value.StartMonitoringOnLaunch = AutoStartCheckBox.IsChecked == true;

            int interval;
            if (!int.TryParse(IntervalTextBox.Text.Trim(), out interval))
            {
                error = T("重试间隔必须填写整数，最小为 5 秒。",
                          "The retry interval must be an integer of at least 5 seconds.");
                return false;
            }
            value.RetryIntervalSeconds = interval;

            int maximum;
            if (!int.TryParse(MaxAttemptsTextBox.Text.Trim(), out maximum))
            {
                error = T("最多次数只能填写 -1（无限）或 1 到 999。",
                          "Maximum attempts must be -1 (unlimited) or between 1 and 999.");
                return false;
            }
            value.MaxAttempts = maximum;
            error = value.Validate(requireExistingDirectory);
            return string.IsNullOrEmpty(error);
        }

        private async void StartStop_Click(object sender, RoutedEventArgs e)
        {
            if (engine.IsRunning)
                await engine.StopAsync();
            else
                await StartMonitoringAsync();
        }

        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            GuardConfig value;
            string error;
            if (!TryReadConfig(true, out value, out error))
            {
                ShowValidationError(error);
                return;
            }

            bool restart = engine.IsRunning;
            SaveButton.IsEnabled = false;
            try
            {
                if (restart)
                    await engine.StopAsync();
                ConfigStore.Save(configPath, value);
                currentConfig = value;
                AppendLog(DateTime.Now, GuardLogLevel.Success,
                    T("配置已保存并应用。", "Configuration saved and applied."));
                if (restart)
                    engine.Start(value);
            }
            catch (Exception exception)
            {
                ShowValidationError(T("保存配置失败：", "Failed to save configuration: ") + exception.Message);
            }
            finally
            {
                SaveButton.IsEnabled = true;
            }
        }

        private void Browse_Click(object sender, RoutedEventArgs e)
        {
            using (Forms.FolderBrowserDialog dialog = new Forms.FolderBrowserDialog())
            {
                dialog.Description = T(
                    "选择 Codex 数据目录（目录下应包含 sessions 文件夹）",
                    "Select the Codex data directory (it should contain a sessions folder)");
                string expanded = Environment.ExpandEnvironmentVariables(CodexHomeTextBox.Text.Trim());
                if (Directory.Exists(expanded))
                    dialog.SelectedPath = expanded;
                if (dialog.ShowDialog() == Forms.DialogResult.OK)
                    CodexHomeTextBox.Text = dialog.SelectedPath;
            }
        }

        private async void Probe_Click(object sender, RoutedEventArgs e)
        {
            ProbeButton.IsEnabled = false;
            channelState = ChannelDisplayState.Probing;
            UpdateChannelStatus();
            ChannelStatusText.Foreground = MutedBrush;
            try
            {
                List<AppProbe> probes = await engine.ProbeAsync();
                int found = probes.Count(item => item.PipeFound);
                channelFound = found;
                channelTotal = probes.Count;
                if (found > 0)
                {
                    channelState = ChannelDisplayState.Available;
                    UpdateChannelStatus();
                    ChannelStatusText.Foreground = new SolidColorBrush(Color.FromRgb(22, 163, 74));
                    AppendLog(DateTime.Now, GuardLogLevel.Success,
                        T("App 通道探测通过，可用实例 " + found + " 个。",
                          "App channel probe passed; " + found + " instance(s) available."));
                }
                else
                {
                    channelState = ChannelDisplayState.Unavailable;
                    UpdateChannelStatus();
                    ChannelStatusText.Foreground = new SolidColorBrush(Color.FromRgb(217, 119, 6));
                    AppendLog(DateTime.Now, GuardLogLevel.Warning,
                        T("未找到可用 App 通道。", "No available App channel was found."));
                }
            }
            catch (Exception exception)
            {
                channelState = ChannelDisplayState.Failed;
                UpdateChannelStatus();
                ChannelStatusText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
                AppendLog(DateTime.Now, GuardLogLevel.Error,
                    T("App 通道探测失败：", "App channel probe failed: ") + exception.Message);
            }
            finally
            {
                ProbeButton.IsEnabled = true;
            }
        }

        private void EngineOnLogReceived(object sender, GuardLogEventArgs e)
        {
            if (Dispatcher.HasShutdownStarted)
                return;
            Dispatcher.BeginInvoke(new Action(() => AppendLog(e.Timestamp, e.Level, e.Message)));
        }

        private void EngineOnStatusChanged(object sender, GuardStatusEventArgs e)
        {
            if (Dispatcher.HasShutdownStarted)
                return;
            Dispatcher.BeginInvoke(new Action(() => ApplyStatus(e)));
        }

        private void ApplyStatus(GuardStatusEventArgs status)
        {
            lastStatus = status;
            StatusText.Text = status.Running
                ? T("●  正在监控", "●  Monitoring")
                : T("●  已停止", "●  Stopped");
            StatusText.Foreground = status.Running
                ? new SolidColorBrush(Color.FromRgb(134, 239, 172))
                : new SolidColorBrush(Color.FromRgb(203, 213, 225));
            StatusBadge.Background = status.Running
                ? new SolidColorBrush(Color.FromRgb(20, 83, 45))
                : new SolidColorBrush(Color.FromRgb(30, 41, 59));
            PendingValueText.Text = status.PendingCount.ToString();
            NextRetryValueText.Text = status.NextRetryLocal.HasValue ? status.NextRetryLocal.Value.ToString("HH:mm:ss") : "—";
            LastEventValueText.Text = string.IsNullOrEmpty(status.LastEvent)
                ? T("等待事件", "Waiting")
                : status.LastEvent;
            StartStopButton.Content = status.Running
                ? T("停止监控", "Stop monitoring")
                : T("开始监控", "Start monitoring");
            StartStopButton.Style = (Style)FindResource(status.Running ? "SecondaryButtonStyle" : "PrimaryButtonStyle");
            UpdateTrayMenu(status.Running);
            if (trayIcon != null)
                trayIcon.Text = status.Running
                    ? T("Codex会话守护 - 正在监控", "Codex Session Guard - Monitoring")
                    : T("Codex会话守护 - 已停止", "Codex Session Guard - Stopped");
        }

        private void AppendLog(DateTime timestamp, GuardLogLevel level, string message)
        {
            Brush foreground = MutedBrush;
            if (level == GuardLogLevel.Success)
                foreground = SuccessBrush;
            else if (level == GuardLogLevel.Warning)
                foreground = WarningBrush;
            else if (level == GuardLogLevel.Error)
                foreground = ErrorBrush;
            else
                foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225));

            while (logItems.Count >= 500)
                logItems.RemoveAt(0);
            UiLogEntry item = new UiLogEntry
            {
                Time = timestamp.ToString("HH:mm:ss"),
                Message = message,
                Foreground = foreground
            };
            logItems.Add(item);
            LogList.ScrollIntoView(item);
        }

        private void ReplyTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateReplyCount();
        }

        private void UpdateReplyCount()
        {
            if (ReplyCountText != null && ReplyTextBox != null)
                ReplyCountText.Text = ReplyTextBox.Text.Length + T(" 字符", " chars");
        }

        private void UpdateTrayMenu(bool monitoring)
        {
            if (trayStartItem == null || trayStopItem == null)
                return;
            trayStartItem.Enabled = !monitoring;
            trayStopItem.Enabled = monitoring;
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            DependencyObject source = e.OriginalSource as DependencyObject;
            if (FindAncestor<Button>(source) != null)
                return;
            if (e.ClickCount == 2)
                ToggleMaximize();
            else if (e.LeftButton == MouseButtonState.Pressed)
                DragMove();
        }

        private static T FindAncestor<T>(DependencyObject source) where T : DependencyObject
        {
            while (source != null)
            {
                T match = source as T;
                if (match != null)
                    return match;
                source = VisualTreeHelper.GetParent(source);
            }
            return null;
        }

        private void Minimize_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void Maximize_Click(object sender, RoutedEventArgs e)
        {
            ToggleMaximize();
        }

        private void ToggleMaximize()
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            MaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void HideToTray_Click(object sender, RoutedEventArgs e)
        {
            HideToTray();
        }

        private void Window_StateChanged(object sender, EventArgs e)
        {
            MaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
            if (WindowState == WindowState.Minimized && MinimizeToTrayCheckBox.IsChecked == true && !previewMode)
                Dispatcher.BeginInvoke(new Action(HideToTray), DispatcherPriority.ApplicationIdle);
        }

        private void HideToTray()
        {
            if (previewMode)
                return;
            Hide();
            ShowInTaskbar = false;
            if (trayIcon != null)
            {
                trayIcon.Visible = true;
                if (!trayHintShown)
                {
                    trayHintShown = true;
                    trayIcon.BalloonTipTitle = T("Codex会话守护仍在运行", "Codex Session Guard is still running");
                    trayIcon.BalloonTipText = T(
                        "双击托盘图标可重新打开主窗口。",
                        "Double-click the tray icon to reopen the main window.");
                    trayIcon.ShowBalloonTip(2500);
                }
            }
        }

        private void RestoreWindow()
        {
            ShowInTaskbar = true;
            Show();
            WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
            Focus();
        }

        public void SafeRestoreWindow()
        {
            if (Dispatcher.HasShutdownStarted)
                return;
            Dispatcher.BeginInvoke(new Action(RestoreWindow));
        }

        public void SafeExitApplication()
        {
            if (Dispatcher.HasShutdownStarted)
                return;
            Dispatcher.BeginInvoke(new Action(ExitApplicationAsync));
        }

        private async void ExitApplicationAsync()
        {
            if (shutdownStarted)
                return;
            shutdownStarted = true;
            allowExit = true;
            if (trayIcon != null)
                trayIcon.Visible = false;
            await engine.StopAsync();
            Close();
        }

        public void ExitPreview()
        {
            allowExit = true;
            Close();
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (previewMode || allowExit)
                return;
            e.Cancel = true;
            if (MinimizeToTrayCheckBox.IsChecked == true)
                HideToTray();
            else
                ExitApplicationAsync();
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            if (trayIcon != null)
            {
                trayIcon.Visible = false;
                trayIcon.Dispose();
                trayIcon = null;
            }
            if (trayApplicationIcon != null)
            {
                trayApplicationIcon.Dispose();
                trayApplicationIcon = null;
            }
            engine.Dispose();
        }

        private void ShowValidationError(string message)
        {
            MessageBox.Show(this, message, T("配置需要调整", "Configuration needs attention"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}

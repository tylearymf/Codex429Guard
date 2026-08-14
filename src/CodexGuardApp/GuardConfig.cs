using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace CodexGuard
{
    /// <summary>
    /// 图形守护器的持久化配置。重试间隔是固定间隔，最小 5 秒；最大次数支持 -1 表示无限。
    /// </summary>
    internal sealed class GuardConfig
    {
        public GuardConfig()
        {
            UiLanguage = LanguageText.Chinese;
            CodexHome = @"%USERPROFILE%\.codex";
            SessionId = string.Empty;
            Detect429 = true;
            DetectCapacity = true;
            ResumeGoalOnTrigger = true;
            ReplyText = "继续";
            RetryIntervalSeconds = 10;
            MaxAttempts = 20;
            PollSeconds = 2;
            MinimizeToTray = true;
            StartMonitoringOnLaunch = true;
            StartMinimized = false;
            IncludeExisting = false;
        }

        public string UiLanguage { get; set; }
        public string CodexHome { get; set; }
        public string SessionId { get; set; }
        public bool Detect429 { get; set; }
        public bool DetectCapacity { get; set; }
        public bool ResumeGoalOnTrigger { get; set; }
        public string ReplyText { get; set; }
        public int RetryIntervalSeconds { get; set; }
        public int MaxAttempts { get; set; }
        public int PollSeconds { get; set; }
        public bool MinimizeToTray { get; set; }
        public bool StartMonitoringOnLaunch { get; set; }
        public bool StartMinimized { get; set; }
        public bool IncludeExisting { get; set; }

        public GuardConfig Clone()
        {
            return new GuardConfig
            {
                UiLanguage = UiLanguage,
                CodexHome = CodexHome,
                SessionId = SessionId,
                Detect429 = Detect429,
                DetectCapacity = DetectCapacity,
                ResumeGoalOnTrigger = ResumeGoalOnTrigger,
                ReplyText = ReplyText,
                RetryIntervalSeconds = RetryIntervalSeconds,
                MaxAttempts = MaxAttempts,
                PollSeconds = PollSeconds,
                MinimizeToTray = MinimizeToTray,
                StartMonitoringOnLaunch = StartMonitoringOnLaunch,
                StartMinimized = StartMinimized,
                IncludeExisting = IncludeExisting
            };
        }

        /// <summary>
        /// 展开环境变量并得到实际 Codex 数据目录。
        /// </summary>
        public string GetCodexHome()
        {
            string expanded = Environment.ExpandEnvironmentVariables(CodexHome ?? string.Empty);
            return Path.GetFullPath(expanded);
        }

        /// <summary>
        /// 得到实际会话根目录，用于启动前验证与监控。
        /// </summary>
        public string GetSessionsRoot()
        {
            return Path.Combine(GetCodexHome(), "sessions");
        }

        /// <summary>
        /// 验证所有会改变守护行为的输入，返回第一条面向用户的错误说明；空字符串表示有效。
        /// </summary>
        public string Validate(bool requireExistingDirectory)
        {
            string expandedHome;
            try
            {
                expandedHome = Environment.ExpandEnvironmentVariables(CodexHome ?? string.Empty);
                if (string.IsNullOrWhiteSpace(expandedHome))
                    return LanguageText.Pick(UiLanguage, "Codex 数据目录不能为空。", "The Codex data directory cannot be empty.");
                Path.GetFullPath(expandedHome);
            }
            catch (Exception)
            {
                return LanguageText.Pick(UiLanguage, "Codex 数据目录不是有效路径。", "The Codex data directory is not a valid path.");
            }

            if (requireExistingDirectory && !Directory.Exists(Path.Combine(Path.GetFullPath(expandedHome), "sessions")))
                return LanguageText.Pick(UiLanguage, "找不到 Codex 会话目录：", "Codex sessions directory not found: ") +
                       Path.Combine(Path.GetFullPath(expandedHome), "sessions");

            if (!string.IsNullOrWhiteSpace(SessionId))
            {
                Guid parsed;
                if (!Guid.TryParse(SessionId.Trim(), out parsed))
                    return LanguageText.Pick(UiLanguage,
                        "任务 ID 必须是 UUID，留空表示监控全部任务。",
                        "The task ID must be a UUID. Leave it empty to monitor all tasks.");
            }

            if (string.IsNullOrWhiteSpace(ReplyText))
                return LanguageText.Pick(UiLanguage, "自动回复内容不能为空。", "The automatic reply cannot be empty.");
            if (Encoding.UTF8.GetByteCount(ReplyText) > 16 * 1024)
                return LanguageText.Pick(UiLanguage,
                    "自动回复内容不能超过 16 KiB UTF-8。",
                    "The automatic reply cannot exceed 16 KiB in UTF-8.");
            if (RetryIntervalSeconds < 5 || RetryIntervalSeconds > 86400)
                return LanguageText.Pick(UiLanguage,
                    "重试间隔必须在 5 到 86400 秒之间。",
                    "The retry interval must be between 5 and 86400 seconds.");
            if (MaxAttempts != -1 && (MaxAttempts < 1 || MaxAttempts > 999))
                return LanguageText.Pick(UiLanguage,
                    "最多次数只能是 -1（无限）或 1 到 999。",
                    "Maximum attempts must be -1 (unlimited) or between 1 and 999.");
            if (PollSeconds < 1 || PollSeconds > 60)
                return LanguageText.Pick(UiLanguage,
                    "检测频率必须在 1 到 60 秒之间。",
                    "The polling interval must be between 1 and 60 seconds.");
            return string.Empty;
        }
    }

    /// <summary>
    /// 读取、兼容迁移并原子保存 guard.config.json。
    /// </summary>
    internal static class ConfigStore
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        public static GuardConfig Load(string path)
        {
            GuardConfig config = new GuardConfig();
            if (!File.Exists(path))
                return config;

            JavaScriptSerializer serializer = CreateSerializer();
            Dictionary<string, object> values = serializer.DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) as Dictionary<string, object>;
            if (values == null)
                return config;

            config.UiLanguage = LanguageText.Normalize(ReadString(values, "uiLanguage", config.UiLanguage));
            config.CodexHome = ReadString(values, "codexHome", config.CodexHome);
            config.SessionId = ReadString(values, "sessionId", config.SessionId);
            config.Detect429 = ReadBool(values, "detect429", config.Detect429);
            config.DetectCapacity = ReadBool(values, "detectCapacity", config.DetectCapacity);
            config.ResumeGoalOnTrigger = ReadBool(values, "resumeGoalOnTrigger", config.ResumeGoalOnTrigger);
            config.ReplyText = values.ContainsKey("replyText")
                ? ReadString(values, "replyText", config.ReplyText)
                : ReadString(values, "prompt", config.ReplyText);
            config.RetryIntervalSeconds = values.ContainsKey("retryIntervalSeconds")
                ? ReadInt(values, "retryIntervalSeconds", config.RetryIntervalSeconds)
                : ReadInt(values, "initialDelaySeconds", config.RetryIntervalSeconds);
            config.MaxAttempts = ReadInt(values, "maxAttempts", config.MaxAttempts);
            config.PollSeconds = ReadInt(values, "pollSeconds", config.PollSeconds);
            config.MinimizeToTray = ReadBool(values, "minimizeToTray", config.MinimizeToTray);
            config.StartMonitoringOnLaunch = ReadBool(values, "startMonitoringOnLaunch", config.StartMonitoringOnLaunch);
            config.StartMinimized = ReadBool(values, "startMinimized", config.StartMinimized);
            config.IncludeExisting = ReadBool(values, "includeExisting", config.IncludeExisting);
            return config;
        }

        public static void Save(string path, GuardConfig config)
        {
            Dictionary<string, object> value = new Dictionary<string, object>
            {
                { "uiLanguage", LanguageText.Normalize(config.UiLanguage) },
                { "codexHome", config.CodexHome },
                { "sessionId", config.SessionId },
                { "detect429", config.Detect429 },
                { "detectCapacity", config.DetectCapacity },
                { "resumeGoalOnTrigger", config.ResumeGoalOnTrigger },
                { "replyText", config.ReplyText },
                { "retryIntervalSeconds", config.RetryIntervalSeconds },
                { "maxAttempts", config.MaxAttempts },
                { "pollSeconds", config.PollSeconds },
                { "minimizeToTray", config.MinimizeToTray },
                { "startMonitoringOnLaunch", config.StartMonitoringOnLaunch },
                { "startMinimized", config.StartMinimized },
                { "includeExisting", config.IncludeExisting }
            };
            string json = CreateSerializer().Serialize(value);
            AtomicWrite(path, PrettyPrint(json));
        }

        private static JavaScriptSerializer CreateSerializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 100 };
        }

        private static string ReadString(IDictionary<string, object> values, string key, string fallback)
        {
            object value;
            return values.TryGetValue(key, out value) && value != null ? Convert.ToString(value) : fallback;
        }

        private static bool ReadBool(IDictionary<string, object> values, string key, bool fallback)
        {
            object value;
            bool parsed;
            return values.TryGetValue(key, out value) && value != null && bool.TryParse(Convert.ToString(value), out parsed)
                ? parsed
                : fallback;
        }

        private static int ReadInt(IDictionary<string, object> values, string key, int fallback)
        {
            object value;
            int parsed;
            return values.TryGetValue(key, out value) && value != null && int.TryParse(Convert.ToString(value), out parsed)
                ? parsed
                : fallback;
        }

        private static void AtomicWrite(string path, string text)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            string temporary = path + ".tmp-" + System.Diagnostics.Process.GetCurrentProcess().Id;
            File.WriteAllText(temporary, text, Utf8NoBom);
            if (File.Exists(path))
                File.Replace(temporary, path, null);
            else
                File.Move(temporary, path);
        }

        /// <summary>
        /// 对 JavaScriptSerializer 的紧凑 JSON 做轻量缩进，配置中只有字符串和标量，不改变数据内容。
        /// </summary>
        private static string PrettyPrint(string json)
        {
            StringBuilder output = new StringBuilder(json.Length + 128);
            bool inString = false;
            bool escaped = false;
            int indent = 0;
            for (int index = 0; index < json.Length; index++)
            {
                char ch = json[index];
                if (inString)
                {
                    output.Append(ch);
                    if (escaped)
                        escaped = false;
                    else if (ch == '\\')
                        escaped = true;
                    else if (ch == '"')
                        inString = false;
                    continue;
                }

                if (ch == '"')
                {
                    inString = true;
                    output.Append(ch);
                }
                else if (ch == '{' || ch == '[')
                {
                    output.Append(ch).AppendLine();
                    indent++;
                    output.Append(new string(' ', indent * 2));
                }
                else if (ch == '}' || ch == ']')
                {
                    output.AppendLine();
                    indent--;
                    output.Append(new string(' ', indent * 2)).Append(ch);
                }
                else if (ch == ',')
                {
                    output.Append(ch).AppendLine().Append(new string(' ', indent * 2));
                }
                else if (ch == ':')
                {
                    output.Append(": ");
                }
                else if (!char.IsWhiteSpace(ch))
                {
                    output.Append(ch);
                }
            }
            return output.AppendLine().ToString();
        }
    }
}

using System;

namespace CodexGuard
{
    /// <summary>
    /// 界面语言选择与双语文本辅助。配置只保存稳定的 BCP 47 语言标记。
    /// </summary>
    internal static class LanguageText
    {
        public const string Chinese = "zh-CN";
        public const string English = "en-US";

        public static string Normalize(string value)
        {
            return !string.IsNullOrWhiteSpace(value) &&
                   value.StartsWith("en", StringComparison.OrdinalIgnoreCase)
                ? English
                : Chinese;
        }

        public static bool IsEnglish(string value)
        {
            return string.Equals(Normalize(value), English, StringComparison.OrdinalIgnoreCase);
        }

        public static string Pick(string language, string chinese, string english)
        {
            return IsEnglish(language) ? english : chinese;
        }
    }
}

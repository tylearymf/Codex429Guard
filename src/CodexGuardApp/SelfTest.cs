using System;
using System.IO;

namespace CodexGuard
{
    internal static class SelfTest
    {
        /// <summary>
        /// 覆盖结构化 429、capacity、普通聊天误触发隔离，以及用户要求的配置边界。
        /// </summary>
        public static string Run()
        {
            string rateLimitLine = "{\"timestamp\":\"2026-08-14T00:00:00Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"turn_id\":\"turn-1\",\"error\":{\"message\":\"exceeded retry limit, last status: 429 Too Many Requests\",\"codex_error_info\":{\"response_too_many_failed_attempts\":{\"http_status_code\":429}}}}}";
            string capacityLine = "{\"timestamp\":\"2026-08-14T00:00:01Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"turn_id\":\"turn-2\",\"error\":{\"message\":\"Selected model is at capacity. Please try a different model.\",\"codex_error_info\":\"server_overloaded\"}}}";
            string ordinaryMessage = "{\"timestamp\":\"2026-08-14T00:00:02Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"user_message\",\"message\":\"429 and Selected model is at capacity. Please try a different model.\"}}";
            string successLine = "{\"timestamp\":\"2026-08-14T00:00:03Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"turn_id\":\"turn-3\",\"error\":null}}";

            Assert(CodexEventParser.Parse(rateLimitLine).Kind == CodexEventKind.RateLimit429, "未识别结构化 429");
            Assert(CodexEventParser.Parse(capacityLine).Kind == CodexEventKind.ModelCapacity, "未识别 capacity/server_overloaded");
            Assert(CodexEventParser.Parse(ordinaryMessage).Kind == CodexEventKind.UserMessage, "普通聊天文字发生误触发");
            Assert(CodexEventParser.Parse(successLine).Kind == CodexEventKind.Success, "成功事件分类错误");

            GuardConfig config = new GuardConfig();
            Assert(config.UiLanguage == LanguageText.Chinese, "默认界面语言应为简体中文");
            Assert(config.RetryIntervalSeconds == 10, "默认间隔应为 10 秒");
            Assert(config.MaxAttempts == 20, "默认次数应为 20 次");
            Assert(config.ResumeGoalOnTrigger, "默认应开启 Goal 自动恢复");
            Assert(config.Clone().ResumeGoalOnTrigger, "Goal 自动恢复配置未被 Clone 保留");
            config.UiLanguage = LanguageText.English;
            Assert(config.Clone().UiLanguage == LanguageText.English, "界面语言配置未被 Clone 保留");
            Assert(LanguageText.Normalize("en") == LanguageText.English, "英文语言标记未规范化");
            config.UiLanguage = LanguageText.Chinese;
            config.RetryIntervalSeconds = 4;
            Assert(config.Validate(false).IndexOf("5 到 86400", StringComparison.Ordinal) >= 0, "未拒绝 4 秒间隔");
            config.RetryIntervalSeconds = 5;
            config.MaxAttempts = -1;
            Assert(string.IsNullOrEmpty(config.Validate(false)), "-1 无限次数应有效");
            config.MaxAttempts = 0;
            Assert(config.Validate(false).IndexOf("-1", StringComparison.Ordinal) >= 0, "未拒绝 0 次");
            config.MaxAttempts = 999;
            Assert(string.IsNullOrEmpty(config.Validate(false)), "999 次应有效");
            config.MaxAttempts = 1000;
            Assert(config.Validate(false).IndexOf("999", StringComparison.Ordinal) >= 0, "未拒绝 1000 次");

            string configPath = Path.Combine(Path.GetTempPath(), "Codex429Guard-config-test-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                GuardConfig persisted = new GuardConfig { UiLanguage = LanguageText.English };
                ConfigStore.Save(configPath, persisted);
                Assert(ConfigStore.Load(configPath).UiLanguage == LanguageText.English, "界面语言偏好未持久化");
            }
            finally
            {
                if (File.Exists(configPath))
                    File.Delete(configPath);
            }

            Assert(GoalStateStore.ShouldResumeStatus("paused"), "paused Goal 应自动恢复");
            Assert(GoalStateStore.ShouldResumeStatus("blocked"), "blocked Goal 应自动恢复");
            Assert(!GoalStateStore.ShouldResumeStatus("active"), "active Goal 不应重复恢复");
            Assert(!GoalStateStore.ShouldResumeStatus("complete"), "complete Goal 不应重新启动");
            Assert(!GoalStateStore.ShouldResumeStatus("usage_limited"), "不应绕过用量限制");
            Assert(!GoalStateStore.ShouldResumeStatus("budget_limited"), "不应绕过预算限制");

            string goalRequest = AppServerBridge.BuildGoalResumeRequest(
                "guard-goal-test",
                "00000000-0000-0000-0000-000000000001");
            Assert(goalRequest.IndexOf("\"thread/goal/set\"", StringComparison.Ordinal) >= 0, "Goal 恢复方法错误");
            Assert(goalRequest.IndexOf("\"status\":\"active\"", StringComparison.Ordinal) >= 0, "Goal 未设为 active");
            Assert(goalRequest.IndexOf("\"objective\"", StringComparison.Ordinal) < 0, "恢复 Goal 不应覆盖 objective");

            return "PASS: 中英界面、429、capacity、默认 10 秒/20 次、重试边界、Goal 安全恢复与 app-server 请求全部通过。";
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("自检失败：" + message);
        }
    }
}

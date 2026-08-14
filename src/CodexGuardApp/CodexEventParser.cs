using System;
using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace CodexGuard
{
    internal enum CodexEventKind
    {
        None,
        UserMessage,
        Success,
        RateLimit429,
        ModelCapacity,
        OtherFailure
    }

    internal sealed class CodexEvent
    {
        public CodexEventKind Kind { get; set; }
        public string Timestamp { get; set; }
        public string TurnId { get; set; }
        public string ClientId { get; set; }
        public string ErrorMessage { get; set; }
    }

    /// <summary>
    /// 只解析 JSONL 中结构化的 event_msg。普通聊天即使包含 429 或 capacity 文案，
    /// 也只会分类为 UserMessage，不会被当成故障触发器。
    /// </summary>
    internal static class CodexEventParser
    {
        [ThreadStatic]
        private static JavaScriptSerializer threadSerializer;

        public static CodexEvent Parse(string line)
        {
            if (string.IsNullOrEmpty(line) || line.IndexOf("\"type\":\"event_msg\"", StringComparison.Ordinal) < 0)
                return null;
            if (line.IndexOf("\"type\":\"task_complete\"", StringComparison.Ordinal) < 0 &&
                line.IndexOf("\"type\":\"user_message\"", StringComparison.Ordinal) < 0)
                return null;

            try
            {
                Dictionary<string, object> root = Serializer.DeserializeObject(line) as Dictionary<string, object>;
                Dictionary<string, object> payload = GetDictionary(root, "payload");
                string payloadType = GetString(payload, "type");
                if (string.Equals(payloadType, "user_message", StringComparison.Ordinal))
                {
                    return new CodexEvent
                    {
                        Kind = CodexEventKind.UserMessage,
                        Timestamp = GetString(root, "timestamp"),
                        TurnId = string.Empty,
                        ClientId = GetString(payload, "client_id"),
                        ErrorMessage = string.Empty
                    };
                }

                if (!string.Equals(payloadType, "task_complete", StringComparison.Ordinal))
                    return null;

                object errorObject;
                if (payload == null || !payload.TryGetValue("error", out errorObject) || errorObject == null)
                {
                    return NewCompletion(CodexEventKind.Success, root, payload, string.Empty);
                }

                Dictionary<string, object> error = errorObject as Dictionary<string, object>;
                string errorMessage = GetString(error, "message");
                object infoObject = null;
                if (error != null)
                    error.TryGetValue("codex_error_info", out infoObject);

                bool capacity = errorMessage.IndexOf(
                                    "Selected model is at capacity. Please try a different model.",
                                    StringComparison.OrdinalIgnoreCase) >= 0 ||
                                string.Equals(Convert.ToString(infoObject), "server_overloaded", StringComparison.OrdinalIgnoreCase);
                if (capacity)
                    return NewCompletion(CodexEventKind.ModelCapacity, root, payload, errorMessage);

                bool rateLimit = Is429Info(infoObject) ||
                                 errorMessage.IndexOf("429", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 errorMessage.IndexOf("too many requests", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 errorMessage.IndexOf("exceeded retry limit", StringComparison.OrdinalIgnoreCase) >= 0;
                return NewCompletion(rateLimit ? CodexEventKind.RateLimit429 : CodexEventKind.OtherFailure, root, payload, errorMessage);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static JavaScriptSerializer Serializer
        {
            get
            {
                if (threadSerializer == null)
                    threadSerializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 100 };
                return threadSerializer;
            }
        }

        private static CodexEvent NewCompletion(
            CodexEventKind kind,
            IDictionary<string, object> root,
            IDictionary<string, object> payload,
            string errorMessage)
        {
            return new CodexEvent
            {
                Kind = kind,
                Timestamp = GetString(root, "timestamp"),
                TurnId = GetString(payload, "turn_id"),
                ClientId = string.Empty,
                ErrorMessage = errorMessage ?? string.Empty
            };
        }

        private static bool Is429Info(object infoObject)
        {
            Dictionary<string, object> info = infoObject as Dictionary<string, object>;
            Dictionary<string, object> failedAttempts = GetDictionary(info, "response_too_many_failed_attempts");
            object status;
            int parsed;
            return failedAttempts != null && failedAttempts.TryGetValue("http_status_code", out status) &&
                   status != null && int.TryParse(Convert.ToString(status), out parsed) && parsed == 429;
        }

        private static Dictionary<string, object> GetDictionary(IDictionary<string, object> source, string key)
        {
            object value;
            return source != null && source.TryGetValue(key, out value) ? value as Dictionary<string, object> : null;
        }

        private static string GetString(IDictionary<string, object> source, string key)
        {
            object value;
            return source != null && source.TryGetValue(key, out value) && value != null ? Convert.ToString(value) : string.Empty;
        }
    }
}

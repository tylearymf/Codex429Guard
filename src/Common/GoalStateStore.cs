using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace CodexGuard
{
    internal sealed class GoalStateSnapshot
    {
        public bool Available { get; set; }
        public bool Exists { get; set; }
        public string Status { get; set; }
        public string DatabasePath { get; set; }
        public string Error { get; set; }

        public bool ShouldResume
        {
            get { return Exists && GoalStateStore.ShouldResumeStatus(Status); }
        }
    }

    /// <summary>
    /// 只读查询 Codex 的 goals_1.sqlite。使用 Windows 自带的 winsqlite3.dll，
    /// 不写数据库；Goal 状态的修改仍通过官方 app-server 协议完成。
    /// </summary>
    internal static class GoalStateStore
    {
        private const int SqliteOk = 0;
        private const int SqliteRow = 100;
        private const int SqliteDone = 101;
        private const int SqliteOpenReadOnly = 0x00000001;
        private static readonly IntPtr SqliteTransient = new IntPtr(-1);

        public static GoalStateSnapshot Read(string codexHome, string threadId)
        {
            Guid parsed;
            if (!Guid.TryParse(threadId, out parsed))
            {
                return Unavailable(null, "任务 ID 不是有效 UUID。");
            }

            string databasePath;
            try
            {
                databasePath = ResolveDatabasePath(codexHome);
            }
            catch (Exception exception)
            {
                return Unavailable(null, "无法定位 Goal 数据库：" + exception.Message);
            }

            if (string.IsNullOrEmpty(databasePath) || !File.Exists(databasePath))
                return Unavailable(databasePath, "未找到 goals_1.sqlite。");

            IntPtr database = IntPtr.Zero;
            IntPtr statement = IntPtr.Zero;
            try
            {
                int result = sqlite3_open_v2(ToUtf8Z(databasePath), out database, SqliteOpenReadOnly, IntPtr.Zero);
                if (result != SqliteOk)
                    return Unavailable(databasePath, SqliteError(database, result, "打开 Goal 数据库失败"));

                sqlite3_busy_timeout(database, 1000);
                result = sqlite3_prepare_v2(
                    database,
                    ToUtf8Z("SELECT status FROM thread_goals WHERE thread_id = ?1 LIMIT 1"),
                    -1,
                    out statement,
                    IntPtr.Zero);
                if (result != SqliteOk)
                    return Unavailable(databasePath, SqliteError(database, result, "读取 Goal 状态失败"));

                byte[] idBytes = Encoding.UTF8.GetBytes(threadId.ToLowerInvariant());
                result = sqlite3_bind_text(statement, 1, idBytes, idBytes.Length, SqliteTransient);
                if (result != SqliteOk)
                    return Unavailable(databasePath, SqliteError(database, result, "绑定任务 ID 失败"));

                result = sqlite3_step(statement);
                if (result == SqliteDone)
                {
                    return new GoalStateSnapshot
                    {
                        Available = true,
                        Exists = false,
                        Status = null,
                        DatabasePath = databasePath,
                        Error = null
                    };
                }
                if (result != SqliteRow)
                    return Unavailable(databasePath, SqliteError(database, result, "查询 Goal 状态失败"));

                string status = ReadColumnText(statement, 0);
                return new GoalStateSnapshot
                {
                    Available = true,
                    Exists = !string.IsNullOrWhiteSpace(status),
                    Status = status,
                    DatabasePath = databasePath,
                    Error = null
                };
            }
            catch (DllNotFoundException exception)
            {
                return Unavailable(databasePath, "系统缺少 winsqlite3.dll：" + exception.Message);
            }
            catch (EntryPointNotFoundException exception)
            {
                return Unavailable(databasePath, "系统 SQLite 接口不兼容：" + exception.Message);
            }
            catch (Exception exception)
            {
                return Unavailable(databasePath, "读取 Goal 状态失败：" + exception.Message);
            }
            finally
            {
                if (statement != IntPtr.Zero)
                    sqlite3_finalize(statement);
                if (database != IntPtr.Zero)
                    sqlite3_close(database);
            }
        }

        internal static bool ShouldResumeStatus(string status)
        {
            return string.Equals(status, "paused", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(status, "blocked", StringComparison.OrdinalIgnoreCase);
        }

        private static string ResolveDatabasePath(string codexHome)
        {
            string expanded = Environment.ExpandEnvironmentVariables(codexHome ?? string.Empty);
            string home = Path.GetFullPath(expanded);
            string primary = Path.Combine(home, "goals_1.sqlite");
            if (File.Exists(primary))
                return primary;
            string nested = Path.Combine(home, "sqlite", "goals_1.sqlite");
            return File.Exists(nested) ? nested : primary;
        }

        private static GoalStateSnapshot Unavailable(string databasePath, string error)
        {
            return new GoalStateSnapshot
            {
                Available = false,
                Exists = false,
                Status = null,
                DatabasePath = databasePath,
                Error = error
            };
        }

        private static byte[] ToUtf8Z(string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            Array.Resize(ref bytes, bytes.Length + 1);
            return bytes;
        }

        private static string ReadColumnText(IntPtr statement, int column)
        {
            IntPtr pointer = sqlite3_column_text(statement, column);
            int length = sqlite3_column_bytes(statement, column);
            if (pointer == IntPtr.Zero || length <= 0)
                return string.Empty;
            byte[] bytes = new byte[length];
            Marshal.Copy(pointer, bytes, 0, length);
            return Encoding.UTF8.GetString(bytes);
        }

        private static string SqliteError(IntPtr database, int code, string prefix)
        {
            string detail = database == IntPtr.Zero ? string.Empty : ReadUtf8Z(sqlite3_errmsg(database));
            return prefix + "（SQLite " + code + "）" + (string.IsNullOrEmpty(detail) ? string.Empty : "：" + detail);
        }

        private static string ReadUtf8Z(IntPtr pointer)
        {
            if (pointer == IntPtr.Zero)
                return string.Empty;
            int length = 0;
            while (Marshal.ReadByte(pointer, length) != 0)
                length++;
            if (length == 0)
                return string.Empty;
            byte[] bytes = new byte[length];
            Marshal.Copy(pointer, bytes, 0, length);
            return Encoding.UTF8.GetString(bytes);
        }

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2(byte[] filename, out IntPtr database, int flags, IntPtr vfs);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_busy_timeout(IntPtr database, int milliseconds);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_prepare_v2(IntPtr database, byte[] sql, int byteCount, out IntPtr statement, IntPtr tail);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_text(IntPtr statement, int index, byte[] value, int byteCount, IntPtr destructor);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_step(IntPtr statement);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_text(IntPtr statement, int column);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_column_bytes(IntPtr statement, int column);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_errmsg(IntPtr database);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_finalize(IntPtr statement);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close(IntPtr database);
    }
}

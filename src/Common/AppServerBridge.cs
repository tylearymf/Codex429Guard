using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

namespace CodexGuard
{
    internal sealed class AppProbe
    {
        public int ParentPid { get; set; }
        public bool PipeFound { get; set; }
        public string Error { get; set; }
    }

    internal sealed class DispatchResult
    {
        public string RequestId { get; set; }
        public string GoalRequestId { get; set; }
        public int Dispatched { get; set; }
        public List<AppProbe> Apps { get; set; }
    }

    internal sealed class ProcessEntry
    {
        public uint Pid { get; set; }
        public uint ParentPid { get; set; }
        public string Name { get; set; }
    }

    /// <summary>
    /// 通过 Codex Desktop 已有的 app-server 标准输入管道，在原 App 任务中启动新一轮。
    /// 该类不模拟界面，也不创建 CLI 副本；消息仍由持有目标任务 UUID 的 App 接收。
    /// </summary>
    internal static class AppServerBridge
    {
        private const string PipePrefix = @"\Device\NamedPipe\uv\2-";
        private const uint PreferredLibuvAccess = 0x001E019F;
        private const uint FileWriteData = 0x0002;
        private static readonly Mutex SendMutex = new Mutex(false, @"Local\Codex429Guard-AppServerPipe");

        /// <summary>
        /// 探测当前用户启动的全部 Codex Desktop 实例是否存在可写 app-server 管道。
        /// </summary>
        public static List<AppProbe> Probe()
        {
            List<NativeMethods.SystemHandleEntry> entries = NativeMethods.QuerySystemHandles();
            List<AppProbe> result = new List<AppProbe>();
            foreach (int pid in DiscoverDesktopParentPids())
            {
                try
                {
                    using (SafeFileHandle pipe = NativeMethods.DuplicatePipeByName(pid, PipePrefix + pid, entries))
                    {
                        result.Add(new AppProbe
                        {
                            ParentPid = pid,
                            PipeFound = pipe != null,
                            Error = pipe == null ? "未找到 App app-server 输入管道" : null
                        });
                    }
                }
                catch (Exception exception)
                {
                    result.Add(new AppProbe
                    {
                        ParentPid = pid,
                        PipeFound = false,
                        Error = exception.Message
                    });
                }
            }
            return result;
        }

        /// <summary>
        /// 构造 turn/start JSONL 请求并分发到本机 Codex App。多个 App 同时运行时会全部收到请求，
        /// 只有真正持有 threadId 的实例会接受；调用方还应检查目标 JSONL 中的 clientMessageId。
        /// </summary>
        public static DispatchResult Send(string threadId, string clientMessageId, string message)
        {
            ValidateSendArguments(threadId, clientMessageId, message);
            string requestId = "guard-turn-" + Guid.NewGuid().ToString("N");
            return SendRaw(requestId, null, new[] { BuildTurnRequest(requestId, threadId, clientMessageId, message) });
        }

        /// <summary>
        /// 在同一管道写入中先把该任务的 Goal 设回 active，再启动“继续”轮次。
        /// 两条 JSONL 请求按顺序写入，确保新轮次属于已经恢复的 Goal。
        /// </summary>
        public static DispatchResult ResumeGoalAndSend(string threadId, string clientMessageId, string message)
        {
            ValidateSendArguments(threadId, clientMessageId, message);
            string goalRequestId = "guard-goal-" + Guid.NewGuid().ToString("N");
            string turnRequestId = "guard-turn-" + Guid.NewGuid().ToString("N");
            return SendRaw(turnRequestId, goalRequestId, new[]
            {
                BuildGoalResumeRequest(goalRequestId, threadId),
                BuildTurnRequest(turnRequestId, threadId, clientMessageId, message)
            });
        }

        internal static string BuildGoalResumeRequest(string requestId, string threadId)
        {
            return CreateSerializer().Serialize(new
            {
                id = requestId,
                method = "thread/goal/set",
                @params = new
                {
                    threadId = threadId,
                    status = "active"
                }
            });
        }

        internal static string BuildTurnRequest(string requestId, string threadId, string clientMessageId, string message)
        {
            return CreateSerializer().Serialize(new
            {
                id = requestId,
                method = "turn/start",
                @params = new
                {
                    threadId = threadId,
                    input = new[]
                    {
                        new
                        {
                            type = "text",
                            text = message,
                            text_elements = new object[0]
                        }
                    },
                    clientUserMessageId = clientMessageId
                }
            });
        }

        private static void ValidateSendArguments(string threadId, string clientMessageId, string message)
        {
            Guid parsedThreadId;
            if (!Guid.TryParse(threadId, out parsedThreadId))
                throw new ArgumentException("thread-id 必须是 UUID。", "threadId");
            if (string.IsNullOrWhiteSpace(clientMessageId) || clientMessageId.Length > 200)
                throw new ArgumentException("client-message-id 长度无效。", "clientMessageId");
            if (string.IsNullOrWhiteSpace(message) || Encoding.UTF8.GetByteCount(message) > 16 * 1024)
                throw new ArgumentException("回复内容不能为空且不能超过 16 KiB UTF-8。", "message");
        }

        public static string Serialize(object value)
        {
            return CreateSerializer().Serialize(value);
        }

        private static JavaScriptSerializer CreateSerializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 100 };
        }

        private static DispatchResult SendRaw(string requestId, string goalRequestId, IList<string> requestLines)
        {
            List<NativeMethods.SystemHandleEntry> entries = NativeMethods.QuerySystemHandles();
            List<AppProbe> results = new List<AppProbe>();
            int dispatched = 0;
            bool mutexTaken = false;
            try
            {
                try
                {
                    mutexTaken = SendMutex.WaitOne(TimeSpan.FromSeconds(5));
                }
                catch (AbandonedMutexException)
                {
                    mutexTaken = true;
                }
                if (!mutexTaken)
                    throw new TimeoutException("等待 App 消息管道互斥锁超时。");

                byte[] bytes = Encoding.UTF8.GetBytes(string.Join("\n", requestLines) + "\n");
                foreach (int pid in DiscoverDesktopParentPids())
                {
                    try
                    {
                        using (SafeFileHandle pipe = NativeMethods.DuplicatePipeByName(pid, PipePrefix + pid, entries))
                        {
                            if (pipe == null)
                            {
                                results.Add(new AppProbe { ParentPid = pid, PipeFound = false, Error = "未找到 App app-server 输入管道" });
                                continue;
                            }
                            NativeMethods.WriteAll(pipe, bytes);
                            dispatched++;
                            results.Add(new AppProbe { ParentPid = pid, PipeFound = true, Error = null });
                        }
                    }
                    catch (Exception exception)
                    {
                        results.Add(new AppProbe { ParentPid = pid, PipeFound = false, Error = exception.Message });
                    }
                }
            }
            finally
            {
                if (mutexTaken)
                    SendMutex.ReleaseMutex();
            }

            return new DispatchResult
            {
                RequestId = requestId,
                GoalRequestId = goalRequestId,
                Dispatched = dispatched,
                Apps = results
            };
        }

        private static List<int> DiscoverDesktopParentPids()
        {
            List<ProcessEntry> processes = NativeMethods.ListProcesses();
            Dictionary<uint, ProcessEntry> byPid = processes.ToDictionary(item => item.Pid);
            return processes
                .Where(item => string.Equals(item.Name, "codex.exe", StringComparison.OrdinalIgnoreCase))
                .Where(item => byPid.ContainsKey(item.ParentPid) &&
                               string.Equals(byPid[item.ParentPid].Name, "ChatGPT.exe", StringComparison.OrdinalIgnoreCase))
                .Select(item => checked((int)item.ParentPid))
                .Distinct()
                .OrderBy(item => item)
                .ToList();
        }

        internal static IEnumerable<NativeMethods.SystemHandleEntry> OrderCandidateHandles(
            IEnumerable<NativeMethods.SystemHandleEntry> entries,
            int pid)
        {
            return entries
                .Where(entry => entry.Pid == (ulong)pid && (entry.GrantedAccess & FileWriteData) != 0)
                .OrderByDescending(entry => entry.GrantedAccess == PreferredLibuvAccess);
        }
    }

    /// <summary>
    /// AppServerBridge 所需的 Windows 原生句柄枚举与管道写入函数。
    /// </summary>
    internal static class NativeMethods
    {
        private const int SystemExtendedHandleInformation = 64;
        private const int ObjectNameInformation = 1;
        private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
        private const uint ProcessDupHandle = 0x0040;
        private const uint DuplicateSameAccess = 0x00000002;
        private const uint FileTypePipe = 0x0003;
        private const uint Th32csSnapProcess = 0x00000002;
        private static readonly IntPtr InvalidHandleValue = new IntPtr(-1);

        internal sealed class SystemHandleEntry
        {
            public ulong Pid { get; set; }
            public ulong Handle { get; set; }
            public uint GrantedAccess { get; set; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemHandleTableEntryInfoEx
        {
            public IntPtr Object;
            public UIntPtr UniqueProcessId;
            public UIntPtr HandleValue;
            public uint GrantedAccess;
            public ushort CreatorBackTraceIndex;
            public ushort ObjectTypeIndex;
            public uint HandleAttributes;
            public uint Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct UnicodeString
        {
            public ushort Length;
            public ushort MaximumLength;
            public IntPtr Buffer;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry32
        {
            public uint Size;
            public uint Usage;
            public uint ProcessId;
            public UIntPtr DefaultHeapId;
            public uint ModuleId;
            public uint Threads;
            public uint ParentProcessId;
            public int PriorityClassBase;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string ExeFile;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQuerySystemInformation(int systemInformationClass, IntPtr systemInformation, int systemInformationLength, out int returnLength);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryObject(IntPtr handle, int objectInformationClass, IntPtr objectInformation, int objectInformationLength, out int returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DuplicateHandle(IntPtr sourceProcessHandle, IntPtr sourceHandle, IntPtr targetProcessHandle, out IntPtr targetHandle, uint desiredAccess, bool inheritHandle, uint options);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        private static extern uint GetFileType(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(SafeFileHandle handle, byte[] buffer, uint numberOfBytesToWrite, out uint numberOfBytesWritten, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32 entry);

        public static List<ProcessEntry> ListProcesses()
        {
            IntPtr snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
            if (snapshot == InvalidHandleValue)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateToolhelp32Snapshot 失败");
            try
            {
                List<ProcessEntry> result = new List<ProcessEntry>();
                ProcessEntry32 entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf(typeof(ProcessEntry32)) };
                if (!Process32FirstW(snapshot, ref entry))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Process32First 失败");
                do
                {
                    result.Add(new ProcessEntry { Pid = entry.ProcessId, ParentPid = entry.ParentProcessId, Name = entry.ExeFile });
                    entry.Size = (uint)Marshal.SizeOf(typeof(ProcessEntry32));
                }
                while (Process32NextW(snapshot, ref entry));
                return result;
            }
            finally
            {
                CloseHandle(snapshot);
            }
        }

        public static List<SystemHandleEntry> QuerySystemHandles()
        {
            IntPtr buffer = IntPtr.Zero;
            try
            {
                int length = 1 << 20;
                while (true)
                {
                    buffer = Marshal.AllocHGlobal(length);
                    int required;
                    int status = NtQuerySystemInformation(SystemExtendedHandleInformation, buffer, length, out required);
                    if (status == 0)
                        break;
                    Marshal.FreeHGlobal(buffer);
                    buffer = IntPtr.Zero;
                    if (status != StatusInfoLengthMismatch)
                        throw new Win32Exception(status, "NtQuerySystemInformation 失败: 0x" + status.ToString("X8"));
                    length = Math.Max(length * 2, required + 65536);
                }

                long count = Marshal.ReadIntPtr(buffer).ToInt64();
                int entrySize = Marshal.SizeOf(typeof(SystemHandleTableEntryInfoEx));
                IntPtr cursor = IntPtr.Add(buffer, IntPtr.Size * 2);
                List<SystemHandleEntry> result = new List<SystemHandleEntry>();
                for (long index = 0; index < count; index++)
                {
                    SystemHandleTableEntryInfoEx entry = (SystemHandleTableEntryInfoEx)Marshal.PtrToStructure(cursor, typeof(SystemHandleTableEntryInfoEx));
                    result.Add(new SystemHandleEntry
                    {
                        Pid = entry.UniqueProcessId.ToUInt64(),
                        Handle = entry.HandleValue.ToUInt64(),
                        GrantedAccess = entry.GrantedAccess
                    });
                    cursor = IntPtr.Add(cursor, entrySize);
                }
                return result;
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(buffer);
            }
        }

        public static SafeFileHandle DuplicatePipeByName(int pid, string exactName, IList<SystemHandleEntry> systemHandles)
        {
            IntPtr processHandle = OpenProcess(ProcessDupHandle, false, pid);
            if (processHandle == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法打开 Codex App 进程 " + pid);
            try
            {
                foreach (SystemHandleEntry entry in AppServerBridge.OrderCandidateHandles(systemHandles, pid))
                {
                    IntPtr sourceHandle = new IntPtr(checked((long)entry.Handle));
                    IntPtr duplicate;
                    if (!DuplicateHandle(processHandle, sourceHandle, GetCurrentProcess(), out duplicate, 0, false, DuplicateSameAccess))
                        continue;

                    bool keep = false;
                    try
                    {
                        if (GetFileType(duplicate) != FileTypePipe)
                            continue;
                        string name = QueryObjectName(duplicate);
                        if (!string.Equals(name, exactName, StringComparison.OrdinalIgnoreCase))
                            continue;
                        keep = true;
                        return new SafeFileHandle(duplicate, true);
                    }
                    finally
                    {
                        if (!keep)
                            CloseHandle(duplicate);
                    }
                }
                return null;
            }
            finally
            {
                CloseHandle(processHandle);
            }
        }

        public static void WriteAll(SafeFileHandle pipe, byte[] bytes)
        {
            uint written;
            if (!WriteFile(pipe, bytes, (uint)bytes.Length, out written, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "写入 Codex App 消息管道失败");
            if (written != bytes.Length)
                throw new IOException("Codex App 消息管道发生短写: " + written + "/" + bytes.Length);
        }

        private static string QueryObjectName(IntPtr handle)
        {
            int length = 1024;
            while (true)
            {
                IntPtr buffer = Marshal.AllocHGlobal(length);
                try
                {
                    int required;
                    int status = NtQueryObject(handle, ObjectNameInformation, buffer, length, out required);
                    if (status == 0)
                    {
                        UnicodeString value = (UnicodeString)Marshal.PtrToStructure(buffer, typeof(UnicodeString));
                        return value.Length == 0 || value.Buffer == IntPtr.Zero ? null : Marshal.PtrToStringUni(value.Buffer, value.Length / 2);
                    }
                    if (status != StatusInfoLengthMismatch && required <= length)
                        return null;
                    length = Math.Max(length * 2, required + 1024);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
    }
}

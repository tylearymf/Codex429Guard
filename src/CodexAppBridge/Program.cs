using System;
using System.Collections.Generic;
using System.Linq;
using CodexGuard;

namespace CodexAppBridge
{
    internal static class Program
    {
        /// <summary>
        /// 提供独立的 probe/send 诊断入口。图形守护器会直接调用同一套公共桥接代码，
        /// 此命令行程序主要用于故障排查和兼容性验证。
        /// </summary>
        private static int Main(string[] args)
        {
            try
            {
                if (args.Length == 1 && string.Equals(args[0], "probe", StringComparison.OrdinalIgnoreCase))
                {
                    List<AppProbe> probes = AppServerBridge.Probe();
                    bool success = probes.Any(item => item.PipeFound);
                    Console.WriteLine(AppServerBridge.Serialize(new
                    {
                        success = success,
                        appCount = probes.Count,
                        apps = probes
                    }));
                    return success ? 0 : 3;
                }

                if (args.Length == 3 && string.Equals(args[0], "goal-status", StringComparison.OrdinalIgnoreCase))
                {
                    GoalStateSnapshot goal = GoalStateStore.Read(args[1], args[2].Trim());
                    Console.WriteLine(AppServerBridge.Serialize(new
                    {
                        success = goal.Available,
                        goal.Exists,
                        goal.Status,
                        goal.ShouldResume,
                        goal.Error
                    }));
                    return goal.Available ? 0 : 3;
                }

                if (args.Length == 5 && string.Equals(args[0], "resume-and-send", StringComparison.OrdinalIgnoreCase))
                {
                    GoalStateSnapshot goal = GoalStateStore.Read(args[1], args[2].Trim());
                    DispatchResult resumed = goal.ShouldResume
                        ? AppServerBridge.ResumeGoalAndSend(args[2].Trim(), args[3].Trim(), args[4])
                        : AppServerBridge.Send(args[2].Trim(), args[3].Trim(), args[4]);
                    Console.WriteLine(AppServerBridge.Serialize(new
                    {
                        success = resumed.Dispatched > 0,
                        goalBefore = goal.Status,
                        goalResumeRequested = goal.ShouldResume,
                        resumed.GoalRequestId,
                        resumed.RequestId,
                        resumed.Dispatched,
                        resumed.Apps
                    }));
                    return resumed.Dispatched > 0 ? 0 : 3;
                }

                if (args.Length != 4 || !string.Equals(args[0], "send", StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine("用法:");
                    Console.Error.WriteLine("  CodexAppBridge probe");
                    Console.Error.WriteLine("  CodexAppBridge goal-status <codex-home> <thread-id>");
                    Console.Error.WriteLine("  CodexAppBridge send <thread-id> <client-message-id> <message>");
                    Console.Error.WriteLine("  CodexAppBridge resume-and-send <codex-home> <thread-id> <client-message-id> <message>");
                    return 2;
                }

                DispatchResult result = AppServerBridge.Send(args[1].Trim(), args[2].Trim(), args[3]);
                Console.WriteLine(AppServerBridge.Serialize(new
                {
                    success = result.Dispatched > 0,
                    result.RequestId,
                    result.Dispatched,
                    result.Apps
                }));
                return result.Dispatched > 0 ? 0 : 3;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(exception.Message);
                return 1;
            }
        }
    }
}

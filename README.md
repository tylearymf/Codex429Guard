# Codex会话守护

[![Release](https://img.shields.io/github/v/release/tylearymf/Codex429Guard)](https://github.com/tylearymf/Codex429Guard/releases/latest)
[![Build](https://github.com/tylearymf/Codex429Guard/actions/workflows/release.yml/badge.svg)](https://github.com/tylearymf/Codex429Guard/actions/workflows/release.yml)
[![License](https://img.shields.io/github/license/tylearymf/Codex429Guard)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%20x64-2563EB)](#系统要求)

一个使用 **WPF + .NET Framework 4.8** 开发的 Windows 本地守护程序。它读取 Codex
任务的结构化完成事件；遇到 HTTP 429 或模型容量不足时，等待设定时间，然后在持有该任务的
Codex Desktop 原任务中补发自定义内容。需要时还可以先安全恢复被中断的 Goal。

程序不模拟鼠标键盘、不抢占 Codex 窗口焦点，也不会创建一个只能在终端中看到的任务副本。

> [!IMPORTANT]
> 本项目是非官方社区工具，依赖 Codex Desktop 当前的本地会话格式和 App Server 通道。
> 它不会规避账户限流、用量限制、预算限制或服务端容量限制；它做的是在允许重试后自动恢复任务。

![Codex会话守护主界面](assets/screenshots/main-window.png)

## 功能

- 分别开关 HTTP `429 / Too Many Requests` 与模型 `capacity / server_overloaded` 识别。
- 只解析结构化 `event_msg/task_complete` 错误，普通聊天中的相同文字不会触发。
- 自动回复内容可编辑，默认回复为“继续”。
- 右上角提供中文/English 一键切换，语言偏好会保存并在重启后保持。
- 固定重试间隔可配置，默认 `10` 秒，允许 `5–86400` 秒。
- 最大尝试次数默认 `20` 次，允许 `1–999`；设置为 `-1` 表示无限次。
- Goal 自动恢复是界面上的独立开关，默认开启。
- 仅将 `paused` 或 `blocked` Goal 恢复为 `active`。
- 不会重新启动 `complete` Goal，也不会绕过 `usage_limited` 或 `budget_limited`。
- 可监控全部任务，或只监控指定任务 UUID。
- 支持系统托盘、开机后自动监控、单实例唤醒和实时滚动日志。
- 提供 App 通道检测与独立桥接诊断工具。

## 快速开始

1. 从 [Releases](https://github.com/tylearymf/Codex429Guard/releases/latest) 下载
   `Codex429Guard-v*-win-x64.zip`。
2. 解压到普通可写目录，不要直接在压缩包内运行。
3. 双击 `Codex429Guard.exe` 或 `Start-Guard.cmd`。
4. 确认识别规则、Goal 恢复开关、回复内容、间隔和次数，然后点击“保存并应用”。
5. 点击“开始监控”；默认配置会在程序启动后自动开始。

关闭窗口时，程序默认驻留右下角系统托盘。要完全退出，可使用托盘菜单中的“退出程序”，
或运行 `Stop-Guard.cmd`。

## 默认配置

| 选项 | 默认值 |
| --- | --- |
| 界面语言 | 简体中文，可切换 English |
| 识别 HTTP 429 | 开启 |
| 识别模型容量不足 | 开启 |
| 自动恢复 Goal | 开启 |
| 自动回复 | `继续` |
| 重试间隔 | `10` 秒 |
| 最大尝试次数 | `20` |
| 最小化到托盘 | 开启 |
| 启动后自动监控 | 开启 |

首次运行会使用内置默认值。源码仓库中的 `guard.config.example.json` 是可审阅的配置样例；
Release 包会将它复制为 `guard.config.json`。

## 工作方式

```text
Codex 会话 JSONL
        │
        ▼
结构化 task_complete 错误
        │
        ├─ HTTP 429
        └─ capacity / server_overloaded
        │
        ▼
等待配置的固定间隔
        │
        ├─ Goal 为 paused / blocked → 恢复为 active
        └─ 其他状态或关闭开关      → 不修改 Goal
        │
        ▼
在原任务中发送自定义回复，并等待 client_id 确认
```

开启 Goal 自动恢复时，程序只读查询本地 `goals_1.sqlite`，并仅在安全状态下通过 Codex
App Server 依次发送 `thread/goal/set(status: active)` 和 `turn/start`。原 objective、用量和
预算统计不会被覆盖。

如果等待期间用户已经手动发送新消息，待处理回复会取消，避免重复发送。成功完成或人工发送新消息后，
该任务的连续失败计数会清零。

## 隐私与本地文件

- 配置保存在程序目录的 `guard.config.json`。
- 运行状态与日志保存在 `%LOCALAPPDATA%\Codex429Guard`。
- 日志记录时间、错误类型、简化任务标识、调度和发送结果，不记录对话正文。
- 程序不会上传自己的遥测数据。
- 请勿在公开 Issue 中粘贴未脱敏日志、完整任务 UUID、用户名、本机路径或会话内容。

## App 通道诊断

在界面中点击“测试 App 通道”，或运行：

```powershell
.\bridge\CodexAppBridge.exe probe
.\bridge\CodexAppBridge.exe goal-status "$env:USERPROFILE\.codex" <thread-id>
```

多实例运行 Codex Desktop 时，桥接请求会发送给发现的实例，只有持有目标 UUID 的实例会接受任务。
每条自动回复包含唯一 `client_id`；目标会话确认该 ID 后，程序才记录发送成功。

## 系统要求

- Windows 10 或 Windows 11 x64
- .NET Framework 4.8
- 已运行并登录的 Codex Desktop

## 从源码构建

需要 .NET Framework 4.8 Developer Pack，以及较新的 .NET SDK 或 Visual Studio 2022 Build Tools。

```powershell
git clone https://github.com/tylearymf/Codex429Guard.git
Set-Location .\Codex429Guard
dotnet build .\Codex429Guard.sln -c Release
```

运行内置自检：

```powershell
$app = '.\src\CodexGuardApp\bin\Release\net48\Codex429Guard.exe'
$test = Start-Process $app -ArgumentList '--self-test' -PassThru -Wait
Get-Content (Join-Path $env:TEMP 'Codex429Guard-selftest.txt')
exit $test.ExitCode
```

生成与 GitHub Release 相同的干净发布包：

```powershell
.\scripts\Build-Release.ps1 -Version 1.0.0
```

输出位于 `artifacts/`。发布包不包含源码路径、PDB、日志、数据库或用户配置。

## 仓库结构

```text
Codex429Guard/
├─ .github/workflows/        # 标签发布工作流
├─ assets/                   # 图标与界面截图
├─ scripts/                  # 启停、自检和发布脚本
├─ src/
│  ├─ CodexGuardApp/         # WPF 主程序
│  ├─ CodexAppBridge/        # 独立通道诊断程序
│  └─ Common/                # 两个程序共享的桥接与 Goal 代码
├─ tools/IconBuilder/        # PNG → 多尺寸 ICO 工具
├─ Codex429Guard.sln
└─ guard.config.example.json
```

## 已知限制

- Codex Desktop 大版本更新可能改变本地 JSONL 或 App Server 通道，需要同步适配。
- 守护程序只能在本机 Codex Desktop 正常运行、目标任务仍存在且服务端允许继续时发挥作用。
- 无限重试仍受最小 5 秒间隔约束，请谨慎启用。

## 许可证

本项目使用 [MIT License](LICENSE)。

## 支持项目 / Support

如果 Codex会话守护为你节省了时间，欢迎请作者喝杯咖啡，支持后续维护与适配：

[☕ 在 Ko-fi 上请作者喝杯咖啡](https://ko-fi.com/tylearymf)

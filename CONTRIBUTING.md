# Contributing

Contributions are welcome. Keep changes focused and avoid committing task contents,
thread IDs, local paths, logs, databases, tokens, or personal configuration.

## Development setup

- Windows 10 or later
- .NET Framework 4.8 Developer Pack
- A recent .NET SDK or Visual Studio 2022 Build Tools
- PowerShell 5.1 or later

Build and run the built-in checks:

```powershell
dotnet build .\Codex429Guard.sln -c Release
Start-Process .\src\CodexGuardApp\bin\Release\net48\Codex429Guard.exe `
  -ArgumentList '--self-test' -Wait
Get-Content (Join-Path $env:TEMP 'Codex429Guard-selftest.txt')
```

Before opening a pull request, also run:

```powershell
.\scripts\Build-Release.ps1 -Version 1.0.0
```

Describe the user-visible impact and the validation performed. If diagnostic output is
needed, redact task IDs, usernames, local filesystem paths, and conversation content.

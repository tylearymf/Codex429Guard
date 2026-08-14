#requires -Version 5.1

[CmdletBinding()]
param(
    [ValidateSet('Run', 'Start', 'Stop', 'Status', 'SelfTest')]
    [string]$Action = 'Start'
)

$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'Codex429Guard.exe'

if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
    throw "Executable not found: $exe"
}

function Get-GuardProcess {
    $resolvedExe = [IO.Path]::GetFullPath($exe)
    @(Get-CimInstance Win32_Process -Filter "Name='Codex429Guard.exe'" |
        Where-Object {
            $_.ExecutablePath -and
            [string]::Equals($_.ExecutablePath, $resolvedExe, [StringComparison]::OrdinalIgnoreCase)
        })
}

switch ($Action) {
    'Run' {
        $process = Start-Process -FilePath $exe -PassThru -Wait
        exit $process.ExitCode
    }
    'Start' {
        Start-Process -FilePath $exe
    }
    'Stop' {
        $process = Start-Process -FilePath $exe -ArgumentList '--exit' -WindowStyle Hidden -PassThru -Wait
        exit $process.ExitCode
    }
    'Status' {
        $processes = Get-GuardProcess
        if ($processes.Count -eq 0) {
            Write-Output 'Codex Session Guard: not running'
            exit 1
        }
        Write-Output ("Codex Session Guard: running (PID {0})" -f (($processes.ProcessId | Sort-Object) -join ', '))
    }
    'SelfTest' {
        $process = Start-Process -FilePath $exe -ArgumentList '--self-test' -WindowStyle Hidden -PassThru -Wait
        $resultPath = Join-Path $env:TEMP 'Codex429Guard-selftest.txt'
        if (Test-Path -LiteralPath $resultPath) {
            Get-Content -LiteralPath $resultPath -Raw
        }
        exit $process.ExitCode
    }
}

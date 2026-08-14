#requires -Version 5.1

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$')]
    [string]$Version
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$artifactsRoot = [IO.Path]::GetFullPath((Join-Path $repoRoot 'artifacts'))
$packageName = "Codex429Guard-v$Version-win-x64"
$packageDirectory = [IO.Path]::GetFullPath((Join-Path $artifactsRoot $packageName))
$archivePath = [IO.Path]::GetFullPath((Join-Path $artifactsRoot "$packageName.zip"))
$checksumPath = "$archivePath.sha256"

if (-not $packageDirectory.StartsWith($artifactsRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The package directory escaped the artifacts directory.'
}

New-Item -ItemType Directory -Path $artifactsRoot -Force | Out-Null
if (Test-Path -LiteralPath $packageDirectory) {
    Remove-Item -LiteralPath $packageDirectory -Recurse -Force
}
if (Test-Path -LiteralPath $archivePath) {
    Remove-Item -LiteralPath $archivePath -Force
}
if (Test-Path -LiteralPath $checksumPath) {
    Remove-Item -LiteralPath $checksumPath -Force
}

Push-Location $repoRoot
try {
    & 'dotnet' 'build' '.\Codex429Guard.sln' '-c' 'Release' "/p:Version=$Version"
    if ($LASTEXITCODE -ne 0) {
        throw "Build failed with exit code $LASTEXITCODE."
    }

    $appOutput = Join-Path $repoRoot 'src\CodexGuardApp\bin\Release\net48'
    $bridgeOutput = Join-Path $repoRoot 'src\CodexAppBridge\bin\Release\net48'
    $appExe = Join-Path $appOutput 'Codex429Guard.exe'
    $selfTest = Start-Process -FilePath $appExe -ArgumentList '--self-test' -WindowStyle Hidden -PassThru -Wait
    $selfTestResult = Join-Path $env:TEMP 'Codex429Guard-selftest.txt'
    if ($selfTest.ExitCode -ne 0) {
        $details = if (Test-Path -LiteralPath $selfTestResult) {
            Get-Content -LiteralPath $selfTestResult -Raw
        } else {
            'No self-test result was generated.'
        }
        throw "The built-in self-test failed: $details"
    }

    New-Item -ItemType Directory -Path $packageDirectory -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $packageDirectory 'bridge') -Force | Out-Null

    $rootFiles = @(
        @{ Source = $appExe; Target = 'Codex429Guard.exe' },
        @{ Source = (Join-Path $appOutput 'Codex429Guard.exe.config'); Target = 'Codex429Guard.exe.config' },
        @{ Source = (Join-Path $repoRoot 'guard.config.example.json'); Target = 'guard.config.json' },
        @{ Source = (Join-Path $repoRoot 'README.md'); Target = 'README.md' },
        @{ Source = (Join-Path $repoRoot 'LICENSE'); Target = 'LICENSE' },
        @{ Source = (Join-Path $repoRoot 'scripts\Codex429Guard.ps1'); Target = 'Codex429Guard.ps1' },
        @{ Source = (Join-Path $repoRoot 'scripts\Start-Guard.cmd'); Target = 'Start-Guard.cmd' },
        @{ Source = (Join-Path $repoRoot 'scripts\Stop-Guard.cmd'); Target = 'Stop-Guard.cmd' },
        @{ Source = (Join-Path $repoRoot 'scripts\Status-Guard.cmd'); Target = 'Status-Guard.cmd' },
        @{ Source = (Join-Path $repoRoot 'scripts\Run-Foreground.cmd'); Target = 'Run-Foreground.cmd' },
        @{ Source = (Join-Path $bridgeOutput 'CodexAppBridge.exe'); Target = 'bridge\CodexAppBridge.exe' },
        @{ Source = (Join-Path $bridgeOutput 'CodexAppBridge.exe.config'); Target = 'bridge\CodexAppBridge.exe.config' }
    )

    foreach ($file in $rootFiles) {
        if (-not (Test-Path -LiteralPath $file.Source -PathType Leaf)) {
            throw "Required release file is missing: $($file.Source)"
        }
        Copy-Item -LiteralPath $file.Source -Destination (Join-Path $packageDirectory $file.Target) -Force
    }

    Compress-Archive -Path (Join-Path $packageDirectory '*') -DestinationPath $archivePath -CompressionLevel Optimal
    $hash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $([IO.Path]::GetFileName($archivePath))" |
        Set-Content -LiteralPath $checksumPath -Encoding ASCII

    [pscustomobject]@{
        Version = $Version
        Package = $archivePath
        Sha256 = $hash
        SelfTest = (Get-Content -LiteralPath $selfTestResult -Raw).Trim()
    }
}
finally {
    Pop-Location
}

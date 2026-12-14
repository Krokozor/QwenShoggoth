# Bootstrap: сборка watchdog + хоста, деплой в run/, указатель current.txt.
#
# Usage:  powershell -File tools\bootstrap.ps1
# После:  run\watchdog\Shoggoth.Watchdog.exe --run-dir run
#
# Повторный запуск безопасен: каждая сборка — новый неизменяемый каталог
# run/<version>, pointer переключается атомарно (temp + move).

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$runDir = Join-Path $repo "run"

# Watchdog/launcher пакутся в фикс-каталоги run\watchdog и run\launcher —
# если они запущены, exe заблокирован и publish упадёт на середине.
foreach ($proc in 'Shoggoth.Watchdog', 'Shoggoth.Launcher') {
    $running = Get-Process -Name $proc -ErrorAction SilentlyContinue | Where-Object {
        $_.Path -and $_.Path.StartsWith($runDir + '\', [StringComparison]::OrdinalIgnoreCase)
    }
    if ($running) {
        Write-Error "Процесс $proc запущен — остановите его перед bootstrap (кнопка Stop в лаунчере или Stop-Process -Name $proc)."
        exit 1
    }
}

New-Item -ItemType Directory -Force -Path $runDir | Out-Null

$version = "{0}-{1}" -f (Get-Date -Format "yyyyMMdd-HHmmss"), ([guid]::NewGuid().ToString("N").Substring(0, 8))

Write-Host "==> Publishing watchdog..."
dotnet publish (Join-Path $repo "tools\Shoggoth.Watchdog") -c Release -o (Join-Path $runDir "watchdog") | Out-Null
if ($LASTEXITCODE -ne 0) { throw "dotnet publish Shoggoth.Watchdog failed ($LASTEXITCODE)" }

Write-Host "==> Publishing launcher..."
dotnet publish (Join-Path $repo "tools\Shoggoth.Launcher") -c Release -o (Join-Path $runDir "launcher") | Out-Null
if ($LASTEXITCODE -ne 0) { throw "dotnet publish Shoggoth.Launcher failed ($LASTEXITCODE)" }

Write-Host "==> Publishing host ($version)..."
dotnet publish (Join-Path $repo "src\Shoggoth.Host") -c Release -o (Join-Path $runDir $version) | Out-Null
if ($LASTEXITCODE -ne 0) { throw "dotnet publish Shoggoth.Host failed ($LASTEXITCODE)" }

# Pointer — атомарно (temp + move), та же идея, что VersionPointer в коде.
$pointer = Join-Path $runDir "current.txt"
$tmp = "$pointer.tmp"
[System.IO.File]::WriteAllText($tmp, $version)
Move-Item -Force $tmp $pointer

Write-Host "==> Pointer: $version"
Write-Host "==> Launcher: $runDir\launcher\Shoggoth.Launcher.exe"
Write-Host "==> Или watchdog напрямую:"
Write-Host "    $runDir\watchdog\Shoggoth.Watchdog.exe --run-dir $runDir"
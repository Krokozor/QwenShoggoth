#requires -Version 5.1
# Запускать отдельным процессом. Лаунчер передаёт свой PID и закрывается.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$RepoRoot,
    [int]$LauncherPid = 0,
    [switch]$Interactive
)

$ErrorActionPreference = 'Stop'
$origin = 'https://github.com/Krokozor/QwenShoggoth.git'

function Assert-ZipRoot([IO.DirectoryInfo]$source) {
    if (!$source.Parent -or ($source.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        ![IO.File]::Exists((Join-Path $source.FullName 'Shoggoth.slnx')) -or
        ![IO.File]::Exists((Join-Path $source.FullName 'tools\bootstrap.ps1'))) {
        throw "Укажите корневую папку распакованного Shoggoth: $source"
    }
    if ($source.GetFileSystemInfos('.git').Length) {
        throw "В $($source.FullName) уже есть .git. Переход отменён."
    }
    # Домашний каталог сам может быть репозиторием. Не трогаем чужие tracked-файлы.
    for ($dir = $source.Parent; $dir; $dir = $dir.Parent) {
        if ($dir.GetFileSystemInfos('.git').Length) {
            $tracked = git.exe -C $source.FullName ls-files --cached -- .
            if ($LASTEXITCODE -ne 0 -or $tracked) {
                throw 'Проверьте родительский репозиторий. Переход возможен только для отдельной установки из ZIP.'
            }
            break
        }
    }
    $prefix = $source.FullName + '\'
    foreach ($process in Get-Process -Name Shoggoth.Launcher,Shoggoth.Watchdog,Shoggoth.Host -ErrorAction SilentlyContinue) {
        if ($process.Path -and $process.Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Закройте $($process.ProcessName) из этой установки и повторите переход."
        }
    }
}

function Get-ZipFolder([IO.DirectoryInfo]$parent, [string]$name) {
    if (!$parent) { return }
    # Directory.Exists возвращает false также при ошибке доступа.
    foreach ($item in $parent.GetFileSystemInfos($name)) {
        if ($item -isnot [IO.DirectoryInfo] -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Требуется обычный каталог: $($item.FullName)"
        }
        return $item
    }
}

# Не следуем по ссылкам за пределы данных. При ошибке исходная папка остаётся на месте.
function Copy-ZipState([IO.DirectoryInfo]$source, [string]$target, [switch]$ConfigRoot) {
    if (!$source) { return }
    $destination = [IO.Directory]::CreateDirectory($target)
    if ($destination.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Каталог назначения является ссылкой: $target"
    }
    foreach ($item in $source.GetFileSystemInfos()) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Обнаружена ссылка: $($item.FullName). Проверьте её перед переносом."
        }
        $name = $item.Name
        if ($ConfigRoot -and $name -eq 'profiles') {
            # В новой копии шаблоны под контролем Git должны остаться чистыми.
            if ([IO.Directory]::Exists((Join-Path $source.FullName 'profiles.local'))) { continue }
            $name = 'profiles.local'
        }
        $path = Join-Path $target $name
        if ($item -is [IO.DirectoryInfo]) {
            Copy-ZipState $item $path
        } else {
            [IO.File]::Copy($item.FullName, $path, $false)
        }
    }
}

function New-GitInstallation([string]$stage, [string]$root) {
    Write-Host "Скачиваю main из $origin"
    $env:GIT_TERMINAL_PROMPT = '0'
    $env:GCM_INTERACTIVE = 'Never'
    git.exe clone --branch main --single-branch -- $origin $stage
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось скачать репозиторий. Проверьте доступ к GitHub.' }

    if (![IO.File]::Exists((Join-Path $stage 'tools\Convert-ZipToGit.ps1'))) {
        throw 'В ветке main пока нет поддержки отдельных профилей при переносе из ZIP.'
    }
    Write-Host 'Собираю новую версию. Исходная установка пока не меняется.'
    & (Join-Path $stage 'tools\bootstrap.ps1')
    if ($LASTEXITCODE -ne 0) { throw "Сборка завершилась с кодом $LASTEXITCODE." }
    $version = [IO.File]::ReadAllText((Join-Path $stage 'run\current.txt')).Trim()
    if ($version -notmatch '^[a-zA-Z0-9_-]+$') { throw 'Некорректный номер сборки.' }
    $launcher = 'run\launcher\Shoggoth.Launcher.exe'
    foreach ($file in $launcher, 'run\watchdog\Shoggoth.Watchdog.exe', "run\$version\Shoggoth.Host.exe") {
        if (![IO.File]::Exists((Join-Path $stage $file))) { throw "Сборка не создала $file" }
    }
    # WScript.Shell теряет символы пути вне системной ANSI-кодировки.
    # Shell.Application редактирует ярлык как элемент папки и поддерживает Unicode.
    $target = Join-Path $root $launcher
    $workingDir = Join-Path $root 'run\launcher'
    $folder = (New-Object -ComObject Shell.Application).Namespace($stage)
    [IO.File]::Create((Join-Path $stage 'Shoggoth.lnk')).Dispose()
    $link = $folder.ParseName('Shoggoth.lnk').GetLink
    $link.Path = $target
    $link.WorkingDirectory = $workingDir
    $link.Save()
    $saved = $folder.ParseName('Shoggoth.lnk').GetLink
    if ($saved.Path -ne $target -or $saved.WorkingDirectory -ne $workingDir) {
        throw 'Не удалось сохранить путь к лаунчеру в Shoggoth.lnk.'
    }
}

function Switch-ZipInstallation([string]$root, [string]$stage, [string]$backup) {
    $parent = [IO.Directory]::GetParent($root).FullName
    foreach ($path in $root, $stage, $backup) {
        if ([IO.Path]::GetFullPath($path) -ne $path -or [IO.Directory]::GetParent($path).FullName -ne $parent) {
            throw "Неверная папка для переключения: $path"
        }
    }
    Assert-ZipRoot (Get-Item -LiteralPath $root -Force)
    Write-Host "Резервная копия: $backup"
    [IO.Directory]::Move($root, $backup)
    try {
        [IO.Directory]::Move($stage, $root)
    } catch {
        if (![IO.Directory]::Exists($root) -and ![IO.File]::Exists($root)) {
            [IO.Directory]::Move($backup, $root)
        }
        throw
    }
}

$stage = $null
$backup = $null
$migrationLock = $null
try {
    foreach ($key in 'GIT_DIR','GIT_WORK_TREE','GIT_COMMON_DIR','GIT_INDEX_FILE','GIT_CEILING_DIRECTORIES',
        'GIT_OBJECT_DIRECTORY','GIT_ALTERNATE_OBJECT_DIRECTORIES','GIT_PREFIX','GIT_NAMESPACE') {
        [Environment]::SetEnvironmentVariable($key, $null, 'Process')
    }
    $source = Get-Item -LiteralPath $RepoRoot -Force
    if ($LauncherPid -gt 0) {
        $launcherProcess = Get-Process -Id $LauncherPid -ErrorAction SilentlyContinue
        if ($launcherProcess -and !$launcherProcess.WaitForExit(30000)) { throw 'Лаунчер не закрылся.' }
    }
    Assert-ZipRoot $source
    $root = $source.FullName.TrimEnd('\')
    $parent = $source.Parent.FullName
    # Только один перенос на установку. ОС освобождает файл и при выходе по ошибке.
    $migrationLock = [IO.FileStream]::new("$root.migration.lock", [IO.FileMode]::CreateNew,
        [IO.FileAccess]::Write, [IO.FileShare]::None, 4096, [IO.FileOptions]::DeleteOnClose)
    Set-Location -LiteralPath $parent
    [Environment]::CurrentDirectory = $parent
    $suffix = [Guid]::NewGuid().ToString('N').Substring(0, 10)
    $stage = Join-Path $parent ".shoggoth-new-$suffix"
    $backup = "$root.backup-$(Get-Date -Format yyyyMMdd-HHmmss)-$suffix"
    New-GitInstallation $stage $root

    Assert-ZipRoot $source
    Write-Host 'Копирую проекты, настройки и браузер.'
    Copy-ZipState (Get-ZipFolder $source 'data') (Join-Path $stage 'data')
    Copy-ZipState (Get-ZipFolder $source 'config') (Join-Path $stage 'config') -ConfigRoot
    $external = Get-ZipFolder $source 'external'
    Copy-ZipState (Get-ZipFolder $external 'ms-playwright') (Join-Path $stage 'external\ms-playwright')
    $dirty = git.exe -C $stage status --porcelain --untracked-files=no
    if ($LASTEXITCODE -ne 0 -or $dirty) { throw 'Проверка чистоты новой копии Git не пройдена.' }

    Switch-ZipInstallation $root $stage $backup
    Write-Host "Переход завершён. Ярлык: $root\Shoggoth.lnk"
    if ($Interactive) {
        Start-Process -FilePath (Join-Path $root 'run\launcher\Shoggoth.Launcher.exe') -WorkingDirectory (Join-Path $root 'run\launcher')
    }
} catch {
    Write-Host "Ошибка: $($_.Exception.Message)" -ForegroundColor Red
    if ($backup -and [IO.Directory]::Exists($backup)) { Write-Host "Исходная установка: $backup" }
    if ($stage -and [IO.Directory]::Exists($stage)) { Write-Host "Незавершённая копия: $stage" }
    if ($Interactive) { Read-Host 'Нажмите Enter для выхода' | Out-Null }
    exit 1
} finally {
    if ($migrationLock) { $migrationLock.Dispose() }
}

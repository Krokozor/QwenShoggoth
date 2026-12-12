@echo off
chcp 65001 >nul
setlocal
cd /d "%~dp0"

echo === Shoggoth: bootstrap ===
echo.

REM ---------- 1. Окружение ----------
where dotnet >nul 2>nul
if errorlevel 1 (
    echo [ОШИБКА] dotnet SDK не найден в PATH.
    echo Установи .NET 10 SDK: https://dotnet.microsoft.com/download
    pause
    exit /b 1
)
for /f "delims=" %%v in ('dotnet --version') do set "DOTNET_VER=%%v"
echo dotnet SDK: %DOTNET_VER%
echo %DOTNET_VER% | findstr /r "^10\." >nul
if errorlevel 1 (
    echo [ОШИБКА] Нужен .NET 10 SDK, найден: %DOTNET_VER%
    pause
    exit /b 1
)

where git >nul 2>nul
if errorlevel 1 (
    echo [ПРЕДУПРЕЖДЕНИЕ] git не найден в PATH - кнопка "Скачать с гита"
    echo и git-сегрегация работать не будут.
)

REM ---------- 2. Сборка + деплой: watchdog, лаунчер, хост -> run\ ----------
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\bootstrap.ps1"
if errorlevel 1 (
    echo.
    echo [ОШИБКА] bootstrap.ps1 завершился с ошибкой - см. вывод выше.
    pause
    exit /b 1
)

REM ---------- 3. Ярлык к лаунчеру ----------
powershell -NoProfile -Command "$ws = New-Object -ComObject WScript.Shell; $lnk = $ws.CreateShortcut('%~dp0Shoggoth.lnk'); $lnk.TargetPath = '%~dp0run\launcher\Shoggoth.Launcher.exe'; $lnk.WorkingDirectory = '%~dp0run\launcher'; $lnk.Description = 'Shoggoth launcher'; $lnk.Save()" >nul 2>nul
if errorlevel 1 (
    echo [ПРЕДУПРЕЖДЕНИЕ] Не удалось создать ярлык Shoggoth.lnk
)

echo.
echo === Готово: эстафета передана лаунчеру ===
echo.
echo Дальше:
echo   1. Запусти Shoggoth.lnk  ^(или run\launcher\Shoggoth.Launcher.exe^)
echo   2. В лаунчере:
echo      ▶ Запустить      - поднять хост ^(watchdog следит за ним^)
echo      🔨 Пересобрать   - ручная пересборка харнесса
echo      ⬇ Скачать с гита - git pull + пересборка
echo      ⬇ Установить Chromium - браузер для агентов
echo   3. UI хоста: http://localhost:5080
echo.
pause

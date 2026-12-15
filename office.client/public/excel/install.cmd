@echo off
chcp 65001 >nul
setlocal
rem Registers the "DeepSeek для Excel" add-in for the current Windows user.
set "URL=https://portal.ludilove.ru/excel/manifest.xml"
set "DIR=%LOCALAPPDATA%\DeepSeekExcel"
if not exist "%DIR%" mkdir "%DIR%"
rem Always take the manifest from the portal: a manifest.xml lying next to this file may be stale.
curl -fsSL "%URL%" -o "%DIR%\manifest.xml"
if errorlevel 1 goto :fail
reg add "HKCU\Software\Microsoft\Office\16.0\WEF\Developer" /v "6c1f7e1a-3d0b-4b8e-9c55-2f4e8a7d9b31" /t REG_SZ /d "%DIR%\manifest.xml" /f >nul
if errorlevel 1 goto :fail
echo.
echo Готово. Перезапустите Excel: кнопка DeepSeek появится на вкладке "Главная".
echo.
pause
exit /b 0
:fail
echo.
echo Не удалось установить надстройку. Проверьте, что открывается %URL%
echo.
pause
exit /b 1

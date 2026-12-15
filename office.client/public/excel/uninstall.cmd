@echo off
chcp 65001 >nul
reg delete "HKCU\Software\Microsoft\Office\16.0\WEF\Developer" /v "6c1f7e1a-3d0b-4b8e-9c55-2f4e8a7d9b31" /f >nul 2>&1
del /q "%LOCALAPPDATA%\DeepSeekExcel\manifest.xml" >nul 2>&1
echo Надстройка удалена. Перезапустите Excel.
pause

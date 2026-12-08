@echo off
setlocal
if exist "%~dp0BazaarHub\BazaarHub.exe" (
    start "" /D "%~dp0BazaarHub" "%~dp0BazaarHub\BazaarHub.exe" %*
    exit /b 0
)
if exist "%~dp0..\hub\BazaarHub.exe" (
    start "" /D "%~dp0..\hub" "%~dp0..\hub\BazaarHub.exe" %*
    exit /b 0
)
chcp 65001 >nul
echo [错误] 未找到 BazaarHub\BazaarHub.exe。
echo 请先将整个压缩包完整解压到文件夹，不要只拖出单个启动文件！
pause
exit /b 1

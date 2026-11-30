@echo off
setlocal EnableExtensions DisableDelayedExpansion
set "EXE=%~dp0local_data\downloader\SSH日志下载�?exe"
set "SINSEGYE_LOG_DOWNLOADER_LOGS=%~dp0local_data\logs\SSH"
if not exist "%EXE%" (
  for %%F in ("%~dp0local_data\downloader\*.exe") do set "EXE=%%~fF"
)
if not exist "%EXE%" (
  echo SSH downloader executable not found in local_data\downloader.
  pause
  exit /b 2
)
if not exist "%SINSEGYE_LOG_DOWNLOADER_LOGS%" mkdir "%SINSEGYE_LOG_DOWNLOADER_LOGS%"
start "" "%EXE%"
exit /b 0

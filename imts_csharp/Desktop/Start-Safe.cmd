@echo off
setlocal
set "IMTS_STARTUP_LOG_PATH=%TEMP%\IMTS_Startup.log"
if not exist "%~dp0IMTS.LogWorkbench.exe" goto missing
if not exist "%~dp0IMTS.LogWorkbench.dll" goto missing
if not exist "%~dp0IMTS.LogWorkbench.runtimeconfig.json" goto missing
if not exist "%~dp0coreclr.dll" goto missing
>>"%IMTS_STARTUP_LOG_PATH%" echo [%DATE% %TIME%] SAFE_START_REQUESTED
start "" /d "%~dp0." "%~dp0IMTS.LogWorkbench.exe" --safe-start
if errorlevel 1 goto failed
exit /b 0
:missing
>>"%IMTS_STARTUP_LOG_PATH%" echo [%DATE% %TIME%] PACKAGE_FILES_MISSING
 echo Extract the entire ZIP before launching. Required files are missing.
 goto report
:failed
>>"%IMTS_STARTUP_LOG_PATH%" echo [%DATE% %TIME%] PROCESS_START_FAILED
 echo Windows could not start the program.
:report
 echo Diagnostic log: "%IMTS_STARTUP_LOG_PATH%"
 pause
 exit /b 1

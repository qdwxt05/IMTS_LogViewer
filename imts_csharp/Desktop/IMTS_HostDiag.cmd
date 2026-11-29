@echo off
setlocal
if not exist "%~dp0IMTS.LogWorkbench.exe" (
  echo Put this CMD next to IMTS.LogWorkbench.exe in the fully extracted V1.0.8 folder.
  pause
  exit /b 2
)
set "IMTS_DIAG_DIR=%TEMP%\IMTS_HostDiag_%RANDOM%_%RANDOM%"
mkdir "%IMTS_DIAG_DIR%" 2>nul
if errorlevel 1 (
  echo Cannot create the diagnostic directory under TEMP.
  pause
  exit /b 3
)
set "COREHOST_TRACE=1"
set "COREHOST_TRACE_VERBOSITY=4"
set "COREHOST_TRACEFILE=%IMTS_DIAG_DIR%\IMTS_HostTrace.log"
set "IMTS_STARTUP_LOG_PATH=%IMTS_DIAG_DIR%\IMTS_Startup.log"
(
  echo Host trace requested: %DATE% %TIME%
  ver
  echo PROCESSOR_ARCHITECTURE=%PROCESSOR_ARCHITECTURE%
  echo PROCESSOR_ARCHITEW6432=%PROCESSOR_ARCHITEW6432%
) > "%IMTS_DIAG_DIR%\Run.txt"
for %%F in (IMTS.LogWorkbench.exe IMTS.LogWorkbench.dll IMTS.LogWorkbench.deps.json IMTS.LogWorkbench.runtimeconfig.json hostfxr.dll hostpolicy.dll coreclr.dll) do (
  if exist "%~dp0%%F" (echo PRESENT %%F) else (echo MISSING %%F)
) >> "%IMTS_DIAG_DIR%\Run.txt"
start "" /d "%~dp0." "%~dp0IMTS.LogWorkbench.exe" --safe-start
set "IMTS_START_RC=%ERRORLEVEL%"
>>"%IMTS_DIAG_DIR%\Run.txt" echo CMD start return code: %IMTS_START_RC%
start "" explorer.exe "%IMTS_DIAG_DIR%"
echo Diagnostic files: "%IMTS_DIAG_DIR%"
echo Wait 15 seconds, then copy the diagnostic files. They may include local paths.
exit /b %IMTS_START_RC%

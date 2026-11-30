@echo off
setlocal EnableExtensions DisableDelayedExpansion
set "SCRIPT=%~dp0export_logs.py"
set "BUNDLED=%USERPROFILE%\.cache\codex-runtimes\codex-primary-runtime\dependencies\python\python.exe"
if "%~1"=="" if exist "%~dp0..\..\local_data\logs\Logs\" set "DEFAULT_ARG=%~dp0..\..\local_data\logs\Logs"
if "%~1"=="" if exist "%~dp0..\..\local_data\logs\logs_old\" set "DEFAULT_ARG=%~dp0..\..\local_data\logs\logs_old"
if exist "%BUNDLED%" goto run_bundled
where.exe py.exe >nul 2>&1
if errorlevel 1 goto try_python
py.exe -3 -c "import sys; sys.exit(sys.version_info < (3,10))" >nul 2>&1
if not errorlevel 1 goto run_py
:try_python
where.exe python.exe >nul 2>&1
if errorlevel 1 goto no_python
python.exe -c "import sys; sys.exit(sys.version_info < (3,10))" >nul 2>&1
if errorlevel 1 goto no_python
python.exe -B -X utf8 "%SCRIPT%" %DEFAULT_ARG% %*
goto done
:run_py
py.exe -3 -B -X utf8 "%SCRIPT%" %DEFAULT_ARG% %*
goto done
:run_bundled
"%BUNDLED%" -B -X utf8 "%SCRIPT%" %DEFAULT_ARG% %*
goto done
:no_python
echo Python 3.10 or later was not found. Install Python or run from Codex.
cmd /c exit 2
:done
set "RESULT=%ERRORLEVEL%"
if "%~2"=="" pause
exit /b %RESULT%

@echo off
setlocal EnableExtensions DisableDelayedExpansion
set "SCRIPT=%~dp0src\log_csv_tool\viewer_app.py"
set "BUNDLED=%USERPROFILE%\.cache\codex-runtimes\codex-primary-runtime\dependencies\python\python.exe"
if not "%~1"=="" goto path_set
if exist "%~dp0local_data\logs\lognew0154\" set "INPUT=%~dp0local_data\logs\lognew0154"
if exist "%~dp0local_data\logs\lognew0154_jryr\" set "INPUT=%~dp0local_data\logs\lognew0154_jryr"
goto discover
:path_set
set "INPUT=%~1"
:discover
if not exist "%BUNDLED%" goto check_py
"%BUNDLED%" -B -X utf8 -c "import sys, tkinter; sys.exit(sys.version_info < (3, 10))" >nul 2>&1
if not errorlevel 1 goto bundled
:check_py
where.exe py.exe >nul 2>&1
if errorlevel 1 goto check_python
py.exe -3 -B -X utf8 -c "import sys, tkinter; sys.exit(sys.version_info < (3, 10))" >nul 2>&1
if not errorlevel 1 goto use_py
:check_python
where.exe python.exe >nul 2>&1
if errorlevel 1 goto no_python
python.exe -B -X utf8 -c "import sys, tkinter; sys.exit(sys.version_info < (3, 10))" >nul 2>&1
if errorlevel 1 goto no_python
python.exe -B -X utf8 "%SCRIPT%" "%INPUT%"
goto result
:use_py
py.exe -3 -B -X utf8 "%SCRIPT%" "%INPUT%"
goto result
:bundled
"%BUNDLED%" -B -X utf8 "%SCRIPT%" "%INPUT%"
goto result
:no_python
chcp 65001 >nul
echo 找不到带 Tkinter �?Python 3.10 或更高版本�?
echo 请安�?Python，并在安装时勾�?Tcl/Tk�?
pause
exit /b 2
:result
set "RESULT=%ERRORLEVEL%"
if not "%RESULT%"=="0" pause
exit /b %RESULT%

@echo off
setlocal
set "IMTS_PACKAGE=%~dp0imts_csharp\artifacts\win-x64\IMTS.LogWorkbench.exe"
if not exist "%IMTS_PACKAGE%" (
  echo Trial package is missing: "%IMTS_PACKAGE%"
  pause
  exit /b 1
)
powershell.exe -NoLogo -NoProfile -Command "function HashFile([string]$path){$stream=[IO.File]::OpenRead($path); $sha=[Security.Cryptography.SHA256]::Create(); try { [BitConverter]::ToString($sha.ComputeHash($stream)) } finally { $stream.Dispose(); $sha.Dispose() }}; $ErrorActionPreference='Stop'; try { $dir=Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'IMTS-Trend-Trial'; [void][IO.Directory]::CreateDirectory($dir); $exe=Join-Path $dir 'IMTS.LogWorkbench.exe'; $hash=(HashFile $env:IMTS_PACKAGE); if(-not [IO.File]::Exists($exe) -or (HashFile $exe) -ne $hash){ $stage=Join-Path $dir ([guid]::NewGuid().ToString('N')+'.tmp'); try { [IO.File]::Copy($env:IMTS_PACKAGE,$stage); if((HashFile $stage) -ne $hash){throw 'The copied trial failed its checksum.'}; if([IO.File]::Exists($exe)){[IO.File]::Replace($stage,$exe,$null)}else{[IO.File]::Move($stage,$exe)} } finally { if([IO.File]::Exists($stage)){[IO.File]::Delete($stage)} } }; $info=New-Object System.Diagnostics.ProcessStartInfo; $info.FileName=$exe; $info.WorkingDirectory=$dir; $info.UseShellExecute=$false; $p=[Diagnostics.Process]::Start($info); if($p.WaitForExit(2500)){throw ('The trial closed during startup (exit code '+$p.ExitCode+').')} } catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }"
if errorlevel 1 (
  pause
  exit /b 1
)
exit /b 0

param([Parameter(Mandatory)][string]$Exe,[switch]$Safe)
$ErrorActionPreference='Stop'
$exePath=(Resolve-Path -LiteralPath $Exe).Path
$env:IMTS_STARTUP_LOG_PATH=Join-Path $env:TEMP ('imts-start-test-'+[guid]::NewGuid().ToString('N')+'.log')
$mode=if($Safe){'--safe-start'}else{'--diagnostic'}
$p=Start-Process -FilePath $exePath -ArgumentList $mode -WorkingDirectory (Split-Path $exePath) -PassThru
try {
    for($i=0;$i -lt 60;$i++){
        Start-Sleep -Milliseconds 250
        $p.Refresh()
        if($p.HasExited){throw "Unexpected exit $($p.ExitCode)"}
        if((Test-Path -LiteralPath $env:IMTS_STARTUP_LOG_PATH) -and (Get-Content -LiteralPath $env:IMTS_STARTUP_LOG_PATH -Raw) -match 'FRAME_RENDERED'){break}
    }
    if($p.MainWindowHandle -eq 0){throw 'No main window'}
    $log=Get-Content -LiteralPath $env:IMTS_STARTUP_LOG_PATH -Raw
    foreach($stage in 'MANAGED_ENTRY','WINDOW_CONSTRUCT_BEGIN','WINDOW_HANDLE_CREATED','WINDOW_LOADED','SHOW_RETURNED','FRAME_RENDERED'){
        if($log -notmatch $stage){throw "Missing $stage"}
    }
    if($Safe -and $log -notmatch 'config=off; renderer=software'){throw 'Safe mode did not isolate config and hardware rendering'}
    if($log -match 'FATAL|LOAD_LOG_BEGIN'){throw 'Unexpected exception or switch interpreted as a log path'}
    $log
} finally {
    if(!$p.HasExited){if(!$p.CloseMainWindow() -or !$p.WaitForExit(3000)){Stop-Process -InputObject $p}}
}

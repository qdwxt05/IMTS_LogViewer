param([string]$ProjectRoot=(Join-Path $PSScriptRoot '..'))
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath $ProjectRoot).Path
$icon=Join-Path $root '1.ico'
if(!(Test-Path -LiteralPath $icon -PathType Leaf)){$icon=Join-Path $root 'src/1.ico'}
if(!(Test-Path -LiteralPath $icon -PathType Leaf)){throw 'Project 1.ico not found.'}
$iconLocation="$icon,0"
$releases=Join-Path $root 'local_data/releases'
$shell=New-Object -ComObject WScript.Shell
function Test-ReleaseFile([string]$directory,[string]$name){
    $file=Get-Item -LiteralPath (Join-Path $directory $name) -ErrorAction SilentlyContinue
    return ($file -is [IO.FileInfo] -and $file.Length -gt 0)
}
foreach($edition in 'Python','CSharp'){
    $directory=Join-Path $releases $edition
    $candidates=if(Test-Path -LiteralPath $directory -PathType Container){
        foreach($folder in Get-ChildItem -LiteralPath $directory -Directory){
            if($folder.Name -notmatch '^V(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$'){continue}
            $version=$null
            if(![version]::TryParse($folder.Name.Substring(1),[ref]$version)){continue}
            $exe=if($edition -eq 'CSharp'){'IMTS.LogWorkbench.exe'}else{"IMTS_日志分析软件_$($folder.Name).exe"}
            if(!(Test-ReleaseFile $folder.FullName $exe)){continue}
            if($edition -eq 'CSharp' -and (!(Test-ReleaseFile $folder.FullName 'coreclr.dll') -or !(Test-ReleaseFile $folder.FullName 'PresentationFramework.dll'))){continue}
            [pscustomobject]@{Version=$version; Directory=$folder.FullName; Target=(Join-Path $folder.FullName $exe)}
        }
    }
    $latest=$candidates | Sort-Object -Property Version -Descending | Select-Object -First 1
    if(!$latest){Write-Warning "$edition has no runnable local release; existing shortcut was not changed.";continue}
    $path=Join-Path $root "IMTS $edition.lnk"
    $link=$shell.CreateShortcut($path)
    $link.TargetPath=$latest.Target
    $link.WorkingDirectory=$latest.Directory
    $link.Arguments=''
    $link.IconLocation=$iconLocation
    $link.Description="IMTS $edition V$($latest.Version)"
    $link.Save()
    $saved=$shell.CreateShortcut($path)
    if($saved.TargetPath -ne $latest.Target -or $saved.WorkingDirectory -ne $latest.Directory -or $saved.Arguments -or $saved.IconLocation -ne $iconLocation){throw "Could not verify $path"}
    Write-Host "$path -> $($saved.TargetPath)"
}

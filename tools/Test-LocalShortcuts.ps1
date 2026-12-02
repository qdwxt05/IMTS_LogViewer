$ErrorActionPreference='Stop'
$helper=Join-Path $PSScriptRoot 'Update-LocalShortcuts.ps1'
$fixture=Join-Path ([IO.Path]::GetTempPath()) ('imts-shortcuts-'+[guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($fixture)
function Add-Files($relative,[string[]]$files){
    $dir=Join-Path $fixture ('local_data/releases/'+$relative)
    [void][IO.Directory]::CreateDirectory($dir)
    foreach($file in $files){[IO.File]::WriteAllText((Join-Path $dir $file),'fixture')}
}
function Assert-Link($edition,$relative,$icon=(Join-Path $fixture '1.ico')){
    $shortcut=$shell.CreateShortcut((Join-Path $fixture "IMTS $edition.lnk"))
    $target=Join-Path $fixture ('local_data/releases/'+$relative.Replace('/','\'))
    if($shortcut.IconLocation -ne "$icon,0"){throw "$edition icon mismatch: $($shortcut.IconLocation) versus $icon,0"}
    if($shortcut.TargetPath -ne $target -or $shortcut.WorkingDirectory -ne [IO.Path]::GetDirectoryName($target) -or $shortcut.Arguments){
        throw "$edition target mismatch: $($shortcut.TargetPath) versus $target"
    }
}
try {
    $repo=Split-Path $PSScriptRoot -Parent
    $asset=Join-Path $repo '1.ico'
    if(!(Test-Path -LiteralPath $asset -PathType Leaf)){$asset=Join-Path $repo 'src/1.ico'}
    Copy-Item -LiteralPath $asset -Destination $fixture
    $cs=@('IMTS.LogWorkbench.exe','coreclr.dll','PresentationFramework.dll')
    Add-Files 'Python/V2.1.9' @('IMTS_日志分析软件_V2.1.9.exe')
    Add-Files 'Python/V2.1.10' @('IMTS_日志分析软件_V2.1.10.exe')
    Add-Files 'Python/V99.0.0' @('SSHLogDownloader-win-x64.exe')
    Add-Files 'CSharp/V2.0.9' $cs
    Add-Files 'CSharp/V2.0.10' $cs
    Add-Files 'CSharp/V100.0.0' @('IMTS.LogWorkbench.exe')
    Add-Files 'CSharp/Trial' $cs
    $shell=New-Object -ComObject WScript.Shell
    & $helper -ProjectRoot $fixture
    Assert-Link Python 'Python/V2.1.10/IMTS_日志分析软件_V2.1.10.exe'
    Assert-Link CSharp 'CSharp/V2.0.10/IMTS.LogWorkbench.exe'
    Add-Files 'CSharp/V2.0.11' $cs
    & $helper -ProjectRoot $fixture
    Assert-Link Python 'Python/V2.1.10/IMTS_日志分析软件_V2.1.10.exe'
    Assert-Link CSharp 'CSharp/V2.0.11/IMTS.LogWorkbench.exe'
    Add-Files 'Python/V2.2.0' @('IMTS_日志分析软件_V2.2.0.exe')
    & $helper -ProjectRoot $fixture
    Assert-Link Python 'Python/V2.2.0/IMTS_日志分析软件_V2.2.0.exe'
    Assert-Link CSharp 'CSharp/V2.0.11/IMTS.LogWorkbench.exe'
    $src=Join-Path $fixture 'src'
    [void][IO.Directory]::CreateDirectory($src)
    Move-Item -LiteralPath (Join-Path $fixture '1.ico') -Destination $src
    & $helper -ProjectRoot $fixture
    Assert-Link Python 'Python/V2.2.0/IMTS_日志分析软件_V2.2.0.exe' (Join-Path $src '1.ico')
    Assert-Link CSharp 'CSharp/V2.0.11/IMTS.LogWorkbench.exe' (Join-Path $src '1.ico')
    'PASS: complete releases, numeric ordering, retargeting, and project icons in both layouts'
} finally {
    $target=(Resolve-Path -LiteralPath $fixture).Path
    $temp=[IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')+'\'
    if($target.StartsWith($temp,[StringComparison]::OrdinalIgnoreCase) -and (Split-Path $target -Leaf) -match '^imts-shortcuts-[0-9a-f]{32}$'){
        Remove-Item -LiteralPath $target -Recurse -Force
    }
}

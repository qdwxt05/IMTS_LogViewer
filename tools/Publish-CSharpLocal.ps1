param([string]$Dotnet='dotnet')
$ErrorActionPreference='Stop'
$repo=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$desktop=Join-Path $repo 'imts_csharp/Desktop'
$project=Join-Path $desktop 'Desktop.csproj'
$branch=(& git -C $repo branch --show-current)
if($LASTEXITCODE -or $branch -ne 'main/csharp-net8'){throw 'Use the main/csharp-net8 branch.'}
[xml]$projectXml=Get-Content -LiteralPath $project -Raw -Encoding UTF8
$version=[string]($projectXml.Project.PropertyGroup.Version | Where-Object {$_})
if($version -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$'){throw 'Invalid version in Desktop.csproj.'}
$local=Join-Path $repo 'local_data/releases/CSharp'
$release=Join-Path $local 'release'
$versionDir=Join-Path $local "V$version"
$base='IMTS_LogViewer'
$zip=Join-Path $release "$base.zip"
$manifest=Join-Path $release 'latest-cs.json'
if(Test-Path -LiteralPath $versionDir){throw "Version $version already exists. No files changed."}
[void][IO.Directory]::CreateDirectory($release)
$stage=Join-Path $local ('.stage-'+[guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($stage)
$payload=Join-Path $stage $base
$stageZip=Join-Path $stage "$base.zip"
try {
    & $Dotnet publish $project -c Release -r win-x64 --self-contained true -p:RuntimeFrameworkVersion=8.0.34 -p:PublishSingleFile=false -p:DebugType=none -p:DebugSymbols=false -o $payload
    if($LASTEXITCODE){throw "dotnet publish failed ($LASTEXITCODE)."}
    foreach($script in 'Start-Safe.cmd','IMTS_HostDiag.cmd'){Copy-Item -LiteralPath (Join-Path $desktop $script) -Destination $payload}
    foreach($file in 'IMTS.LogWorkbench.exe','更新日志.md','使用说明.md','coreclr.dll','PresentationFramework.dll'){
        if(!(Test-Path -LiteralPath (Join-Path $payload $file) -PathType Leaf)){throw "Missing publication file: $file"}
    }
    foreach($doc in '更新日志.md','使用说明.md'){
        if((Get-Item -LiteralPath (Join-Path $payload $doc)).Length -le 0){throw "Bundled doc $doc is empty."}
    }
    Add-Type -AssemblyName System.IO.Compression,System.IO.Compression.FileSystem
    $outZip=[IO.Compression.ZipFile]::Open($stageZip,[IO.Compression.ZipArchiveMode]::Create)
    try {
        $prefix=$payload.TrimEnd('\','/')
        foreach($item in Get-ChildItem -LiteralPath $payload -Recurse -File){
            $rel=$item.FullName.Substring($prefix.Length+1).Replace('\','/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($outZip,$item.FullName,"$base/$rel",[IO.Compression.CompressionLevel]::Optimal)
        }
    } finally {$outZip.Dispose()}
    $archive=[IO.Compression.ZipFile]::OpenRead($stageZip)
    try {
        if(!$archive.GetEntry("$base/IMTS.LogWorkbench.exe")){throw 'Invalid ZIP root.'}
        foreach($doc in '更新日志.md','使用说明.md'){
            $docEntry=$archive.GetEntry("$base/$doc")
            if(!$docEntry -or $docEntry.Length -le 0){throw "Invalid ZIP: missing non-empty $base/$doc alongside IMTS.LogWorkbench.exe."}
        }
    }finally{$archive.Dispose()}
    $hash=(Get-FileHash -LiteralPath $stageZip -Algorithm SHA256).Hash.ToLowerInvariant()
    $zipSize=(Get-Item -LiteralPath $stageZip).Length
    [IO.Directory]::Move($payload,$versionDir)
    if(Test-Path -LiteralPath $zip){Remove-Item -LiteralPath $zip -Force}
    [IO.File]::Move($stageZip,$zip)
    [IO.Directory]::Delete($stage,$false)
    $meta=[ordered]@{version=$version;tag="CS_V$version";asset="$base.zip";size=$zipSize;sha256=$hash} | ConvertTo-Json -Depth 3
    [IO.File]::WriteAllText($manifest,$meta+"`n",(New-Object System.Text.UTF8Encoding($false)))
    Add-Content -LiteralPath (Join-Path $local 'SHA256SUMS.txt') -Value "$hash  release/$base.zip # V$version" -Encoding utf8
    & (Join-Path $PSScriptRoot 'Update-LocalShortcuts.ps1') -ProjectRoot $repo
    Get-Item -LiteralPath $versionDir,$zip,$manifest
} catch {
    if(Test-Path -LiteralPath $stage){Write-Warning "Staged files retained at $stage"}
    throw
}

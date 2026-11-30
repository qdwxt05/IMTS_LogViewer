param([switch]$Apply)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$prefix = $root.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
$names = @(
    'src\log_csv_tool\__pycache__',
    'src\release_tools\__pycache__',
    'src\log_csv_tool\tests\__pycache__',
    'src\release_tools\tests\__pycache__',
    'src\ssh_log_downloader\__pycache__',
    'src\ssh_log_downloader\tests\__pycache__',
    '.github\scripts\__pycache__',
    'tmpak6u6dl4'
)
$names += Get-ChildItem -LiteralPath $root -Directory -Filter 'pip-*' -ErrorAction SilentlyContinue |
    ForEach-Object { $_.Name }
foreach ($name in $names) {
    $path = [IO.Path]::GetFullPath((Join-Path $root $name))
    if (-not $path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Path escaped the repository: $path"
    }
    if (-not (Test-Path -LiteralPath $path)) {
        continue
    }
    if ($Apply) {
        Remove-Item -LiteralPath $path -Recurse -Force
        Write-Output "Removed $path"
    } else {
        Write-Output $path
    }
}

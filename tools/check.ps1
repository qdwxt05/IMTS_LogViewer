param(
    [switch]$SkipSsh
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$python = Join-Path $root 'local_data\venv-ssh\Scripts\python.exe'
if (-not (Test-Path -LiteralPath $python)) {
    $python = Join-Path $env:USERPROFILE '.cache\codex-runtimes\codex-primary-runtime\dependencies\python\python.exe'
}
if (-not (Test-Path -LiteralPath $python)) {
    throw 'Python 3.10+ with Tkinter was not found.'
}

Push-Location $root
try {
    $env:PYTHONPATH = 'src;src\log_csv_tool\tests'
    & $python -B -m unittest discover -s src\log_csv_tool\tests -q
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $env:PYTHONPATH = 'src;src\log_csv_tool\tests'
    & $python -B -m unittest discover -s src\release_tools\tests -q
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $env:PYTHONPATH = 'src\log_csv_tool\tests'
    & $python -B -m unittest discover -s .github\scripts -q
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    if (-not $SkipSsh) {
        $sshPython = Join-Path $root 'local_data\venv-ssh\Scripts\python.exe'
        if (-not (Test-Path -LiteralPath $sshPython)) {
            throw 'SSH test runtime missing: local_data\venv-ssh'
        }
        $env:PYTHONPATH = 'src\ssh_log_downloader'
        & $sshPython -B -m unittest discover -s src\ssh_log_downloader\tests -q
        exit $LASTEXITCODE
    }
} finally {
    Pop-Location
}

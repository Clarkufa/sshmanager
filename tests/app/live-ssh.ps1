# Remote Manager 2.0 live SSH test against the tests/vnc bench (ssh on 127.0.0.1:2224, user tester):
# the host-key question appears in the terminal, the saved password goes through askpass, a command runs.
# Uses a temporary ssh folder (never ~/.ssh); the test password is stored only while the test runs.
#   pwsh tests/app/live-ssh.ps1 [-Exe path] [-Port 2224]
param([string]$Exe, [int]$Port = 2224, [string]$Password = 'Vnc-Test-2026')
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '../..')
if (-not $Exe) {
    $name = if ($IsWindows -or $env:OS -eq 'Windows_NT') { 'RemoteManager.exe' } else { 'RemoteManager' }
    $Exe = Get-ChildItem (Join-Path $root 'app/RemoteManager.App/bin') -Recurse -File -Filter $name | Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
}
$work = Join-Path ([IO.Path]::GetTempPath()) ('rm-live-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force (Join-Path $work 'ssh'), (Join-Path $work 'settings') | Out-Null
$known = (Join-Path $work 'ssh/known_hosts') -replace '\\', '/'
@"
Host rm-bench
    HostName 127.0.0.1
    Port $Port
    User tester
    UserKnownHostsFile "$known"
    StrictHostKeyChecking ask
    PubkeyAuthentication no
    PreferredAuthentications password
"@ | Set-Content -NoNewline (Join-Path $work 'ssh/config')
$report = Join-Path $work 'report.txt'
$env:RM_TEST_PASSWORD = $Password
try { & $Exe --ssh-dir (Join-Path $work 'ssh') --settings-dir (Join-Path $work 'settings') --no-status --ssh-live-test $report | Out-Null }
finally { Remove-Item Env:RM_TEST_PASSWORD }
if (-not (Test-Path $report)) { throw 'The live test wrote no report.' }
Get-Content $report
$shot = [IO.Path]::ChangeExtension($report, '.png')
if (Test-Path $shot) { Copy-Item $shot (Join-Path ([IO.Path]::GetTempPath()) 'rm-live-ssh.png') }
$lost = Join-Path $work 'lost.png'
if (Test-Path $lost) { Copy-Item $lost (Join-Path ([IO.Path]::GetTempPath()) 'rm-live-ssh-lost.png') }
$failed = Select-String -Path $report -Pattern '^FAIL'
Remove-Item -Recurse -Force $work
if ($failed) { exit 1 }

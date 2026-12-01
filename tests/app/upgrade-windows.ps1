# The 1.x → 2.0 update on Windows, done by the 1.x program itself (UpdateWorker.Apply in src/AppUpdates.cs, the
# step that runs after it downloaded and checked the file): an installed 1.x gets SshManagerSetup.msi of 2.0, a
# portable 1.x gets SshManager.exe of 2.0. Needs `gh` (downloads the 1.x release) and changes the current user's
# installation, so it runs on CI machines only.
#   pwsh tests/app/upgrade-windows.ps1 -New build/app-release -From v1.20.0 -To 2.0.0
param([Parameter(Mandatory)] [string]$New, [string]$From = 'v1.20.0', [Parameter(Mandatory)] [string]$To)
$ErrorActionPreference = 'Stop'
$New = (Resolve-Path $New).Path
$old = Join-Path ([IO.Path]::GetTempPath()) ('rm-old-' + [guid]::NewGuid().ToString('N'))
gh release download $From --repo Clarkufa/sshmanager --pattern SshManagerSetup.msi --pattern SshManager.exe --dir $old
$failed = @()
function Check([string]$What, [bool]$Ok) { Write-Host (($(if ($Ok) { 'ok   ' } else { 'FAIL ' })) + $What); if (-not $Ok) { $script:failed += $What } }

function Invoke-Worker([string]$Worker, [string]$Payload, [string]$Destination, [string]$Kind) {
    # The stage folder the 1.x updater uses, the payload under its release name and the 1.x program as the worker.
    $stage = Join-Path ([IO.Path]::GetTempPath()) ('SSHManager-Updates\' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force $stage | Out-Null
    Copy-Item $Worker (Join-Path $stage 'SshManagerUpdater.exe')
    Copy-Item $Payload (Join-Path $stage (Split-Path -Leaf $Payload))
    $digest = (Get-FileHash $Payload -Algorithm SHA256).Hash.ToLowerInvariant()
    $gone = Start-Process cmd -ArgumentList '/c', 'exit' -PassThru -WindowStyle Hidden; $gone.WaitForExit()   # an app that has already closed
    # (not $worker: PowerShell names ignore case, and the [string] parameter $Worker would swallow the process)
    $run = Start-Process (Join-Path $stage 'SshManagerUpdater.exe') -PassThru -WorkingDirectory $stage `
        -ArgumentList '--apply-update', $gone.Id, '0', "`"$Destination`"", "v$To", $digest, $Kind, 'default'
    if (-not $run.WaitForExit(300000)) { $run.Kill(); return 'timeout' }
    return $run.ExitCode
}

function Stop-Started() { Get-Process SshManager -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 2 }

# Installed: 1.x MSI, then the 2.0 MSI through the 1.x worker.
$msi = Start-Process msiexec -ArgumentList '/i', "`"$old\SshManagerSetup.msi`"", '/qn' -PassThru -Wait
$installed = Join-Path $env:LOCALAPPDATA 'Programs\SSH Manager\SshManager.exe'
Check "1.x installed (msiexec $($msi.ExitCode))" ((Test-Path $installed) -and (Get-Item $installed).VersionInfo.FileVersion -like '1.*')
$code = Invoke-Worker $installed (Join-Path $New 'SshManagerSetup.msi') $installed 'msi'
Start-Sleep 3
$info = (Get-Item $installed).VersionInfo
Check "MSI update by 1.x (worker $code): now $($info.ProductName) $($info.FileVersion)" ($code -eq 0 -and $info.FileVersion -eq "$To.0" -and $info.ProductName -eq 'SSH Manager')
Check 'the installed path is still registered' ((Get-ItemProperty 'HKCU:\Software\SshManager\Installer').InstallPath -eq $installed)
Check 'the updated app was started' ($null -ne (Get-Process SshManager -ErrorAction SilentlyContinue))
Stop-Started
$self = Start-Process $installed -ArgumentList '--pty-selftest' -PassThru -Wait
Check "2.0 runs from the installed path (self-test $($self.ExitCode))" ($self.ExitCode -eq 0)

# The updater of this version (its own --apply-update helper) runs msiexec over the installed copy: an invalid
# command line (2.0.0–2.0.2 quoted INSTALLDIR wrongly, code 1639) fails here.
$code = Invoke-Worker (Join-Path $New 'SshManager.exe') (Join-Path $New 'SshManagerSetup.msi') $installed 'msi'
Start-Sleep 3
Stop-Started
Check "MSI update by this version's own updater (helper $code)" ($code -eq 0 -and (Get-Item $installed).VersionInfo.FileVersion -eq "$To.0")

# Portable: 1.x SshManager.exe replaced by the 2.0 one through the 1.x worker.
$folder = Join-Path ([IO.Path]::GetTempPath()) ('rm-portable-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $folder | Out-Null
$portable = Join-Path $folder 'SshManager.exe'
Copy-Item "$old\SshManager.exe" $portable
$code = Invoke-Worker $portable (Join-Path $New 'SshManager.exe') $portable 'portable'
Start-Sleep 3
Stop-Started
Check "portable update by 1.x (worker $code)" ($code -eq 0 -and (Get-FileHash $portable).Hash -eq (Get-FileHash (Join-Path $New 'SshManager.exe')).Hash)

if ($failed) { exit 1 }

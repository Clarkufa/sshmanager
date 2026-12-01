# Remote Manager 2.0 for Windows with the 1.x file names, so installed 1.x copies update to it:
#   SshManager.exe       portable, single file, product name «SSH Manager», file version X.Y.Z.0
#   SshManagerSetup.msi  per-user installer from installer/package.py (same UpgradeCode, path and registry keys as 1.x)
# The embedded RDP desktop needs the FreeRDP worker from native/rdp/build.ps1.
#   pwsh app/packaging/windows.ps1 -Version 2.0.0 -Output build/app-release [-Python path\to\python.exe]
param(
    [Parameter(Mandatory)] [string]$Version,
    [string]$Output = 'build/app-release',
    [string]$Python = 'python',
    # Betas ship the portable EXE only: an MSI of 2.0.0-beta.N would carry the same installer version as 2.0.0.
    [switch]$NoMsi
)
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '../..')
$Output = (New-Item -ItemType Directory -Force $Output).FullName
$rdp = & (Join-Path $root 'native/rdp/build.ps1') -BuildDirectory (Join-Path $root 'build/freerdp-deps')
$publish = Join-Path $Output 'publish-win-x64'
Remove-Item -Recurse -Force $publish -ErrorAction SilentlyContinue
dotnet publish (Join-Path $root 'app/RemoteManager.App') -c Release -r win-x64 --self-contained `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:PublishTrimmed=true -p:TrimMode=partial -p:Version=$Version `
    "-p:RdpWorkerX64=$($rdp.Executables.x64)" "-p:RdpWorkerX86=$($rdp.Executables.x86)" "-p:RdpLicenses=$($rdp.Licenses)" `
    -o $publish -nologo
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
$exe = Join-Path $Output 'SshManager.exe'
Copy-Item (Join-Path $publish 'RemoteManager.exe') $exe -Force
$info = (Get-Item $exe).VersionInfo
$numeric = ($Version -split '-')[0]   # file versions have no beta suffix
if ($info.ProductName -ne 'SSH Manager' -or $info.FileVersion -ne "$numeric.0") { throw "SshManager.exe has product «$($info.ProductName)», version $($info.FileVersion)." }
& $exe --pty-selftest | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'The PTY self-test failed.' }
if (-not $NoMsi) {
    & $Python (Join-Path $root 'installer/package.py') $exe (Join-Path $Output 'SshManagerSetup.msi') "$numeric.0"
    if ($LASTEXITCODE -ne 0) { throw 'The MSI build failed.' }
}
Get-ChildItem $Output -File | Select-Object Name, Length | Format-Table | Out-Host

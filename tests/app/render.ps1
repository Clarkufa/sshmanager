# Remote Manager 2.0: screenshots of the main window, the palette and the dialogs in light and dark themes at
# 100/125/150/200 % (a 1920x1080 screen in device-independent pixels), plus the dialog save test.
# Demo data only (app/demo); never the user's ~/.ssh or settings.
#   pwsh tests/app/render.ps1 [-Exe path\to\RemoteManager(.exe)] [-Out folder]
param(
    [string]$Exe,
    # Also the dark theme (off by default: the light one covers the layout; colours rarely change).
    [switch]$Dark,
    [string]$Out = (Join-Path ([IO.Path]::GetTempPath()) 'rm-shots/matrix')
)
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '../..')
if (-not $Exe) {
    $name = if ($IsWindows -or $env:OS -eq 'Windows_NT') { 'RemoteManager.exe' } else { 'RemoteManager' }
    $Exe = Get-ChildItem (Join-Path $root 'app/RemoteManager.App/bin') -Recurse -File -Filter $name | Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $Exe) { throw 'Build app/RemoteManager.App first.' }
Remove-Item -Recurse -Force $Out -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $Out | Out-Null
$demoSsh = Join-Path $root 'app/demo/ssh'
$demoSettings = Join-Path $root 'app/demo/settings'
$scales = [ordered]@{ '100' = @(1920, 1080, '1'); '125' = @(1536, 864, '1.25'); '150' = @(1280, 720, '1.5'); '200' = @(960, 560, '2') }
$failed = @()

function Invoke-Shot([string]$Name, [string[]]$Extra) {
    $settings = Join-Path $Out ".settings-$Name"
    Copy-Item -Recurse $demoSettings $settings
    $png = Join-Path $Out "$Name.png"
    & $Exe --ssh-dir $demoSsh --settings-dir $settings --no-status --screenshot $png @Extra | Out-Null
    Remove-Item -Recurse -Force $settings
    if (-not (Test-Path $png) -or (Get-Item $png).Length -lt 10000) { $script:failed += "no screenshot: $Name" }
}

foreach ($theme in @('light') + @(if ($Dark) { 'dark' })) {
    $themeArgs = if ($theme -eq 'dark') { @('--dark') } else { @() }
    foreach ($scale in $scales.Keys) {
        $w, $h, $s = $scales[$scale]
        $size = @('--size', "${w}x$h", '--scale', $s)
        Invoke-Shot "main-$theme-$scale" ($size + $themeArgs)
        Invoke-Shot "palette-$theme-$scale" ($size + $themeArgs + @('--palette', 'web'))
        foreach ($dialog in 'server', 'edit', 'rdp', 'settings', 'import', 'hosts') { Invoke-Shot "dialog-$dialog-$theme-$scale" ($size + @('--dialog', $dialog) + $themeArgs) }
    }
}

# Add, rename and delete servers through the dialogs, on copies of the demo files.
$work = Join-Path $Out '.save'
Copy-Item -Recurse $demoSsh (Join-Path $work 'ssh')
Copy-Item -Recurse $demoSettings (Join-Path $work 'settings')
$report = Join-Path $Out 'save-test.txt'
& $Exe --ssh-dir (Join-Path $work 'ssh') --settings-dir (Join-Path $work 'settings') --no-status --save-test $report | Out-Null
Remove-Item -Recurse -Force $work
if (-not (Test-Path $report)) { $failed += 'save test wrote no report' }
else { $failed += Get-Content $report | Where-Object { $_ -like 'FAIL*' } }

$count = (Get-ChildItem $Out -Filter *.png).Count
Write-Host "$count screenshots in $Out"
if ($failed) { $failed | ForEach-Object { Write-Host $_ }; exit 1 }
Write-Host 'save test: all checks passed'

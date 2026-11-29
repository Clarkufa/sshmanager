param(
    [Parameter(Mandatory)] [string] $Exe,
    [int] $Port = 2224,
    [string] $Container = 'sshm-vnc',
    [string] $Distro = 'Ubuntu'
)
# A server file opened for editing: saved copies go back to the server (keeping permissions), and a file changed on the
# server meanwhile is reported as a conflict and left alone. Uses a temporary key, ssh config and known_hosts.
$ErrorActionPreference = 'Stop'
$failures = 0
function Check([string] $label, [bool] $ok) {
    if ($ok) { "ok    $label" } else { "FAIL  $label"; $script:failures++ }
}
function Server([string] $command) { wsl.exe -d $Distro -e docker exec -u tester $Container sh -c $command }
function ServerText([string] $path) {
    [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String((Server "base64 -w0 $path")))
}

$NP = [Reflection.BindingFlags]'Instance,Public,NonPublic'
$asm = [Reflection.Assembly]::LoadFrom((Resolve-Path $Exe))
function T([string] $name) { $asm.GetType("SshManager.$name", $true) }

$dir = Join-Path ([IO.Path]::GetTempPath()) ('sshm-edit-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $dir | Out-Null
try {
    $key = Join-Path $dir 'id_ed25519'
    & ssh-keygen.exe -q -t ed25519 -N '""' -f $key | Out-Null
    if (-not (Test-Path $key)) { & ssh-keygen.exe -q -t ed25519 -N '' -f $key | Out-Null }
    $public = (Get-Content "$key.pub" -Raw).Trim()
    Server "mkdir -p ~/.ssh && chmod 700 ~/.ssh && grep -qF '$public' ~/.ssh/authorized_keys 2>/dev/null || echo '$public' >> ~/.ssh/authorized_keys; chmod 600 ~/.ssh/authorized_keys"
    $config = Join-Path $dir 'config'
    $slash = { param($p) $p.Replace('\', '/') }
    @"
Host edit-test
    HostName 127.0.0.1
    Port $Port
    User tester
    IdentityFile "$(& $slash $key)"
    IdentitiesOnly yes
    BatchMode yes
    UserKnownHostsFile "$(& $slash (Join-Path $dir 'known_hosts'))"
    StrictHostKeyChecking accept-new
"@ | Set-Content -LiteralPath $config -Encoding ascii

    $remotePath = '/home/tester/правка.txt'
    $original = "Исходный текст`nстрока 2`n"
    $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($original))
    Server "printf %s $encoded | base64 -d > '$remotePath' && chmod 640 '$remotePath'"

    $target = (T 'PasswordTarget').GetMethod('From', [Type[]]@([string], [string], [string], [string])).Invoke($null, @('edit-test', '127.0.0.1', 'tester', "$Port"))
    if ($null -eq $target) { throw 'PasswordTarget.From returned nothing.' }
    $client = [Activator]::CreateInstance((T 'SftpClient'), $NP, $null, [object[]]@('edit-test', $target.psobject.BaseObject, [string]$config), $null)
    $client.Initialize()

    $editsType = T 'RemoteEdits'
    $edit = $editsType.GetMethod('Prepare').Invoke($null, @($remotePath, 'правка.txt'))
    $stream = [IO.File]::Create($edit.LocalPath)
    try { $client.Download($remotePath, $stream, [Action[long, long]] { param($d, $t) }, [Threading.CancellationToken]::None) }
    finally { $stream.Dispose() }
    Check 'download keeps Cyrillic' ([IO.File]::ReadAllText($edit.LocalPath, [Text.Encoding]::UTF8) -eq $original)

    $edits = [Activator]::CreateInstance($editsType)
    $editsType.GetMethod('Start').Invoke($edits, @($edit, $client.Info($remotePath)))
    $script:events = @()
    $upload = {
        param($item)
        $current = $client.Info($item.RemotePath)
        if ($item.ChangedOnServer($current)) {
            $script:events += 'conflict'
            $editsType.GetMethod('Complete').Invoke($edits, @($item, $false, $true, $current))
        } else {
            $ask = [Management.Automation.LanguagePrimitives]::ConvertTo({ param($a, $b) 'Cancel' },
                [Func`3].MakeGenericType([string], [bool], (T 'FileConflict')))
            $transfers = [Activator]::CreateInstance((T 'SftpTransfers'), $NP, $null, [object[]]@($client.psobject.BaseObject,
                [Threading.CancellationToken]::None, $ask, [Action[string, long, long]] { param($a, $b, $c) }), $null)
            $transfers.Put($item.LocalPath, $item.RemotePath, $true, $current.Permissions)
            $script:events += 'saved'
            $editsType.GetMethod('Complete').Invoke($edits, @($item, $true, $false, $client.Info($item.RemotePath)))
        }
        $true
    }
    $funcType = [Func`2].MakeGenericType((T 'RemoteEdit'), [bool])
    $editsType.GetField('Upload').SetValue($edits, [Management.Automation.LanguagePrimitives]::ConvertTo($upload, $funcType))
    $checkMethod = $editsType.GetMethod('Check', $NP)
    $now = [DateTime]::UtcNow
    function Tick([double] $seconds) { $checkMethod.Invoke($edits, @($now.AddSeconds($seconds))) }

    Tick 0
    Check 'unchanged copy is not uploaded' ($script:events.Count -eq 0)
    $edited = "Изменено в редакторе`nстрока 2`n"
    Start-Sleep -Milliseconds 50
    [IO.File]::WriteAllText($edit.LocalPath, $edited, (New-Object Text.UTF8Encoding($false)))
    Tick 10
    Check 'change waits for the copy to settle' ($script:events.Count -eq 0 -and @($editsType.GetProperty('Pending').GetValue($edits)).Count -eq 1)
    Tick 11.5
    Check 'settled change is saved' ($script:events -join ',' -eq 'saved')
    Check 'server has the edited text' ((ServerText "'$remotePath'") -eq $edited)
    Check 'permissions are kept' ((Server "stat -c %a '$remotePath'").Trim() -eq '640')
    Check 'nothing pending after save' (@($editsType.GetProperty('Pending').GetValue($edits)).Count -eq 0)

    Server "sleep 1; echo 'с сервера' >> '$remotePath'"
    $serverVersion = ServerText "'$remotePath'"
    [IO.File]::WriteAllText($edit.LocalPath, "Вторая правка`n", (New-Object Text.UTF8Encoding($false)))
    Tick 20
    Tick 21.5
    Check 'server change is reported as a conflict' ($script:events -join ',' -eq 'saved,conflict')
    Check 'server file is left alone' ((ServerText "'$remotePath'") -eq $serverVersion)

    [IO.File]::WriteAllText($edit.LocalPath, "Третья правка`n", (New-Object Text.UTF8Encoding($false)))
    Tick 30
    Tick 31.5
    Check 'after «Нет» the next save compares with the new server state' ($script:events -join ',' -eq 'saved,conflict,saved' -and
        (ServerText "'$remotePath'") -eq "Третья правка`n")
    $client.Dispose()
    $edits.Dispose()
    Remove-Item -LiteralPath (Split-Path $edit.LocalPath) -Recurse -Force
} finally {
    Server "rm -f '/home/tester/правка.txt'"
    Remove-Item -LiteralPath $dir -Recurse -Force -ErrorAction SilentlyContinue
}
"failures: $failures"
if ($failures) { exit 1 }

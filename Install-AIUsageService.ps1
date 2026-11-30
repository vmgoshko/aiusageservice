param([ValidateRange(1024, 65535)][int]$Port = 8770, [switch]$ImportDock, [switch]$NoHttp)
$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'AIUsageService.exe'
if (!(Test-Path -LiteralPath $source)) { throw 'Run this script from the extracted Windows release.' }

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$task = 'AI Usage Service ' + $identity.User.Value
$appDir = Join-Path $env:LOCALAPPDATA 'Programs\AIUsageService'
$app = Join-Path $appDir 'AIUsageService.exe'
$data = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.ai-usage-service'
$lock = Join-Path $data 'instance.lock'
if (Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue) { Stop-ScheduledTask -TaskName $task }

if (Test-Path -LiteralPath $lock) {
    $released = $false
    for ($attempt = 0; $attempt -lt 20; $attempt++) {
        try {
            $handle = [IO.File]::Open($lock, 'Open', 'ReadWrite', 'None')
            $handle.Dispose()
            $released = $true
            break
        } catch [IO.IOException] { Start-Sleep -Milliseconds 250 }
    }
    if (!$released) { throw 'Close the running AI Usage Service before updating.' }
}

New-Item -ItemType Directory -Path $appDir -Force | Out-Null
Get-ChildItem -LiteralPath $PSScriptRoot | Copy-Item -Destination $appDir -Recurse -Force
$arguments = "serve --port $Port"
if ($ImportDock) { $arguments += ' --import-dock' }
if ($NoHttp) { $arguments += ' --no-http' }
$quotedApp = "'" + $app.Replace("'", "''") + "'"
$quotedData = "'" + $data.Replace("'", "''") + "'"
$body = @"
New-Item -ItemType Directory -Path $quotedData -Force | Out-Null
& $quotedApp $arguments *> (Join-Path $quotedData 'service.log')
"@
$body += [Environment]::NewLine + 'exit $LASTEXITCODE'
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($body))
$launcher = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$action = New-ScheduledTaskAction -Execute $launcher -Argument "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand $encoded"
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $identity.Name
$principal = New-ScheduledTaskPrincipal -UserId $identity.Name -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName $task -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
Start-ScheduledTask -TaskName $task
& $app status | Out-Null
if ($LASTEXITCODE -ne 0) { throw "The scheduled task did not start the collector. See $data\service.log." }
Write-Output "Installed: $app"

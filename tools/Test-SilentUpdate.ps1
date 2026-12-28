# Installs the built setup, then updates it the way Spezi does: silently, while Spezi.exe is
# still locked for a moment, and expects Spezi to be running again afterwards.
# Only for disposable machines (CI): it installs Spezi for the current user.
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$target = Join-Path ([IO.Path]::GetTempPath()) 'Spezi update test'
$log = Join-Path ([IO.Path]::GetTempPath()) 'spezi-update.log'
$setup = Start-Process (Join-Path $root 'installer\Spezi-Setup.exe') -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/DIR=`"$target`"" -PassThru
if (!$setup.WaitForExit(180000) -or $setup.ExitCode -ne 0) { throw "Setup failed ($($setup.ExitCode))" }
$exe = Join-Path $target 'Spezi.exe'
$marker = Join-Path $target 'Spezi.dll'
[IO.File]::WriteAllText($marker, 'old')

$lock = [IO.File]::Open($exe, 'Open', 'Read', 'Read')
$update = Start-Process (Join-Path $root 'updater\Spezi-Updater.exe') -ArgumentList '/SILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', '/RELAUNCH=1', "/DIR=`"$target`"", "/LOG=`"$log`"" -PassThru
Start-Sleep 6
if ((Get-Item $marker).Length -ne 3) { throw 'The updater replaced files while Spezi was still closing.' }
$lock.Dispose()
$finished = $update.WaitForExit(180000)
Get-Content $log -Tail 25
if (!$finished -or $update.ExitCode -ne 0) { throw "Update failed ($($update.ExitCode))" }
if ((Get-Item $marker).Length -lt 1000) { throw 'Files were not updated.' }
Start-Sleep 6
$running = @(Get-Process Spezi -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe })
if (!$running.Count) { throw 'Spezi was not started again.' }
Write-Host "Updated and restarted: $($running[0].MainModule.FileVersionInfo.ProductVersion)"
$running | Stop-Process -Force

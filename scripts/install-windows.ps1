param(
    [string]$Source = (Join-Path $PSScriptRoot 'payload'),
    [switch]$NoStart,
    [switch]$AgentOnly,
    [ValidateSet('','Normal','Elevated')]
    [string]$AgentMode = ''
)

$ErrorActionPreference = 'Stop'
$ModeFile = Join-Path (Join-Path $env:APPDATA 'MateMCP') 'agent-run-mode.txt'

if ([string]::IsNullOrWhiteSpace($AgentMode)) {
    $persistedMode = if (Test-Path $ModeFile) { (Get-Content $ModeFile -Raw).Trim() } else { '' }
    $AgentMode = if ($persistedMode -in @('Normal','Elevated')) { $persistedMode } else { 'Normal' }
}

# In a unified Desktop package, install-windows.ps1 is the obvious entry point a
# user will choose. Delegate to the Desktop installer unless this script is being
# invoked internally for the Agent component only.
$DesktopInstaller = Join-Path $PSScriptRoot 'install-desktop-windows.ps1'
$AgentPayload = Join-Path $PSScriptRoot 'agent-payload'
$CompanionPayload = Join-Path $PSScriptRoot 'companion-payload'
if (-not $AgentOnly -and
    (Test-Path $DesktopInstaller) -and
    (Test-Path (Join-Path $AgentPayload 'MateMCP.Agent.exe')) -and
    (Test-Path (Join-Path $CompanionPayload 'MateMCP.Agent.Companion.exe'))) {
    if ($NoStart) { & $DesktopInstaller -NoStart -AgentMode $AgentMode } else { & $DesktopInstaller -AgentMode $AgentMode }
    return
}

$Target = Join-Path $env:LOCALAPPDATA 'MateMCP'
$Bin = Join-Path $Target 'bin'
$Exe = Join-Path $Target 'MateMCP.Agent.exe'
$Shim = Join-Path $Bin 'matemcp.cmd'
$HiddenLauncher = Join-Path $Target 'start-agent-hidden.vbs'
$ConfigureMode = Join-Path $Target 'configure-agent-mode-windows.ps1'

if (-not (Test-Path (Join-Path $Source 'MateMCP.Agent.exe'))) { throw "MateMCP payload not found at: $Source" }

New-Item -ItemType Directory -Force -Path $Target, $Bin | Out-Null
# Agent and Companion intentionally share the MateMCP root. The Companion
# installer owns replacement of its subtree and its shortcuts.
$PreserveNames = @('bin', 'Companion', 'uninstall-desktop-windows.ps1')
$ProcessSnapshot = @(Get-CimInstance -ClassName Win32_Process -ErrorAction Stop)
$ProcessById = @{}
foreach ($entry in $ProcessSnapshot) {
    $ProcessById[[int]$entry.ProcessId] = $entry
}

function Get-AgentDescendantProcessIds {
    param(
        [int]$RootProcessId,
        [object[]]$Snapshot
    )

    $pending = [System.Collections.Generic.Queue[int]]::new()
    $descendants = [System.Collections.Generic.List[int]]::new()
    $pending.Enqueue($RootProcessId)

    while ($pending.Count -gt 0) {
        $parentId = $pending.Dequeue()
        foreach ($child in $Snapshot) {
            if ([int]$child.ParentProcessId -ne $parentId) { continue }

            $childId = [int]$child.ProcessId
            if ($descendants.Contains($childId)) { continue }

            $descendants.Add($childId)
            $pending.Enqueue($childId)
        }
    }

    return $descendants.ToArray()
}

$targetPrefix = [IO.Path]::GetFullPath($Target).TrimEnd('\') + '\'
$companionPrefix = [IO.Path]::GetFullPath((Join-Path $Target 'Companion')).TrimEnd('\') + '\'
$agentProcesses = @($ProcessSnapshot | Where-Object {
    $_.Name -eq 'MateMCP.Agent.exe' -and
        $_.ExecutablePath -and
        $_.ExecutablePath.StartsWith($targetPrefix, [StringComparison]::OrdinalIgnoreCase)
})
foreach ($agentProcess in $agentProcesses) {
    # Refuse self-update from an Agent-owned shell: killing that process tree
    # would terminate this installer before it can finish.
    $ancestorId = $PID
    $visited = [System.Collections.Generic.HashSet[int]]::new()
    while ($ProcessById.ContainsKey($ancestorId) -and $visited.Add($ancestorId)) {
        $parentId = [int]$ProcessById[$ancestorId].ParentProcessId
        if ($parentId -eq [int]$agentProcess.ProcessId) {
            throw 'The installer was launched from a MateMCP Agent shell. Run it from a separate Windows terminal or use Companion Update now.'
        }
        $ancestorId = $parentId
    }
}

# Stop the Agent and its complete child process tree. Killing only the Agent
# leaves shell/PTY descendants alive; those processes can keep payload files
# such as arm64/OpenConsole.exe locked during replacement.
$processIdsToStop = [System.Collections.Generic.HashSet[int]]::new()
foreach ($agentProcess in $agentProcesses) {
    $agentProcessId = [int]$agentProcess.ProcessId
    $null = $processIdsToStop.Add($agentProcessId)
    foreach ($descendantId in (Get-AgentDescendantProcessIds -RootProcessId $agentProcessId -Snapshot $ProcessSnapshot)) {
        $null = $processIdsToStop.Add([int]$descendantId)
    }
}

# Also catch orphaned helper processes whose parent Agent has already exited.
$payloadProcesses = @($ProcessSnapshot | Where-Object {
    $executablePath = $_.ExecutablePath
    $executablePath -and
        $executablePath.StartsWith($targetPrefix, [StringComparison]::OrdinalIgnoreCase) -and
        -not $executablePath.StartsWith($companionPrefix, [StringComparison]::OrdinalIgnoreCase)
})
foreach ($payloadProcess in $payloadProcesses) {
    $null = $processIdsToStop.Add([int]$payloadProcess.ProcessId)
}

$taskkillPath = Join-Path $env:WINDIR 'System32\taskkill.exe'
function Stop-ProcessTreeBestEffort {
    param([int]$ProcessId)

    $previousErrorActionPreference = $ErrorActionPreference
    try {
        # A process may exit between the snapshot/Get-Process check and taskkill.
        # Treat that race as benign; the verification loop below still fails
        # if any process from the original Agent tree remains alive.
        $ErrorActionPreference = 'Continue'
        & $taskkillPath /PID $ProcessId /T /F *> $null
    }
    catch {
        # Process termination is verified against the captured PIDs below.
    }
    finally {
        $ErrorActionPreference = $previousErrorActionPreference
    }
}

foreach ($agentProcess in $agentProcesses) {
    Stop-ProcessTreeBestEffort -ProcessId ([int]$agentProcess.ProcessId)
}
foreach ($payloadProcess in $payloadProcesses) {
    if (Get-Process -Id $payloadProcess.ProcessId -ErrorAction SilentlyContinue) {
        Stop-ProcessTreeBestEffort -ProcessId ([int]$payloadProcess.ProcessId)
    }
}

$stopDeadline = [DateTime]::UtcNow.AddSeconds(15)
while ([DateTime]::UtcNow -lt $stopDeadline) {
    $remainingProcesses = @($processIdsToStop | Where-Object {
        Get-Process -Id $_ -ErrorAction SilentlyContinue
    })
    if ($remainingProcesses.Count -eq 0) { break }
    Start-Sleep -Milliseconds 100
}
$remainingProcesses = @($processIdsToStop | Where-Object {
    Get-Process -Id $_ -ErrorAction SilentlyContinue
})
if ($remainingProcesses.Count -gt 0) {
    throw 'MateMCP Agent process tree did not stop before payload replacement.'
}

# Move the previous payload to a same-volume backup before copying the new one.
# If any file is still locked/inaccessible, the move fails and the old payload
# is restored instead of being partially deleted.
$AgentPayloadBackup = Join-Path (Split-Path $Target -Parent) ('MateMCP-AgentBackup-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $AgentPayloadBackup | Out-Null
$AgentPayloadItems = @(Get-ChildItem $Target -Force | Where-Object {
    $PreserveNames -notcontains $_.Name
})
$AllOldPayloadMoved = $false
try {
    foreach ($item in $AgentPayloadItems) {
        Move-Item -LiteralPath $item.FullName -Destination $AgentPayloadBackup -ErrorAction Stop
    }

    $AllOldPayloadMoved = $true
    Copy-Item (Join-Path $Source '*') $Target -Recurse -Force -ErrorAction Stop
}
catch {
    $replacementError = $_
    try {
        if ($AllOldPayloadMoved) {
            Get-ChildItem $Target -Force |
                Where-Object { $PreserveNames -notcontains $_.Name } |
                Remove-Item -Recurse -Force -ErrorAction Stop
        }

        Get-ChildItem $AgentPayloadBackup -Force | ForEach-Object {
            $backupItem = $_
            $destination = Join-Path $Target $backupItem.Name

            if (Test-Path -LiteralPath $destination) {
                $destinationItem = Get-Item -LiteralPath $destination -Force
                if ($backupItem.PSIsContainer -and $destinationItem.PSIsContainer) {
                    $backupChildren = @(Get-ChildItem $backupItem.FullName -Force)
                    if ($backupChildren.Count -gt 0) {
                        Copy-Item -Path (Join-Path $backupItem.FullName '*') -Destination $destination -Recurse -Force -ErrorAction Stop
                    }
                    Remove-Item -LiteralPath $backupItem.FullName -Recurse -Force -ErrorAction Stop
                }
                elseif (-not $backupItem.PSIsContainer -and -not $destinationItem.PSIsContainer) {
                    # A failed directory move can leave the original item in place
                    # and a partial duplicate in the backup. Restore the backup copy.
                    Copy-Item -LiteralPath $backupItem.FullName -Destination $destination -Force -ErrorAction Stop
                    Remove-Item -LiteralPath $backupItem.FullName -Force -ErrorAction Stop
                }
                else {
                    throw "Cannot restore '$($backupItem.Name)' because the destination already exists with a different item type."
                }
            }
            else {
                Move-Item -LiteralPath $backupItem.FullName -Destination $Target -ErrorAction Stop
            }
        }
    }
    catch {
        throw "Agent payload replacement failed: $($replacementError.Exception.Message). Automatic rollback failed: $($_.Exception.Message). Previous payload backup retained at '$AgentPayloadBackup'."
    }

    Remove-Item $AgentPayloadBackup -Recurse -Force -ErrorAction SilentlyContinue
    throw $replacementError
}

@"
@echo off
"$Exe" %*
"@ | Set-Content -Path $Shim -Encoding ASCII

$escapedExe = $Exe.Replace('"', '""')
$escapedTarget = $Target.Replace('"', '""')
@"
Set shell = CreateObject("WScript.Shell")
shell.CurrentDirectory = "$escapedTarget"
shell.Run Chr(34) & "$escapedExe" & Chr(34), 0, False
"@ | Set-Content -Path $HiddenLauncher -Encoding ASCII

$packageUninstall = Join-Path $PSScriptRoot 'uninstall-windows.ps1'
if (Test-Path $packageUninstall) { Copy-Item $packageUninstall (Join-Path $Target 'uninstall-windows.ps1') -Force }
$packageConfigureMode = Join-Path $PSScriptRoot 'configure-agent-mode-windows.ps1'
if (-not (Test-Path $packageConfigureMode)) { throw "Agent mode configurator not found: $packageConfigureMode" }
Copy-Item $packageConfigureMode $ConfigureMode -Force

$currentUserPath = [Environment]::GetEnvironmentVariable('Path', 'User')
$parts = @($currentUserPath -split ';' | Where-Object { $_ })
if ($parts -notcontains $Bin) {
    $newPath = (($parts + $Bin) -join ';').Trim(';')
    [Environment]::SetEnvironmentVariable('Path', $newPath, 'User')
}
$currentProcessParts = @($env:Path -split ';' | Where-Object { $_ })
if ($currentProcessParts -notcontains $Bin) { $env:Path = (($currentProcessParts + $Bin) -join ';').Trim(';') }

# Configure startup only after payload replacement so upgrades keep the selected
# execution model. Elevated mode intentionally requires an already elevated
# installer process; the Desktop wrapper can request UAC when needed.
& $ConfigureMode -Mode $AgentMode -NoStart

Write-Host 'MateMCP installed/upgraded.'
Write-Host "Binary: $Exe"
Write-Host "Command: $Shim"
Write-Host "Config: $env:APPDATA\MateMCP\appsettings.json"
Write-Host 'Credentials: Windows Credential Manager'
Write-Host "Agent execution mode: $AgentMode"
Write-Host "Uninstall: powershell -ExecutionPolicy Bypass -File `"$Target\uninstall-windows.ps1`""
Write-Host ''
Write-Host 'The matemcp command is now available in this installer process and in newly opened terminals.'

if (-not $NoStart) {
    & $ConfigureMode -Mode $AgentMode
    Write-Host 'MateMCP Agent started in the configured background mode.'
}

if (Test-Path $AgentPayloadBackup) {
    Remove-Item -LiteralPath $AgentPayloadBackup -Recurse -Force -ErrorAction SilentlyContinue
}

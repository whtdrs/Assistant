[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"
$serviceName = "AssistantVpnKillSwitch"
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this recovery command from an elevated PowerShell session."
}

function Assert-NoReparsePoint {
    param([Parameter(Mandatory = $true)][string]$Path)
    $currentPath = [IO.Path]::GetFullPath($Path)
    while (-not [string]::IsNullOrWhiteSpace($currentPath)) {
        if (Test-Path -LiteralPath $currentPath) {
            $item = Get-Item -LiteralPath $currentPath -Force
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Refusing a reparse point in the VPN protection service path: $currentPath"
            }
        }
        $parent = [IO.Directory]::GetParent($currentPath)
        if ($null -eq $parent) { break }
        $currentPath = $parent.FullName
    }
}

$programFiles = [IO.Path]::GetFullPath($env:ProgramFiles)
$serviceDirectory = Join-Path $programFiles "Assistant\VpnKillSwitch"
Assert-NoReparsePoint -Path $serviceDirectory

$service = Get-Service -Name $serviceName -ErrorAction Stop
$serviceExecutable = Join-Path $serviceDirectory "AssistantVpnKillSwitchService.exe"
if (-not (Test-Path -LiteralPath $serviceExecutable -PathType Leaf)) {
    throw "Assistant VPN protection service executable is missing. The recovery command cannot safely continue."
}
Assert-NoReparsePoint -Path $serviceExecutable

& $serviceExecutable --recover
$recoveryExitCode = $LASTEXITCODE
if ($recoveryExitCode -eq 2) {
    throw "Recovery was refused because an Assistant VPN engine or tunnel is still active. Disconnect the VPN first, then retry."
}
if ($recoveryExitCode -eq 3) {
    throw "The service reports that its policy state still needs recovery. No successful disarm was confirmed."
}
if ($recoveryExitCode -ne 0) {
    throw "The service could not confirm policy removal (exit code $recoveryExitCode). Assistant-owned filters may still be armed."
}

$service = Get-Service -Name $serviceName
if ($service.Status -ne "Running") {
    throw "The policy was disarmed, but the protection service did not remain running."
}

Write-Host "Assistant-owned Kill Switch filters were removed and verified."
Write-Host "The service and WFP provider remain installed; Windows Firewall and other WFP providers were not changed."

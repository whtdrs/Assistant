[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$SourceDirectory
)

$ErrorActionPreference = "Stop"
$serviceName = "AssistantVpnKillSwitch"
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this installer from an elevated PowerShell session."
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

$source = (Resolve-Path -LiteralPath $SourceDirectory).Path
Assert-NoReparsePoint -Path $source
$required = @(
    "AssistantVpnKillSwitchService.exe",
    "AssistantVpnKillSwitchService.dll",
    "AssistantVpnKillSwitchService.deps.json",
    "AssistantVpnKillSwitchService.runtimeconfig.json",
    "VpnKillSwitch.dll"
)
foreach ($file in $required) {
    $sourceFile = Join-Path $source $file
    if (-not (Test-Path -LiteralPath $sourceFile -PathType Leaf)) {
        throw "Missing required Kill Switch service file: $file"
    }
    Assert-NoReparsePoint -Path $sourceFile
}

$programFiles = [IO.Path]::GetFullPath($env:ProgramFiles)
$destination = Join-Path $programFiles "Assistant\VpnKillSwitch"
Assert-NoReparsePoint -Path $programFiles
Assert-NoReparsePoint -Path $destination

$existing = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
if ($null -ne $existing -and $existing.Status -ne "Stopped") {
    Stop-Service -Name $serviceName -Force
    $stopDeadline = [DateTime]::UtcNow.AddSeconds(30)
    while ((Get-Service -Name $serviceName).Status -ne "Stopped") {
        if ([DateTime]::UtcNow -ge $stopDeadline) {
            throw "Timed out waiting for the Assistant VPN protection service to stop."
        }
        Start-Sleep -Milliseconds 250
    }
}

New-Item -ItemType Directory -Path $destination -Force | Out-Null
Assert-NoReparsePoint -Path $destination
& icacls.exe $destination /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)(F)" "*S-1-5-32-544:(OI)(CI)(F)" "*S-1-5-32-545:(OI)(CI)(RX)" | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Could not secure the Kill Switch service directory." }

foreach ($file in $required) {
    Copy-Item -LiteralPath (Join-Path $source $file) -Destination (Join-Path $destination $file) -Force
}

$binaryPath = '"' + (Join-Path $destination "AssistantVpnKillSwitchService.exe") + '"'
if ($null -eq $existing) {
    & sc.exe create $serviceName binPath= $binaryPath start= auto obj= LocalSystem DisplayName= "Assistant VPN Protection" depend= BFE
    if ($LASTEXITCODE -ne 0) { throw "Could not register the Assistant VPN protection service." }
} else {
    & sc.exe config $serviceName binPath= $binaryPath start= auto obj= LocalSystem depend= BFE
    if ($LASTEXITCODE -ne 0) { throw "Could not update the Assistant VPN protection service." }
}

& sc.exe description $serviceName "Maintains Assistant VPN network protection policy."
if ($LASTEXITCODE -ne 0) { throw "Could not set the service description." }
& sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/15000/restart/60000
if ($LASTEXITCODE -ne 0) { throw "Could not configure service recovery actions." }

& sc.exe sdset $serviceName "D:P(A;;GA;;;SY)(A;;GA;;;BA)" | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "Could not restrict Kill Switch service controls to SYSTEM and Administrators."
}

Start-Service -Name $serviceName
$service = Get-Service -Name $serviceName
if ($service.Status -ne "Running") {
    throw "Assistant VPN protection service did not reach the Running state."
}
Write-Host "Assistant VPN protection service installed and running."
Write-Host "The service is ready but does not arm a network policy until an authenticated administrative command requests it."

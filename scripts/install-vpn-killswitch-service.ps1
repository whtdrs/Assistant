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

$source = (Resolve-Path -LiteralPath $SourceDirectory).Path
$required = @(
    "AssistantVpnKillSwitchService.exe",
    "AssistantVpnKillSwitchService.dll",
    "AssistantVpnKillSwitchService.deps.json",
    "AssistantVpnKillSwitchService.runtimeconfig.json",
    "VpnKillSwitch.dll"
)
foreach ($file in $required) {
    if (-not (Test-Path -LiteralPath (Join-Path $source $file) -PathType Leaf)) {
        throw "Missing required Kill Switch service file: $file"
    }
}

$destination = Join-Path $env:ProgramFiles "Assistant\VpnKillSwitch"
New-Item -ItemType Directory -Path $destination -Force | Out-Null
& icacls.exe $destination /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)(F)" "*S-1-5-32-544:(OI)(CI)(F)" "*S-1-5-32-545:(OI)(CI)(RX)" | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Could not secure the Kill Switch service directory." }

foreach ($file in $required) {
    Copy-Item -LiteralPath (Join-Path $source $file) -Destination (Join-Path $destination $file) -Force
}

$binaryPath = '"' + (Join-Path $destination "AssistantVpnKillSwitchService.exe") + '"'
$existing = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
if ($null -eq $existing) {
    & sc.exe create $serviceName binPath= $binaryPath start= auto obj= LocalSystem DisplayName= "Assistant VPN Protection"
    if ($LASTEXITCODE -ne 0) { throw "Could not register the Assistant VPN protection service." }
} else {
    & sc.exe config $serviceName binPath= $binaryPath start= auto obj= LocalSystem
    if ($LASTEXITCODE -ne 0) { throw "Could not update the Assistant VPN protection service." }
}

& sc.exe description $serviceName "Maintains Assistant VPN network protection policy."
if ($LASTEXITCODE -ne 0) { throw "Could not set the service description." }
& sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/15000/restart/60000
if ($LASTEXITCODE -ne 0) { throw "Could not configure service recovery actions." }

Start-Service -Name $serviceName
$service = Get-Service -Name $serviceName
if ($service.Status -ne "Running") {
    throw "Assistant VPN protection service did not reach the Running state."
}
Write-Host "Assistant VPN protection service installed and running."
Write-Host "This build registers only the persistent WFP provider and sublayer; it does not block or redirect network traffic."

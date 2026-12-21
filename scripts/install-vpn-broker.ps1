[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$SourceDirectory
)

$ErrorActionPreference = "Stop"

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this installer from an elevated PowerShell session."
}

$source = (Resolve-Path -LiteralPath $SourceDirectory).Path
$requiredFiles = @(
    "VpnBroker.exe",
    "VpnBroker.dll",
    "VpnBroker.deps.json",
    "VpnBroker.runtimeconfig.json"
)

foreach ($file in $requiredFiles) {
    $sourceFile = Join-Path $source $file
    if (-not (Test-Path -LiteralPath $sourceFile -PathType Leaf)) {
        throw "Missing $file in source directory: $source"
    }
}

$destination = Join-Path $env:ProgramFiles "Assistant\VpnBroker"
New-Item -ItemType Directory -Path $destination -Force | Out-Null

foreach ($file in $requiredFiles) {
    Copy-Item -LiteralPath (Join-Path $source $file) -Destination (Join-Path $destination $file) -Force
}

& icacls.exe $destination /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)(F)" "*S-1-5-32-544:(OI)(CI)(F)" "*S-1-5-32-545:(OI)(CI)(RX)" /T /C | Out-Host
if ($LASTEXITCODE -ne 0) {
    throw "Could not apply the protected VPN broker directory ACL."
}

Write-Host "Protected VPN broker installed to: $destination"
Write-Host "Assistant can now be run from its normal build or publish directory."

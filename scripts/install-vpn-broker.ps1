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

function Assert-NoReparsePoint {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    $current = [IO.Path]::GetFullPath($Path)
    while (-not [string]::IsNullOrWhiteSpace($current)) {
        if (Test-Path -LiteralPath $current) {
            $item = Get-Item -LiteralPath $current -Force
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Refusing to use a reparse point in the VPN broker installation path: $current"
            }
        }

        $parent = [IO.Directory]::GetParent($current)
        if ($null -eq $parent) {
            break
        }
        $current = $parent.FullName
    }
}

$source = (Resolve-Path -LiteralPath $SourceDirectory).Path
Assert-NoReparsePoint -Path $source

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
    Assert-NoReparsePoint -Path $sourceFile
}

$programFiles = [IO.Path]::GetFullPath($env:ProgramFiles)
$destination = Join-Path $programFiles "Assistant\VpnBroker"
Assert-NoReparsePoint -Path $programFiles
Assert-NoReparsePoint -Path (Join-Path $programFiles "Assistant")
Assert-NoReparsePoint -Path $destination

New-Item -ItemType Directory -Path $destination -Force | Out-Null

# Secure the existing/new directory before writing any elevated executable into it.
# Program Files is not writable by standard users, so a newly-created child inherits
# a protected parent ACL. Existing destination ACLs are replaced before file copies.
Assert-NoReparsePoint -Path $destination
& icacls.exe $destination /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)(F)" "*S-1-5-32-544:(OI)(CI)(F)" "*S-1-5-32-545:(OI)(CI)(RX)"
if ($LASTEXITCODE -ne 0) {
    throw "Could not secure the VPN broker directory before installation."
}

foreach ($file in $requiredFiles) {
    Copy-Item -LiteralPath (Join-Path $source $file) -Destination (Join-Path $destination $file) -Force
}

# Re-apply recursively so every copied file has the expected protected ACL.
& icacls.exe $destination /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)(F)" "*S-1-5-32-544:(OI)(CI)(F)" "*S-1-5-32-545:(OI)(CI)(RX)" /T /C
if ($LASTEXITCODE -ne 0) {
    throw "Could not verify the protected VPN broker directory ACL."
}

Assert-NoReparsePoint -Path $destination
foreach ($file in $requiredFiles) {
    Assert-NoReparsePoint -Path (Join-Path $destination $file)
}

Write-Host "Protected VPN broker installed to: $destination"
Write-Host "Assistant can now be run from its normal build or publish directory."

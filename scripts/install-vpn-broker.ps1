[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$SourceDirectory,
    [switch]$SkipKillSwitchService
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

function Set-ProtectedDirectoryAcl {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path,
        [switch]$Recurse
    )

    # Remove pre-existing explicit ACEs as well as inherited ones. Merely disabling
    # inheritance leaves explicit grants (including stale Users:Modify entries) intact.
    $resetArguments = @($Path, "/reset")
    if ($Recurse) {
        $resetArguments += @("/T", "/C")
    }

    & icacls.exe @resetArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Could not reset the existing VPN broker ACL on: $Path"
    }

    $arguments = @(
        $Path,
        "/inheritance:r",
        "/grant:r",
        "*S-1-5-18:(OI)(CI)(F)",
        "*S-1-5-32-544:(OI)(CI)(F)",
        "*S-1-5-32-545:(OI)(CI)(RX)"
    )
    if ($Recurse) {
        $arguments += @("/T", "/C")
    }

    & icacls.exe @arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Could not apply the protected VPN broker ACL to: $Path"
    }
}

function Set-ProtectedFileAcl {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    # File ACEs must grant rights directly. OI/CI are inheritance flags for
    # child objects; applying them to a file creates inherit-only entries and
    # can leave the executable with an empty effective DACL.
    & icacls.exe $Path "/reset"
    if ($LASTEXITCODE -ne 0) {
        throw "Could not reset the existing VPN broker file ACL on: $Path"
    }

    $arguments = @(
        $Path,
        "/inheritance:r",
        "/grant:r",
        "*S-1-5-18:(F)",
        "*S-1-5-32-544:(F)",
        "*S-1-5-32-545:(RX)"
    )
    & icacls.exe @arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Could not apply the protected VPN broker file ACL to: $Path"
    }
}

$source = (Resolve-Path -LiteralPath $SourceDirectory).Path
Assert-NoReparsePoint -Path $source

$requiredFiles = @(
    "VpnBroker.exe",
    "VpnBroker.dll",
    "VpnBroker.deps.json",
    "VpnBroker.runtimeconfig.json",
    # VpnBroker has a project reference to this assembly. It is emitted beside
    # the broker output and must be deployed beside VpnBroker.dll so the elevated
    # process can load its kill-switch implementation at startup.
    "VpnKillSwitch.dll"
)

foreach ($file in $requiredFiles) {
    $sourceFile = Join-Path $source $file
    if (-not (Test-Path -LiteralPath $sourceFile -PathType Leaf)) {
        throw "Missing $file in source directory: $source"
    }
    Assert-NoReparsePoint -Path $sourceFile
}

$programFiles = [IO.Path]::GetFullPath($env:ProgramFiles)
$appDirectory = Join-Path $programFiles "Assistant"
$destination = Join-Path $appDirectory "VpnBroker"
Assert-NoReparsePoint -Path $programFiles
Assert-NoReparsePoint -Path $appDirectory
Assert-NoReparsePoint -Path $destination

# Secure the application directory before creating or replacing the broker directory.
# This prevents a pre-existing user-writable parent from allowing replacement of the
# broker directory after its own ACL has been tightened.
New-Item -ItemType Directory -Path $appDirectory -Force | Out-Null
Assert-NoReparsePoint -Path $appDirectory
Set-ProtectedDirectoryAcl -Path $appDirectory

New-Item -ItemType Directory -Path $destination -Force | Out-Null
Assert-NoReparsePoint -Path $destination

# Tighten the broker directory before writing any elevated executable into it.
Set-ProtectedDirectoryAcl -Path $destination

# Repair existing destination files BEFORE replacement. A previous installer
# version could have applied directory-only inheritance flags to files, leaving
# an empty effective DACL. In that state Copy-Item cannot open the old file for
# replacement, even though the containing directory is writable.
foreach ($file in $requiredFiles) {
    $installedFile = Join-Path $destination $file
    if (Test-Path -LiteralPath $installedFile -PathType Leaf) {
        Set-ProtectedFileAcl -Path $installedFile
    }
}

foreach ($file in $requiredFiles) {
    Copy-Item -LiteralPath (Join-Path $source $file) -Destination (Join-Path $destination $file) -Force
}

# Reapply direct file permissions after replacement so the final files have
# the intended protected ACL regardless of source-file permissions.
foreach ($file in $requiredFiles) {
    $installedFile = Join-Path $destination $file
    Set-ProtectedFileAcl -Path $installedFile
}

Assert-NoReparsePoint -Path $destination
foreach ($file in $requiredFiles) {
    Assert-NoReparsePoint -Path (Join-Path $destination $file)
}

Write-Host "Protected VPN broker installed to: $destination"

if (-not $SkipKillSwitchService) {
    $killSwitchInstaller = Join-Path $PSScriptRoot "install-vpn-killswitch-service.ps1"
    if (-not (Test-Path -LiteralPath $killSwitchInstaller -PathType Leaf)) {
        throw "The VPN protection service installer is missing: $killSwitchInstaller"
    }

    # The published Assistant output already contains the service binaries.
    # Install the service alongside the broker so enabling Kill Switch in the UI
    # never depends on a separate manual setup step.
    & $killSwitchInstaller -SourceDirectory $source
    Write-Host "Assistant VPN protection service installed and running."
}

Write-Host "Assistant can now be run from its normal build or publish directory."

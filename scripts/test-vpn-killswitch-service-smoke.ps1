[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$SourceDirectory
)

$ErrorActionPreference = "Stop"
$serviceName = "AssistantVpnKillSwitch"
$programFiles = [IO.Path]::GetFullPath($env:ProgramFiles)
$serviceDirectory = Join-Path $programFiles "Assistant\VpnKillSwitch"
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)

if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run the VPN service smoke test from an elevated PowerShell session."
}

$source = (Resolve-Path -LiteralPath $SourceDirectory).Path
$serviceExecutable = Join-Path $source "AssistantVpnKillSwitchService.exe"
if (-not (Test-Path -LiteralPath $serviceExecutable -PathType Leaf)) {
    throw "Published VPN protection service executable was not found."
}

if (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) {
    throw "Refusing to replace an existing $serviceName service during the smoke test."
}
if (Test-Path -LiteralPath $serviceDirectory) {
    throw "Refusing to overwrite an existing VPN protection service directory."
}

try {
    # This read-only check fails if any Assistant-owned persistent or dynamic
    # WFP filter is present. It does not initialize policy or install filters.
    & $serviceExecutable --smoke-check
    if ($LASTEXITCODE -ne 0) {
        throw "Pre-install WFP check failed (exit code $LASTEXITCODE)."
    }

    & (Join-Path $PSScriptRoot "install-vpn-killswitch-service.ps1") -SourceDirectory $source
    if ($LASTEXITCODE -ne 0) {
        throw "VPN protection service installer returned a non-zero exit code."
    }

    $service = Get-Service -Name $serviceName -ErrorAction Stop
    if ($service.Status -ne "Running") {
        throw "VPN protection service did not reach Running after installation."
    }

    & (Join-Path $serviceDirectory "AssistantVpnKillSwitchService.exe") --smoke-check
    if ($LASTEXITCODE -ne 0) {
        throw "WFP smoke check failed after service startup (exit code $LASTEXITCODE)."
    }

    Stop-Service -Name $serviceName
    $stopDeadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        Start-Sleep -Milliseconds 250
        $service = Get-Service -Name $serviceName
    } while ($service.Status -ne "Stopped" -and [DateTime]::UtcNow -lt $stopDeadline)
    if ($service.Status -ne "Stopped") {
        throw "VPN protection service did not stop cleanly."
    }

    Start-Service -Name $serviceName
    $startDeadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        Start-Sleep -Milliseconds 250
        $service = Get-Service -Name $serviceName
    } while ($service.Status -ne "Running" -and [DateTime]::UtcNow -lt $startDeadline)
    if ($service.Status -ne "Running") {
        throw "VPN protection service did not start after a clean stop."
    }

    & (Join-Path $serviceDirectory "AssistantVpnKillSwitchService.exe") --smoke-check
    if ($LASTEXITCODE -ne 0) {
        throw "WFP smoke check failed after a clean stop/start cycle (exit code $LASTEXITCODE)."
    }

    $serviceInfo = Get-CimInstance Win32_Service -Filter "Name='$serviceName'"
    $originalProcessId = [int]$serviceInfo.ProcessId
    if ($originalProcessId -le 0) {
        throw "The running service did not expose a valid process ID."
    }

    # Terminate the service process as an unexpected crash. SCM recovery actions
    # must start a new process; no policy-arm command is ever sent by this test.
    Stop-Process -Id $originalProcessId -Force

    $recoveryDeadline = [DateTime]::UtcNow.AddSeconds(90)
    $recovered = $false
    while ([DateTime]::UtcNow -lt $recoveryDeadline) {
        Start-Sleep -Milliseconds 500
        $serviceInfo = Get-CimInstance Win32_Service -Filter "Name='$serviceName'" -ErrorAction SilentlyContinue
        if ($null -ne $serviceInfo -and
            $serviceInfo.State -eq "Running" -and
            [int]$serviceInfo.ProcessId -gt 0 -and
            [int]$serviceInfo.ProcessId -ne $originalProcessId) {
            $recovered = $true
            break
        }
    }

    if (-not $recovered) {
        throw "SCM did not restart the VPN protection service with a new process after its crash."
    }

    & (Join-Path $serviceDirectory "AssistantVpnKillSwitchService.exe") --smoke-check
    if ($LASTEXITCODE -ne 0) {
        throw "WFP smoke check failed after SCM crash recovery (exit code $LASTEXITCODE)."
    }

    Write-Host "PASS: service installed and started."
    Write-Host "PASS: service process recovered after forced termination."
    Write-Host "PASS: no Assistant-owned WFP filters were present before or after recovery."
    Write-Host "No blocking filters were installed by this smoke test."
}
finally {
    $current = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
    if ($null -ne $current) {
        if ($current.Status -ne "Stopped") {
            Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
            $stopDeadline = [DateTime]::UtcNow.AddSeconds(30)
            do {
                Start-Sleep -Milliseconds 250
                $current = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
            } while ($null -ne $current -and $current.Status -ne "Stopped" -and [DateTime]::UtcNow -lt $stopDeadline)
        }

        & sc.exe delete $serviceName | Out-Null
        $deleteDeadline = [DateTime]::UtcNow.AddSeconds(15)
        while ((Get-Service -Name $serviceName -ErrorAction SilentlyContinue) -and [DateTime]::UtcNow -lt $deleteDeadline) {
            Start-Sleep -Milliseconds 250
        }
    }

    # The installer may fail after creating the directory but before registering
    # the service. The path was verified absent before the test, so always remove it.
    if (Test-Path -LiteralPath $serviceDirectory) {
        Remove-Item -LiteralPath $serviceDirectory -Recurse -Force -ErrorAction SilentlyContinue
    }
}

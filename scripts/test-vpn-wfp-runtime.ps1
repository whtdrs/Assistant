param()

$ErrorActionPreference = "Stop"

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "WFP runtime integration tests require an elevated PowerShell session."
}

$programFiles = [IO.Path]::GetFullPath($env:ProgramFiles)
$serviceName = "AssistantVpnKillSwitch"
$serviceDirectory = Join-Path $programFiles "Assistant\VpnKillSwitch"
$engineDirectory = Join-Path $programFiles "Assistant\Vpn\Engine"
$engineExecutable = Join-Path $engineDirectory "sing-box.exe"

if (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) {
    throw "Refusing to replace an existing VPN protection service during WFP runtime tests."
}
if (Test-Path -LiteralPath $serviceDirectory) {
    throw "Refusing to overwrite an existing VPN protection service directory."
}
if (Test-Path -LiteralPath $engineDirectory) {
    throw "Refusing to overwrite an existing Assistant VPN engine directory."
}
if ([string]::IsNullOrWhiteSpace($env:ASSISTANT_SINGBOX_EXE) -or -not (Test-Path -LiteralPath $env:ASSISTANT_SINGBOX_EXE -PathType Leaf)) {
    throw "The pinned sing-box executable is required for the service WFP runtime test."
}

$probeOutput = Join-Path $env:RUNNER_TEMP "assistant-vpn-wfp-runtime-probe"
$serviceOutput = Join-Path $env:RUNNER_TEMP "assistant-vpn-wfp-runtime-service"

try {
    dotnet publish .\src\VpnWfpRuntimeProbe\VpnWfpRuntimeProbe.csproj --configuration Release --output $probeOutput
    if ($LASTEXITCODE -ne 0) {
        throw "WFP runtime probe publish failed."
    }

    dotnet publish .\src\VpnKillSwitchService\VpnKillSwitchService.csproj --configuration Release --output $serviceOutput
    if ($LASTEXITCODE -ne 0) {
        throw "VPN protection service publish failed for the WFP runtime test."
    }

    New-Item -ItemType Directory -Path $engineDirectory -Force | Out-Null
    Copy-Item -LiteralPath $env:ASSISTANT_SINGBOX_EXE -Destination $engineExecutable -Force

    $wintunDll = Get-ChildItem -Path (Split-Path -Parent $env:ASSISTANT_SINGBOX_EXE) -Filter "wintun.dll" -File -Recurse | Select-Object -First 1
    if ($null -ne $wintunDll) {
        Copy-Item -LiteralPath $wintunDll.FullName -Destination (Join-Path $engineDirectory "wintun.dll") -Force
    }

    $env:ASSISTANT_WFP_PROBE_EXE = Join-Path $probeOutput "VpnWfpRuntimeProbe.exe"
    $env:ASSISTANT_WFP_SERVICE_ENGINE_EXE = $engineExecutable
    if (-not (Test-Path -LiteralPath $env:ASSISTANT_WFP_PROBE_EXE -PathType Leaf)) {
        throw "Published WFP runtime probe executable was not found."
    }

    & .\scripts\install-vpn-killswitch-service.ps1 -SourceDirectory $serviceOutput

    # Opt in only for this isolated, elevated runtime-test invocation.
    $env:ASSISTANT_RUN_WFP_RUNTIME_TESTS = "1"
    dotnet test .\src\Assistant.Tests\Assistant.Tests.csproj --configuration Release --no-build --no-restore --filter "Category=WfpRuntime"
    if ($LASTEXITCODE -ne 0) {
        throw "WFP runtime integration tests failed."
    }
}
finally {
    Remove-Item Env:ASSISTANT_RUN_WFP_RUNTIME_TESTS -ErrorAction SilentlyContinue
    $serviceExecutable = Join-Path $serviceDirectory "AssistantVpnKillSwitchService.exe"
    if (Test-Path -LiteralPath $serviceExecutable -PathType Leaf) {
        & $serviceExecutable --recover
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "Service-mediated WFP recovery returned exit code $LASTEXITCODE; attempting isolated filter cleanup."
        }
    }

    $service = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
    if ($null -ne $service -and $service.Status -ne "Stopped") {
        Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
        $stopDeadline = [DateTime]::UtcNow.AddSeconds(30)
        do {
            Start-Sleep -Milliseconds 250
            $service = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
        } while ($null -ne $service -and $service.Status -ne "Stopped" -and [DateTime]::UtcNow -lt $stopDeadline)
    }

    if (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) {
        & sc.exe delete $serviceName | Out-Null
        $deleteDeadline = [DateTime]::UtcNow.AddSeconds(30)
        while ((Get-Service -Name $serviceName -ErrorAction SilentlyContinue) -and [DateTime]::UtcNow -lt $deleteDeadline) {
            Start-Sleep -Milliseconds 250
        }
    }

    $cleanupProbe = Join-Path $probeOutput "VpnWfpRuntimeProbe.exe"
    if (Test-Path -LiteralPath $cleanupProbe -PathType Leaf) {
        & $cleanupProbe --cleanup-owned-filters
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "Final isolated WFP filter cleanup returned exit code $LASTEXITCODE."
        }
    }

    if (Test-Path -LiteralPath $serviceDirectory) {
        Remove-Item -LiteralPath $serviceDirectory -Recurse -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path -LiteralPath $engineDirectory) {
        Remove-Item -LiteralPath $engineDirectory -Recurse -Force -ErrorAction SilentlyContinue
    }

    $vpnDirectory = Join-Path $programFiles "Assistant\Vpn"
    if (Test-Path -LiteralPath $vpnDirectory) {
        $remaining = @(Get-ChildItem -LiteralPath $vpnDirectory -Force -ErrorAction SilentlyContinue)
        if ($remaining.Count -eq 0) {
            Remove-Item -LiteralPath $vpnDirectory -Force -ErrorAction SilentlyContinue
        }
    }
}

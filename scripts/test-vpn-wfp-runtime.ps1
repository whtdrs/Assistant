param()

$ErrorActionPreference = "Stop"

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "WFP runtime integration tests require an elevated PowerShell session."
}

$probeOutput = Join-Path $env:RUNNER_TEMP "assistant-vpn-wfp-runtime-probe"
dotnet publish .\src\VpnWfpRuntimeProbe\VpnWfpRuntimeProbe.csproj --configuration Release --output $probeOutput
if ($LASTEXITCODE -ne 0) {
    throw "WFP runtime probe publish failed."
}

$env:ASSISTANT_WFP_PROBE_EXE = Join-Path $probeOutput "VpnWfpRuntimeProbe.exe"
if (-not (Test-Path -LiteralPath $env:ASSISTANT_WFP_PROBE_EXE)) {
    throw "Published WFP runtime probe executable was not found."
}

dotnet test .\src\Assistant.Tests\Assistant.Tests.csproj --configuration Release --no-build --no-restore --filter "Category=WfpRuntime"
if ($LASTEXITCODE -ne 0) {
    throw "WFP runtime integration tests failed."
}

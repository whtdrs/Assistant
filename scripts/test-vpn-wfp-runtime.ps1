param()

$ErrorActionPreference = "Stop"

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "WFP runtime integration tests require an elevated PowerShell session."
}

dotnet test .\src\Assistant.Tests\Assistant.Tests.csproj --configuration Release --no-build --no-restore --filter "Category=WfpRuntime"

if ($LASTEXITCODE -ne 0) {
    throw "WFP runtime integration tests failed."
}

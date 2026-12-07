param([ValidateSet('Development','Tests')][string]$Database='Development')
$ErrorActionPreference = 'Stop'
$taskWorkspace = Split-Path $PSScriptRoot -Parent | Split-Path -Parent
$taskLocal = Join-Path $taskWorkspace '.local'
$taskProtected = Join-Path $taskLocal 'auth-settings.dpapi'
if (-not (Test-Path -LiteralPath $taskProtected)) { throw 'Run Initialize-LocalAuthentication.ps1 first.' }
$taskSecure = Get-Content -LiteralPath $taskProtected -Raw | ConvertTo-SecureString
$taskSettings = [Net.NetworkCredential]::new('', $taskSecure).Password | ConvertFrom-Json
function Set-LocalAuthVariables([string]$Prefix, $Value) {
    if ($Value -is [System.Collections.IDictionary]) {
        foreach ($taskKey in $Value.Keys) { Set-LocalAuthVariables -Prefix $(if ($Prefix) { "$Prefix`__$taskKey" } else { $taskKey }) -Value $Value[$taskKey] }
    } elseif ($Value -is [pscustomobject]) {
        foreach ($taskProperty in $Value.PSObject.Properties) {
            Set-LocalAuthVariables -Prefix $(if ($Prefix) { "$Prefix`__$($taskProperty.Name)" } else { $taskProperty.Name }) -Value $taskProperty.Value
        }
    } else { [Environment]::SetEnvironmentVariable($Prefix, [string]$Value, 'Process') }
}
foreach ($taskProperty in $taskSettings.PSObject.Properties) {
    if ($taskProperty.Name -ne 'Smtp') { Set-LocalAuthVariables -Prefix $taskProperty.Name -Value $taskProperty.Value }
}
$env:ConnectionStrings__Hrms = "Server=DESKTOP-TRTIUPB;Database=SparklingGlamHrms_$Database;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;Connect Timeout=5"
$env:ConnectionStrings__Migrations = $env:ConnectionStrings__Hrms
$env:HRMS_TEST_CONNECTION_STRING = 'Server=DESKTOP-TRTIUPB;Database=SparklingGlamHrms_Tests;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;Connect Timeout=5'
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:ASPNETCORE_URLS = 'https://localhost:7080'
$env:DOTNET_ENVIRONMENT = 'Development'
$env:HRMS_DEV_CERT_PATH = Join-Path $taskLocal 'devcert.pfx'
$env:HRMS_DEV_CERT_CA_PATH = Join-Path $taskLocal 'devcert.pem'
$env:ASPNETCORE_Kestrel__Certificates__Default__Path = $env:HRMS_DEV_CERT_PATH
$env:ASPNETCORE_Kestrel__Certificates__Default__Password = $env:HRMS_DEV_CERT_PASSWORD
$env:API_PROXY_TARGET = 'https://localhost:7080'
Write-Output 'Local authentication configuration loaded into this process. Secret values are not displayed.'

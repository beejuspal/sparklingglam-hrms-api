# Builds one zip for a Windows Azure App Service: the API, the web app in wwwroot and the email worker as a
# continuous WebJob. It only builds files. It deploys nothing and contains no secrets.
[CmdletBinding()]
param(
    [string]$WebRepository
)
$ErrorActionPreference = 'Stop'

if (-not $WebRepository) { $WebRepository = Join-Path $PSScriptRoot '..\..\employee-hrms-web' }

$api = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$web = (Resolve-Path $WebRepository).Path
$artifacts = Join-Path $api 'artifacts'
$staging = Join-Path $artifacts 'appservice'
$zip = Join-Path $artifacts 'hrms-appservice.zip'

function Invoke-Step([scriptblock]$Command) {
    & $Command
    if ($LASTEXITCODE -ne 0) { throw "Step failed with exit code $LASTEXITCODE." }
}

if (Test-Path $staging) { Remove-Item -Recurse -Force $staging }
if (Test-Path $zip) { Remove-Item -Force $zip }

Push-Location $web
try {
    if (-not (Test-Path 'node_modules')) { Invoke-Step { npm ci } }
    Invoke-Step { npm run build }
}
finally { Pop-Location }

$job = Join-Path $staging 'App_Data\jobs\continuous\hrms-email'
Invoke-Step { dotnet publish (Join-Path $api 'src\HRMS.Api') -c Release -o $staging }
Invoke-Step { dotnet publish (Join-Path $api 'src\HRMS.Worker') -c Release -o $job }

Copy-Item (Join-Path $web 'dist') (Join-Path $staging 'wwwroot') -Recurse
Set-Content (Join-Path $job 'run.cmd') "@echo off`r`ndotnet HRMS.Worker.dll" -Encoding Ascii
# One copy of the worker, even when the app is scaled out.
Set-Content (Join-Path $job 'settings.job') '{ "is_singleton": true }' -Encoding Ascii

# tar writes forward-slash entry names, which Compress-Archive on Windows PowerShell does not.
Invoke-Step { & "$env:SystemRoot\System32\tar.exe" -a -c -f $zip -C $staging . }
Write-Host "Package ready: $zip"

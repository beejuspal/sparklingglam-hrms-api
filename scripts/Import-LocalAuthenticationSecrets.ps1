# One-time import for script-free API/worker Development startup. Supports PowerShell 5.1 and 7.
$ErrorActionPreference = 'Stop'
$taskRepository = Split-Path $PSScriptRoot -Parent
$taskWorkspace = Split-Path $taskRepository -Parent
$taskLocal = Join-Path $taskWorkspace '.local'
$taskProtected = Join-Path $taskLocal 'auth-settings.dpapi'
$taskProject = Join-Path $taskRepository 'src\HRMS.Api'
if (-not (Test-Path -LiteralPath $taskProtected)) { throw 'Existing protected local authentication settings are required. No keys were generated.' }

$taskExistingKeys = @{}
dotnet user-secrets list --project $taskProject | ForEach-Object {
    # Read key names only into the comparison map. Never output the CLI's credential values.
    if ($_ -match '^(.+?)\s+=\s') { $taskExistingKeys[$Matches[1].Trim()] = $true }
}
if ($LASTEXITCODE -ne 0) { throw 'Could not inspect User Secrets key names.' }

$taskSecure = $null
$taskSettings = $null
$taskImport = @{}
function Add-MissingLocalSecret([string]$Prefix, $Value) {
    # Windows PowerShell can wrap cmdlet-returned strings as PSObjects; keep them scalar.
    if ($Value -is [pscustomobject] -and $Value -isnot [string]) {
        foreach ($taskProperty in $Value.PSObject.Properties) {
            Add-MissingLocalSecret -Prefix "$Prefix`:$($taskProperty.Name)" -Value $taskProperty.Value
        }
    } elseif (-not $taskExistingKeys.ContainsKey($Prefix)) {
        $taskImport[$Prefix] = [string]$Value
    }
}
try {
    $taskSecure = Get-Content -LiteralPath $taskProtected -Raw | ConvertTo-SecureString
    $taskSettings = [Net.NetworkCredential]::new('', $taskSecure).Password | ConvertFrom-Json
    Add-MissingLocalSecret -Prefix 'Authentication' -Value $taskSettings.Authentication
    Add-MissingLocalSecret -Prefix 'ConnectionStrings:Hrms' -Value 'Server=DESKTOP-TRTIUPB;Database=SparklingGlamHrms_Development;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;Connect Timeout=5'
    Add-MissingLocalSecret -Prefix 'Kestrel:Certificates:Default:Path' -Value (Join-Path $taskLocal 'devcert.pfx')
    Add-MissingLocalSecret -Prefix 'Kestrel:Certificates:Default:Password' -Value $taskSettings.HRMS_DEV_CERT_PASSWORD
    if ($taskImport.Count -eq 0) {
        Write-Output 'Required local settings already exist in User Secrets. Existing values retained.'
    } else {
        # JSON stdin prevents keys/passwords from appearing in process arguments or command history.
        $taskImport | ConvertTo-Json -Compress | dotnet user-secrets set --project $taskProject
        if ($LASTEXITCODE -ne 0) { throw 'Could not import existing local settings into User Secrets.' }
        Write-Output 'Existing authentication settings imported. Existing User Secrets, including SMTP credentials, were retained. Values withheld.'
    }
} finally {
    $taskImport.Clear()
    $taskSettings = $null
    if ($taskSecure) { $taskSecure.Dispose() }
}

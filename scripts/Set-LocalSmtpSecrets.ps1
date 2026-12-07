param([string]$Username = 'hamroappinfo@gmail.com')
$ErrorActionPreference = 'Stop'
$taskProject = Join-Path (Split-Path $PSScriptRoot -Parent) 'src\HRMS.Api'
$taskPassword = Read-Host 'Gmail app password (hidden)' -AsSecureString
try {
    $taskPlain = [Net.NetworkCredential]::new('', $taskPassword).Password
    if ([string]::IsNullOrWhiteSpace($taskPlain)) { throw 'An app password is required.' }
    # Send JSON on stdin so the password does not enter command-line history/arguments.
    @{ 'Smtp:Username' = $Username; 'Smtp:Password' = $taskPlain } | ConvertTo-Json -Compress |
        dotnet user-secrets set --project $taskProject
    if ($LASTEXITCODE -ne 0) { throw 'Secret Manager could not save the development settings.' }
} finally {
    $taskPlain = $null
    if ($taskPassword) { $taskPassword.Dispose() }
}

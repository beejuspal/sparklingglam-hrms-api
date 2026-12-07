param()
$ErrorActionPreference = 'Stop'
$taskWorkspace = Split-Path $PSScriptRoot -Parent | Split-Path -Parent
$taskLocal = Join-Path $taskWorkspace '.local'
[void](New-Item -ItemType Directory -Path $taskLocal -Force)
$taskProtected = Join-Path $taskLocal 'auth-settings.dpapi'
if (Test-Path -LiteralPath $taskProtected) {
    Write-Output 'Protected local settings already exist; existing keys retained.'
    return
}
function New-AuthKey { [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)) }
$taskSettings = @{
    Authentication = @{
        OrganizationId = [guid]::NewGuid().ToString()
        JwtSigningKey = New-AuthKey
        AbuseHmacKey = New-AuthKey
        CurrentOtpKeyId = 'v1'
        OtpHmacKeys = @{ v1 = New-AuthKey }
        CurrentEmailKeyId = 'v1'
        EmailEncryptionKeys = @{ v1 = New-AuthKey }
        DataProtectionKeyPath = (Join-Path $taskLocal 'data-protection')
    }
    HRMS_ORGANIZATION_NAME = 'SparklingGlam-HRMS'
    HRMS_ORGANIZATION_CODE = 'SPARKLINGGLAM-HRMS'
    HRMS_BOOTSTRAP_EMAIL = 'beejus.pal@gmail.com'
    HRMS_DEV_CERT_PASSWORD = New-AuthKey
}
$taskJson = $taskSettings | ConvertTo-Json -Depth 8 -Compress
$taskSecure = ConvertTo-SecureString -String $taskJson -AsPlainText -Force
$taskSecure | ConvertFrom-SecureString | Set-Content -LiteralPath $taskProtected -NoNewline
Write-Output 'Local authentication keys generated and protected with Windows CurrentUser DPAPI. No plaintext keys written.'

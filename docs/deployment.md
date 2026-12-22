# Deploying to Azure App Service

One **Windows** App Service runs everything: the API, the web app (served from `wwwroot`, so both share one address) and the email worker (a continuous WebJob). SQL Server runs on a separate server.

## 1. Database server (once)

1. Create an empty database.
2. Create two SQL logins: one for setup (`db_owner` on this database) and one for the running app (`db_datareader` and `db_datawriter` only).
3. Install a TLS certificate that the app trusts, so the connection can use `Encrypt=True;TrustServerCertificate=False`.
4. Let the App Service reach the server: allow its outbound IP addresses in the firewall, or use VNet integration or a Hybrid Connection for a private server. Do not open SQL Server to the whole internet.
5. Schedule backups and test a restore before real data goes in.

## 2. Create the tables and the first administrator

Run from this repository on a trusted PC that can reach the database. Use the setup login. `HRMS_MIGRATION_DATABASE` must repeat the database name exactly; without it, only development and test databases are accepted.

```powershell
$env:ConnectionStrings__Migrations = 'Server=<server>;Database=<database>;User Id=<setup-login>;Password=<password>;Encrypt=True;TrustServerCertificate=False'
$env:HRMS_MIGRATION_DATABASE = '<database>'
dotnet run --project src\HRMS.DbMigrator -- --apply
```

```powershell
$env:Authentication__OrganizationId = [guid]::NewGuid().ToString()
$env:HRMS_ORGANIZATION_CODE = '<short code>'
$env:HRMS_ORGANIZATION_NAME = '<organization name>'
$env:HRMS_BOOTSTRAP_EMAIL = '<first administrator email>'
dotnet run --project src\HRMS.Setup -- --bootstrap
```

Keep the organization id: the app needs the same value. Close the window afterwards so the password does not stay in the environment.

## 3. App Service settings

Plan: **Basic or higher**, Windows, runtime **.NET 10**. In *Configuration*, turn on **Always On** (the email worker stops without it) and **HTTPS Only**. Set the health check path to `/health/ready`.

Add these as application settings. The API and the worker both read them. Never commit the values.

| Setting | Value |
| --- | --- |
| `ConnectionStrings__Hrms` | App login connection string, with `Encrypt=True` |
| `AllowedHosts` | The full default domain from the App Service *Overview* page, then `;<your domain>` if you have one |
| `Proxy__TrustForwardedHeaders` | `true` (required: App Service ends HTTPS before the app) |
| `Authentication__OrganizationId` | The id from step 2 |
| `Authentication__AllowedOrigins__0` | `https://<the address people use>` |
| `Authentication__JwtSigningKey` | New random key |
| `Authentication__AbuseHmacKey` | New random key |
| `Authentication__OtpHmacKeys__v1` | New random key |
| `Authentication__EmailEncryptionKeys__v1` | New random key |
| `LeaveNotifications__PublicAppUrl` | `https://<the address people use>` |
| `Smtp__Host`, `Smtp__Port`, `Smtp__From` | Your mail server and sender |
| `Smtp__Username`, `Smtp__Password` | Mail account credentials |

Make each key separately (all four must differ, and must not be your development keys):

```powershell
$b = New-Object byte[] 32; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [Convert]::ToBase64String($b)
```

Leave `Authentication__DataProtectionKeyPath` unset; App Service keeps those keys itself.

## 4. Build and deploy

GitHub Actions does this: `.github/workflows/main_sparklingglam-hrms-api.yml` in the API repository.

- Every push to `main` in the API repository tests both projects, builds one package and deploys it to the `sparklingglam-hrms-api` App Service.
- A push to the web repository does not deploy by itself. Afterwards open *Actions > Build and deploy to Azure > Run workflow* in the API repository.
- The last step calls `/health/ready`. If the run fails there, the files were deployed but the app cannot start or cannot reach its database. Check the settings in step 3 first.
- It does not run database migrations. Apply new ones (step 2, first block) before pushing code that needs them.
- It signs in to Azure with the three `AZUREAPPSERVICE_*` repository secrets that the Azure portal created. Reconnecting the repository in the portal's *Deployment Center* can overwrite this file with one that publishes only the API.
- It downloads the web repository without a token, which works while that repository is public. If it becomes private, the second checkout step needs a read-only token.

To build the same package by hand, with both repositories side by side:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\Publish-AzureAppService.ps1
```

This only creates `artifacts\hrms-appservice.zip`.

## 5. Check after each deployment

1. `https://<address>/health/ready` returns `Healthy`.
2. In *WebJobs*, `hrms-email` shows **Running**.
3. Sign in with the administrator email. The code must arrive.
4. Add employees, shifts, holidays and, before the first payroll, the income tax slabs (with none, tax is 0).

For an update: back up the database, apply migrations (step 2, first block), then deploy. Migrations only go forward; to go back, redeploy the previous zip and restore the backup if the schema changed.

## Not covered yet

- Application logs go to the console only. Turn on App Service logging or add Application Insights to keep them.
- The deployment goes straight to production; there is no staging slot or approval step.
- A Linux App Service needs a different WebJob start script; this package is for Windows.

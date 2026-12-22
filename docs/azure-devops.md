# Moving to Azure DevOps (UAT-Dev and Prod)

`azure-pipelines.yml` builds and tests both repositories once, then deploys the same package to **UAT-Dev** and, after approval, to **Prod**. The App Service settings themselves are described in `deployment.md`.

## 1. Project and code
1. At `https://dev.azure.com`, create a private project (for example `SparklingGlam-HRMS`).
2. Under *Repos*, create two empty repositories named exactly `sparklingglam-hrms-api` and `sparklingglam-hrms-web`. Do not add a README.
3. Push each repository's `main` from your PC (replace `<org>` and `<project>`):

```powershell
git remote add azure https://dev.azure.com/<org>/<project>/_git/sparklingglam-hrms-api
git push azure main
```

Fetch from GitHub and bring local `main` up to date first, so the newest code is pushed.

## 2. Azure resources (one set per stage)
| | UAT-Dev | Prod |
|---|---|---|
| App Service (Windows, .NET 10) | new, for example `sparklingglam-hrms-uat` | `sparklingglam-hrms-api` |
| Database | its own, for example `SparklingGlamHrms_UAT` | its own |
| App settings and keys | its own | its own |

Never point UAT-Dev at the production database, and use different signing and encryption keys. UAT sends real email if SMTP is set, so use test addresses there. Create the first administrator in each database (`deployment.md`, step 2).

## 3. Azure DevOps settings
1. **Service connections** (*Project settings > Service connections > Azure Resource Manager*, workload identity federation): `hrms-azure-uat` and `hrms-azure-prod`. Limit each to its resource group.
2. **Variable groups** (*Pipelines > Library*): `hrms-uat` and `hrms-prod`, each with:
   - `AppName`: the App Service name.
   - `SiteUrl`: its full `https://` address.
   - `MigrationDatabase`: the exact database name.
   - `MigrationConnectionString`: the setup login's connection string. **Mark it secret.** Leave it out to apply migrations by hand.
3. **Environments** (*Pipelines > Environments*): `hrms-uat` and `hrms-prod`. On `hrms-prod`, add an **Approvals** check with yourself as approver.
4. **Pipeline**: *Pipelines > New pipeline > Azure Repos Git > sparklingglam-hrms-api > Existing YAML file* `/azure-pipelines.yml`. The first run asks you to permit the connections, variable groups, environments and web repository.
5. Optional, for pull requests: create a second pipeline from `/azure-pipelines.yml` in the web repository and add both as **Build validation** policies on `main`. Pull request runs skip the deploy stages.

## 4. Two things that can stop the first run
- **No free build agent:** new organizations often have no free Microsoft-hosted parallel job for private projects. Request the free grant, buy one, or install a self-hosted agent and change `pool:` to `name: <pool>`.
- **Database firewall:** Microsoft-hosted agents have changing IP addresses, so they usually cannot reach a private SQL Server. Use a self-hosted agent on a machine that can, or leave `MigrationConnectionString` unset and migrate by hand.

## 5. After it works
Disable or delete `.github/workflows/main_sparklingglam-hrms-api.yml` in GitHub, otherwise a push there still deploys straight to production. Back up the production database before approving a release that has new migrations.

SQL integration tests are not run by this pipeline; they need a SQL Server test database. Run them locally before merging.

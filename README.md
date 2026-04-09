# ADO Leadership Metrics

A .NET 8 solution that collects Azure DevOps delivery metrics and presents executive dashboards.

This repository contains **two applications**:

1. `AdoMetrics.Collector` — Azure Functions (isolated worker) timer app that pulls Azure DevOps data and writes to Azure SQL.
2. `AdoMetrics.Dashboard` — ASP.NET Core MVC web app that reads Azure SQL and renders leadership metrics.

---

## Solution Structure

- `AdoMetrics.Collector/` — collector function app source
- `AdoMetrics.Dashboard/` — dashboard web app source
- `scripts/deploy-prod.ps1` — end-to-end production deployment script
- `infra/` — IaC assets (if present)
- `ADODashboard.slnx` — solution file

---

## High-Level Architecture

```mermaid
flowchart LR
    A[Azure DevOps REST APIs] --> B[AdoMetrics.Collector\nAzure Function Timer]
    B --> C[Azure Key Vault\nPAT secrets]
    B --> D[Azure SQL Database\nadometricsdb]
    E[AdoMetrics.Dashboard\nASP.NET Core MVC] --> D
    F[CIO / Leadership Users] --> E
```

### Runtime Security Architecture

```mermaid
flowchart TB
    U[Managed Identity: Function App] --> KV[Key Vault Secrets User]
    U --> ST[Storage RBAC\nBlob Owner, Queue Contributor, Table Contributor]
    U --> SQL1[SQL User + Roles\ndb_datareader/db_datawriter/db_ddladmin]

    W[Managed Identity: Web App] --> SQL2[SQL User + Role\ndb_datareader]
    W --> KV2[Optional Key Vault access]
```

---

## Application Details

## 1) `AdoMetrics.Collector` (Function App)

### Responsibilities

- Runs on schedule (default every 3 hours)
- Reads organization-to-secret mappings from `config/organizations.txt`
- Resolves PATs from Key Vault using `DefaultAzureCredential`
- Calls Azure DevOps APIs (projects, teams, iterations, work items, capacity, builds)
- Upserts data into Azure SQL tables

### Triggers

- Timer trigger: `AdoMetricsCollector`
- HTTP health endpoint: `CollectorHealth` (`/api/health`)

### Required App Settings

- `FUNCTIONS_WORKER_RUNTIME=dotnet-isolated`
- `FUNCTIONS_EXTENSION_VERSION=~4`
- `COLLECTOR_SCHEDULE=0 0 */3 * * *`
- `ADO_METRICS_KEYVAULT_URL=https://<kv-name>.vault.azure.net/`
- `ADO_METRICS_SQL_CONNECTION_STRING=Server=tcp:<sql>.database.windows.net,1433;Database=<db>;Authentication=Active Directory Managed Identity;Encrypt=True;TrustServerCertificate=False;Connection Timeout=30;`

### Required host storage settings (identity-based)

- `AzureWebJobsStorage__accountName=<storage-account>`
- `AzureWebJobsStorage__blobServiceUri=https://<storage>.blob.core.windows.net`
- `AzureWebJobsStorage__queueServiceUri=https://<storage>.queue.core.windows.net`
- `AzureWebJobsStorage__tableServiceUri=https://<storage>.table.core.windows.net`
- `AzureWebJobsStorage__credential=managedidentity`

> Do **not** use empty/invalid `AzureWebJobsStorage`. Timer functions require schedule monitor storage.

### Organization Mapping File

Path: `AdoMetrics.Collector/config/organizations.txt`

Format:

```text
organization|keyvault-secret-name
SP-POC|ado-pat-sp-poc
saurangpatel|ado-pat-saurangpatel
```

---

## 2) `AdoMetrics.Dashboard` (Web App)

### Responsibilities

- Reads pre-aggregated metrics from Azure SQL
- Provides leadership views for:
  - executive KPIs
  - velocity trends
  - work item state/type distribution
  - team metrics
  - build trend and drilldown
- Exposes health endpoint `/health`

### Required App Settings

- `ADO_METRICS_SQL_CONNECTION_STRING=Server=tcp:<sql>.database.windows.net,1433;Database=<db>;Authentication=Active Directory Managed Identity;Encrypt=True;TrustServerCertificate=False;Connection Timeout=30;`
- `ASPNETCORE_ENVIRONMENT=Production`
- `ASPNETCORE_DETAILEDERRORS=false`

---

## Data Model (Core Tables)

Collector initializes and upserts these tables in Azure SQL:

- `Projects`
- `Teams`
- `Iterations`
- `SprintSnapshots`
- `WorkItems`
- `BuildSnapshots`
- `BuildRuns`

---

## Deployment (Production)

Use `scripts/deploy-prod.ps1`.

This script creates/configures everything for a typical production baseline:

- App Service Plan `P1v3` with 2 workers
- Azure SQL Database `S3`
- Storage Account + Key Vault
- Web App + Function App
- Managed Identity + RBAC
- SQL principal/role setup
- Build/publish/deploy both applications

### Steps

1. Open `scripts/deploy-prod.ps1`
2. Fill **only 6 variables** at the top:
   - subscription
   - location
   - resource group
   - name suffix
   - SQL DB name
   - organization mappings
3. Run script:

```powershell
./scripts/deploy-prod.ps1
```

4. Provide PAT values when prompted
5. Validate:
   - Dashboard URL returns 200
   - Function app lists functions
   - Manual trigger succeeds
   - SQL tables populated

---

## Manual Post-Deploy Validation

### Trigger collector manually

1. Get function host master key:

```bash
az functionapp keys list -g <rg> -n <func-app> --query masterKey -o tsv
```

2. Call admin endpoint:

```http
POST https://<func-app>.azurewebsites.net/admin/functions/AdoMetricsCollector
x-functions-key: <masterKey>
Content-Type: application/json

{}
```

### Check SQL data quickly

```sql
SELECT 'Projects' AS T, COUNT(*) C FROM dbo.Projects
UNION ALL SELECT 'Teams', COUNT(*) FROM dbo.Teams
UNION ALL SELECT 'Iterations', COUNT(*) FROM dbo.Iterations
UNION ALL SELECT 'SprintSnapshots', COUNT(*) FROM dbo.SprintSnapshots
UNION ALL SELECT 'WorkItems', COUNT(*) FROM dbo.WorkItems
UNION ALL SELECT 'BuildSnapshots', COUNT(*) FROM dbo.BuildSnapshots
UNION ALL SELECT 'BuildRuns', COUNT(*) FROM dbo.BuildRuns;
```

---

## Required Azure RBAC Summary

### Function App identity

- Key Vault: `Key Vault Secrets User`
- Storage: `Storage Blob Data Owner`, `Storage Queue Data Contributor`, `Storage Table Data Contributor`
- SQL roles (database principal): `db_datareader`, `db_datawriter`, `db_ddladmin`

### Web App identity

- SQL role (database principal): `db_datareader`
- Optional Key Vault access if future secrets are moved there

---

## Troubleshooting

### 1) Functions visible but not running timer

Symptom:
- `Could not create BlobContainerClient for ScheduleMonitor`

Fix:
- Ensure identity-based `AzureWebJobsStorage__*` settings are present
- Ensure storage RBAC roles are assigned to Function managed identity
- Restart function app after settings/RBAC updates

### 2) Collector runs but org/team processing errors

Fix checks:
- Secret names in `organizations.txt` exactly match Key Vault secret names
- PAT values exist and are enabled
- PAT scopes include Build/Work Item/Project-Team reads required by APIs

### 3) Dashboard returns HTTP 500

Common causes fixed in this codebase:
- SQL syntax incompatibility from SQLite migration (`DISTINCT + ORDER BY` case)
- numeric aggregate cast issues (`Int32` vs `Double`)

If needed, temporarily set:
- `ASPNETCORE_ENVIRONMENT=Development`
- `ASPNETCORE_DETAILEDERRORS=true`

Then revert back to `Production`.

---

## Cost Guidance (Approximate)

Typical production target used here:

- App Service Plan `P1v3 x2`
- SQL `S3`
- Storage + Key Vault + monitoring

Approximate total range: **~$460 to $870 / month** (region/usage dependent).

Use Azure Pricing Calculator for exact numbers.

---

## Security Notes

- Never store PATs in source control.
- Keep PAT values only in Key Vault secrets.
- `organizations.txt` must contain **secret names only**, not PAT values.
- Prefer private networking and stricter SQL firewall rules for hardened production.

---

## Local Development Notes

- Collector local settings template is in `AdoMetrics.Collector/local.settings.json`
- Dashboard local config is in `AdoMetrics.Dashboard/appsettings.json`
- For local testing against Azure SQL, use a valid connection string and identity/auth appropriate to your workstation.

---

## License / Internal Use

Add your organization’s license and governance statements here if needed.

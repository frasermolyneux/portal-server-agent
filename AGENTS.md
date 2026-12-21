# portal-server-agent

Follow the shared [delivery workflow](https://github.com/frasermolyneux/.github/blob/main/docs/delivery-workflow.md).

## Purpose

.NET 11 worker hosted as a Docker container in Azure Container Apps. It discovers
agent-enabled game servers, connects over FTP or SFTP, tails and parses logs, and
publishes server events to Azure Service Bus.

## Repository map

- `src/XtremeIdiots.Portal.Server.Agent.App/` — worker, orchestration, transports,
  parsers, storage, integrations, and event publishing.
- `src/XtremeIdiots.Portal.Server.Agent.App.Tests/` — unit tests.
- `src/Dockerfile` — production container build and entry point.
- `terraform/` — Container App, storage, identity/RBAC, monitoring, and remote-state
  integration for dev and production.
- `.github/workflows/` — CI, container delivery, infrastructure, and deployment.

## Boundaries

- `src/contract/` mirrors platform-monitoring's process-health policy/helper; update
  it with the strategic contract-sync utility, not independently. Aggregate health
  must use complete configured intent and actual progress, not game-event volume
  or successful publication alone. Missing individual agents contribute Degraded;
  stale/unavailable inventory is Unknown. Preserve bounded five-minute snapshots
  without public server identifiers or additional paid per-server alert series.

- This service is the event producer. Service Bus processing belongs in
  `portal-server-events`.
- Preserve the per-server lifecycle: configuration refresh starts, restarts, or
  stops agents; shutdown closes remote-operation sessions and releases resources.
- Blob-backed locks prevent concurrent ownership, and blob offsets preserve log
  tail progress. Do not weaken lease, offset, or cancellation behavior.
- Keep file transport, parsing, publishing, RCON synchronization, plugin lifecycle,
  and ban-file reconciliation as separate integration boundaries.
- Event payloads and queue names come from
  `XtremeIdiots.Portal.Server.Events.Abstractions.V1`; coordinate contract changes
  with its publisher/consumer compatibility.
- Runtime configuration comes from the Repository and Servers Integration APIs plus
  typed settings contracts. Do not embed server addresses or credentials.
- Azure App Configuration, Key Vault, Service Bus, and Blob Storage authenticate
  with managed identity. Do not introduce client secrets or connection strings.
- Preserve Container Apps hosting, health endpoints, and the Docker execution path.

## Change guidance

- Target .NET 11 and use the SDK pinned in `global.json`.
- Keep settings parsing centralized in `IServerConfigProvider` implementations and
  retain compatibility handling unless the consuming contract is deliberately
  changed.
- Add or update focused tests beside changed lifecycle, transport, parsing, storage,
  or publishing behavior.
- For Terraform changes, retain the existing azurerm backend, OIDC remote-state
  access, file-per-resource layout, and dev/prd backend and tfvars selection.

## Useful validation

Choose checks that cover the change:

```pwsh
dotnet build src/XtremeIdiots.Portal.Server.Agent.slnx
dotnet test src/XtremeIdiots.Portal.Server.Agent.slnx
dotnet format src/XtremeIdiots.Portal.Server.Agent.slnx --verify-no-changes
docker build -t portal-server-agent -f src/Dockerfile src/
terraform -chdir=terraform fmt -check -recursive
terraform -chdir=terraform validate
```

## PR verification and deployment

Follow the [PR Verify event matrix](README.md#pr-verification-and-deployment).
Keep `build-and-test` exclusive to real non-draft source validation in PR Verify.
Route label additions through PR Controls, not the required check workflow.
Adding `run-prd-plan` must verify that validation for the exact merge with
`actions: read` only; never substitute a label build or a skipped check.
Re-run all PR Controls jobs for a label-plan retry. Keep the same-attempt
receipt check and live PR, label, head and merge checks before Terraform. Use
`deploy-dev` only for an intended Dev deployment, not to exercise CI. Keep
Terraform and deployment jobs outside source-build cancellation.

CI-only main pushes are excluded by deployment push-path filters before workflow concurrency; they do not enqueue or displace cloud/backend deployments. Automatic deployment requires a change to the workload inputs already declared by the deployment filters; scheduled maintenance and explicit workflow dispatch retain their existing behavior. A deployment-workflow-only change requires explicit dispatch to exercise cloud operations.

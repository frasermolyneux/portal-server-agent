# Portal Server Agent

[![Build and Test](https://github.com/frasermolyneux/portal-server-agent/actions/workflows/build-and-test.yml/badge.svg)](https://github.com/frasermolyneux/portal-server-agent/actions/workflows/build-and-test.yml)
[![Code Quality](https://github.com/frasermolyneux/portal-server-agent/actions/workflows/codequality.yml/badge.svg)](https://github.com/frasermolyneux/portal-server-agent/actions/workflows/codequality.yml)
[![Copilot Setup Steps](https://github.com/frasermolyneux/portal-server-agent/actions/workflows/copilot-setup-steps.yml/badge.svg)](https://github.com/frasermolyneux/portal-server-agent/actions/workflows/copilot-setup-steps.yml)
[![Dependabot Auto-Merge](https://github.com/frasermolyneux/portal-server-agent/actions/workflows/dependabot-automerge.yml/badge.svg)](https://github.com/frasermolyneux/portal-server-agent/actions/workflows/dependabot-automerge.yml)
[![Deploy Dev](https://github.com/frasermolyneux/portal-server-agent/actions/workflows/deploy-dev.yml/badge.svg)](https://github.com/frasermolyneux/portal-server-agent/actions/workflows/deploy-dev.yml)
[![Deploy Prd](https://github.com/frasermolyneux/portal-server-agent/actions/workflows/deploy-prd.yml/badge.svg)](https://github.com/frasermolyneux/portal-server-agent/actions/workflows/deploy-prd.yml)
[![Destroy Development](https://github.com/frasermolyneux/portal-server-agent/actions/workflows/destroy-development.yml/badge.svg)](https://github.com/frasermolyneux/portal-server-agent/actions/workflows/destroy-development.yml)
[![Destroy Environment](https://github.com/frasermolyneux/portal-server-agent/actions/workflows/destroy-environment.yml/badge.svg)](https://github.com/frasermolyneux/portal-server-agent/actions/workflows/destroy-environment.yml)
[![PR Verify](https://github.com/frasermolyneux/portal-server-agent/actions/workflows/pr-verify.yml/badge.svg)](https://github.com/frasermolyneux/portal-server-agent/actions/workflows/pr-verify.yml)

## Documentation

* [Manual Steps](/docs/manual-steps.md) - Post-deployment and environment-specific operational actions
* [Platform Settings Contracts](/docs/platform-settings-contracts.md) - Typed settings contract usage and migration guidance
* [CoD4x Plugin Source Behaviour Matrix](/docs/cod4x-plugin-source-behaviour-matrix.md) - Runtime ownership matrix for plugin-enabled vs agent-owned behavior
* [TeamSpeak Collector](/docs/teamspeak-collector.md) - Read-only voice snapshots, country enrichment and disabled-by-default activation requirements

## Overview

Portal Server Agent is a .NET 11 worker that tails game-server logs over FTP or SFTP and publishes structured events to Azure Service Bus. It runs in Azure Container Apps and coordinates per-server agents for log parsing, ban-file monitoring, status publication, and RCON-backed vote handling. The produced events are consumed by downstream processing components in the portal event pipeline. Infrastructure and deployment are managed through Terraform and GitHub Actions.

Detected truncation or rotation is logged as a possible data gap; replacement
files that grow past the previous offset may not be detectable.

Each parsed chat event receives a capture GUID in `occurrenceId`. Publishing
retries of that capture retain its server-prefixed broker message ID. The identity
does not deduplicate a log line reread after restart: a crash before the next
successful offset checkpoint can produce a new capture of an already published line.
Checkpoint failures can extend that window; this is not exactly-once delivery.

The dedicated playtime producer uses the existing RCON poll for bounded
CoD2, CoD4 and CoD5 roster observations. CoD4x playtime is reserved for the
plugin; the agent does not emit CoD4x observations. For CoD2, CoD4 and CoD5,
join, quit and map records read after the initial end of the log also produce
playtime observations. Their timestamps are agent parse times, not timestamps
from the game log; buffered or delayed logs can shift session boundaries.
Catch-up records are excluded, and detected source interruptions create gaps.
The first record after an uncertain initial end boundary is discarded. Sanitized pending
observations and source cursors use the existing server lock blob, with the
blob lease fencing writes. Coverage counters use a durable per-server producer
epoch (retained across process restarts) and are frozen with each roster; a roster skipped because the in-memory
outbox backlog is occupied increments the capacity counter. Send failures are
retried, not counted as attempt drops. Pending observations more than 24 hours
old are dropped and counted atomically because first submissions beyond that
age are rejected downstream. Stale or untrusted source data is recorded
separately as a gap rather than an outbox age drop. Gaps are logged
and recorded in the blob; they are not all represented by the coverage counters.
An observation or drop held only in memory while blob storage is unavailable
can be lost on abrupt termination. A stored gap does not establish that the
replacement log is fresh or that all source losses were detected.

For Siege and Dry Run sessions, log-source agents check current session state
at most once per minute, with coalesced earlier checks after joins. A confirmed
active session enables a targeted RCON identity/IP refresh every 10 seconds;
lookup failures or expiry stop the faster refresh. Connection IDs are omitted
when continuity is uncertain, including pre-existing or possible map-transition
occupants. Log timestamps and slot/GUID checks cannot prove atomic connection
identity; downstream admission and enforcement must recheck the live occupant.
CoD4x plugin-source mode retains ownership of its own events.

CoD4x plugin install and rollback requests require `artifactPath`,
`artifactStorageAccountName`, and `artifactContainerName`; an optional
`artifactBlobPath` must exactly match the path relative to the agent's configured
`PORTAL_COD4X_PLUGIN_ARTIFACT_ROOT` (default `/tmp/portal-cod4x-plugin-artifacts`).
The path is a blob identifier, not a local artifact source. The managed identity
must have access to the blob. Blobs over 8 MiB are rejected; each concurrent
operation buffers its artifact in memory before unloading the plugin. Configure
the producer and agent with matching roots. Blob paths must use
`releases/{version}/{linux|windows}/x86/portal-cod4x-plugin.{so|dll}` and match
the effective operation version and current Repository server platform; a failed
platform lookup prevents deployment. Deploy producers that supply these fields
for rollback before deploying agent enforcement. Local-only artifact requests
are no longer supported.

## Process health

The monitoring-owned contract mirrored under `src/contract/` publishes bounded
five-minute fleet and ban-delivery snapshots. Expected agents come from the full
paginated inventory, including invalid configurations and disabled-agent ban-sync
intent. Heartbeats prove loop progress; ban checks additionally report transport
failure, overdue delivery and import convergence. Publication acknowledgement is
not database persistence. Individual server failures remain aggregate Degraded;
operational per-server detail stays in Portal. Missing or stale inventory is Unknown.

Application Insights Service Profiler is disabled by default to avoid continuous
profiling overhead. To enable it when needed, set
`ApplicationInsights:Profiler:Enabled` to `true` in the environment's Azure App
Configuration and restart the application. This does not disable ordinary
Application Insights telemetry or process-health snapshots.

## PR verification and deployment

[PR Verify](.github/workflows/pr-verify.yml) runs on `opened`, `synchronize`,
`reopened` and `ready_for_review`. [PR Controls](.github/workflows/pr-controls.yml)
handles label additions separately so they cannot replace source checks.

| Event | Validation | Development | Production |
| --- | --- | --- | --- |
| Non-draft source event | Required `build-and-test` and test summary | Plan by default; with `deploy-dev`, plan, apply and deploy instead | Plan if `run-prd-plan` is present |
| Add `deploy-dev` | Separate same-run build and tests, no PR test summary | Plan, apply and deploy | None, even with `run-prd-plan` present |
| Add `run-prd-plan` | Verify prior source build only; no new build or test summary | None, even with `deploy-dev` present | Plan only after verification |
| Draft, unrelated label addition or label removal | None | None | None |

Dev apply and deployment exclude Dependabot PRs. Plans and deployments require
successful validation. Removing a label starts no work and does not cancel
Terraform already running.

Wait for the latest non-draft source `build-and-test` to succeed before adding
`run-prd-plan`. The read-only verifier must match the exact tested PR merge.
Missing, stale, skipped, cancelled or failed validation cannot authorize a
plan. A label run cannot refresh a required check. If the merge changed,
validate the updated branch through a source event.

After entering the Production queue slot, every production plan rechecks that
the PR is open, non-draft and still has `run-prd-plan` on the same head and
tested merge. A removed label or unreadable PR blocks the plan. To retry a
label-requested plan, **re-run all PR Controls jobs**. A partial retry cannot
reuse verification from a previous attempt.

Development is ephemeral: [Destroy Development](.github/workflows/destroy-development.yml)
is scheduled daily at 23:00 UTC. A plan does not recreate it. Use `deploy-dev`
or dispatch [Deploy Dev](.github/workflows/deploy-dev.yml) only when a deployment
is intended. [Deploy Prd](.github/workflows/deploy-prd.yml) runs on `main`
pushes changing `src/**` or `terraform/**`, on its schedule or by dispatch.
Workflow and documentation changes alone do not trigger a production deployment.

## Contributing

Please read the [contributing](CONTRIBUTING.md) guidance; this is a learning and development project.

## Security

Please read the [security](SECURITY.md) guidance; I am always open to security feedback through email or opening an issue.

# Manual Steps

These are the manual prerequisites and one-off operator tasks that sit outside Terraform / CI for `portal-server-agent`. Keep this short — anything that *can* be automated should be.

---

## CoD4x server operator prerequisites

`portal-server-agent` supports CoD4x as a distinct `GameType` (`CallOfDuty4x`) alongside vanilla `CallOfDuty4`. CoD4x writes a different log format (UTC datestamped per-line; modern player identifiers) and ships with its own ban-file plugins. Server operators must apply the steps below **once per CoD4x server** before the agent is enabled.

### Required server-side plugins

Both plugins are required so the agent's dual-format ban-file push (Phase 3) lands cleanly:

| Plugin          | Purpose                                                                                           |
| --------------- | ------------------------------------------------------------------------------------------------- |
| `legacybanlist` | Maintains the original `ban.txt` (vanilla CoD4 format) — preserved for backwards compatibility.   |
| `simplebanlist` | Maintains the CoD4x "simple" ban list — the format actually consumed by CoD4x servers at runtime. |

Add both to the server's plugin load configuration (typically `loadPlugin legacybanlist` and `loadPlugin simplebanlist` in `server.cfg`). The agent pushes both files on every ban-file sync cycle; either plugin missing on the server side will silently drop the corresponding ban list.

### Required server-side cvars

The agent's CoD4x log parser is built against the **modern** CoD4x log format. The following cvar values are checked once per agent lifecycle via a startup probe (`Cod4xCvarProbe`) that runs immediately after the first successful RCON sync. The probe is **read-only** — it never writes cvars.

| Cvar                      | Required value               | Action on mismatch                                                                                                                                                  |
| ------------------------- | ---------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `g_logSync`               | `1` or `3` (either accepted) | Probe-only — value is logged at Information level for inventory. `3` (instant flush) is preferred for low-latency event ingest; `1` (per-line flush) is acceptable. |
| `g_logTimeStampInSeconds` | `0` or `1` (either accepted) | Probe-only — value is logged at Information level for inventory. Parser handles both timestamp shapes.                                                              |
| `logfile`                 | any non-zero value           | Probe-only — value is logged at Information level for inventory. `0` means no log file is written and the agent will have nothing to tail.                          |

### Verifying after rollout

1. Bring the agent up against the server (`RconEnabled=true`, `GameType="CallOfDuty4x"`).
2. Optional — to see the per-cvar inventory traces (`g_logSync`, `g_logTimeStampInSeconds`, and `logfile`), temporarily override `ApplicationInsights:TelemetryFilter:Traces:MinSeverity` to `Information` in App Configuration. The default `Warning` minimum filters these out.

### CoD4x plugin runtime config automation

`portal-server-agent` now generates and uploads `portal-cod4x-plugin.config.json` automatically during CoD4x plugin install and rollback operations.

- No manual config file creation/copy step is required as part of normal plugin rollout.
- The generated config always uses the current server context `gameServerId`.
- Runtime config values are resolved from `XtremeIdiots.Portal.Server.Agent.App:CoD4xPlugin:*` App Configuration keys (or equivalent environment variable overrides).
- If required runtime config values are missing, lifecycle execution fails closed and records the failure in the `cod4xPlugin` runtime state.
- Publishing a plugin artifact does not install it. Queue an install operation for the target version on each server; the agent attempts to unload the old plugin, uploads the binary and configuration, loads it, and checks its version with `pluginInfo`. For version 0.3 and later it also checks `portalpluginhealth` for the loaded version, server, configuration, `rulesProtocolVersion=1`, and capabilities `cod4x.player.drop`, `cod4x.chat.public`, and `cod4x.chat.private`. Confirm that the health command returns these fields over RCON on each server before enabling rules. Do not restart a game server merely to validate the rollout.

### CoD4x plugin accidental-copy endpoint guard

For plugin versions 0.4.0 and later, the generated runtime config includes both
`expectedBindIp` (the Portal server's `Hostname`, as a canonical dotted-decimal IPv4
address) and `expectedListenPort` (the Portal server's `QueryPort`, an integer from
1 to 65535). The plugin compares these with its current `net_ip` and `net_port`
cvars before Portal I/O. A mismatch or unverifiable configured requirement blocks
Portal I/O while `portalpluginhealth` remains available.

Before requesting a guarded install or rollback, verify that the Portal address
and query port match the running server's `net_ip` and `net_port`. The Portal
hostname must be a concrete, non-loopback unicast IPv4 literal; DNS names, wildcard
addresses and IPv6 are not supported by this guard. The agent does not resolve DNS
or translate public/NAT endpoints to local binds. Invalid endpoint input fails the
guarded operation before unloading, loading or uploading to the target. For a
guarded operation to succeed, `portalpluginhealth` must also report the Portal
endpoint, `endpointGuard=Matched`, `endpointGuardConfigured=true`, and
`outboundBlocked=false`.

This is an accidental-copy check for statically bound servers, not cryptographic
identity. Copies that retain the same cvars, or a deliberately modified plugin,
are outside its protection.

Deploying the agent does not retrofit existing plugin config files. A
user-initiated install of a new version regenerates the config; requesting the
already-current version skips regeneration only when it is healthy and its guard
matches the Portal endpoint. Requesting an install of an unguarded or mismatched
current version regenerates its config. Existing configs with neither expected
key retain legacy behavior until such an install, and older plugin versions ignore
the added keys. No additional Portal settings fields are required.

Versions below 0.4.0 are deployed without the pair and emit an unguarded warning,
including on rollback; they do not enforce this check. For safety, versions that
cannot be classified as an older numeric version require a valid endpoint pair.

### Per-server plugin credentials

Credential management is opt-in. Before enabling it, deploy the compatible
gateway receipt policy, publish a receipt-capable plugin artifact (0.5 or later),
and assign the Agent's managed identity these APIM subscription actions:
`Microsoft.ApiManagement/service/subscriptions/read`,
`Microsoft.ApiManagement/service/subscriptions/write`, and
`Microsoft.ApiManagement/service/subscriptions/listSecrets/action`.
No runtime subscription delete or regenerate permission is required.

Set these nonsecret App Configuration keys under
`XtremeIdiots.Portal.Server.Agent.App:CoD4xPluginCredentials:`:

| Key | Value |
| --- | --- |
| `Enabled` | `false` until the coordinated prerequisites and development validation pass |
| `ApiManagementResourceId` | Full ARM resource ID of the environment's APIM service |
| `ProductId` | `cod4x-plugin` |

Options are bound at startup: enabling requires an Agent restart/new revision.
Credentials are never stored in App Configuration or the Repository settings
document. Existing `cod4xPlugin` operation requests remain the operator surface;
no new settings fields or UI are required.

When enabled, each explicit install or rollback stages a fresh credential for
`cod4x-server-{gameServerId}` and regenerates the runtime config, including
`credentialRotationId`. Even an install of the already-current version reloads
the plugin and rotates its credential. Retrying the same operation ID reuses a
staged candidate; an interruption before staging can regenerate it. Health
polling does not rotate credentials. Targets below 0.5
are rejected before APIM or game-server mutation. Publishing an Agent or plugin
release does not itself queue a game-server installation.

New operations validate the artifact path, extension, plugin root and any
required blob-source metadata before starting rotation. Artifact staging and
runtime-config validation finish before the current plugin is unloaded.
Transient staging failures leave an existing rotation pending for retry with
the same staged credential.

The old dedicated key remains valid until the currently loaded plugin reports
a v2 receipt for its own accepted ingest request, with the expected server,
subscription, rotation ID and nonce. The Agent independently verifies the
HMAC-SHA256 using the staged key and requires `endpointGuard=Matched` and
outbound I/O allowed. A hash-only/v1 receipt is not accepted. The shared-key MAC
is not gateway-exclusive attestation. No synthetic Agent ingest probe is used.
An install can remain Running while waiting for real accepted traffic; initial
migration never revokes the shared legacy credential.

Running is recorded once; pending ticks do not repeatedly upsert the Repository
document. Pending phase/error details remain in the journal and operational
telemetry, so the UI's pending timestamp/reason is not continuously refreshed.
Terminal updates re-read and merge the latest settings, but the existing
unversioned whole-document API still permits a concurrent edit after that read
to be overwritten. This mitigation removes the new hot-loop write exposure;
it does not claim atomic terminal updates or eliminate the pre-existing race.

Agent-owned runtime/health/rollout presentation updates do not restart the
server agent. Operator configuration and operation-request changes still do.
A confirmed unloaded plugin during a pending rotation is restored with the
same staged credential; an RCON outage or missing receipt alone does not
trigger reinstallation. A pending operation pauses without changing keys if
its target, agent name, endpoint or rollout gate becomes invalid; restore
the original values to resume. If management is disabled and the journal
cannot be checked, the operation stays queued without shared-key fallback.
An unload must use a separate operation ID while a rotation is pending; a
same-ID unload waits. After a separate unload, restore the original request
and operation ID to resume the rotation. A malformed request that may belong
to an unfinished rotation remains queued until corrected.

The separate leased journal is `server-locks/credentials/{gameServerId}.json`;
the existing server lock/playtime outbox payload is unchanged. It contains
operation IDs, phases, ETags and key fingerprints, not raw keys. Interrupted
steps resume on subsequent lifecycle ticks while the original request remains
queued. Before staging a key, the agent journals its fingerprint; a staged key
is accepted only if it matches that fingerprint and the untouched key remains
unchanged. If an earlier interrupted PATCH arrives after a retry has journaled
a different candidate, the mismatch stops rotation for operator investigation;
the old key is not retired. A lost retirement response is recovered only when
the candidate still matches, the old key changed, this operation's retirement
marker is present, and current receipt/endpoint proof passes again.
If that request was removed or replaced, recover the original operation
ID, action and target rather than queueing a different rotation. An observed
ownership/key conflict stops explicitly and requires operator investigation.
Do not delete the journal or revoke keys to force progress: an existing
subscription without a matching journal is refused to protect its unknown
active credential. A migrated server also refuses shared-key fallback when
credential management is disabled; queued operations remain pending and resume
with the same ID when management is re-enabled.

Absent subscriptions are provisioned automatically with a keyless PUT under
the journal lease; subsequent key changes use concrete ETag-conditional,
single-slot PATCH requests. APIM does not provide usable conditional creation:
a late PUT can preserve keys yet overwrite operational metadata if a privileged
external operator creates or edits the same subscription concurrently. Avoid
manual APIM edits during provisioning/rotation. Observed conflicts fail closed;
the journal lease does not fence external administrators, and this residual
rare provisioning race is not claimed to be eliminated.

### Rules trigger identity

The agent emits a distinct observation ID for each parsed connect or IP-resolution event and uses it in the Service Bus message ID. An IP-resolution retry retains its ID and original observation time while the same player and connection remain tracked; a continuity reset invalidates that pending identity. Other messages use a fresh message ID per send. Log joins and individually identified RCON players receive a best-effort connection ID, reused for matching IP and status observations and replaced on an observed disconnect or slot occupant change. A partial roster does not establish that missing players have disconnected. Map transitions preserve matching tracked IDs; a transport or publishing continuity failure resets them.

The agent does not invent a native generation or plugin connection ID. RCON and logs cannot prove continuity across every missed or replayed event: a same-GUID reconnect may be mistaken for the previous connection, while a restart or replay can cause a rule to run again. Slot/GUID checks cannot eliminate a race before an RCON action. These IDs do not add an outbox or guarantee replay after a publish failure or process restart. Plugin-enabled CoD4x servers remain the source of their own events.

### Cross-references

- Log parser: `src/XtremeIdiots.Portal.Server.Agent.App/Parsing/Cod4xLogParser.cs` (Phase 1 — modern format only).
- Ban-file dual-format push: `src/XtremeIdiots.Portal.Server.Agent.App/BanFiles/` (Phase 3 — pushes both `ban.txt` legacy and CoD4x simple formats).
- Cvar probe service: `src/XtremeIdiots.Portal.Server.Agent.App/Agents/Cod4xCvarProbe.cs`.
- Platform settings architecture and troubleshooting: [Platform Settings Contracts](platform-settings-contracts.md).

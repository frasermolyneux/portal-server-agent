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

### Rules trigger identity

The agent emits a distinct observation ID for each parsed connect or IP-resolution event and uses it in the Service Bus message ID. An IP-resolution retry retains its ID and original observation time while the same player and connection remain tracked; a continuity reset invalidates that pending identity. Other messages use a fresh message ID per send. Log joins and individually identified RCON players receive a best-effort connection ID, reused for matching IP and status observations and replaced on an observed disconnect or slot occupant change. A partial roster does not establish that missing players have disconnected. Map transitions preserve matching tracked IDs; a transport or publishing continuity failure resets them.

The agent does not invent a native generation or plugin connection ID. RCON and logs cannot prove continuity across every missed or replayed event: a same-GUID reconnect may be mistaken for the previous connection, while a restart or replay can cause a rule to run again. Slot/GUID checks cannot eliminate a race before an RCON action. These IDs do not add an outbox or guarantee replay after a publish failure or process restart. Plugin-enabled CoD4x servers remain the source of their own events.

### Cross-references

- Log parser: `src/XtremeIdiots.Portal.Server.Agent.App/Parsing/Cod4xLogParser.cs` (Phase 1 — modern format only).
- Ban-file dual-format push: `src/XtremeIdiots.Portal.Server.Agent.App/BanFiles/` (Phase 3 — pushes both `ban.txt` legacy and CoD4x simple formats).
- Cvar probe service: `src/XtremeIdiots.Portal.Server.Agent.App/Agents/Cod4xCvarProbe.cs`.
- Platform settings architecture and troubleshooting: [Platform Settings Contracts](platform-settings-contracts.md).

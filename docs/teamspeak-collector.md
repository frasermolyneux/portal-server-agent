# TeamSpeak collector

The worker can independently collect TeamSpeak 3 channel/member snapshots and
send `VoiceObservationDto` to Repository `client.Voice.V1.Observe`
(`PUT v1/voice-servers/{id}/observations`). Repository owns identities, session
boundaries and last-good snapshots; the agent is not a second session database.
The Repository client, abstractions, testing client and settings contracts use
the published 6.0.10 release.

Collection is **disabled by default**. It does not depend on `AgentEnabled` and
never starts a game-agent run loop or contributes game-health intent for TeamSpeak. Its lease uses
`server-locks/voice/{server-guid}.lock`, separate from the game lease, with the
existing managed-identity storage access. A lost lease cancels the query and
prevents publication. Settings refresh on every polling cycle, and each
connection is disposed after observation and any icon downloads, or on
cancellation or failure. Each discovered
server has an independent start-to-start polling loop; a slow server does not delay
other targets. Confirmed inventory removal cancels that server's loop.

## Read-only query path

Only these commands are sent over SSH ServerQuery, with strict SHA256 host-key
verification: `use sid=N`, `serverinfo`,
`channellist -topic -flags -voice -limits -icon`,
`clientlist -uid -groups -ip -times`, and `ftinitdownload` for channel icons only.
The client and server counts are read again before building the observation.
No raw TCP query, `serveradmin`, trust-on-first-use,
notifications, channel subscriptions, permission edits, kicks or bans are used.
The transport has bounded command timeouts and response sizes. Future administration
should be a separate operation/credential boundary, not a change to this read-only
collector or a global prohibition on TeamSpeak administration.

### Channel icons

Custom channel icon ids are published with each channel; built-in client icons
(ids up to 600) have no server file and are omitted. After publishing, the agent
downloads only the ids Repository returns in `MissingIconIds`: at most five per
cycle, one at a time, within 10 seconds and 64 KiB each. Each file needs outbound
TCP to the configured hostname on the port TeamSpeak returns (normally 30033);
the transfer is unencrypted, so the bytes must match the icon id (CRC32) and be
PNG, GIF or JPEG. A failed or rejected icon is retried after an hour and never
affects the observation. No permissions beyond the existing query account are
needed.

Channel order is resolved as a sibling predecessor chain, not an ID sort.
Invalid/cyclic hierarchies, command failures and missing required fields are
failures, not empty complete snapshots. ServerQuery sends empty values as bare
keys. When one identity holds several connections, only the oldest is published.
Query clients are not published as voice members and do not affect completeness. A failure log names the failing step; exception text is included
only for the collector's own data-free validation messages.

The connection key hashes UID, `clid` and `client_lastconnected`, never an IP.
It is stable across collector restarts/lease handovers and changes on reconnect
only if the server supplies a reliable last-connected timestamp. Until verified,
`ConnectionIdentityVerified` must remain false and observations remain Partial
(see the [accepted Production exception](#accepted-production-exception)).
Before setting it true, demonstrate stable keys over consecutive polls and a
different key on reconnect (including recyclable `clid` and rapid reconnects)
on every configured target. If the second-resolution timestamp cannot distinguish
connections, retain Partial and revise the identity source; do not accept a collision.

Complete also requires server-reported channel and voice-client counts to match
both reads, unchanged voice-client identity/channel/group data between reads,
valid channel references, positive connection timestamps, and IP visibility for
every voice member. The voice count is `virtualserver_clientsonline` minus
`virtualserver_queryclientsonline`: the total on its own can lag the client list
while ServerQuery bots (or the collector's own login) connect and disconnect.
Reads are not atomic; changed voice membership is Partial, and an
`observation incomplete` log names the failed checks.
Query failures publish QueryFailed/Unreachable with no fabricated members.
Partial/failure observations do not close sessions in Repository.

IPs are sent only to the same managed-identity/API Management GeoLocation
`GeoLookup.V1_1.GetIpIntelligence` route games use. Its existing server-side IP
cache is reused, plus library-default client caching. Only country code/name
are included in observations; IPs, credentials and raw responses are not logged
by the collector or persisted in its lease. A failed country lookup is an explicit
query failure, not successful enrichment. Failed/unavailable MaxMind country
results are rejected even when the overall API response is successful; a
ProxyCheck-only failure does not block country data because it is unused.
Repository and GeoLocation clients are resolved within explicit DI scopes.
The enabled collector suppresses Application Insights dependency telemetry for
its configured GeoLocation endpoint, on both successful and failed HTTP requests,
so IP-bearing request paths/names/properties are not retained. Other API routes
and the collector's sanitized failure logs remain observable.
Querying plus enrichment has a total
30-second deadline, with separate 10-second setup and 5-second publication budgets.
Expiry publishes a fresh failure observation, never a restamped old roster.
These bounds and the maximum 60-second per-server interval preserve headroom
under Repository's 120-second observation/session freshness contract.

## Activation and portal-environments handoff

The approved password location is Portal's existing **Repository Key Vault**:
`{server-guid}-teamspeak-query-password`. Store/update it through the existing
per-server `teamspeak-query` settings route, which resolves it on configuration
reads. Do not copy the password into App Configuration, worker environment
variables, another vault, or source control. The schemaVersion 1 settings document
needs `hostname`, `port` (10022), `virtualServerId`, dedicated `username`,
`password`, `hostKeyFingerprint`, `publicHostname` and `voicePort` (9182).
Account creation and the server record are later owner-controlled rollout steps.

The dedicated account needs these effective permissions on its selected virtual
server, not a general administrator group:

| Permission | Needed operation |
| --- | --- |
| `b_virtualserver_select` | Select the configured virtual server |
| `b_virtualserver_info_view` | Read server information/counts |
| `b_virtualserver_channel_list` | List channels |
| `b_virtualserver_client_list` | List clients including UID/groups/times |
| `b_client_remoteaddress_view` | Read voice-client IPs |
| `i_channel_subscribe_power` | At least the highest channel needed subscribe power for complete visibility |
| `i_client_serverquery_view_power` | At least query clients' needed view power for count reconciliation |

This is the required read capability set, **not a verified production grant**.
The owner must confirm effective permissions, hidden-channel visibility and
voice-client IPs against the running TeamSpeak permission system. Create the
dedicated ServerQuery login using the existing owner administration path; login
creation/modification permissions must not be granted to the deployed collector.
Do not grant permission-management, client-move/kick/ban, server/channel edit,
file-transfer, flood-exemption or cross-server administrator permissions.

In portal-environments' existing environment-labelled App Configuration data:

| Key | Initial value/action |
| --- | --- |
| `XtremeIdiots.Portal.Server.Agent.App:VoiceCollector:Enabled` | `false` until the monitored activation window |
| `XtremeIdiots.Portal.Server.Agent.App:VoiceCollector:ConnectionIdentityVerified` | `false` until identity evidence on all targets |
| `XtremeIdiots.Portal.Server.Agent.App:VoiceCollector:PollIntervalSeconds` | `60` (30-60 supported, independent per-server start-to-start cadence) |
| `XtremeIdiots.Portal.Server.Agent.App:VoiceCollector:CommandIntervalMilliseconds` | `1000` (500-3000 supported within the collection budget) |
| `GeoLocationApi:BaseUrl` / `GeoLocationApi:ApplicationAudience` | Reuse the existing games GeoLocation route/audience |
| `XtremeIdiots.Portal.Server.Agent.App:GeoLocationApi:ApiKey` | Agent consumer's Key Vault-backed API Management subscription reference, never plaintext |

The worker already selects `XtremeIdiots.Portal.Server.Agent.App:*` and now also
`GeoLocationApi:*` with its environment label. These options are bound at startup;
restart/redeploy for option changes. Repository per-server settings refresh each cycle.
Confirm the agent identity is authorised for the existing GeoLocation API route/
subscription; the Repository API ServiceAccount role already covers observations.
Use portal-environments' existing
`terraform/app_configuration_key.tf` / `geo_location_api.consumers` mechanism:
add the agent consumer with `app_config_prefix =
"XtremeIdiots.Portal.Server.Agent.App"` and its `keyvault_secret_uri`. The prefix
is trimmed by the worker, resolving to `GeoLocationApi:ApiKey`. The shared
GeoLocation base URL/audience keys already exist. Add the four collector option
keys alongside the existing agent-scoped keys with `label = var.environment`.
No new password distribution or worker direct access to the Repository password
vault is needed. Do not reuse another application's subscription without its
documented consumer authorisation.

The runtime route must be Container Apps outbound DNS/public TCP **10022** to
the configured query hostname. Confirm host/firewall allowlisting for its actual
egress addresses. The owner's Tailscale route is **not** a deployed runtime route;
do not add Tailscale or an SSH tunnel as a workaround. Pin the independently
verified public host key in settings; do not hard-code a production hostname/key.

Do not insert a `GameType = 25` / TeamSpeak3 record until every unfiltered inventory
consumer has upgraded its enum and query/RCON handling. This agent now understands
25 and excludes it from game run loops, but does not upgrade other consumers.
The observation endpoint rejects records not stored as TeamSpeak3, so a fake
game type is not a rollout workaround.

Use staged acceptance:

1. Before enabling, the owner verifies authentication and the required read
   capabilities with the dedicated account, including visibility, counts and
   voice-client IPs. A prior short owner probe at 500 ms pacing with no voice
   clients proved none of these.
2. Enable Production with `ConnectionIdentityVerified=false` for a monitored
   acceptance window. Observations remain Partial and do not close sessions.
   Verify authentication from the Azure runtime, outbound TCP 10022, count
   reconciliation, voice-client IP visibility and country lookup, and sustained
   polling without flood rejections. Keep the 1000 ms/60 s defaults initially;
   do not treat them as measured safe rates. Record the deployed revision,
   readiness and successful observation counts/status for the explicit window.
   Existing game-process health is not proof of voice collection.
3. If any acceptance check fails, disable collection and redeploy through the
   normal workflow, then verify that a new agent process picked up the disabled
   option and stopped querying. A dispatch with the same image reference does
   not guarantee a new revision or restart. Do not mark the feature
   production-verified merely because the image ships.

Keep `ConnectionIdentityVerified=false` until the connection-key behaviour above
has been verified on every configured target.

### Accepted Production exception

On 2027-01-01 the owner set `ConnectionIdentityVerified=true` for Production
(portal-environments #121) with part of the evidence above outstanding. The
evidence covers the one target configured then, virtual server 3:

- Keys did not change in 837 comparisons between consecutive polls, and no voice
  client lacked a last-connected timestamp. This is the total for the whole watch
  (21:23-21:38 UTC); portal-environments #121 quotes the interim count of 487
  taken at 21:31 UTC.
- One voice client that reconnected after about 11 seconds got a new key, with a
  new `clid` and last-connected timestamp.

A reconnect within the same second and a reconnect reusing the same `clid` were
**not** tested. The owner accepted that risk. The acceptance does not extend to
other targets. If a key collision is observed, set the option back to `false`,
restart the agent and revise the identity source.

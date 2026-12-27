# Runtime limits

MateMCP applies configurable fairness limits to each Agent and each validated OAuth authorization grant. Policy is managed centrally and propagated to the Agent and Relay without restarting either process.

## Policy hierarchy

Effective values use this precedence:

1. OAuth client override for the selected Agent and stable ClientKey.
2. Agent override.
3. System default.

A blank Agent/client override inherits the next level. System defaults require all eight values.

| Limit | System default | Per-client default | Allowed range |
|---|---:|---:|---:|
| Concurrent MCP requests | 16 | 8 | 1–64 |
| Pending Relay requests | 64 | 32 | 1–4096 |
| Requests per minute | 300 | 120 | 1–10,000 |
| Interactive shell sessions | 8 | 4 | 1–64 |

The pending-request limit is enforced by Relay. Concurrency, request-rate, and shell-session limits are enforced by the Agent.

## Enforcement

- Relay pending capacity: AgentConnection tracks total and per-client admitted requests. A client over its own limit receives 429 client_busy; an Agent over its aggregate limit receives 429 agent_busy. Responses include Retry-After and bounded capacity headers.
- Relayed concurrency: RelayRequestScheduler uses cancellation-aware dynamic gates for Agent-wide and per-client concurrency. Updated policies resize gates without terminating active requests.
- Agent-side concurrency: AgentRequestConcurrencyMiddleware applies the shared dynamic Agent/client gates to every MCP request, including relayed and direct/local traffic. RelayRequestScheduler also gates relayed work upstream to prevent excessive queueing; the Agent gate is the final combined cap.
- Request rate: AgentRequestRateLimitMiddleware uses one-minute fixed windows at Agent and client scope. It runs after authenticated request context is established and prunes inactive client windows; the in-memory client-window table is capped at 4096 entries.
- Shell sessions: InteractiveShellSessionManager reserves Agent and client capacity before spawning PTY/ConPTY. Reservations are released on success or failure; closing/expiry frees the active slot.

Browser automation and native Computer Use remain a single shared resource protected by the exclusive lease. They do not receive configurable concurrency greater than one.

## Administration and propagation

- Portal: /admin/limits (requires the admin policy and antiforgery token).
- Persistence: AgentRuntimeLimitPolicies with system, agent, and client scopes.
- Client directory: AgentRuntimeClients, populated from validated runtime activity. It stores a stable grant key and display name, not OAuth tokens or raw grant identifiers.
- Audit: each successful policy change writes admin.runtime_limits.updated with the acting administrator, scope, previous stored values, new stored values, and application=pending. Null override values mean inheritance (or built-in defaults if no system policy existed).
- After successful application, the authenticated Agent and Relay acknowledge the version at their respective runtime-limits/applied endpoints. Failed acknowledgements are retried on subsequent polls; duplicate/older versions are ignored by the API.
- The portal displays the desired policy version and last acknowledged version and timestamp for the selected Agent and the last reporting Relay instance. This is historical application confirmation, not a live connectivity or all-Relay-replicas guarantee.
- Snapshot reads retry on a subsequent poll if a policy change is detected between version and policy reads.
- Agent snapshot: GET /api/agents/{agentId}/runtime-limits, authenticated with the enrolled Agent device credential.
- Relay snapshot: GET /internal/relay/runtime-limits, authenticated with the configured internal API key.
- Agent and Relay poll every 20 seconds. Snapshot versions are based on the monotonic audit-event ID; stale or duplicate versions are ignored.

Schema upgrades create the policy and client-registry tables for both SQLite and SQL Server. The existing EnsureCreated startup flow remains unchanged.

## Runtime behavior

- Lowering concurrency does not cancel admitted work. New requests wait until active work drains below the new limit.
- Lowering pending capacity rejects new Relay admissions; already pending requests are not discarded.
- Lowering shell-session capacity does not close existing shells. New sessions are rejected until the active count falls below the new limit.
- Rate-limit changes use the existing fixed-window counters. A lower value can therefore reject requests immediately until the current minute window resets.
- Removing an Agent/client override restores inheritance from the next policy level.
- A disconnected Agent/Relay applies the latest policy after reconnect and the next successful poll.

## Validation

~~~powershell
dotnet test tests/MateMCP.Agent.Tests/MateMCP.Agent.Tests.csproj --no-restore --filter "FullyQualifiedName!~UserSecretStorePlatformTests"
dotnet test tests/MateMCP.Relay.Tests/MateMCP.Relay.Tests.csproj --no-restore
dotnet test tests/MateMCP.Api.Tests/MateMCP.Api.Tests.csproj --no-restore
~~~

The tests cover policy precedence and validation, SQLite schema upgrade, authenticated snapshot endpoints, admin authorization/antiforgery, live Agent concurrency/rate/shell limits, and Relay per-client backpressure.
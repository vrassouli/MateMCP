# Agent client isolation

Use this skill when changing how multiple independent MCP clients share one MateMCP Agent.

## Trusted identity flow

- Relay derives ClientKey and ClientName from the validated OAuth principal or the Control Plane-validated per-device API key (`AgentId` + `KeyId`, displayed as `"API key client"`), never from MCP arguments or caller-provided identity headers.
- ClientKey must distinguish OAuth authorization grants and per-device API keys, not merely user accounts or provider names. The current identity is derived from the client ID plus verified grant/key identifier and stored as a stable hash. Renewing or rotating a device API key changes its `KeyId` and `ClientKey`.
- Relay-to-Agent identity metadata is authenticated with the per-Agent HMAC key. The Agent rejects partial, missing-signature, expired, or invalid internal context headers.
- The Agent stores the verified AgentRequestContext in HttpContext.Items and pushes it to an AsyncLocal ambient scope only for the authenticated request lifetime. Always restore the previous ambient context when the request completes.
- A direct/local MCP request without Relay metadata is treated as the local MCP client. Never use an untrusted header or tool argument as a substitute for the signed Relay context.

## Approval semantics

- AllowSession is scoped by both ClientKey and MCP logical SessionId. A grant from ChatGPT/session A must not authorize Gemini or ChatGPT/session B.
- Persistent AllowAlways rules intentionally remain Agent-wide. Do not scope or reinterpret them by client without an explicit product decision and migration plan.
- The cross-layer two-client concurrency path is covered by tests/MateMCP.Relay.Tests/MultiClientIsolationIntegrationTests.cs: separate OAuth grant identities pass through RelayRequestScheduler, signed Agent context headers, BearerTokenMiddleware, and the Agent concurrency gate.
- Pending approval records and remote approval summaries should identify the requesting client and a bounded session label without exposing tokens or raw request payloads.
- Relay operation deduplication must be scoped by ClientKey, logical SessionId, and OperationId. When a legacy request has no authenticated ClientKey, do not deduplicate it across requests.

## Stateful resource ownership

- Each interactive shell session records its owner ClientKey and resource session. Enforce ownership on read, write, secret injection, command inspection, and close. The local Companion management surface is a trusted local control path and may inspect/manage all local sessions.
- For authenticated relayed OAuth grants and verified per-device API keys (carrying a Control Plane-verified `KeyId`), the reserved relay-stateless-<GUID> correlation ID (including an echoed Relay-generated ID) denotes a transport without stable session identity. Shell, browser/desktop leases, and visual captures use the same grant/key-scoped resource identity across these IDs. Explicit client session IDs, local clients, legacy API-key auth responses without a `KeyId`, OAuth principals without a verified grant identifier, and legacy Relay clients retain session boundaries. The Relay emits or accepts the reserved marker only for a verified grant/key identity; unqualified marker inputs are normalized. The Agent additionally requires the signed HasVerifiedGrant flag, which defaults false for older Relay versions. Never infer verified grant identity from the marker or client key prefix alone. Stateless conversations on a single OAuth grant or device API key cannot be distinguished. Never use ResourceSessionId for AllowSession approvals or operation deduplication; those continue to use the complete logical SessionId. Never infer statelessness from arbitrary GUID-shaped explicit session IDs.
- The configured project workspace is shared across OAuth clients. filesystem_write requires expectedSha256 for updates to existing files, serializes writes per normalized path, writes atomically, and returns conflict on stale versions. New files are created without overwriting an existing path. Arbitrary shell commands can still mutate the shared workspace outside this coordinator; do not claim shell-level write isolation.
- Browser automation and native desktop Computer Use currently share one exclusive per-Agent lease because both operate on shared interactive state. Acquire/renew it before a stateful action; reject a different owner with a clear conflict message.
- CDP WebSocket shutdown must be bounded: send the close frame with a short timeout, cancel the receive loop, wait briefly, then abort the socket as a fallback. Never await a full WebSocket close handshake with CancellationToken.None during disposal. Bound connection setup and individual CDP commands as well.
- BrowserAutomationService.DisposeAsync must also bound its gate wait and abort active CDP sockets before best-effort process cleanup; never wait indefinitely for an in-flight browser operation.
- The lease has a configurable idle duration (five minutes by default) captured when acquired. Pin ownership while authenticated owner requests are in flight; do not allow explicit release to transfer ownership during another active owner request. Release explicitly through computer_use_release when idle. The local Companion Stop action remains authoritative and clears the lease.
- Keep the public Companion indicator limited to the client display name. Do not expose ClientKey, OwnerSessionId, target/window title, or other private state in the public indicator file.
- Browser visual captures are owned by the creating ClientKey and resource session; another client or explicit resource session must not be able to compare or retrieve them.

## Activity attribution and privacy

- Runtime activity may include validated ClientKey, bounded ClientName, and bounded MCP SessionId, in addition to JSON-RPC method, tool name, safe outcome, duration, and correlation ID.
- Project telemetry is allowed only when the Agent resolves a project reference and returns its canonical configured project name through dedicated internal response metadata.
- Never persist MCP arguments, command text, request/response bodies, file contents, credentials, tokens, environment values, approval secrets, or raw exception payloads.

## Runtime limits

- Persist policy in the API AgentRuntimeLimitPolicies table with three scopes: system, agent, and client. Effective precedence is client override → Agent override → system default.
- The /admin/limits portal is admin-only and antiforgery-protected. Every successful change must save an admin.runtime_limits.updated audit event in the same database save.
- Store the validated OAuth grant identity in AgentRuntimeClients as a stable bounded ClientKey plus display name and first/last-seen timestamps. Never store OAuth tokens or raw grant identifiers in this registry.
- Agent polls its own snapshot using its enrolled device credential; Relay polls active-Agent snapshots using the configured internal API key. Both poll every 20 seconds and apply only newer versions.
- Relay enforces pending-request capacity and upstream concurrency per Agent/OAuth grant. Agent applies a shared final concurrency gate to all MCP requests (relayed and direct/local), plus fixed-window request rates and shell-session limits per Agent/grant.
- Reductions never cancel admitted requests or terminate existing shell sessions. Pending capacity reductions reject new admissions until the queue drains. Rate limits use current fixed-window counters.
- Runtime policy defaults: Agent concurrency 16, pending requests 64, requests/minute 300, shell sessions 8; per-client defaults 8, 32, 120, and 4 respectively. Allowed ranges are validated in the API before persistence.

- System/Agent operational limits cover shell lifetime/buffers, interactive lease idle duration, MCP body size, Relay timeouts/grace and Code Mode admission/batches/timeout. Preserve existing session/lease settings, enforce hard transport/sandbox ceilings, and retain Agent/client overrides on system reset. See docs/runtime-limits.md.

## Remaining product controls

- Browser automation and native Computer Use still share one browser/desktop context. The per-Agent exclusive lease serializes stateful control; separate browser contexts per OAuth client remain future work.

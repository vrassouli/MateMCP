# Agent client isolation

Use this skill when changing how multiple independent MCP clients share one MateMCP Agent.

## Trusted identity flow

- Relay derives ClientKey and ClientName from the validated OAuth principal, never from MCP arguments or caller-provided identity headers.
- ClientKey must distinguish OAuth authorization grants, not merely user accounts or provider names. The current identity is derived from the OAuth client ID plus authorization/grant ID and stored as a stable hash.
- Relay-to-Agent identity metadata is authenticated with the per-Agent HMAC key. The Agent rejects partial, missing-signature, expired, or invalid internal context headers.
- The Agent stores the verified AgentRequestContext in HttpContext.Items and pushes it to an AsyncLocal ambient scope only for the authenticated request lifetime. Always restore the previous ambient context when the request completes.
- A direct/local MCP request without Relay metadata is treated as the local MCP client. Never use an untrusted header or tool argument as a substitute for the signed Relay context.

## Approval semantics

- AllowSession is scoped by both ClientKey and MCP logical SessionId. A grant from ChatGPT/session A must not authorize Gemini or ChatGPT/session B.
- Persistent AllowAlways rules intentionally remain Agent-wide. Do not scope or reinterpret them by client without an explicit product decision and migration plan.
- Pending approval records and remote approval summaries should identify the requesting client and a bounded session label without exposing tokens or raw request payloads.

## Stateful resource ownership

- Each interactive shell session records its owner ClientKey and MCP SessionId. Enforce ownership on read, write, secret injection, command inspection, and close. The local Companion management surface is a trusted local control path and may inspect/manage all local sessions.
- Browser automation and native desktop Computer Use currently share one exclusive per-Agent lease because both operate on shared interactive state. Acquire/renew it before a stateful action; reject a different owner with a clear conflict message.
- The lease expires after five minutes without activity and can be released explicitly through computer_use_release. The local Companion Stop action remains authoritative and clears the lease.
- Keep the public Companion indicator limited to the client display name. Do not expose ClientKey, OwnerSessionId, target/window title, or other private state in the public indicator file.
- Browser visual captures are owned by the creating ClientKey and SessionId; another client/session must not be able to compare or retrieve them.

## Activity attribution and privacy

- Runtime activity may include validated ClientKey, bounded ClientName, and bounded MCP SessionId, in addition to JSON-RPC method, tool name, safe outcome, duration, and correlation ID.
- Project telemetry is allowed only when the Agent resolves a project reference and returns its canonical configured project name through dedicated internal response metadata.
- Never persist MCP arguments, command text, request/response bodies, file contents, credentials, tokens, environment values, approval secrets, or raw exception payloads.

## Remaining product controls

- Per-client configurable request/concurrency/rate quotas and an admin-managed limits UI are not implied by session ownership or the exclusive interactive lease. Implement them as a separate persisted policy with authenticated admin-only management and tests.
- Isolated browser contexts per client are not provided by the current shared browser. The exclusive lease is the intentional safety boundary until separate browser profiles/contexts are implemented.
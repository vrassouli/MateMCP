# Architecture

MateMCP is a macOS-first local Agent connected through a Relay and OAuth Control Plane. Direct port forwarding is no longer required for the normal product flow.

## Boundaries

- Project roots are configured by the user and enforced by MateMCP's own path resolver.
- MCP Roots are not treated as an authorization mechanism.
- Every remote `/mcp/{agentId}` URL requires an OAuth token issued to the Agent owner for that exact Agent resource.
- The public `/mcp` endpoint is additive: OAuth selects one active Agent owned by the authenticated account, then binds the token to that Agent and the stable `/mcp` audience. Relay routing uses only the token's `agent_id` claim; request arguments cannot choose an Agent.
- Legacy `/mcp/{agentId}` URLs remain supported with their original per-Agent audience and token/path equality checks.
- The public connection profile is read-only and identifies the token-bound Agent; profile lookup is owner-scoped and does not expose Agent credentials or secret material.
- Public deployments must use HTTPS; insecure HTTP exists only as an explicit development override.
- File operations are project-relative and canonicalized before access.
- Shell execution uses a configured project as its working directory.
- Every implemented filesystem and shell action writes an audit entry.

## Identity and enrollment

The Companion uses a native browser sign-in flow based on OAuth Authorization Code + PKCE. It starts a temporary callback listener bound only to `127.0.0.1`, opens the Control Plane authorization page, and completes enrollment after the authenticated user confirms the account and device. The authorization code and PKCE verifier are exchanged directly by the local Agent; no device code or credential is copied through the UI. The resulting per-Agent credential is stored in the operating system secure store (macOS Keychain or Windows Credential Manager). Relay validates it with the Control Plane at WebSocket connection time. The legacy device-authorization endpoints remain available for compatibility, but the current Companion uses the native flow.

## Approval model

Shell approval is shown locally and published to the owner's dashboard. Either channel can decide the request. Remote requests contain an operation hash and expiration; decisions are one-use and audit logged. Out-of-root access is always denied rather than implicitly approved.

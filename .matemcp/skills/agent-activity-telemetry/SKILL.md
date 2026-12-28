---
name: agent-activity-telemetry
description: Preserve MateMCP Agent activity visibility without leaking command payloads or destabilizing the MCP request path.
---

# Agent activity telemetry

Use this skill when changing Agent online/activity visibility, Relay runtime telemetry, or the portal's recent-activity view.

## Storage and retention

- Runtime Agent activity is stored in the existing API `AuditEvents` stream with event types under `runtime.*` while the API still uses the current `EnsureCreated` schema flow.
- Keep runtime telemetry logically separate from security/audit history by prefix. Do not prune enrollment, revoke, approval, credential, or admin audit records just to enforce the runtime history limit.
- Retain the newest 500 runtime events per Agent. Use the monotonic audit `Id` for bounded newest-first queries so the SQLite regression path does not depend on `DateTimeOffset` ordering translation.

- Keep durable OAuth client display identity in AgentRuntimeClients separately from the 500-event runtime stream. Store only the bounded stable ClientKey, ClientName, and first/last-seen timestamps; never store OAuth tokens or raw grant identifiers.

## Last Used semantics

- AgentDevice.LastUsedAt is the durable per-device summary of the latest successful runtime.request activity.
- Update it only when a runtime.request is normalized to success; connected, disconnected, and heartbeat-driven LastSeenAt updates must never change it.
- Store the summary in UTC and keep it independent of the 500-event runtime retention window so old successful use does not disappear when telemetry events are pruned.
- When adding the column to an existing database, backfill from the newest retained runtime.request events ordered by monotonic audit Id, selecting the latest successful event. Keep the SQLite and SQL Server schema upgrade paths additive and idempotent.
- Companion consumes the timestamp in its existing batched device response and existing refresh cycle; do not add per-device polling.

## Privacy boundary

- Relay telemetry may record the JSON-RPC method and, for `tools/call`, the tool name.
- Project metadata may be persisted only when the Agent resolves a supplied project reference against its local `ProjectRegistry` and returns the canonical configured project name as dedicated internal response metadata. The Relay must never derive project telemetry directly from arbitrary MCP arguments, and the internal metadata header must be stripped before the client response is sent.
- Never persist MCP arguments, command text, request bodies, response bodies, credentials, tokens, approval secrets, environment values, file contents, or raw exception payloads as runtime activity.
- Record generic outcome messages, status, duration, and a bounded request/correlation identifier instead.
- The API must sanitize and bound text again before persistence even when the Relay already emits safe fields. Treat this as defense in depth.
- Portal rendering must HTML-encode activity fields and remain scoped to the authenticated device owner.

## Reliability

- Activity reporting is best-effort and must never block or materially delay the MCP request path.
- Use a bounded asynchronous queue between Relay request handling and control-plane activity writes. When pressure exceeds the queue limit, dropping old telemetry is preferable to stalling Agent work.
- Telemetry delivery failures must not fail an otherwise-valid Agent request.

## Verification

- Keep tests proving tool-call arguments and secrets never enter the activity description.
- Keep API integration coverage for internal-key enforcement, redaction, owner-scoped display/filtering, and the 500-event runtime retention limit.
- When changing the portal view, retain responsive activity-filter/list coverage and perform browser QA when practical.
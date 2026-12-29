# MateMCP Relay deployment

## Single-instance requirement

The Relay currently owns Agent WebSocket connections in an in-process `AgentRegistry`. A connected Agent is therefore reachable only from the Relay process that owns that WebSocket.

The production Compose deployment is intentionally single-instance (`container_name: matemcp-relay`). Do not scale the Relay service to multiple containers/processes or add multiple Relay backends behind a load balancer until distributed Agent connection ownership/routing is implemented. Ordinary HTTP sticky sessions are not sufficient because an Agent WebSocket and an independent MCP client request can originate from different clients.

Relay startup, `/health`, MCP response headers, Agent connection lifecycle logs, and `device_offline` diagnostics include a Relay instance identity. `MATEMCP_RELAY_INSTANCE_ID` can be set to a stable non-sensitive deployment identifier; if omitted, Relay generates a process-unique identity.

When investigating `device_offline`, compare the Relay instance identity and Agent connection/generation ID around register, replace, remove, stale-remove, disconnect, and MCP request events before assuming the Agent itself is down.

## Per-Agent backpressure

Relay bounds pending MCP work for each connected Agent so a slow Agent or a burst of concurrent AI sessions cannot grow the in-memory pending request set without limit. The default capacity is 32 pending requests per Agent connection and can be changed with `MATEMCP_RELAY_MAX_PENDING_REQUESTS_PER_AGENT` (Relay clamps configured values to 1..4096).

When the capacity is full, existing in-flight requests continue normally and only new work is rejected immediately with HTTP `429`, `Retry-After: 1`, and `X-MateMCP-Backpressure: agent_busy`. The response also exposes `X-MateMCP-Agent-Pending` and `X-MateMCP-Agent-Capacity` for diagnostics. Relay logs the device, connection, session, operation, pending count, and configured capacity for each backpressure rejection.

Capacity is reclaimed when a request completes, times out, is cancelled, or its Agent transport is lost. A replacement Agent connection gets its own fresh bounded admission state; operation/session recovery remains independent of the physical connection generation.

## Graceful restart and drain

The Compose deployment gives Relay a 30-second container stop grace period. On SIGTERM/shutdown, Relay first marks all current Agent connections as draining. Already-admitted MCP requests are allowed to finish for up to 15 seconds by default, while new work receives HTTP `503` with `error=relay_draining`, `Retry-After: 2`, and `X-MateMCP-Relay-State: draining`.

The drain window can be changed with `MATEMCP_RELAY_SHUTDOWN_DRAIN_SECONDS`; Relay clamps it to 0..120 seconds. Keep the Docker/orchestrator termination grace comfortably larger than the configured drain window. The checked-in Compose default is intentionally 30 seconds for the default 15-second drain.

After all pending requests finish, or when the drain window expires, Relay deliberately disconnects its Agent WebSockets and logs the drain outcome and remaining pending count. The Agent reconnect/backoff logic then binds to the replacement Relay process. This makes planned deploys distinguishable from unexpected transport loss, but it does not make in-memory Relay state survive a process crash.

For routine Docker Compose updates, the existing command remains appropriate because Compose honors `stop_grace_period` while replacing the old container:

```bash
docker compose pull
docker compose up -d --force-recreate --remove-orphans
```


## Device API-key links

Device API-key links use the device-specific endpoint (`/mcp/{deviceId}?api_key=...`). The key is accepted only over HTTPS. When TLS terminates at Nginx, Relay trusts `X-Forwarded-Proto` only from addresses configured in `Relay:TrustedProxyAddresses` (`MATEMCP_RELAY_TRUSTED_PROXY_0`, optional `_1`, and the configured network gateway). The Compose stack reserves `172.31.240.0/24` by default and trusts its gateway (`172.31.240.1`) for a same-host Nginx proxy. Configure the exact proxy source address seen by the Relay container if your proxy is elsewhere; override the subnet/gateway variables if the default range conflicts. Do not trust arbitrary networks or all forwarded headers. The installer now binds the published Relay port to loopback by default so a same-host reverse proxy is the public entry point.

API-key links are an additional authentication option, not a replacement for OAuth. The existing device URL without the `api_key` query parameter must continue to use its OAuth flow. Issuing, renewing, revoking, or deleting an API key must not revoke or replace existing OAuth grants or change the legacy device URL. Configure the exact reverse-proxy source address seen by the Relay container; otherwise forwarded HTTPS may be ignored and API-key requests will be rejected even when the public URL uses HTTPS.

Companion manages one key per enrolled device: create, renew, revoke, or delete. The Control Plane stores the SHA-256 validation hash and a separately protected recoverable copy of newly issued keys. An active enrolled device can retrieve the current key for any active device owned by the same account through the dedicated no-store management endpoint; the device list exposes metadata only. Companion keeps the recovered link in memory, not local persistent storage. Keys issued before recovery support remain valid but must be explicitly renewed once to enable retrieval. Revocation clears the protected copy. Back up the dedicated agent-api-key-protection key ring under MateMCP:KeyPath separately from the database, restrict access to the API service account, and preserve it across upgrades. Losing this ring makes existing encrypted copies unrecoverable but does not invalidate their hashes. Treat backups containing both the ring and database as credentials. A key is bound to its device ID and inherits only that device's configured MCP scopes. It does not grant account-wide or cross-device access and does not start an OAuth flow. Use the per-device `/mcp/{deviceId}` URL; the stable `/mcp` endpoint does not accept API keys.
The Nginx example uses a query-free access-log format (`$uri`, never `$request`, `$request_uri`, or `$args`) and adds `Referrer-Policy: no-referrer` plus `Cache-Control: no-store` to MCP responses. Keep equivalent query-string redaction enabled in any other reverse proxy, CDN, ingress, tracing, and analytics layer. Do not log the `api_key` query parameter. Relay also suppresses `Microsoft.AspNetCore.Hosting.Diagnostics` request lifecycle logs because the framework formats those messages with the complete request URL. The Relay structured request diagnostic remains enabled and records method, path (without query), status, duration, request ID, protocol, and Relay instance. If external tracing or analytics instrumentation is enabled, configure it to omit/redact `api_key` and do not export full request URLs containing query strings. Relay removes `api_key` before forwarding the request to the local Agent, validates every request against the Control Plane so revocation takes effect immediately, and applies a per-client-IP token-bucket limit to API-key requests.

## Reverse proxy / Nginx

`nginx.example.conf` contains a production-oriented baseline for the Relay. The important transport assumptions are:

- `/relay/agent/` must support WebSocket upgrade and HTTP/1.1;
- proxy read/send timeouts should exceed normal Relay request timeout and tolerate idle periods around WebSocket keepalive traffic;
- `/mcp/` should not be response-buffered, and request buffering can be disabled so the proxy does not add another large buffering layer;
- upstream keepalive should be enabled for ordinary HTTP traffic;
- the proxy should preserve `Host`, `X-Forwarded-For`, and `X-Forwarded-Proto`.

The sample uses 180-second proxy read/send timeouts, which is deliberately above the current 120-second Relay request timeout. If `MATEMCP_RELAY_REQUEST_TIMEOUT_SECONDS` is increased, review the proxy timeouts at the same time rather than treating either value in isolation.

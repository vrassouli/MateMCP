# Agent Platform Feature Parity

MateMCP ships one Agent application for macOS and Windows. Supported Agent capabilities must remain aligned across both platforms unless this document records a concrete technical limitation and fallback.

## Current capability matrix

| Capability | macOS | Windows | Verification |
| --- | --- | --- | --- |
| Streamable HTTP MCP endpoint | Supported | Supported | Agent build and native package smoke test |
| Loopback management UI and root redirect | Supported | Supported | Native package smoke test checks `/health`, `/`, and `/ui` |
| Projects and approval management | Supported | Supported | Shared Agent routes and tests |
| Built-in web research (Bing search, DuckDuckGo Lite fallback, direct public-page reader) | Shared Agent implementation | Shared Agent implementation | WebResearchService/WebPageReader tests plus macOS/Windows Agent build/package CI; outbound internet access is required |
| Project-scoped filesystem metadata and bounded UTF-8 range reads (filesystem_stat, filesystem_list metadata, filesystem_read byte offsets) | Shared Agent implementation | Shared Agent implementation | FileSystemToolsTests plus macOS/Windows Agent build/package CI |
| Generic interactive terminal sessions | PTY via shared `shell_session_*` MCP tools | ConPTY via shared `shell_session_*` MCP tools | Shared interactive-shell tests plus real SSH password-authentication integration test through the generic API |
| Multi-client MCP isolation and fair-use limits | Shared Agent implementation | Shared Agent implementation | Signed OAuth grant identity; session-scoped approvals and shell sessions; exclusive browser/desktop lease; persisted system/Agent/client quotas enforced by Agent and Relay; admin limits portal; Agent/Relay/API regression suites |
| Desktop visual inspection (`screen_list`, `window_list`, `screen_capture`) | CoreGraphics/Quartz discovery and `screencapture`; requires macOS Screen Recording permission for pixels | Win32 discovery and signed-in desktop capture with per-monitor DPI awareness | Shared tool-contract tests plus Windows/macOS build/package jobs; real packaged screenshot verification remains required before #126 is closed |
| Native actionable approval notifications | Notification Center actions | Windows App SDK notifications when supported; unpackaged Win32 toast fallback otherwise | Companion build plus notification fallback regression coverage; real desktop field verification remains required after packaging changes |
| Named secret management | macOS Keychain | Windows Credential Manager | Platform credential-store integration test |
| Credential injection policy and audit | Supported | Supported | Shared Agent integration tests |
| Companion desktop shell | Follows system light/dark mode, `MateMCP Companion` window title, independent navigation/content scrolling, bounded lifecycle journal with clean/unexpected-exit detection | Follows system light/dark mode, `MateMCP Companion` window title, independent navigation/content scrolling, bounded lifecycle journal with clean/unexpected-exit detection | Companion lifecycle/store tests, host UI regression test, and cross-platform Companion build/package jobs; real desktop visual verification after packaging changes |
| Companion device/account lifecycle | Sign out/remove current device, explicit re-enrollment, owner-scoped Other Devices list/revoke, per-device Last Used timestamp | Sign out/remove current device, explicit re-enrollment, owner-scoped Other Devices list/revoke, per-device Last Used timestamp | Shared Agent/API behavior, Last Used API/formatting regression tests, and cross-platform Companion build/package jobs; secure credential deletion uses Keychain/Credential Manager respectively |
| Install from stable release channel | `agent-latest` | `agent-latest` | Delivery parity regression test |
| Desktop self-update handoff | Application-owned download survives navigation; verified package stages until Agent idle; explicit Install now can force drain with interruption warning | Application-owned download survives navigation; verified package stages until Agent idle; explicit Install now can force drain with interruption warning | Agent tests, updater UX regression coverage, and cross-platform Companion build/package jobs |
| Headless opt-in Desktop auto-update | Agent-owned polling while Companion is closed; SHA-256 verification; active-work deferral; preserves a running Companion across update handoff without enabling autostart | Agent-owned polling while Companion is closed; SHA-256 verification; active-work deferral; preserves a running Companion across update handoff without enabling autostart | Agent tests plus cross-platform Companion package jobs |
| Start after install | Per-user LaunchAgent | User process | Delivery parity regression test |
| Start on sign-in | Per-user LaunchAgent | Per-user startup shortcut | Delivery parity regression test |
| Project-scoped native image content delivery (filesystem_read_image) | Shared Agent implementation | Shared Agent implementation | ProjectImageToolsTests plus macOS/Windows Agent build/package CI |
| Native Code Mode (`codemode_execute`) | Separately packaged, ad-hoc-signed self-contained `MateMCP.CodeModeWorker.app` with its own App Sandbox and Hardened Runtime JIT entitlements; launched directly by the unsandboxed Agent over redirected stdin/stdout/stderr; Worker startup enforces `RLIMIT_NPROC=0`, CPU-time/file-size/open-file/core limits and a 2 GiB managed-heap ceiling; Agent samples `phys_footprint` every 10 ms and kills above 3 GiB (best-effort, not a hard kernel cap); nine native/App Sandbox integration cases cover Worker execution, cancellation, process/filesystem/network restrictions, managed-heap exhaustion/recovery, and footprint watchdog behavior. The Worker bundle is included in the normal macOS Desktop archive and installed by the existing installer; Developer ID signing/notarization is optional in the existing post-release workflow, not a release prerequisite | Opt-in AppContainer + Job Object Worker is wired to `CodeModeExecutor`; project permissions, approvals, and AuditLog are preserved; Job Object enforces one process, 512 MiB memory and a 50% hard CPU cap; probes cover parent temp/profile/project read/write denial, loopback TCP/UDP, child-process denial, and environment stripping | Windows Worker/Executor process tests and CI; macOS signed App Sandbox Worker execution/resource-monitor tests plus cross-platform adversarial/resource coverage; broader resource-stress and adversarial coverage remain follow-up hardening; keep opt-in for controlled rollout (the macOS memory trade-off is accepted) |
| Companion AI & Code Mode settings | Shared Agent loopback-only GET/PUT management API plus Companion tab on both platforms; three AI tool-selection preferences are sent as advisory MCP server instructions at initialize; Worker isolation availability is reported per platform, saved locally and atomically, audited, and applied after a controlled Agent restart | Windows and macOS Agent/Companion build and package workflows; settings store/instruction tests; Companion UI regression tests; installed macOS Worker availability and elevated-mode verification |

## Interactive terminal design rule

The PTY/ConPTY session API is intentionally protocol-agnostic. SSH, FTP clients, database shells, package managers, REPLs, `sudo`, and other interactive CLI programs must use the same generic `shell_session_start` → `shell_session_read` → `shell_session_write` / `shell_session_send_secret` → `shell_session_close` flow. Platform parity must be solved inside the shared terminal implementation, not by publishing OS- or protocol-specific MCP tools.

## Multi-client isolation

- Relay derives a stable client key from the validated OAuth principal and authorization grant. It signs the client key, display name, MCP logical session ID, request ID, and operation ID for the Agent. The Agent rejects missing/invalid internal signatures and does not treat caller-supplied headers as identity proof.
- AllowSession approval decisions are scoped to the owning client key and MCP session. Persistent AllowAlways policies deliberately remain Agent-wide; this change does not silently reinterpret their existing semantics.
- Every interactive shell session is bound to the authenticated client key and resource session that created it. Read, write, secret injection, command inspection, and close enforce that ownership. Companion local management remains a trusted local control path.
- When a relayed client omits a stable MCP session header, the Relay generates a unique relay-stateless-<GUID> correlation ID. For authenticated OAuth grants only, shell sessions, browser/desktop leases and visual captures use grant-scoped resource ownership across these IDs (including echoed Relay-generated IDs). Distinct OAuth grants and explicit MCP sessions remain isolated. Stateless conversations sharing one OAuth grant cannot be distinguished reliably and therefore share that grant's resource scope. Approval and operation-deduplication keys still use the full logical session ID; there is no grant-wide AllowSession fallback.
- Browser automation and native Computer Use share one per-Agent exclusive interactive lease because they use shared browser/desktop state. The lease is owned by one client/session, renews on use, expires after a configurable idle period (five minutes by default) once in-flight owner requests finish, and can be explicitly released with computer_use_release. Companion shows the owning client; local Stop overrides every remote lease.
- Runtime activity includes the validated client display name and bounded MCP session identifier, alongside method/tool name and safe outcome metadata. MCP arguments, command text, request/response bodies, credentials, and secrets remain excluded.
- Per-client request/concurrency/rate quotas have persisted admin-managed policy and regression coverage. See the runtime limits section below.
## Runtime limits

- Runtime limits are persisted in AgentRuntimeLimitPolicies. Precedence is OAuth client override → Agent override → system default. Empty Agent/client override fields inherit; the eight base system fairness values are required; optional operational fields inherit built-in defaults.
- The administration portal is /admin/limits, protected by the admin authorization policy and antiforgery validation. Every policy update is saved with an admin.runtime_limits.updated audit event.
- AgentRuntimeClients is the durable, per-Agent list of validated OAuth grant identities. It stores only the bounded stable client key, display name, and first/last-seen timestamps; it never stores OAuth tokens or raw grant identifiers.
- The Agent reads its own effective snapshot from /api/agents/{agentId}/runtime-limits using its enrolled device credential. Relay reads the active-Agent snapshot from /internal/relay/runtime-limits using the configured internal key. Both poll every 20 seconds and apply only newer policy versions.
- Relay enforces per-Agent and per-client pending-request capacity. Its request scheduler enforces per-Agent and per-client concurrency for relayed work. The Agent applies a shared final concurrency gate to all MCP requests (relayed and direct/local), applies global and per-client fixed-window rate limits to /mcp, and enforces shell-session admission limits.
- Lowering concurrency or shell limits does not terminate already-running work or sessions. Lowering pending capacity rejects new requests while existing pending requests drain. Rate-limit changes use the current fixed-window counters.
- Browser automation and native Computer Use remain a shared exclusive resource protected by a configurable idle lease (five minutes by default). Separate browser contexts per OAuth client are not implemented; simultaneous browser/desktop control is intentionally serialized.
- System and Agent operational settings cover shell lifetime/buffers, interactive lease duration, MCP payload size, Relay timeout/reconnect grace, and Code Mode admission/batches/timeout on both platforms. Security ceilings remain fixed. See docs/runtime-limits.md.

## Change checklist

For every Agent-facing change:

1. Identify whether it affects shared code, OS integration, installer/bootstrap behavior, or release packaging.
2. Implement the capability in shared code where possible.
3. Add or update automated coverage for both platforms. For secure storage, exercise the real platform store without exposing values.
4. Keep macOS and Windows bootstrap scripts on the same release channel.
5. Verify the installed package starts the new binary and exposes `/health`, `/`, `/ui`, and any new local route.
6. Confirm both macOS architectures (`osx-arm64`, `osx-x64`) and both Windows architectures (`win-x64`, `win-arm64`) produce installable artifacts. Execute package smoke tests where the CI host can run the target architecture; cross-published artifacts still require successful publish and archive steps.
7. Document any unavoidable exception here with its reason, user impact, and fallback.

An Issue about platform parity remains open until the relevant build/package workflows are green and the installable artifacts have been produced.

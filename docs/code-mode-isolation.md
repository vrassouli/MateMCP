# Code Mode OS-isolated worker design

Status: architecture decision for Issue #373; this is not an implementation claim. Until both platform backends and adversarial process tests pass, Code Mode remains a constrained in-process Jint runtime and PR #370 remains Draft.

## Objective and trust model

Move generated JavaScript and Jint out of the Agent process. Treat the worker as untrusted. The Agent remains the policy authority: authentication, authorization, project-root resolution, approvals, tool invocation, audit, and MCP response assembly remain in the parent.

The worker must not inherit credentials, configuration secrets, project paths, open file handles, browser objects, process handles, or network access. It receives only JavaScript source, a bounded allow-listed tool catalog, resource limits, and private IPC endpoints.

## Non-negotiable invariants

1. Never pass ClaimsPrincipal, bearer tokens, credentials, environment secrets, MCP server objects, project-root paths, browser handles, or filesystem handles to the worker.
2. The host keeps the original authenticated principal, incoming MCP request service provider, McpServer, and original registered tool methods.
3. Every worker tool request is re-checked against the allow-list and executed through the existing McpServerTool invocation path. Original permission checks, approvals, and per-tool AuditLog remain authoritative.
4. Network/browser functionality stays host-mediated and approval-controlled. Worker has no network capability.
5. One fresh process per execution. Crash, timeout, malformed IPC, or cancellation kills it; no state survives.
6. Sandbox setup failure is a hard failure. Never fall back to in-process execution silently.
7. Retain Jint and host-side source, statement, recursion, array, regex, result, tool-count, concurrency, and wall-clock limits.

## Process model

The worker is a single-purpose mode of the published Agent executable, selected before WebApplication, configuration bootstrap, credential resolution, logging, or hosted services initialize. This avoids a second runtime/package payload across macOS and Windows.

Each request starts one worker; it executes, responds, and exits. The parent owns process lifetime and concurrency slots. Worker stdout is protocol-only. Diagnostics use a separate bounded stderr channel and must not contain source, arguments, environment values, result bodies, or local paths.

## IPC protocol

Use two private pipes and a length-prefixed JSON protocol. Each frame is a 4-byte unsigned big-endian length followed by UTF-8 JSON. Validate the maximum before allocating. Reject zero-length/oversized frames, malformed JSON, unknown protocol versions/types, duplicate or out-of-order IDs, and premature EOF. Use typed DTOs, not polymorphic deserialization.

Initial host-to-worker request: protocol version, host-generated correlation ID, source (maximum 64 KiB), bounded catalog, and documented limits.

Worker-to-host messages: invoke (allow-listed tool name and JSON object arguments); invoke_batch (up to four validated operations); include (ID of a completed result retained in host memory); completed (bounded final JSON-compatible value); failed (bounded error category/message only).

Host-to-worker messages: invoke_result (matching ID and bounded result metadata/text); cancelled (cancellation notification).

The worker receives textual results and opaque IDs only. Images and other non-text ContentBlocks stay in host memory. tools.include() asks the host to append the original result blocks to the final MCP response; image bytes never cross into the worker. Host enforces per-tool and aggregate budgets before returning anything.

A dedicated worker IPC reader observes cancellation while Jint is running. tools.call() waits for its matching response. tools.parallel() sends one bounded batch; the host executes it concurrently under the existing limit and preserves input order. The host must remain able to cancel and kill a worker even while it is waiting on a tool invocation.

## Windows backend

Use a per-user AppContainer (evaluate LPAC where compatible) with no declared network capabilities. The AppContainer package SID is the worker's restricted OS security identity. Grant no filesystem, registry, COM, network, device, or other capabilities unless a runtime dependency demonstrates a narrowly-scoped need.

Launch with STARTUPINFOEX and PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES. Explicitly allow-list only IPC handles; do not inherit other Agent handles. Supply a minimal environment block and an empty private working directory.

Create the worker suspended, assign it to a Job Object, then resume it. Apply kill-on-job-close, active-process limit one (blocks child processes), per-process memory limit, CPU hard cap/rate control, and host-enforced wall-clock limit. Worker/runtime files must be readable without granting access to the user's profile/project roots; the worker must not write to the Agent install directory.

Validate the real token, effective ACLs, environment, handle inheritance, network denial, child-process denial, Job limits, and crash cleanup on a Windows runner. A successful compile is not evidence of isolation. The separate `MateMCP.Agent.AppContainerProbe` test executable exercises restrictions from inside the actual AppContainer rather than adding a diagnostic mode to the production Agent.

## macOS backend

There is no macOS launcher implemented yet. The installed Agent is a separate per-user LaunchAgent, while the desktop Companion is a Mac Catalyst app. The current Agent/Companion packaging and ad-hoc signing flow do not establish an independently restricted worker process.

A direct child launched by the ordinary, unsandboxed Agent through `Process`/`NSTask` does not acquire a new App Sandbox. Keep the trust boundary in a distinct launchd-managed helper, independent of Companion UI lifetime. The helper is a separately signed, minimal broker with App Sandbox enabled; it starts one fresh Code Mode worker for each accepted execution. The worker child is signed with the App Sandbox inheritance entitlement and inherits the broker's restricted sandbox. The broker and worker executables, including the self-contained .NET runtime payload, must be inside the helper's signed bundle so the sandbox does not need ambient access to the user's install or project directories.

For the host/broker transport, prefer a private Unix-domain socket placed inside the shared macOS App Group container. This keeps the existing length-prefixed worker protocol and `ICodeModeWorkerSession` stream contract intact without adding a Swift-to-.NET XPC bridge. Apple documents Unix-domain sockets as an App Group IPC mechanism, including the requirement that the socket path be inside the group container. The unsandboxed Agent receives only the App Groups entitlement; it must not receive the App Sandbox entitlement. The broker receives `com.apple.security.app-sandbox` plus the same App Group entitlement and no network/file-selection/device capabilities. The per-execution worker receives exactly `com.apple.security.app-sandbox` and `com.apple.security.inherit`; it inherits the broker's static sandbox rights and must not add independent App Sandbox capabilities. Validate these exact signing entitlements on the packaged executables, not just on source entitlement plists.

Derive the macOS App Group identifier from the Developer ID team at signing time as `<TEAM_ID>.com.matemcp.codemode`, and place the socket at a short, fixed relative path in that group container. Apple's current App Groups documentation explicitly supports the `<team identifier>.<group name>` form on macOS without registering that identifier in the Developer website; the `group.` form has separate provisioning requirements. The host Agent and helper must be signed by the same team. Do not hard-code a team identifier in source, expose signing secrets, or guess the group container path: the helper should resolve it through Foundation and the host should use the same documented group-container contract. The existing macOS release signing workflow already imports a Developer ID identity and has `MATEMCP_APPLE_TEAM_ID`; extend that controlled signing path to sign and verify the Agent, helper broker, and inherited-sandbox worker with their distinct entitlement files.

Use a per-user LaunchAgent in Normal mode and a corresponding system LaunchDaemon only if Elevated mode is explicitly supported and separately validated. Installation, update, and uninstall must manage the helper payload and launchd registration idempotently. `SMAppService.agent(plistName:)` is available on macOS 13+ for helpers embedded in an app; the existing script-managed LaunchAgent approach remains a compatibility candidate for the current standalone Agent package and must be tested on the supported OS range. The helper must fail closed if its app-group container, socket permissions, peer identity, or worker signature is invalid.

The broker must authenticate the connecting local Agent, restrict the socket to the current account/service, use a clean environment and working directory, pass only the one IPC descriptor to the worker, and kill the complete worker process on EOF, cancellation, timeout, malformed IPC, or host shutdown. Add a watchdog and validate `RLIMIT_CPU`/memory limits experimentally; do not describe macOS limits as equivalent to Windows Job Object hard quotas unless enforcement is proven. App Group membership is a narrowly scoped IPC permission, not a substitute for authenticating the peer.

Do not make `/usr/bin/sandbox-exec` the production security boundary. It is not the selected architecture for this project; any experimental use must remain isolated from release claims and must fail closed if unavailable.

This design does not imply a separate POSIX UID. Do not silently add a shared service account or privileged installer helper; any separate-account design requires an explicit lifecycle and privilege review. A local Swift prototype has verified the basic launchd/NSXPC listener handshake without App Sandbox, but the ad-hoc-signed MacBook3 environment cannot validate the App Group entitlement or sandbox enforcement. That prototype is diagnostic only and is not part of the product implementation.

macOS wall-clock/resource watchdog must terminate workers exceeding bounds. Parent-side RSS/CPU monitoring is not equivalent to Windows Job Object hard quotas. This difference remains a release gate until adversarial tests establish acceptable bounds or a stronger supported primitive is adopted.


## Failure and lifecycle

Validate caller identity, source size, concurrency admission, and catalog before starting the worker. Establish sandbox and pipes before sending source. Bound every frame and accumulated result. On cancellation, timeout, protocol violation, crash, or host shutdown: cancel host tool calls, notify worker where possible, terminate the complete worker process/job, close pipes, remove temp files, and record a bounded audit outcome. Never reuse a failed worker.

## Adversarial test matrix

Both platform CI jobs must execute real sandboxed child processes, not only unit-test policy generation.

| Area | Required assertion |
| --- | --- |
| Identity/environment | Restricted identity is active; secret-shaped parent environment values are absent |
| Handles | Only IPC handles are placed in the explicit inherited-handle allow-list; Windows test marks a parent sentinel file handle inheritable, keeps the Worker alive, closes the parent copy and verifies exclusive reopen succeeds. This proves non-inheritance for that sentinel, not a complete child-handle-table enumeration |
| Filesystem | Home/profile, SSH/cloud credentials, project roots, Agent config, arbitrary temp paths are denied (Windows temp, profile and repository-root read/write probes implemented) |
| Network | DNS, public TCP/UDP, loopback, and Unix sockets denied (Windows loopback TCP and UDP currently tested) |
| Process | Shell, child process, fork/exec, helper launch denied (Windows child process currently tested) |
| Resources | Infinite loop, deep recursion, array/regex pressure, oversized frames/results, memory/CPU pressure bounded |
| Cancellation | Cancellation during Jint and during host tool invocation kills worker and releases host work |
| IPC | Invalid length/JSON/type/version, replay/duplicate ID, oversized response, EOF fail closed |
| Resilience | Crash/kill/timeout/malformed IPC do not wedge Agent; next request succeeds |
| Authorization | Original principal, request DI scope, permissions, approvals, and AuditLog remain in use |
| Non-disclosure | No source, arguments, user files, environment values, or secrets in diagnostics/audit/errors |

Run the full Agent suite plus Windows/macOS Agent package workflows. Keep Issue #373 open until process-level tests pass and platform limitations are resolved or explicitly accepted by the product security threat model.

## Implementation sequence

1. Add worker mode, protocol DTOs, bounded frame parser, supervisor abstraction, and protocol tests without changing the public MCP tool contract.
2. Implemented: Windows AppContainer + Job Object launcher. Still required: adversarially validate effective file, network, process, handle, resource, and cleanup restrictions.
3. Resolve the macOS Agent/Companion launch boundary, then implement and adversarially validate the signed launchd broker, App Group socket, inherited-sandbox worker, and watchdog on supported macOS versions.
4. Implemented and exercised (opt-in Windows): `CodeModeExecutor` dispatches to the supervisor while preserving the original principal, request DI scope, approvals, and AuditLog; Windows end-to-end tests cover project-permission enforcement and browser-approval denial.
5. Add cross-platform process tests and package checks. Only then enable isolated execution by default. During development the in-process runtime must remain explicitly labeled non-sandboxed; never use it as an automatic fallback.

## Current implementation checkpoint

- Implemented: strict length-prefixed framing, envelope/version/type/ID validation, `--codemode-worker` early startup mode, worker-side IPC client, background cancellation reception, and process-level protocol tests.
- Implemented: host-side worker supervisor/IPC dispatcher, catalog allow-list enforcement, bounded argument/result validation, request ID sequencing, process termination on cancellation/protocol failure, and a Windows AppContainer launcher.
- Windows verification completed on Dev01: the worker is launched with a real AppContainer token, zero declared capabilities, an explicit inherited-handle allow-list, and Job Object limits (single process, 512 MiB process/job memory, 50% CPU hard cap, kill-on-job-close). Regression tests read the effective Job Object settings back from the kernel. This proves the configured launch path and those effective settings, not the complete adversarial threat matrix.
- Windows process-level tests now verify that marker files under the parent temp directory, user profile and repository root cannot be read or written; loopback TCP and UDP traffic are denied; child-process creation is denied; and a parent-only environment variable is absent. A sentinel file handle marked inheritable in the parent is not inherited by the Worker: the test keeps the Worker alive, closes the parent handle, then successfully reopens the file with an exclusive share lock. This is a targeted non-inheritance proof, not a full enumeration of the child handle table. A separate test queries the live Job Object and confirms the effective one-process, 512 MiB process/job memory and 50% hard CPU settings. Still outstanding: DNS/public TCP/UDP/Unix-socket denial, resource-limit enforcement under load, full child-handle-table enumeration, and cleanup under hostile exits.
- A dedicated PR workflow, `.github/workflows/windows-codemode-isolation.yml`, now builds the Agent test project and runs the process/AppContainer, fail-closed supervisor, and executor host-bridge test classes on `windows-2025` for relevant changes. The workflow is authored locally; its first remote run is pending the branch update.
- Outstanding on macOS: there is no isolated worker launcher yet. The Agent is installed as a separate per-user LaunchAgent; the current Companion is a Mac Catalyst app and its existing packaging does not provide an independently sandboxed worker target.
- macOS validation on the dedicated development worktree: the full `MateMCP.slnx` Release build completed with zero warnings/errors and the Agent suite passed 475/475 on Apple Silicon using the installed .NET 11.0.100 SDK (the repository-pinned 10.0.403 SDK was unavailable locally; `global.json` was restored byte-for-byte after validation). These are code/build regressions only, not sandbox tests. The installed MacBook3 Agent is ad-hoc signed (`TeamIdentifier=not set`), and the device has no local Developer ID signing identity, so App Group and App Sandbox enforcement still require the official signed CI/release path.
- macOS architecture decision: do not treat `Process.Start` in the unsandboxed Agent as a way to create a sandbox with different entitlements. The candidate is a separately signed launchd broker with App Sandbox and a Team-ID-prefixed App Group, exposing a private Unix-domain socket from its group container; it starts one inherited-sandbox worker per execution. The host Agent receives only the App Groups entitlement, not App Sandbox. The helper and worker bundle, install/update/uninstall lifecycle, peer authentication, resource enforcement, and signed entitlement checks remain unimplemented and must be verified on supported macOS versions. `sandbox-exec` is not accepted as the production security boundary.
- Implemented on Windows (opt-in): `CodeModeExecutor` launches the supervisor when `Mate:CodeMode:IsolatedWorkerEnabled=true`; end-to-end Windows tests exercise tool invocation through the AppContainer while preserving project permissions, request context, approval denial, and audit. The setting remains disabled by default while validation is incomplete. On platforms without a verified worker backend, enabling it fails closed; there is no silent fallback to in-process Jint. With the setting disabled, the existing in-process Jint path remains active.
- The process tests that use an ordinary child process on non-Windows systems verify only IPC/protocol behavior. They are not macOS isolation tests and do not change the current threat model.

The Windows launcher passes the AppContainer SID as its canonical string form to GetAppContainerFolderPath (PCWSTR), not as the binary SID pointer (PSID).


## Apple platform references

- [XPC overview and service process types](https://developer.apple.com/documentation/xpc)
- [Creating XPC services](https://developer.apple.com/documentation/xpc/creating-xpc-services)
- [SMAppService](https://developer.apple.com/documentation/servicemanagement/smappservice)
- [App Groups entitlement and macOS IPC](https://developer.apple.com/documentation/bundleresources/entitlements/com.apple.security.application-groups)
- [App Sandbox inheritance for child processes](https://developer.apple.com/library/archive/documentation/Miscellaneous/Reference/EntitlementKeyReference/Chapters/EnablingAppSandbox.html)
- [SMAppService LaunchAgent registration](https://developer.apple.com/documentation/servicemanagement/smappservice)
- [App Sandbox helper-process guidance](https://developer.apple.com/documentation/security/discovering-and-diagnosing-app-sandbox-violations)

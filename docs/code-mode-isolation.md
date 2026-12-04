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

The Agent is currently an ordinary per-user LaunchAgent and is not itself App-Sandboxed. On macOS, use a distinct, independently signed `MateMCP.CodeModeWorker.app` bundle rather than a second launchd broker or App Group socket. The unsandboxed Agent launches the app bundle's executable directly with redirected stdin/stdout/stderr and the existing length-prefixed worker protocol. Do not add `com.apple.security.inherit`: the worker needs its own `com.apple.security.app-sandbox` entitlement and a distinct bundle identifier. A child launched by an already sandboxed parent inherits that parent's sandbox; this design instead relies on the Agent parent being unsandboxed and the Worker executable having its own signed App Sandbox.

Publish the Worker as a self-contained, single-file .NET apphost for each supported macOS RID (`osx-arm64`, `osx-x64`). Place the apphost at `MateMCP.CodeModeWorker.app/Contents/MacOS/MateMCP.CodeModeWorker`, with a valid `Contents/Info.plist` and a stable bundle ID such as `com.matemcp.agent.codemode.worker`. Sign the `.app` with Developer ID and hardened runtime, preserving exactly `com.apple.security.app-sandbox=true` and no App Groups, network, file-selection, device, or other extra capabilities. The current release signing workflow imports a Developer ID identity and notarizes the Agent package; extend it to sign and verify this nested Worker app with its specific entitlement file. The macOS package CI must also build the Worker app, apply the App Sandbox entitlement, verify its signature, and run process-level probes before archiving it. Never ship an ad-hoc-signed Worker as a production artifact.

The Agent installs the Worker app alongside `MateMCP.Agent` in its protected install directory. Resolve the executable from that known install root, not from `Assembly.Location` (which is empty in a single-file publish). Keep the Worker app bundle immutable to the ordinary user after install; verify signature/entitlement and install ownership as part of packaging and installation. If the app bundle is missing, tampered with, has a mismatched bundle ID/team/entitlement, or cannot start in App Sandbox, fail closed. There is no in-process fallback when isolated mode is enabled. The Agent itself does not receive the App Sandbox entitlement and no App Group is required.

A local Apple-Silicon macOS 27.2.1 experiment verified that an independently signed `.app` with `com.apple.security.app-sandbox=true`, launched from an unsandboxed process, receives its own container: reading a file in the user's home and opening a loopback TCP connection both failed with `EPERM`; its `HOME` resolved to the app's private container. A child shell launched from that sandboxed app also could not read the host-home file, confirming that child processes inherit the worker's restrictions. A self-contained single-file .NET Worker apphost started successfully inside that sandbox and completed a real Code Mode protocol request (`return 42;`) through redirected stdin/stdout. These are local ad-hoc-signing experiments, not Developer ID release-signing or CI proofs.

App Sandbox did not block `posix_spawn` of a child executable in the probe. Signed App Sandbox probes confirmed `setpgid(0, 0)` succeeds and a non-process-group-leader child can call `setsid()` successfully; App Sandbox alone therefore does not prevent a child from detaching. The Worker now applies `RLIMIT_NPROC=0` before accepting IPC or executing untrusted code, then performs a real `Process.Start("/usr/bin/true")` self-test and fails closed unless process creation is denied (`EAGAIN` or `EPERM`). This rlimit is set on the Worker process and inherited by descendants; it does not change the Agent's own process limit, although Darwin evaluates the limit against the real UID's process count. A macOS integration test proves that `posix_spawn` returns `EAGAIN` after the limit is applied. The test also deliberately creates a detached child before applying the limit to demonstrate why ordering matters: that pre-existing child survives process-group/tree cleanup, while ordinary same-group children are terminated. Production applies the limit before any untrusted code can run, preventing the Worker from creating such descendants through normal process-creation syscalls. The same integration test probes host temp/project files, DNS (when the host resolver succeeds), loopback TCP/UDP, public TCP (when the host can reach the probe target), and Unix-domain sockets; those attempts are denied by the sandbox. This is a per-Worker process-creation limit, not a general macOS container or a Windows Job Object equivalent; keep the startup self-test and CI coverage mandatory.

The Worker must establish its own process group before reading the first IPC frame; the host verifies this during startup and fails closed if it cannot. The Agent must start the Worker with a minimal environment (no parent secrets, credentials, project paths, or arbitrary configuration), a private working directory inside the Worker container, and only the three IPC streams. Verify that the sandboxed Worker and its descendants cannot read the Agent installation/configuration, SSH/cloud credentials, project directories, arbitrary temp paths, or make loopback, DNS, public TCP/UDP, or Unix-socket connections. Keep all actual network/browser work in the parent through the existing approval-controlled tool bridge.

Use a monotonic wall-clock watchdog and cancellation that terminates the Worker process group and process tree. macOS now applies `RLIMIT_NPROC=0` and verifies that child-process creation is blocked before accepting code. Local probes verified kernel enforcement for `RLIMIT_CPU` (a 1/2-second test ended with `SIGXCPU`), `RLIMIT_FSIZE` (the configured 16 MiB ceiling returned `EFBIG`), and `RLIMIT_NOFILE` (the configured 1024-descriptor ceiling returned `EMFILE`). A .NET 10 probe with the Worker's 512 MiB `DOTNET_GCHeapHardLimit` reported 512 MiB total available managed heap and raised `OutOfMemoryException` after about 496 MiB of retained allocations. The unsandboxed Agent also samples the Worker's kernel-reported `phys_footprint` every 50 ms and terminates it above 768 MiB; inability to sample a live Worker fails closed. This is a parent-side watchdog rather than a kernel-enforced cap, so transient overshoot between samples is possible. CPU seconds are not a CPU percentage quota, and sustained end-to-end CPU/physical-memory stress remains required. Do not enable isolated Code Mode on macOS until the remaining Worker stress tests and CI checks pass or an explicit security exception is approved. Elevated Agent mode remains unsupported until root/launch behavior is separately tested.

Do not make `/usr/bin/sandbox-exec` or deprecated `sandbox_init()` the production security boundary. Do not add a separate POSIX user, privileged installer, LaunchAgent broker, or App Group as part of this design.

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
3. Implement and package the independently App-Sandboxed macOS Worker apphost, then add signed-entitlement, process-tree, network/file, resource, and cleanup tests on both macOS architectures.
4. Implemented and exercised (opt-in Windows): `CodeModeExecutor` dispatches to the supervisor while preserving the original principal, request DI scope, approvals, and AuditLog; Windows end-to-end tests cover project-permission enforcement and browser-approval denial.
5. Add cross-platform process tests and package checks. Only then enable isolated execution by default. During development the in-process runtime must remain explicitly labeled non-sandboxed; never use it as an automatic fallback.

## Current implementation checkpoint

- Implemented: strict length-prefixed framing, envelope/version/type/ID validation, `--codemode-worker` early startup mode, worker-side IPC client, background cancellation reception, and process-level protocol tests.
- Implemented: host-side worker supervisor/IPC dispatcher, catalog allow-list enforcement, bounded argument/result validation, request ID sequencing, process termination on cancellation/protocol failure, and a Windows AppContainer launcher.
- Windows verification completed on Dev01: the worker is launched with a real AppContainer token, zero declared capabilities, an explicit inherited-handle allow-list, and Job Object limits (single process, 512 MiB process/job memory, 50% CPU hard cap, kill-on-job-close). Regression tests read the effective Job Object settings back from the kernel. This proves the configured launch path and those effective settings, not the complete adversarial threat matrix.
- Windows process-level tests now verify that marker files under the parent temp directory, user profile and repository root cannot be read or written; loopback TCP and UDP traffic are denied; child-process creation is denied; and a parent-only environment variable is absent. A sentinel file handle marked inheritable in the parent is not inherited by the Worker: the test keeps the Worker alive, closes the parent handle, then successfully reopens the file with an exclusive share lock. This is a targeted non-inheritance proof, not a full enumeration of the child handle table. A separate test queries the live Job Object and confirms the effective one-process, 512 MiB process/job memory and 50% hard CPU settings. Still outstanding: DNS/public TCP/UDP/Unix-socket denial, resource-limit enforcement under load, full child-handle-table enumeration, and cleanup under hostile exits.
- A dedicated PR workflow, `.github/workflows/windows-codemode-isolation.yml`, now builds the Agent test project and runs the process/AppContainer, fail-closed supervisor, and executor host-bridge test classes on `windows-2025` for relevant changes. The workflow is authored locally; its first remote run is pending the branch update.
- Implemented on the dedicated macOS worktree: an independently signed `MateMCP.CodeModeWorker.app` is launched directly by the unsandboxed Agent through the existing length-prefixed stdin/stdout/stderr protocol. The Worker has its own App Sandbox and Hardened Runtime JIT entitlements; no App Group, XPC broker, or App Sandbox entitlement is added to the host Agent.
- macOS validation on the dedicated Apple-Silicon worktree: the full `MateMCP.slnx` Release build completed with zero warnings/errors using installed SDK 11.0.100 (repo-pinned 10.0.403 is unavailable locally; `global.json` was restored byte-for-byte). The complete Agent suite passed 481/481 with the Worker app path configured, including a real Worker managed-heap exhaustion test followed by a clean Worker restart and successful execution. A separately signed App Sandbox native probe allocates and touches 192 MiB, verifying that the parent-side `phys_footprint` monitor terminates an over-budget sandboxed process. The macOS integration tests exercise signed Worker execution/cancellation, `RLIMIT_NPROC=0` startup enforcement, host temp and project-file denial, DNS (conditional on host resolution), loopback TCP/UDP denial, public TCP denial (when host connectivity is available), Unix-domain socket denial, same-group child termination, and the pre-limit `setsid()` escape used to verify process-limit ordering, managed-heap exhaustion/fail-closed recovery, and parent-side physical-footprint termination. A self-contained single-file `.app` signed with Hardened Runtime plus exact `app-sandbox` and `allow-jit` entitlements executed `return 42;`; direct probes denied host-home file access and loopback TCP with `EPERM`, and its spawned shell inherited the file restriction. Tests used an ad-hoc local signature, not a Developer ID identity.
- macOS resource-limit enforcement probes on the dedicated MacBook3: `RLIMIT_NPROC=0` caused sandboxed `posix_spawn` to return `EAGAIN`; `RLIMIT_CPU` at a short 1/2-second test produced `SIGXCPU`; `RLIMIT_FSIZE` at the production 16 MiB value returned `EFBIG` exactly at 16,777,216 bytes; `RLIMIT_NOFILE` at the production 1024 value returned `EMFILE` after 1020 additional descriptors; and a .NET 10 process with the production 512 MiB GC hard limit OOM'd at 520,093,696 bytes of retained managed allocations (`TotalAvailableMemoryBytes=536,870,912`). The Agent's `proc_pid_rusage(RUSAGE_INFO_V4)` watcher samples live Worker `ri_phys_footprint` every 50 ms and kills above 768 MiB; its native allocation regression probe passed. This is not a hard kernel memory cap, and stress tests must characterize overshoot under rapid native allocation.
- macOS architecture decision: the unsandboxed Agent launches the separately signed `MateMCP.CodeModeWorker.app` executable directly. The Worker has its own App Sandbox + Hardened Runtime JIT entitlements; the host Agent has no App Sandbox or App Group entitlement. The Worker now applies `RLIMIT_NPROC` (0 child processes), `RLIMIT_CPU` (120/125 CPU seconds), `RLIMIT_FSIZE` (16 MiB), `RLIMIT_NOFILE` (up to 1024, never above the inherited limit), and `RLIMIT_CORE` (0) before accepting code; it also sets a 512 MiB .NET managed GC heap hard limit. The parent Agent enforces a best-effort 768 MiB `phys_footprint` ceiling by sampling the live process every 50 ms and terminating on breach or monitor failure. The Worker self-tests that `Process.Start` is denied before it reads IPC. `RLIMIT_NPROC` is a per-process limit inherited by descendants; Darwin evaluates it against the real UID's process count, but it does not alter the Agent's own limit. The test confirms `posix_spawn` returns `EAGAIN` after applying the limit. CPU seconds and the managed GC heap ceiling are not hard quotas on CPU percentage or total RSS/native allocations. Existing stricter launchd limits are preserved. Developer ID signing/team validation, notarization/stapling, sustained CPU and physical-footprint stress (including watchdog overshoot characterization), and production install/uninstall verification remain release gates. The current network/filesystem checks are regression probes, not exhaustive proofs of every possible path or protocol. The physical-footprint watcher samples every 50 ms with a 768 MiB budget; it is best-effort parent-side enforcement and may overshoot before the next sample. App Sandbox alone permits `posix_spawn` and `setsid`; process creation is blocked by the Worker-specific `RLIMIT_NPROC=0` startup gate. `sandbox-exec` is not accepted as the production security boundary.
- Implemented on Windows (opt-in): `CodeModeExecutor` launches the supervisor when `Mate:CodeMode:IsolatedWorkerEnabled=true`; end-to-end Windows tests exercise tool invocation through the AppContainer while preserving project permissions, request context, approval denial, and audit. The setting remains disabled by default while validation is incomplete. On platforms without a verified worker backend, enabling it fails closed; there is no silent fallback to in-process Jint. With the setting disabled, the existing in-process Jint path remains active.
- The process tests that use an ordinary child process on non-Windows systems verify only IPC/protocol behavior. They are not macOS isolation tests and do not change the current threat model.

The Windows launcher passes the AppContainer SID as its canonical string form to GetAppContainerFolderPath (PCWSTR), not as the binary SID pointer (PSID).


## Apple platform references

- [App Sandbox entitlement](https://developer.apple.com/documentation/bundleresources/entitlements/com.apple.security.app-sandbox)
- [Hardened Runtime](https://developer.apple.com/documentation/security/hardened-runtime)
- [App Sandbox violation diagnostics](https://developer.apple.com/documentation/security/discovering-and-diagnosing-app-sandbox-violations)

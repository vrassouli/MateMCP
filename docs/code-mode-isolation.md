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

Validate the real token, effective ACLs, environment, handle inheritance, network denial, child-process denial, Job limits, and crash cleanup on a Windows runner. A successful compile is not evidence of isolation.

## macOS backend

Use a deny-default Seatbelt SBPL profile. Allow only the worker executable/runtime and minimum read-only system paths needed to start .NET, plus a dedicated empty temp directory if required. Deny user-profile/project reads, writes outside that temp directory, all inbound/outbound network, process creation, and unrelated Mach/IPC access. Pass only private IPC handles and a minimal environment. Canonicalize paths and pass them as SBPL parameters; never interpolate user-controlled paths into policy source.

The current practical launcher is /usr/bin/sandbox-exec. Apple marks it deprecated and has not published a general replacement for applying Seatbelt profiles to arbitrary non-App-Sandbox CLI processes. Detect support, validate the policy, fail closed when unavailable, and keep the backend behind an interface so a supported replacement can be adopted. Test effective restrictions on currently supported macOS versions and packaged/development paths.

Seatbelt enforces a kernel sandbox policy but does not change the worker's POSIX UID. This design does not claim a separate Unix account. A separate UID would require a privileged install-time helper and separately reviewed account lifecycle; do not silently add a shared service account to a per-user install.

macOS wall-clock/resource watchdog must terminate workers exceeding bounds. Parent-side RSS/CPU monitoring is not equivalent to Windows Job Object hard quotas. This difference remains a release gate until adversarial tests establish acceptable bounds or a stronger supported primitive is adopted.

## Failure and lifecycle

Validate caller identity, source size, concurrency admission, and catalog before starting the worker. Establish sandbox and pipes before sending source. Bound every frame and accumulated result. On cancellation, timeout, protocol violation, crash, or host shutdown: cancel host tool calls, notify worker where possible, terminate the complete worker process/job, close pipes, remove temp files, and record a bounded audit outcome. Never reuse a failed worker.

## Adversarial test matrix

Both platform CI jobs must execute real sandboxed child processes, not only unit-test policy generation.

| Area | Required assertion |
| --- | --- |
| Identity/environment | Restricted identity is active; secret-shaped parent environment values are absent |
| Handles | Only IPC handles are inherited; worker cannot inspect/control Agent |
| Filesystem | Home/profile, SSH/cloud credentials, project roots, Agent config, arbitrary temp paths are denied |
| Network | DNS, public TCP/UDP, loopback, and Unix sockets denied |
| Process | Shell, child process, fork/exec, helper launch denied |
| Resources | Infinite loop, deep recursion, array/regex pressure, oversized frames/results, memory/CPU pressure bounded |
| Cancellation | Cancellation during Jint and during host tool invocation kills worker and releases host work |
| IPC | Invalid length/JSON/type/version, replay/duplicate ID, oversized response, EOF fail closed |
| Resilience | Crash/kill/timeout/malformed IPC do not wedge Agent; next request succeeds |
| Authorization | Original principal, request DI scope, permissions, approvals, and AuditLog remain in use |
| Non-disclosure | No source, arguments, user files, environment values, or secrets in diagnostics/audit/errors |

Run the full Agent suite plus Windows/macOS Agent package workflows. Keep Issue #373 open until process-level tests pass and platform limitations are resolved or explicitly accepted by the product security threat model.

## Implementation sequence

1. Add worker mode, protocol DTOs, bounded frame parser, supervisor abstraction, and protocol tests without changing the public MCP tool contract.
2. Implement and adversarially validate Windows AppContainer + Job Object backend.
3. Implement and adversarially validate macOS Seatbelt backend and watchdog; verify minimum/current supported macOS.
4. Integrate the host tool bridge while preserving principal, DI scope, approvals, and AuditLog.
5. Add cross-platform process tests and package checks. Only then enable isolated execution by default. During development the in-process runtime must remain explicitly labeled non-sandboxed; never use it as an automatic fallback.

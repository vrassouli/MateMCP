# Native Code Mode

Issue: [#369 — Prototype native Code Mode execution and benchmark against traditional MCP calling](https://github.com/vrassouli/MateMCP/issues/369)

## Purpose

The codemode_execute tool lets an AI client submit one bounded JavaScript program that composes an allow-listed set of existing MateMCP tools. The JavaScript can inspect tool schemas, make sequential or conditional calls, run a small parallel batch, and return one compact result. It is an additional MCP entry point; it does not replace the individual tools.

The first version is deliberately read/inspect-oriented. It does not expose a general shell, file writes, project registration, credential access, or desktop input. The top-level tool requires the existing mcp:shell OAuth scope because its approved browser-navigation and viewport tools are classified as host-control operations by Relay; it does not grant shell execution or writes to the JavaScript program.

## Request and invocation flow

~~~mermaid
flowchart TD
    A[AI client: codemode_execute] --> B[Agent MCP endpoint]
    B --> C[Bearer token and MCP rate limit]
    C --> D[Agent activity lease]
    D --> E[CodeModeTools]
    E --> F[CodeModeExecutor]
    F --> G[Tool catalog: SDK schemas]
    F --> H[Jint execution with restricted host bridge]
    H --> I[Allow-listed MCP tool]
    I --> J[Original method argument binding]
    J --> K[Project permissions / approval / audit in tool]
    K --> L[Bounded tool result]
    L --> H
    H --> M[Final JSON + optional selected content]
~~~

The top-level codemode_execute request uses the normal Agent MCP endpoint and therefore enters the existing bearer-token middleware, MCP rate limiter, and AgentActivityGate request lease.

### Local request identity

The Agent bearer middleware validates the local access token in constant time and assigns a minimal authenticated `MateMCP.LocalBearer` principal to that MCP HTTP request. Its identity is `local-mcp-client`; it carries no human-account or administrative roles. Some stateless Streamable HTTP SDK versions do not copy `HttpContext.User` into `RequestContext.User`, so `CodeModeTools` uses the SDK principal when present and otherwise reads the already-authenticated request principal through `IHttpContextAccessor`. It fails closed if neither is authenticated. This principal represents the holder of the local Agent credential only; it does not create a Relay/OAuth account identity or grant any role.

For each internal invocation, Code Mode creates the same SDK McpServerTool representation from the original annotated tool method and calls McpServerTool.InvokeAsync with:
- the active McpServer instance and current authenticated ClaimsPrincipal;
- the exact request-scoped service provider supplied by the incoming MCP request (Code Mode does not create a second scope);
- the original tool's MCP argument binder and protocol schema.

The original method is executed. Project-root/read checks, browser/visual approvals, and existing tool audit calls remain inside those methods; Code Mode does not substitute its own project authorization or approval decision.

### SDK filters

The Agent registers its annotated tools with WithToolsFromAssembly() and does not add a separate call-tool filter. In the installed MCP SDK version, CallToolFilters are fallback handlers for tool names that are not found in the registered McpServerTool collection; they do not wrap these registered method tools. McpServerTool.InvokeAsync is the SDK argument-binding and method-invocation primitive used here. Code Mode builds a per-execution SDK tool wrapper from the same annotated method and invokes it with the current McpServer, authenticated principal, and scoped services; it does not reuse the same registered tool instance.

The security checks that matter for this first version remain in the original methods and their injected services: project read permissions, browser/visual approvals, and tool-owned audit behavior. The outer Code Mode request also passes through the normal Agent endpoint middleware. If new cross-cutting invocation policy is added later, put it in a reusable service and invoke it from both the registered-tool path and Code Mode; do not make authorization depend only on transport-level hooks.
## AI client tool-selection preference

The Agent exposes a device-local `Mate:CodeMode:ToolSelectionMode` preference in the Companion **AI & Code Mode** tab. The selected value is published in the standard MCP server-instructions field during the `initialize` handshake:

| Preference | Guidance sent to compatible AI clients |
| --- | --- |
| `Automatic` (default) | Use `codemode_execute` for multi-step, dependent, conditional, or parallel workflows within the read/inspect allow-list; use individual tools for simple operations and unsupported capabilities. |
| `PreferCodeMode` | Prefer Code Mode for supported multi-step read/inspect work; use individual tools for simple or unsupported operations. |
| `TraditionalMcp` | Prefer individual MCP tool calls; keep Code Mode available when explicitly requested or needed for a bounded composition. |

These instructions are advisory model guidance, not an authorization or enforcement boundary. A client may ignore server instructions or apply its own tool-selection policy; neither preference disables an MCP tool. The value is persisted only in the local Agent configuration, is not synchronized through Relay/cloud, and is delivered to clients on a new MCP initialization handshake. Reconnect the AI client after changing the preference.

## Execution isolation setting

The same Companion tab exposes `Mate:CodeMode:IsolatedWorkerEnabled` independently from tool selection. Windows uses the packaged AppContainer/Job Object Worker. macOS requires the packaged App Sandbox Worker and a non-elevated Agent. Unsupported platforms and missing Worker payloads fail closed; there is no silent fallback to in-process execution when isolation is explicitly enabled. If the Agent environment overrides this key, Companion displays that fact and disables only the isolation toggle; the AI tool-selection preference remains editable, and saving it preserves the underlying isolation value. An unparseable override is shown as a warning and treated as disabled. Changes are persisted atomically and require an Agent restart to affect execution.
## JavaScript API

The program is a JavaScript function body. It must finish with return of a JSON-compatible value.

~~~javascript
const toolsInScope = tools.list();

const projects = tools.call("project_list", {});
const readableFiles = tools.call("filesystem_list", {
  project: "Bluent",
  path: "."
});

const [viewportPresets, browserState] = tools.parallel([
  { name: "visual_viewports", arguments: {} },
  { name: "browser_snapshot", arguments: { maxElements: 200 } }
]);

return {
  availableTools: toolsInScope.map(tool => tool.name),
  projects: projects.text,
  rootEntries: readableFiles.text,
  viewportPresets: viewportPresets.text,
  browser: browserState.text
};
~~~

- tools.list() returns the allow-listed names, original descriptions, and JSON input schemas.
- tools.call(name, arguments) invokes one tool and returns { id, name, isError, text, contentBlocks, imageBlocks }.
- tools.parallel([{ name, arguments }]) starts a batch of one to four calls concurrently and returns the results in input order.
- tools.include(callId) includes that completed call's original content blocks (including an image, when present) in the final MCP response. Intermediate content is not echoed by default.

A tool-method exception is normalized to a normal tool result with `isError: true`, bounded error text, and a per-tool audit event. The JavaScript program may inspect that result and continue or branch to another call, matching MCP's tool-error semantics. Cancellation and Code Mode execution-limit violations still terminate the execution rather than being converted into ordinary tool errors.

The JavaScript boundary is intentionally synchronous in v1: tools.call waits for the underlying asynchronous .NET tool operation before returning to JavaScript. Use tools.parallel for bounded concurrency rather than JavaScript await/Promise.all. This keeps the runtime behavior explicit and avoids promising top-level-await semantics that the selected Jint configuration does not provide.

## Allow-list

Only these existing tools are visible to Code Mode:

| Area | Tools |
| --- | --- |
| Project discovery | project_list, project_get, project_resolve, filesystem_projects |
| Project inspection | filesystem_list, filesystem_stat, filesystem_read |
| Browser navigation and inspection | browser_open, browser_snapshot, browser_screenshot, browser_set_viewport, browser_reload, browser_back, browser_forward, browser_diagnostics, browser_wait_for |
| Visual QA | visual_viewports, visual_capture, visual_compare |

The following capability groups are intentionally excluded: shell_exec and interactive shell sessions, filesystem_write, project registration/update/removal, memory mutation, secret management/injection, browser click/fill, and native desktop keyboard/mouse input.

Browser and visual operations continue to run their original method-level approval and availability checks wherever those checks apply. The JavaScript API does not provide a direct network client; browser navigation is an explicit, individually approved MateMCP capability.

For Browser observation benchmarks, start the static fixture or development server outside Code Mode, then run both paths against the same already-running URL and browser session. This keeps the measured workflow read/inspect-only and avoids granting generated JavaScript arbitrary shell execution.

## Limits

| Resource | Limit |
| --- | ---: |
| Concurrent Code Mode executions per Agent | 2 |
| Total execution wall clock | 90 seconds |
| JavaScript engine execution interval | 12 seconds |
| Request cancellation | Linked to Jint cancellation constraint; observed at amortized statement checkpoints |
| JavaScript statements | 50,000 |
| Jint engine memory | 32 MiB |
| Jint recursion depth | 64 frames, plus native StackOverflowGuard |
| JavaScript array length | 10,000 |
| Regular-expression timeout | 1 second |
| Promise timeout | 1 second |
| Atomics.pause iterations | 100 (Atomics itself is unavailable to scripts) |
| Source size | 64 KiB |
| Internal tool invocations | 32 |
| Parallel batch size / active tool calls | 4 |
| One tool's intermediate result | 2 MiB |
| Total intermediate tool results | 6 MiB |
| Final JSON result | 256 KiB |
| One tool's arguments | 64 KiB |

Each Code Mode request gets a fresh Jint engine. CLR interop is disabled; reflection and GetType access are disabled; dynamic string compilation is disabled; and JavaScript receives only four explicit bridge functions. JavaScript does not receive a host filesystem, process, environment, or direct network API.

Limits are enforced by both the JavaScript runtime and the host-side invocation layer. Tool arguments and tool results are validated and measured before being returned to JavaScript.

## Audit and metrics

Code Mode emits codemode.execute and codemode.tool audit events containing tool names, outcome categories, durations, and byte counts. The Code Mode audit layer does not persist the JavaScript source, tool arguments, file contents, or tool response bodies. Existing tool methods continue to write their own audit records.

The final result includes:
- model-visible execution calls (one);
- internal tool invocation count;
- aggregate argument bytes and intermediate output bytes;
- scriptResultBytes (UTF-8 bytes of the JavaScript return value, excluding the status/metrics wrapper), selectedContentBytes (selected text/image content), their sum as resultBytes, and wall-clock duration;
- tool failures and selected content/image counts.

resultBytes is the logical result payload size: the JavaScript return value plus content explicitly selected through tools.include(). It excludes the outer status/metrics JSON wrapper and MCP transport framing. For images and other non-text content blocks, selected content bytes are measured from the serialized content-block representation. It is neither full wire size nor a provider-token metric.

Provider-reported token counts are not available from the Agent execution path. Token counts must therefore be collected from the AI provider when available; otherwise the benchmark must label tokenizer counts as estimates. Byte counts are measured locally and must not be presented as token counts.

## Security boundary and limitations

Jint is the JavaScript engine in both execution modes, but the OS isolation boundary depends on the configured mode. When `Mate:CodeMode:IsolatedWorkerEnabled` is unset or `false`, Jint runs in the Agent process. That compatibility/development mode is a constrained interpreter, not an operating-system sandbox, and must not be described as a complete boundary for hostile code. When the setting is `true`, `CodeModeExecutor` launches the platform-specific OS-isolated Worker and the same bounded Jint execution runs inside that process. The Worker communicates with the trusted Agent through bounded, length-prefixed standard-stream IPC; actual MCP tool invocations remain in the Agent and retain the original authenticated principal, request-scoped services, project permissions, approvals, and per-tool audit behavior.

The Jint 4.18.2 engine is configured with CLR interop disabled, reflection and GetType access disabled, string compilation disabled, a 32 MiB memory limit, a 50,000-statement limit, a 12-second engine timeout, a native StackOverflowGuard, and a 64-frame recursion ceiling. Array length is capped at 10,000; regular-expression and Promise timeouts are 1 second. The StackOverflowGuard is important because Jint 4.x leaves it disabled by default: without it, certain unbounded recursion paths can exhaust the native .NET stack and terminate the Agent process instead of producing a catchable JavaScript error.

SharedArrayBuffer and Atomics are replaced with non-writable, non-configurable undefined globals before the generated program runs. Generated programs do not need shared-memory primitives or JavaScript Web Worker APIs; removing these globals prevents a script from using Atomics.wait() to block its execution thread indefinitely. The OS-isolated Code Mode Worker is a separate .NET process, not a JavaScript Worker API. Atomics.pause is also capped defensively.

These controls reduce interpreter-level and resource-exhaustion risks; they do not turn the in-process mode into an OS sandbox. The OS-isolated Worker implementation now exists on both supported desktop platforms: Windows uses an AppContainer with no declared capabilities plus a Job Object; macOS uses a separately packaged App-Sandboxed Worker app with Hardened Runtime and JIT entitlements. The isolated path keeps the same narrow host bridge and original per-tool authorization checks. It fails closed when enabled on an unsupported platform or an unvalidated elevated macOS Agent mode; it never silently falls back to in-process execution. Keep `Mate:CodeMode:IsolatedWorkerEnabled` enabled only where the matching Worker payload is installed and the platform isolation checks have passed. Do not expose unrestricted CLR interop or shell execution to the interpreter.

## Benchmark status

The reproducible connector-path A/B suite for W1 (aggregation), W2 (conditional/parallel), and W3 (static Browser observation) has 20 measured pairs per workload. On the recorded Mac setup, Code Mode was faster in all 60 retained pairs and preserved the requested facts/evidence. See docs/code-mode-benchmark.md for fixture identity, sample arrays, medians, p95 values, and measurement boundaries. These results exclude model inference and provider token/cost accounting; no token- or cost-saving claim is made. Provider-level token/cost accounting is an optional benchmark follow-up, not a prerequisite for the Code Mode runtime.


## OS-isolated worker status

The process/IPC foundation includes a `--codemode-worker` entry point, bounded length-prefixed stdin/stdout framing, a host-mediated tool-call protocol, cancellation, and process-level regression tests.

### Windows

The Windows launcher runs the Worker in a fresh AppContainer with zero declared capabilities, an explicit inherited-handle allow-list, and a Job Object. The Job Object enforces one active process, a 512 MiB memory limit, and a 50% hard CPU-rate cap. The isolation probe covers parent-profile/project access, loopback network access, child-process creation, inherited environment and handles, and Job Object limits. The Windows Code Mode Isolation workflow is now passing on GitHub Actions.

### macOS

The macOS launcher starts a self-contained single-file `MateMCP.CodeModeWorker.app` directly from the unsandboxed Agent through redirected standard streams. The Worker has its own App Sandbox and Hardened Runtime with only the required App Sandbox and JIT entitlements; the host Agent is not sandboxed. Before accepting code, the Worker applies `RLIMIT_NPROC=0`, CPU-time, file-size, open-file, and core-dump limits, plus a 2 GiB managed-heap ceiling. The parent samples kernel-reported `phys_footprint` every 10 ms and terminates above 3 GiB or when the monitor fails. The managed-heap limit is runtime-enforced; the physical-footprint threshold is sampled, best-effort enforcement, not a hard kernel cap. The signed native probe waits for a baseline sample, then touches memory gradually at approximately 1 MiB/ms. Across two warmed 10 ms runs, the first-sampled overrun under the deliberately small baseline + 32 MiB test budget ranged from 0.05 to 9.05 MiB. Under the previous 768 MiB budget, two 10 ms runs observed 3.84–3.99 MiB of first-sampled overrun for an 896 MiB native allocation; one comparable 50 ms run observed 15.67 MiB. These measurements are historical and do not characterize the new 3 GiB threshold. These are sampled observations, not the true instantaneous peak or a hard native-memory cap; abrupt allocations and other workloads may behave differently. Nine signed-bundle integration cases cover Worker execution, cancellation, process creation and filesystem/network restrictions, managed-heap exhaustion/recovery, and three physical-footprint allocation bursts. The local MacBook3 isolated suite passed 9/9 and the full Agent suite passed 484/484 using the same single-file publish flags as CI.

### Activation and release limits

`CodeModeExecutor` dispatches to the isolated Worker only when `Mate:CodeMode:IsolatedWorkerEnabled=true`. The setting remains opt-in for controlled rollout, not because of the accepted macOS memory trade-off. The macOS Worker uses a 2 GiB managed-heap cap and a 3 GiB sampled physical-footprint watchdog; strict kernel memory enforcement is not a release prerequisite. When enabled, unsupported platforms and elevated macOS Agent mode fail closed; there is no silent fallback to in-process Jint. With the setting disabled, the existing constrained in-process Jint path remains active and is not an OS isolation boundary. On the PR branch, the macOS Worker bundle is ad-hoc signed with Hardened Runtime plus its App Sandbox/JIT entitlements and staged in the normal Desktop archive; PR CI verifies installer installation and removal. PR #370 remains Draft, so the current main/agent-latest release does not yet contain Code Mode. After merge, the standard main/tag release pipeline will publish the Worker using the existing ad-hoc signing model. Developer ID signing/notarization remains an optional post-release enhancement, not a prerequisite for publishing the current release channel. Production install ownership/immutability and upgrade behavior remain further package-level verification items. See [docs/code-mode-isolation.md](code-mode-isolation.md).

### macOS memory budget

The macOS App Sandbox Worker allows a **2 GiB managed GC heap** and uses a **3 GiB sampled `phys_footprint` watchdog** (10 ms sampling). The GC heap ceiling is runtime-enforced; the physical-footprint watchdog is best-effort and may observe a transient overshoot between samples. This limitation is accepted for the current product implementation and does not require a Linux microVM. Windows continues to enforce its 512 MiB Job Object memory limit.

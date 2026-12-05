# Code Mode vs Traditional MCP — Reproducible Benchmark

Issue: [#369](https://github.com/vrassouli/MateMCP/issues/369)
PR: [#370](https://github.com/vrassouli/MateMCP/pull/370)

## Objective

Measure the end-to-end trade-offs of native Code Mode versus traditional model-driven MCP tool calls. Bluent is not the subject under test; it is not required for the first two workloads and may be used only as an optional Browser fixture.

The benchmark must answer:

1. Does Code Mode reduce the complete model transcript and provider cost, not merely the final tool output bytes?
2. How does it affect end-to-end latency, Agent orchestration time, and underlying tool time?
3. Does it preserve result correctness, error handling, project permissions, approvals, and per-tool audit behavior?
4. Which workload shapes benefit, and where does Code Mode add overhead without a measurable benefit?

## Paths under comparison

**Traditional MCP:** the model receives the regular MateMCP tool catalog and invokes the individual tools. Each tool result is returned to the model before the next model decision. Independent calls may be issued in one assistant tool-call batch when supported; count the actual model turn and individual tool calls separately.

**Code Mode:** the model receives the single `codemode_execute` entry point and its instructions. It submits one bounded JavaScript function body. The function uses `tools.list()`, `tools.call()`, and `tools.parallel()` to invoke the same allowed underlying tools and returns the same final JSON schema as the Traditional path.

The workload prompt, fixture state, browser session assumptions, expected facts, and final output schema must remain equivalent. The tool definitions/program are intentionally different between the two paths and must be included in transcript accounting.

## Workloads

### W1 — Multi-tool aggregation

**Purpose:** measure sequential composition and compaction of intermediate data.

**Fixture:** registered, readable `MateMCP` project. Read-only access to `src/MateMCP.Agent/Tools`.

**Prompt:**

> Inspect the registered MateMCP project. Determine whether it is available and readable, count the immediate entries in `src/MateMCP.Agent/Tools`, and inspect metadata for `BrowserTools.cs`. Do not read file contents. Return only JSON with `projectName`, `projectReadable`, `entryCount`, `fileKind`, `fileSizeBytes`, and `lastModifiedUtc`.

**Underlying operations:** `project_list`, `filesystem_list`, `filesystem_stat`.

**Code Mode shape:** perform the same three operations sequentially; parse the bounded list result; return only the six requested fields. Do not include the directory listing or any file content in the final result.

**Correctness checks:** registered project state matches `project_list`; `entryCount` matches the list length; file kind/size/mtime match `filesystem_stat`; no source content is returned.

### W2 — Conditional + parallel orchestration

**Purpose:** measure a data-dependent branch followed by bounded parallel calls.

**Fixture:** the same registered, readable MateMCP project and directory.

**Prompt:**

> List the immediate entries in `src/MateMCP.Agent/Tools`. If both `BrowserTools.cs` and `FileSystemTools.cs` exist, inspect their metadata concurrently. Otherwise, inspect only the metadata for whichever one exists. Return JSON with the two presence booleans, a metadata object for each file that exists, and a `missingFiles` array. Do not read file contents.

**Underlying operations:** `filesystem_list`, then one or two `filesystem_stat` calls. The second stage is conditional on the actual list result. In Traditional MCP, issue independent metadata calls concurrently if the client supports parallel tool calls; otherwise record that they were sequential. Code Mode uses `tools.parallel()` for the same independent calls.

**Correctness checks:** branch decision matches the actual list result; all present files have complete metadata; absent files are not probed; no source content is returned.

### W3 — Browser observation (optional fixture)

**Purpose:** measure a heterogeneous workflow that combines navigation, DOM inspection, viewport configuration, and visual evidence. This is a tool-orchestration test, not a UI quality evaluation.

**Fixture:** prefer a small static local test page served outside both execution paths. The page should have a fixed title, stable landmarks, and no external network dependencies. Bluent may be substituted only when a local static fixture is less reproducible. Record the exact URL and fixture revision/hash.

**Prompt:**

> Open the fixed fixture URL. Inspect it at desktop 1440×900, tablet 768×1024, and mobile 390×844. For each viewport, capture a DOM/geometry snapshot and a screenshot, check browser diagnostics, and report the title, viewport dimensions, number of visible elements, and any horizontal overflow. Do not interact with page controls or modify application files. Return the same bounded JSON schema for both paths.

**Underlying operations:** `browser_open`, `browser_set_viewport`, `browser_snapshot`, `browser_screenshot`, and `browser_diagnostics`. Restore the same initial URL and browser session state before each paired run. Keep screenshots and diagnostics subject to the same evidence cap in both paths.

**Correctness checks:** page title and viewport dimensions match the fixture; snapshots are not truncated; overflow and console/JavaScript errors are reported accurately; requested evidence is present in both results.

## Paired-run protocol

- Use the same model/provider, model version, temperature, reasoning setting, system instructions, task prompt, project permissions, Agent version, and allowed tool capability set for both paths.
- Start from a fresh model conversation for each trial so prior tool outputs cannot leak into the next trial's context.
- Run two warm-up pairs per workload; exclude them from summary statistics but retain their raw results.
- Collect at least **20 measured pairs per workload**. Alternate or randomize A/B order within each pair to reduce order and cache bias.
- Restore the same fixture and browser state before each paired run. For filesystem workloads, use the same immutable project tree and record its commit/hash.
- Use the same maximum output/evidence cap. Do not let one path omit required facts or screenshots to appear cheaper.
- Record all failures, retries, timeouts, cancellations, and approval decisions. Do not discard failed attempts from cost/latency accounting.
- Report median and p95 for latency and token counts, plus sample count and the full distribution or raw JSONL data.

## Accounting requirements

### Provider usage — primary

Capture provider-reported input, output, cached input tokens, and cost for every model turn. Include the full model request/response, not only the final user-facing answer. Start each trial in a fresh conversation and preserve the usage records associated with every turn.

### Tokenizer estimate — fallback only

When provider usage is unavailable, tokenize the exact serialized transcript with a named tokenizer and version corresponding to the selected model. Count and report separately:

- system/developer/user prompt tokens;
- Traditional MCP tool definitions or the Code Mode tool definition;
- generated Code Mode JavaScript source (Code Mode only);
- tool arguments and transport metadata visible to the model;
- every model-visible intermediate tool result;
- final tool result and final assistant answer.

Label these values **estimates**. Do not convert serialized bytes to tokens using a fixed ratio. Report tokenizer version and exact serialization method.

### Timing and execution metrics

Record separately whenever instrumentation permits:

- end-to-end elapsed time from first model request to final answer;
- model/provider wait time;
- host/connector/relay round-trip time;
- Agent Code Mode orchestration time;
- duration of each underlying tool invocation;
- model turns, model-visible MCP calls, internal tool invocation count, and parallel batch width;
- failure count, retries, timeout/cancellation count, and approval count/decision.

Do not label host/connector elapsed time as Agent-only execution time. Report p50/p95 and sample count; for small exploratory samples, show the observed range instead of implying statistical confidence.

## Security and audit parity checks

These are correctness gates, not optional performance wins:

- Run a denied `Read=false` project read through both paths and verify that neither path returns file metadata or contents.
- Run an allowed read and verify the original tool audit event is emitted.
- Run a Browser operation in `Ask` mode, deny the pending approval, and verify neither path proceeds with the browser action.
- Verify the Code Mode outer execution and every internal invocation are audited, including tool failures.
- Verify the incoming authenticated principal and exact MCP request-scoped service provider reach internal tool invocation.
- Verify a tool exception is returned as `isError=true` and the JavaScript program may branch/continue; cancellation and execution-limit failures must still abort appropriately.

Do not change the Agent access mode, approval policies, or project permissions between paired paths. If the active configuration auto-allows a low-risk operation, record that state and use the same state for both runs.

## Provider-usage instrumentation boundary

MateMCP Agent is the MCP tool server in this comparison. It receives model-issued MCP requests and executes the requested tools; it does not issue the model's completion requests and therefore does not receive the provider's assistant-turn usage object. Agent-side byte counts, internal tool counts, and executor timings cannot be used to reconstruct provider input/output tokens or billed cost.

Provider accounting must be captured at the **model-client / inference-proxy boundary** that sends the prompt and receives the model response. For each model turn, that layer must persist the provider's returned usage metadata alongside the paired trial ID and the exact model request/response. Map provider-specific fields into the result schema without assuming that all providers use identical field names:

- input/prompt tokens;
- output/completion tokens;
- cached input tokens, when separately reported;
- reasoning/thinking tokens, when separately reported;
- provider-reported monetary cost, only when actually returned or calculable from a documented price schedule that is dated and tied to the exact model/version.

For a local inference server, report the model identifier, quantization, runtime version, hardware, prompt/completion token counts, and measured throughput when the API exposes them. Do not invent a monetary cost for a local model. If the selected client or connector does not expose usage metadata, leave the provider fields null and use the named-tokenizer estimate described above against the exact serialized transcript. Record the client/proxy boundary and capture method in the raw JSONL.

The current connector-path harness does not have access to the calling model's provider usage object. Completing this gap requires a client-side benchmark adapter or an inference proxy that owns both the model requests and the MCP calls; it cannot be solved by adding token counters to CodeModeExecutor alone.

## Result schema

Store one JSONL record per trial with at least:

`workload`, `path`, `pairId`, `trialOrder`, `model`, `modelVersion`, `agentCommit`, `fixtureRevision`, `startedAt`, `durationMs`, `modelTurns`, `modelVisibleToolCalls`, `internalToolCalls`, `parallelWidth`, `providerInputTokens`, `providerOutputTokens`, `providerCachedTokens`, `providerCost`, `estimatedTranscriptTokens`, `tokenizer`, `serializedInputBytes`, `serializedOutputBytes`, `intermediateOutputBytes`, `failures`, `retries`, `timeouts`, `approvalDecisions`, `correctnessChecks`, and `rawEvidenceRefs`.

Use null when a measurement is unavailable; never fill missing provider token data with byte-derived guesses. Keep sensitive tool arguments, file contents, credentials, and unrelated user data out of the raw report.

## Reporting conclusions

Report results by workload first, then aggregate only where the workloads are meaningfully comparable. Separate measured provider usage from estimates. Distinguish:

- fewer model-visible round trips;
- fewer model turns;
- reduced model transcript tokens/cost;
- reduced host/Agent/tool latency;
- improved or degraded correctness and evidence retention.

A reduction in returned bytes or MCP calls alone is not evidence of token or cost savings. If Code Mode is slower on localhost but faster on a remote path due to fewer round trips, report both and explain the boundary conditions. Do not claim a universal advantage if results vary by workload.

## Measured connector-path results — 2026-12-02

The first complete paired run was executed through the official connected Mac MateMCP tools against the same registered read-only project and a local static Browser fixture. The benchmark harness orchestrated Traditional MCP calls as separate host requests and Code Mode as one codemode_execute request that invokes the same allow-listed tools internally.

These are **host/connector/tool-path measurements**, not full model-to-model conversation timings. Model inference/planning waits, provider token usage, cached tokens, and monetary cost were not available to the harness. Therefore no token- or cost-saving percentage is claimed. The timings include the observed connector/Agent path; they must not be described as Agent-only runtime except where the Code Mode response explicitly reports its own internal wallClockMilliseconds.

Two warm-up pairs preceded W1 and W2; one warm-up pair preceded W3. Twenty measured pairs per workload were run with A/B order alternated. All failed/invalid attempts were excluded only when a pair did not complete both paths; W3 initial incomplete timing attempts were rerun before the 20-pair measured sample. No failures occurred in the 20 retained Code Mode runs per workload.

| Workload | N | Traditional median | Traditional p95 | Code Mode median (outer) | Code Mode p95 (outer) | Paired Code Mode wins | Median outer-path reduction |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 — aggregation | 20 | 5.249 s | 7.315 s | 2.169 s | 3.219 s | 20/20 | 58.7% |
| W2 — conditional + parallel | 20 | 5.576 s | 6.949 s | 2.108 s | 2.592 s | 20/20 | 62.2% |
| W3 — Browser observation | 20 | 20.229 s | 24.297 s | 3.413 s | 3.951 s | 20/20 | 83.1% |

p95 uses the nearest-rank 95th percentile (the 19th observation in the sorted 20-sample distribution). These small, single-device samples are useful for a controlled within-environment comparison; they are not a multi-host production performance guarantee.

Raw external elapsed-time observations (milliseconds), in paired-trial order:

- W1 Traditional: 6557, 5126, 5855, 65830, 5774, 5497, 5573, 5040, 5267, 4282, 4720, 5646, 5737, 4619, 5231, 4854, 4701, 4166, 7315, 5016.
- W1 Code Mode: 2512, 2439, 1944, 2820, 3219, 2441, 4198, 2116, 1913, 3093, 1909, 1936, 2362, 1878, 2222, 2100, 2095, 1876, 2409, 1816.
- W2 Traditional: 5661, 6563, 5263, 5414, 5578, 6949, 5093, 5271, 9764, 5872, 5381, 5618, 5658, 5620, 5567, 5290, 5093, 5050, 5574, 5651.
- W2 Code Mode: 2274, 2162, 1936, 1865, 2111, 3972, 1816, 1934, 2104, 2500, 1708, 2064, 2397, 2592, 2181, 2032, 1844, 1937, 2429, 2226.
- W3 Traditional: 17850, 18633, 19534, 19692, 20048, 24297, 20423, 21914, 19193, 23866, 20522, 20023, 20635, 25139, 20569, 18576, 20410, 18888, 21449, 19157.
- W3 Code Mode: 3655, 2711, 3599, 3462, 3312, 3831, 3623, 2804, 3466, 3207, 3022, 3095, 3364, 3176, 3951, 3172, 4056, 3679, 3558, 3343.


### W1 — Multi-tool aggregation

- Fixture: registered MateMCP project; src/MateMCP.Agent/Tools; BrowserTools.cs.
- Operations: project_list, filesystem_list, filesystem_stat.
- All 20 output comparisons matched the six requested fields exactly; 0 Code Mode tool failures.
- Traditional intermediate payload: 2,515 bytes per run. Code Mode final JSON: 158 bytes. This is a 93.7% reduction in the measured data presented to the outer caller for this task shape; it is not a provider-token measurement.
- One Traditional observation was 65.830 seconds and remains in the recorded sample set. It was not silently removed as an outlier.

### W2 — Conditional + parallel orchestration

- Fixture: same registered project and directory.
- Operations: filesystem_list, then conditional parallel filesystem_stat for BrowserTools.cs and FileSystemTools.cs.
- The branch decision and both metadata records matched exactly in all 20 pairs; 0 Code Mode tool failures.
- Traditional intermediate payload: 1,316 bytes per run. Code Mode final JSON: 463 bytes (64.8% smaller by serialized-byte count, not tokens).
- Each Code Mode run invoked 3 internal tools; the two independent metadata operations used the bounded parallel bridge.

### W3 — Browser observation

- Fixture revision: w3-static-1, served locally at http://127.0.0.1:18765/. SHA-256 of index.html: 7051ee8d3ac3f6ab0b62ac52739a4457c7f68cf5b372303af4c9371ff7e7cb0e.
- Viewports: desktop 1440×900, tablet 768×1024, mobile 390×844.
- Each path captured a DOM snapshot, screenshot, and browser diagnostics for all three viewports. Each Code Mode run invoked 13 internal tools and explicitly included the three screenshot results.
- All 20 paired observations matched on title, viewport dimensions, 42 DOM elements, 39 visible elements, non-truncated snapshots, no detected horizontal overflow, and zero browser diagnostic entries. Code Mode tool failures: 0.
- Traditional screenshot bytes per run: 216,500 total (desktop 83,908; tablet 82,118; mobile 50,474). These payload sizes are supplementary measurements, not tokens. The resultBytes metric is logical payload size and excludes the outer status/metrics wrapper and MCP transport framing.
- Code Mode internal executor/Jint wall-clock median: 180.5 ms; p95: 216 ms. Code Mode outer connector median/p95 are shown in the summary table above.

### Interpretation and remaining measurement gaps

The three representative workloads consistently show lower observed connector-path latency for Code Mode on this Mac/Agent/Relay setup. W1/W2 also show smaller final JSON after deliberately selecting only the facts required by the task. W3 demonstrates that selected image content can be included and measured by the revised resultBytes metric, while the DOM and diagnostics remain equivalent.

This experiment still does **not** measure:
- model inference/planning time between Traditional calls;
- a fresh-conversation assistant A/B using identical model/provider/version and prompts;
- provider-reported input/output/cached tokens or monetary cost;
- exact model transcript tokenization with a named tokenizer;
- p50/p95 over multiple machines, networks, Agent versions, or providers.

The results support continued engineering validation, not a claim of universal performance or cost superiority. Keep PR #370 Draft until the remaining security, platform, connector, and provider-accounting gates are resolved.

### Runtime hardening added after the initial benchmark

The Jint 4.18.2 runtime now enables the native StackOverflowGuard, caps recursion at 64 frames, caps arrays at 10,000 entries, and limits regular-expression and Promise timeouts to one second. SharedArrayBuffer and Atomics are removed as non-writable/non-configurable globals because Code Mode does not need shared memory and Atomics.wait() can otherwise block an Agent execution thread. Regression tests cover deep recursion recovery, array limits, regex timeouts, and the unavailable shared-memory globals. These limits are security controls, not evidence of process isolation: Jint still executes in-process, so an OS-isolated worker remains a prerequisite before accepting hostile generated code as a production threat.

Request cancellation is wired into Jint constraint checks and translated to the standard .NET OperationCanceledException contract at the runtime boundary.

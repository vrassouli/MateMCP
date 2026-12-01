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

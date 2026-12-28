using System.Security.Claims;
using System.Text.Json;
using MateMCP.Api.Data;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;

namespace MateMCP.Api.Portal;

public static class PortalRuntimeLimitEndpoints
{
    private const string SystemScopeKey = "system";
    private const string PolicyAuditEvent = "admin.runtime_limits.updated";

    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/admin/limits").RequireAuthorization("admin");

        group.MapGet("", async (HttpContext context, ClaimsPrincipal principal, ControlPlaneDbContext db,
            string? agentId = null, string? clientKey = null, string? notice = null, string? error = null) =>
        {
            var agents = await db.Agents.AsNoTracking()
                .Where(x => !x.IsRevoked && x.Owner != null && !x.Owner.IsDisabled)
                .OrderBy(x => x.Name).Take(250).ToListAsync(context.RequestAborted);
            var selectedAgent = agents.FirstOrDefault(x => string.Equals(x.PublicId, agentId, StringComparison.Ordinal))
                ?? agents.FirstOrDefault();

            var policies = await db.AgentRuntimeLimitPolicies.AsNoTracking().ToListAsync(context.RequestAborted);
            var systemPolicy = policies.SingleOrDefault(x => x.ScopeKey == SystemScopeKey);
            var system = RuntimeLimitPolicyResolver.Resolve(systemPolicy, null, [], 0);
            var agentPolicy = selectedAgent is null ? null : policies.SingleOrDefault(x => x.ScopeKey == AgentScopeKey(selectedAgent.Id));
            var effective = selectedAgent is null ? system : RuntimeLimitPolicyResolver.Resolve(
                systemPolicy, agentPolicy,
                policies.Where(x => x.AgentDeviceId == selectedAgent.Id && x.Scope == "client"), 0);

            var knownClients = selectedAgent is null ? [] : await GetKnownClientsAsync(db, selectedAgent.Id, context.RequestAborted);
            var selectedClient = knownClients.FirstOrDefault(x => string.Equals(x.ClientKey, clientKey, StringComparison.Ordinal))
                ?? knownClients.FirstOrDefault();
            var clientPolicy = selectedAgent is null || selectedClient is null ? null :
                policies.SingleOrDefault(x => x.ScopeKey == ClientScopeKey(selectedAgent.Id, selectedClient.ClientKey));

            var version = await db.AuditEvents.Where(x => x.EventType == PolicyAuditEvent)
                .Select(x => (long?)x.Id).MaxAsync(context.RequestAborted) ?? 0;
            var relayAck = await db.AuditEvents.AsNoTracking()
                .Where(x => x.EventType == "admin.runtime_limits.relay_applied" && x.AgentDeviceId == null)
                .OrderByDescending(x => x.Id).FirstOrDefaultAsync(context.RequestAborted);
            var agentAck = selectedAgent is null ? null : await db.AuditEvents.AsNoTracking()
                .Where(x => x.EventType == "admin.runtime_limits.agent_applied" && x.AgentDeviceId == selectedAgent.Id)
                .OrderByDescending(x => x.Id).FirstOrDefaultAsync(context.RequestAborted);
            var applicationStatus = $"""
                <section class="portal-section limits-section">
                  <div class="portal-section-header"><div><h2>Configuration application status</h2><p>Desired version: {version}. Last reported application, not live connectivity.</p></div></div>
                  <p><strong>Selected Agent:</strong> {PortalUi.H(DescribeApplication(agentAck, version))}</p>
                  <p><strong>Relay (last reporting instance):</strong> {PortalUi.H(DescribeApplication(relayAck, version))}</p>
                </section>
                """;

            var body = RenderPage(agents, selectedAgent, systemPolicy, agentPolicy, effective,
                knownClients, selectedClient, clientPolicy, notice, error, applicationStatus);
            return PortalUi.AppPage(context, "Runtime limits",
                principal.Identity?.Name ?? "MateMCP administrator", body, "admin");
        });

        group.MapPost("/system", async (HttpContext context, ClaimsPrincipal principal, ControlPlaneDbContext db) =>
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            var policy = await db.AgentRuntimeLimitPolicies.SingleOrDefaultAsync(
                x => x.ScopeKey == SystemScopeKey, context.RequestAborted)
                ?? new AgentRuntimeLimitPolicy { ScopeKey = SystemScopeKey, Scope = "system" };
            var previous = DescribePolicy(policy);
            ReadAgentValues(form, policy);
            ReadClientDefaults(form, policy);
            if (RuntimeLimitPolicyValidation.ValidateSystem(policy).Count > 0)
                return Results.Redirect("/admin/limits?error=invalid-system");

            policy.Scope = "system";
            policy.AgentDeviceId = null;
            policy.ClientKey = null;
            policy.UpdatedAt = DateTimeOffset.UtcNow;
            policy.UpdatedByUserId = CurrentUserId(principal);
            if (db.Entry(policy).State == EntityState.Detached) db.AgentRuntimeLimitPolicies.Add(policy);
            await SaveAuditAsync(db, principal, "system", null, null, previous, DescribePolicy(policy), context.RequestAborted);
            return Results.Redirect("/admin/limits?notice=system-saved");
        });

        group.MapPost("/system/reset", async (HttpContext context, ClaimsPrincipal principal, ControlPlaneDbContext db) =>
        {
            var policy = await db.AgentRuntimeLimitPolicies.SingleOrDefaultAsync(x => x.ScopeKey == SystemScopeKey, context.RequestAborted);
            if (policy is not null)
            {
                var previous = DescribePolicy(policy);
                db.AgentRuntimeLimitPolicies.Remove(policy);
                await SaveAuditAsync(db, principal, "system", null, null, previous,
                    DescribePolicy(new AgentRuntimeLimitPolicy { ScopeKey = SystemScopeKey, Scope = "system" }), context.RequestAborted);
            }
            return Results.Redirect("/admin/limits?notice=system-reset");
        });

        group.MapPost("/agent", async (HttpContext context, ClaimsPrincipal principal, ControlPlaneDbContext db) =>
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            var publicId = form["agentId"].ToString().Trim();
            var agent = await db.Agents.SingleOrDefaultAsync(
                x => x.PublicId == publicId && !x.IsRevoked, context.RequestAborted);
            if (agent is null) return Results.NotFound();

            var scopeKey = AgentScopeKey(agent.Id);
            var policy = await db.AgentRuntimeLimitPolicies.SingleOrDefaultAsync(
                x => x.ScopeKey == scopeKey, context.RequestAborted)
                ?? new AgentRuntimeLimitPolicy { ScopeKey = scopeKey, Scope = "agent", AgentDeviceId = agent.Id };
            var previous = DescribePolicy(policy);
            ReadAgentValues(form, policy);
            ReadClientDefaults(form, policy);
            if (ValidateOptionalPolicy(policy).Count > 0)
                return Results.Redirect($"/admin/limits?agentId={Uri.EscapeDataString(publicId)}&error=invalid-agent");

            policy.Scope = "agent";
            policy.AgentDeviceId = agent.Id;
            policy.ClientKey = null;
            policy.UpdatedAt = DateTimeOffset.UtcNow;
            policy.UpdatedByUserId = CurrentUserId(principal);
            if (!RuntimeLimitPolicyValidation.HasValues(policy))
            {
                if (db.Entry(policy).State != EntityState.Detached) db.AgentRuntimeLimitPolicies.Remove(policy);
            }
            else if (db.Entry(policy).State == EntityState.Detached)
                db.AgentRuntimeLimitPolicies.Add(policy);

            await SaveAuditAsync(db, principal, "agent", agent.PublicId, null, previous, DescribePolicy(policy), context.RequestAborted);
            return Results.Redirect($"/admin/limits?agentId={Uri.EscapeDataString(publicId)}&notice=agent-saved");
        });

        group.MapPost("/client", async (HttpContext context, ClaimsPrincipal principal, ControlPlaneDbContext db) =>
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            var publicId = form["agentId"].ToString().Trim();
            var clientKey = form["clientKey"].ToString().Trim();
            var agent = await db.Agents.SingleOrDefaultAsync(
                x => x.PublicId == publicId && !x.IsRevoked, context.RequestAborted);
            if (agent is null) return Results.NotFound();

            var knownClients = await GetKnownClientsAsync(db, agent.Id, context.RequestAborted);
            if (!knownClients.Any(x => string.Equals(x.ClientKey, clientKey, StringComparison.Ordinal)))
                return Results.Redirect($"/admin/limits?agentId={Uri.EscapeDataString(publicId)}&error=unknown-client");

            var scopeKey = ClientScopeKey(agent.Id, clientKey);
            var policy = await db.AgentRuntimeLimitPolicies.SingleOrDefaultAsync(
                x => x.ScopeKey == scopeKey, context.RequestAborted)
                ?? new AgentRuntimeLimitPolicy { ScopeKey = scopeKey, Scope = "client", AgentDeviceId = agent.Id, ClientKey = clientKey };
            var previous = DescribePolicy(policy);
            policy.MaxConcurrentRequests = ReadOptionalInt(form, "maxConcurrentRequests");
            policy.MaxPendingRequests = ReadOptionalInt(form, "maxPendingRequests");
            policy.RequestsPerMinute = ReadOptionalInt(form, "requestsPerMinute");
            policy.MaxShellSessions = ReadOptionalInt(form, "maxShellSessions");

            if (RuntimeLimitPolicyValidation.Validate(policy.MaxConcurrentRequests, policy.MaxPendingRequests,
                policy.RequestsPerMinute, policy.MaxShellSessions, required: false).Count > 0)
                return Results.Redirect($"/admin/limits?agentId={Uri.EscapeDataString(publicId)}&clientKey={Uri.EscapeDataString(clientKey)}&error=invalid-client");

            policy.Scope = "client";
            policy.AgentDeviceId = agent.Id;
            policy.ClientKey = clientKey;
            policy.UpdatedAt = DateTimeOffset.UtcNow;
            policy.UpdatedByUserId = CurrentUserId(principal);
            if (!RuntimeLimitPolicyValidation.HasValues(policy))
            {
                if (db.Entry(policy).State != EntityState.Detached) db.AgentRuntimeLimitPolicies.Remove(policy);
            }
            else if (db.Entry(policy).State == EntityState.Detached)
                db.AgentRuntimeLimitPolicies.Add(policy);

            await SaveAuditAsync(db, principal, "client", agent.PublicId, clientKey, previous, DescribePolicy(policy), context.RequestAborted);
            return Results.Redirect($"/admin/limits?agentId={Uri.EscapeDataString(publicId)}&clientKey={Uri.EscapeDataString(clientKey)}&notice=client-saved");
        });
    }

    private static string RenderPage(
        IReadOnlyList<AgentDevice> agents, AgentDevice? selectedAgent,
        AgentRuntimeLimitPolicy? systemPolicy, AgentRuntimeLimitPolicy? agentPolicy,
        AgentRuntimeLimitsSnapshot effective, IReadOnlyList<KnownClient> knownClients,
        KnownClient? selectedClient, AgentRuntimeLimitPolicy? clientPolicy, string? notice, string? error, string applicationStatus)
    {
        var noticeMarkup = notice switch
        {
            "system-reset" => PortalUi.Alert("Built-in system defaults restored. Agent and client overrides are retained.", "success"),
            "system-saved" => PortalUi.Alert("System defaults saved. Connected Agents and Relay will pick up the new values automatically.", "success"),
            "agent-saved" => PortalUi.Alert("Agent overrides saved. Blank fields inherit system defaults.", "success"),
            "client-saved" => PortalUi.Alert("Client overrides saved. Blank fields inherit the Agent-level client defaults.", "success"),
            _ => string.Empty
        };
        var errorMarkup = error switch
        {
            "invalid-system" => PortalUi.Alert("System defaults contain invalid or missing values. Review the allowed ranges.", "warning"),
            "invalid-agent" => PortalUi.Alert("Agent overrides contain values outside the allowed ranges.", "warning"),
            "invalid-client" => PortalUi.Alert("Client overrides contain values outside the allowed ranges.", "warning"),
            "unknown-client" => PortalUi.Alert("That client identity is not registered for this Agent.", "warning"),
            _ => string.Empty
        };

        var agentOptions = agents.Count == 0
            ? "<option value=\"\">No enrolled Agents</option>"
            : string.Join("", agents.Select(x =>
                $"<option value=\"{PortalUi.H(x.PublicId)}\"{(selectedAgent?.Id == x.Id ? " selected" : "")}>{PortalUi.H(x.Name)} · {PortalUi.H(x.Platform)}</option>"));

        var inheritedOperational = RuntimeLimitPolicyResolver.Resolve(systemPolicy, null, [], 0).Operational!;
        var systemForm = $"""
            <section class="portal-section limits-section">
              <div class="portal-section-header"><div><h2>System defaults</h2><p>Applied to every Agent unless an Agent-level override exists.</p></div></div>
              <form method="post" action="/admin/limits/system" class="limits-form">
                <div class="limits-fields">
                  {Field("maxConcurrentRequests", "Agent concurrent requests", systemPolicy?.MaxConcurrentRequests ?? RuntimeLimitPolicyResolver.DefaultAgent.MaxConcurrentRequests, "1–64", 1, 64)}
                  {Field("maxPendingRequests", "Agent pending requests", systemPolicy?.MaxPendingRequests ?? RuntimeLimitPolicyResolver.DefaultAgent.MaxPendingRequests, "1–4096", 1, 4096)}
                  {Field("requestsPerMinute", "Agent requests / minute", systemPolicy?.RequestsPerMinute ?? RuntimeLimitPolicyResolver.DefaultAgent.RequestsPerMinute, "1–10000", 1, 10000)}
                  {Field("maxShellSessions", "Agent shell sessions", systemPolicy?.MaxShellSessions ?? RuntimeLimitPolicyResolver.DefaultAgent.MaxShellSessions, "1–64", 1, 64)}
                  {Field("maxConcurrentRequestsPerClient", "Per-client concurrent requests", systemPolicy?.MaxConcurrentRequestsPerClient ?? RuntimeLimitPolicyResolver.DefaultClient.MaxConcurrentRequests, "1–64", 1, 64)}
                  {Field("maxPendingRequestsPerClient", "Per-client pending requests", systemPolicy?.MaxPendingRequestsPerClient ?? RuntimeLimitPolicyResolver.DefaultClient.MaxPendingRequests, "1–4096", 1, 4096)}
                  {Field("requestsPerMinutePerClient", "Per-client requests / minute", systemPolicy?.RequestsPerMinutePerClient ?? RuntimeLimitPolicyResolver.DefaultClient.RequestsPerMinute, "1–10000", 1, 10000)}
                  {Field("maxShellSessionsPerClient", "Per-client shell sessions", systemPolicy?.MaxShellSessionsPerClient ?? RuntimeLimitPolicyResolver.DefaultClient.MaxShellSessions, "1–64", 1, 64)}
                </div>
                <h3>Interactive resource limits</h3>
                <p>Applied to new shell sessions and new ownership leases without restart; existing sessions keep their original limits.</p>
                <div class="limits-fields">
                  {Field("shellIdleTimeoutSeconds", "Shell idle timeout (seconds)", systemPolicy?.ShellIdleTimeoutSeconds ?? 600, "1–86400", 1, 86400)}
                  {Field("shellMaxLifetimeSeconds", "Shell maximum lifetime (seconds)", systemPolicy?.ShellMaxLifetimeSeconds ?? 3600, "1–604800", 1, 604800)}
                  {Field("shellMaxOutputChars", "Shell output buffer (characters)", systemPolicy?.ShellMaxOutputChars ?? 500000, "4096–2000000", 4096, 2000000)}
                  {Field("shellMaxInputChars", "Shell input limit (characters)", systemPolicy?.ShellMaxInputChars ?? 65536, "1–262144", 1, 262144)}
                  {Field("interactiveLeaseIdleSeconds", "Browser / Computer Use lease idle (seconds)", systemPolicy?.InteractiveLeaseIdleSeconds ?? 300, "60–1800", 60, 1800)}
                </div>
                <h3>Request and Code Mode limits</h3>
                <p>Applied without restart to new requests; Code Mode bounds remain within the sandbox safety ceiling.</p>
                <div class="limits-fields">
                  {Field("maxMcpRequestBytes", "MCP request body (bytes)", systemPolicy?.MaxMcpRequestBytes ?? 4194304, "65536–4194304", 65536, 4194304)}
                  {Field("relayRequestTimeoutSeconds", "Relay request timeout (seconds)", systemPolicy?.RelayRequestTimeoutSeconds ?? 120, "1–600", 1, 600)}
                  {Field("agentReconnectGraceSeconds", "Agent reconnect grace (seconds)", systemPolicy?.AgentReconnectGraceSeconds ?? 20, "0–300", 0, 300)}
                  {Field("maxCodeModeExecutions", "Concurrent Code Mode executions", systemPolicy?.MaxCodeModeExecutions ?? 2, "1–2", 1, 2)}
                  {Field("maxCodeModeParallelCalls", "Parallel calls per Code Mode batch", systemPolicy?.MaxCodeModeParallelCalls ?? 4, "1–4", 1, 4)}
                  {Field("codeModeTimeoutSeconds", "Code Mode execution timeout (seconds)", systemPolicy?.CodeModeTimeoutSeconds ?? 90, "1–90", 1, 90)}
                </div>
                <div class="limits-form-footer"><span>Lowering limits does not terminate work already admitted.</span><button class="button button-primary" type="submit">Save system defaults</button></div>
              </form>
              <form method="post" action="/admin/limits/system/reset"><button class="button button-secondary" type="submit">Restore built-in system defaults</button></form>
            </section>
            """;

        var agentSection = selectedAgent is null
            ? PortalUi.EmptyState("No Agents enrolled", "Enroll an Agent before configuring device-specific limits.")
            : $"""
              <section class="portal-section limits-section">
                <div class="portal-section-header"><div><h2>Agent override</h2><p>Overrides system values for <strong>{PortalUi.H(selectedAgent.Name)}</strong>. Leave a field blank to inherit.</p></div></div>
                <form method="get" action="/admin/limits" class="limits-agent-picker">
                  <label for="limits-agent">Agent</label><select id="limits-agent" name="agentId" onchange="this.form.submit()">{agentOptions}</select>
                  <noscript><button class="button button-secondary button-compact" type="submit">Load Agent</button></noscript>
                </form>
                <form method="post" action="/admin/limits/agent" class="limits-form">
                  <input type="hidden" name="agentId" value="{PortalUi.H(selectedAgent.PublicId)}">
                  <div class="limits-fields">
                    {Field("maxConcurrentRequests", "Agent concurrent requests", agentPolicy?.MaxConcurrentRequests, $"Inherited: {effective.Agent.MaxConcurrentRequests}", 1, 64)}
                    {Field("maxPendingRequests", "Agent pending requests", agentPolicy?.MaxPendingRequests, $"Inherited: {effective.Agent.MaxPendingRequests}", 1, 4096)}
                    {Field("requestsPerMinute", "Agent requests / minute", agentPolicy?.RequestsPerMinute, $"Inherited: {effective.Agent.RequestsPerMinute}", 1, 10000)}
                    {Field("maxShellSessions", "Agent shell sessions", agentPolicy?.MaxShellSessions, $"Inherited: {effective.Agent.MaxShellSessions}", 1, 64)}
                    {Field("maxConcurrentRequestsPerClient", "Per-client concurrent requests", agentPolicy?.MaxConcurrentRequestsPerClient, $"Inherited: {effective.ClientDefaults.MaxConcurrentRequests}", 1, 64)}
                    {Field("maxPendingRequestsPerClient", "Per-client pending requests", agentPolicy?.MaxPendingRequestsPerClient, $"Inherited: {effective.ClientDefaults.MaxPendingRequests}", 1, 4096)}
                    {Field("requestsPerMinutePerClient", "Per-client requests / minute", agentPolicy?.RequestsPerMinutePerClient, $"Inherited: {effective.ClientDefaults.RequestsPerMinute}", 1, 10000)}
                    {Field("maxShellSessionsPerClient", "Per-client shell sessions", agentPolicy?.MaxShellSessionsPerClient, $"Inherited: {effective.ClientDefaults.MaxShellSessions}", 1, 64)}
                  </div>
                  <h3>Interactive resource overrides</h3>
                  <p>Blank fields inherit system defaults. Applied to new sessions and ownership leases.</p>
                  <div class="limits-fields">
                    {Field("shellIdleTimeoutSeconds", "Shell idle timeout (seconds)", agentPolicy?.ShellIdleTimeoutSeconds, $"Inherited: {inheritedOperational.ShellIdleTimeoutSeconds}", 1, 86400)}
                    {Field("shellMaxLifetimeSeconds", "Shell maximum lifetime (seconds)", agentPolicy?.ShellMaxLifetimeSeconds, $"Inherited: {inheritedOperational.ShellMaxLifetimeSeconds}", 1, 604800)}
                    {Field("shellMaxOutputChars", "Shell output buffer (characters)", agentPolicy?.ShellMaxOutputChars, $"Inherited: {inheritedOperational.ShellMaxOutputChars}", 4096, 2000000)}
                    {Field("shellMaxInputChars", "Shell input limit (characters)", agentPolicy?.ShellMaxInputChars, $"Inherited: {inheritedOperational.ShellMaxInputChars}", 1, 262144)}
                    {Field("interactiveLeaseIdleSeconds", "Browser / Computer Use lease idle (seconds)", agentPolicy?.InteractiveLeaseIdleSeconds, $"Inherited: {inheritedOperational.InteractiveLeaseIdleSeconds}", 60, 1800)}
                  </div>
                  <h3>Request and Code Mode overrides</h3>
                  <div class="limits-fields">
                    {Field("maxMcpRequestBytes", "MCP request body (bytes)", agentPolicy?.MaxMcpRequestBytes, $"Inherited: {inheritedOperational.MaxMcpRequestBytes}", 65536, 4194304)}
                    {Field("relayRequestTimeoutSeconds", "Relay request timeout (seconds)", agentPolicy?.RelayRequestTimeoutSeconds, $"Inherited: {inheritedOperational.RelayRequestTimeoutSeconds}", 1, 600)}
                    {Field("agentReconnectGraceSeconds", "Agent reconnect grace (seconds)", agentPolicy?.AgentReconnectGraceSeconds, $"Inherited: {inheritedOperational.AgentReconnectGraceSeconds}", 0, 300)}
                    {Field("maxCodeModeExecutions", "Concurrent Code Mode executions", agentPolicy?.MaxCodeModeExecutions, $"Inherited: {inheritedOperational.MaxCodeModeExecutions}", 1, 2)}
                    {Field("maxCodeModeParallelCalls", "Parallel calls per Code Mode batch", agentPolicy?.MaxCodeModeParallelCalls, $"Inherited: {inheritedOperational.MaxCodeModeParallelCalls}", 1, 4)}
                    {Field("codeModeTimeoutSeconds", "Code Mode execution timeout (seconds)", agentPolicy?.CodeModeTimeoutSeconds, $"Inherited: {inheritedOperational.CodeModeTimeoutSeconds}", 1, 90)}
                  </div>
                  <div class="limits-form-footer"><span>Current effective Agent concurrency: {effective.Agent.MaxConcurrentRequests}; pending: {effective.Agent.MaxPendingRequests}.</span><button class="button button-primary" type="submit">Save Agent overrides</button></div>
                </form>
              </section>
              """;

        var clientOptions = knownClients.Count == 0
            ? "<option value=\"\">No client activity recorded yet</option>"
            : string.Join("", knownClients.Select(x =>
                $"<option value=\"{PortalUi.H(x.ClientKey)}\"{(selectedClient?.ClientKey == x.ClientKey ? " selected" : "")}>{PortalUi.H(x.ClientName)} · {PortalUi.H(x.ClientKey[..Math.Min(12, x.ClientKey.Length)])}</option>"));

        var clientSection = selectedAgent is null ? string.Empty : $"""
            <section class="portal-section limits-section">
              <div class="portal-section-header"><div><h2>OAuth client overrides</h2><p>Fairness limits for one authenticated OAuth grant. Identity is derived by Relay, not supplied by the client.</p></div></div>
              <form method="get" action="/admin/limits" class="limits-agent-picker">
                <input type="hidden" name="agentId" value="{PortalUi.H(selectedAgent.PublicId)}">
                <label for="limits-client">Connected client</label><select id="limits-client" name="clientKey" onchange="this.form.submit()">{clientOptions}</select>
                <noscript><button class="button button-secondary button-compact" type="submit">Load client</button></noscript>
              </form>
              {(selectedClient is null
                  ? PortalUi.EmptyState("No connected clients found", "Client identities appear after an authenticated MCP request is recorded in runtime activity.")
                  : $"""
                    <form method="post" action="/admin/limits/client" class="limits-form">
                      <input type="hidden" name="agentId" value="{PortalUi.H(selectedAgent.PublicId)}">
                      <input type="hidden" name="clientKey" value="{PortalUi.H(selectedClient.ClientKey)}">
                      <div class="limits-client-identity"><strong>{PortalUi.H(selectedClient.ClientName)}</strong><span>{PortalUi.H(selectedClient.ClientKey)}</span></div>
                      <div class="limits-fields">
                        {Field("maxConcurrentRequests", "Concurrent requests", clientPolicy?.MaxConcurrentRequests, $"Inherited: {effective.ClientDefaults.MaxConcurrentRequests}", 1, 64)}
                        {Field("maxPendingRequests", "Pending requests", clientPolicy?.MaxPendingRequests, $"Inherited: {effective.ClientDefaults.MaxPendingRequests}", 1, 4096)}
                        {Field("requestsPerMinute", "Requests / minute", clientPolicy?.RequestsPerMinute, $"Inherited: {effective.ClientDefaults.RequestsPerMinute}", 1, 10000)}
                        {Field("maxShellSessions", "Shell sessions", clientPolicy?.MaxShellSessions, $"Inherited: {effective.ClientDefaults.MaxShellSessions}", 1, 64)}
                      </div>
                      <div class="limits-form-footer"><span>Blank fields inherit the Agent's per-client defaults.</span><button class="button button-primary" type="submit">Save client overrides</button></div>
                    </form>
                    """)}
            </section>
            """;

        return $"""
            {PortalUi.PageHeading("Administration", "Runtime capacity & limits", "Configure system defaults, Agent overrides, and per-client fairness limits. Settings are validated and persisted centrally.", """<a class="button button-ghost" href="/admin">Back to administration</a>""")}
            {noticeMarkup}
            {errorMarkup}
            {applicationStatus}
            {systemForm}
            {agentSection}
            {clientSection}
            <section class="portal-section limits-notes">
              <h2>Application behavior</h2>
              <ul>
                <li>Precedence: OAuth client override → Agent override → system default.</li>
                <li>Concurrency reductions stop new admissions until active work drains; running requests are not cancelled.</li>
                <li>Rate-limit changes use current fixed-window counters; changing a limit does not reset the window.</li>
                <li>Browser and Computer Use remain an exclusive shared resource with concurrency fixed at one until isolated browser contexts exist.</li>
                <li>Agent and Relay poll the control plane for changes. Disconnected Agents receive current values after reconnect.</li>
              </ul>
            </section>
            """;
    }

    private static string Field(string name, string label, int? value, string hint, int min, int max)
    {
        var valueText = value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        return $"""
            <label class="limits-field" for="limit-{name}">
              <span>{PortalUi.H(label)}</span>
              <input id="limit-{name}" name="{PortalUi.H(name)}" type="number" min="{min}" max="{max}" step="1" value="{PortalUi.H(valueText)}" placeholder="{PortalUi.H(hint)}">
              <small>{min}–{max}</small>
            </label>
            """;
    }

    private static void ReadAgentValues(IFormCollection form, AgentRuntimeLimitPolicy policy)
    {
        policy.MaxConcurrentRequests = ReadOptionalInt(form, "maxConcurrentRequests");
        policy.MaxPendingRequests = ReadOptionalInt(form, "maxPendingRequests");
        policy.RequestsPerMinute = ReadOptionalInt(form, "requestsPerMinute");
        policy.MaxShellSessions = ReadOptionalInt(form, "maxShellSessions");
        policy.ShellIdleTimeoutSeconds = ReadOptionalInt(form, "shellIdleTimeoutSeconds");
        policy.ShellMaxLifetimeSeconds = ReadOptionalInt(form, "shellMaxLifetimeSeconds");
        policy.ShellMaxOutputChars = ReadOptionalInt(form, "shellMaxOutputChars");
        policy.ShellMaxInputChars = ReadOptionalInt(form, "shellMaxInputChars");
        policy.InteractiveLeaseIdleSeconds = ReadOptionalInt(form, "interactiveLeaseIdleSeconds");
        policy.MaxMcpRequestBytes = ReadOptionalInt(form, "maxMcpRequestBytes");
        policy.RelayRequestTimeoutSeconds = ReadOptionalInt(form, "relayRequestTimeoutSeconds");
        policy.AgentReconnectGraceSeconds = ReadOptionalInt(form, "agentReconnectGraceSeconds");
        policy.MaxCodeModeExecutions = ReadOptionalInt(form, "maxCodeModeExecutions");
        policy.MaxCodeModeParallelCalls = ReadOptionalInt(form, "maxCodeModeParallelCalls");
        policy.CodeModeTimeoutSeconds = ReadOptionalInt(form, "codeModeTimeoutSeconds");
    }

    private static void ReadClientDefaults(IFormCollection form, AgentRuntimeLimitPolicy policy)
    {
        policy.MaxConcurrentRequestsPerClient = ReadOptionalInt(form, "maxConcurrentRequestsPerClient");
        policy.MaxPendingRequestsPerClient = ReadOptionalInt(form, "maxPendingRequestsPerClient");
        policy.RequestsPerMinutePerClient = ReadOptionalInt(form, "requestsPerMinutePerClient");
        policy.MaxShellSessionsPerClient = ReadOptionalInt(form, "maxShellSessionsPerClient");
    }

    private static int? ReadOptionalInt(IFormCollection form, string key)
    {
        var raw = form[key].ToString().Trim();
        if (raw.Length == 0) return null;
        return int.TryParse(raw, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : int.MinValue;
    }

    private static IReadOnlyList<string> ValidateOptionalPolicy(AgentRuntimeLimitPolicy policy)
    {
        var errors = RuntimeLimitPolicyValidation.Validate(policy.MaxConcurrentRequests, policy.MaxPendingRequests,
            policy.RequestsPerMinute, policy.MaxShellSessions, required: false).ToList();
        errors.AddRange(RuntimeLimitPolicyValidation.Validate(policy.MaxConcurrentRequestsPerClient,
            policy.MaxPendingRequestsPerClient, policy.RequestsPerMinutePerClient,
            policy.MaxShellSessionsPerClient, required: false));
        errors.AddRange(RuntimeLimitPolicyValidation.ValidateOperational(policy));
        return errors;
    }

    private static async Task<List<KnownClient>> GetKnownClientsAsync(ControlPlaneDbContext db, Guid agentDeviceId, CancellationToken ct)
    {
        var persisted = await db.AgentRuntimeClients.AsNoTracking()
            .Where(x => x.AgentDeviceId == agentDeviceId)
            .ToListAsync(ct);
        var recentEvents = await db.AuditEvents.AsNoTracking()
            .Where(x => x.AgentDeviceId == agentDeviceId && x.EventType.StartsWith("runtime."))
            .OrderByDescending(x => x.Id).Take(500).ToListAsync(ct);

        var eventClients = recentEvents.Select(AgentActivityEndpoints.ToEntry)
            .OfType<AgentActivityEntry>()
            .Where(x => !string.IsNullOrWhiteSpace(x.ClientKey) && !string.IsNullOrWhiteSpace(x.ClientName))
            .Select(x => new KnownClient(x.ClientKey!, x.ClientName!, x.CreatedAt));

        return persisted.Select(x => new KnownClient(x.ClientKey, x.ClientName, x.LastSeenAt))
            .Concat(eventClients)
            .GroupBy(x => x.ClientKey, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(x => x.LastSeenAt).First())
            .OrderBy(x => x.ClientName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
    private static string DescribeApplication(AuditEvent? acknowledgement, long desiredVersion)
    {
        if (acknowledgement is null || !long.TryParse(acknowledgement.Detail, out var applied))
            return "Not acknowledged";
        var state = applied == desiredVersion ? "Acknowledged" : "Pending newer version";
        return $"{state}: version {applied}, {acknowledgement.CreatedAt:u}";
    }

    private static string DescribePolicy(AgentRuntimeLimitPolicy policy)
        => JsonSerializer.Serialize(new
        {
            policy.MaxConcurrentRequests,
            policy.MaxPendingRequests,
            policy.RequestsPerMinute,
            policy.MaxShellSessions,
            policy.MaxConcurrentRequestsPerClient,
            policy.MaxPendingRequestsPerClient,
            policy.RequestsPerMinutePerClient,
            policy.MaxShellSessionsPerClient,
            policy.ShellIdleTimeoutSeconds,
            policy.ShellMaxLifetimeSeconds,
            policy.ShellMaxOutputChars,
            policy.ShellMaxInputChars,
            policy.InteractiveLeaseIdleSeconds,
            policy.MaxMcpRequestBytes,
            policy.RelayRequestTimeoutSeconds,
            policy.AgentReconnectGraceSeconds,
            policy.MaxCodeModeExecutions,
            policy.MaxCodeModeParallelCalls,
            policy.CodeModeTimeoutSeconds
        });
    private static async Task SaveAuditAsync(ControlPlaneDbContext db, ClaimsPrincipal principal,
        string scope, string? agentPublicId, string? clientKey, string previous, string next, CancellationToken ct)
    {
        db.AuditEvents.Add(new AuditEvent
        {
            UserId = CurrentUserId(principal),
            EventType = PolicyAuditEvent,
            Detail = $"scope={scope}; agent={agentPublicId ?? "all"}; client={clientKey ?? "all"}; previous={previous}; new={next}; application=pending",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(ct);
    }

    private static Guid? CurrentUserId(ClaimsPrincipal principal)
        => Guid.TryParse(principal.FindFirstValue(OpenIddictConstants.Claims.Subject)
            ?? principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    private static string AgentScopeKey(Guid id) => $"agent:{id:N}";
    private static string ClientScopeKey(Guid id, string key) => $"client:{id:N}:{key}";
    private sealed record KnownClient(string ClientKey, string ClientName, DateTimeOffset LastSeenAt);
}
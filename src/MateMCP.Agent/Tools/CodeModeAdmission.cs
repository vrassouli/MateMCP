using MateMCP.Agent.Configuration;
using MateMCP.Agent.Relay;

namespace MateMCP.Agent.Tools;

/// <summary>One Agent-wide execution gate for both in-process and isolated Code Mode.</summary>
public sealed class CodeModeAdmission : IDisposable
{
    private readonly AgentRuntimeLimitsProvider _provider;
    private readonly DynamicConcurrencyGate _gate;

    public CodeModeAdmission(AgentRuntimeLimitsProvider provider)
    {
        _provider = provider;
        _gate = new DynamicConcurrencyGate(provider.Current.Operational?.MaxCodeModeExecutions ?? CodeModeScriptRuntime.MaxConcurrentExecutions);
        _provider.Changed += OnChanged;
    }

    public Task<IDisposable> AcquireAsync(CancellationToken ct) => _gate.AcquireAsync(ct);

    private void OnChanged(AgentRuntimeLimitsSnapshot snapshot) =>
        _gate.UpdateLimit(snapshot.Operational?.MaxCodeModeExecutions ?? CodeModeScriptRuntime.MaxConcurrentExecutions);

    public void Dispose()
    {
        _provider.Changed -= OnChanged;
        _gate.Dispose();
    }
}
using System.Collections.Concurrent;
using MateMCP.Agent.Configuration;
using MateMCP.Agent.Relay;

namespace MateMCP.Agent.Security;

public sealed class AgentRequestConcurrencyLimiter : IDisposable
{
    private readonly AgentRuntimeLimitsProvider _limits;
    private readonly DynamicConcurrencyGate _agentGate;
    private readonly ConcurrentDictionary<string, DynamicConcurrencyGate> _clientGates = new(StringComparer.Ordinal);
    private bool _disposed;

    public AgentRequestConcurrencyLimiter(AgentRuntimeLimitsProvider limits)
    {
        _limits = limits;
        _agentGate = new DynamicConcurrencyGate(limits.Current.Agent.MaxConcurrentRequests);
        _limits.Changed += OnLimitsChanged;
    }

    public async Task<IDisposable> AcquireAsync(string clientKey, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var clientGate = _clientGates.GetOrAdd(
            clientKey,
            key => new DynamicConcurrencyGate(_limits.ForClient(key).MaxConcurrentRequests));
        clientGate.UpdateLimit(_limits.ForClient(clientKey).MaxConcurrentRequests);

        var clientLease = await clientGate.AcquireAsync(ct);
        try
        {
            _agentGate.UpdateLimit(_limits.Current.Agent.MaxConcurrentRequests);
            var agentLease = await _agentGate.AcquireAsync(ct);
            return new CompositeLease(clientLease, agentLease);
        }
        catch
        {
            clientLease.Dispose();
            throw;
        }
    }

    private void OnLimitsChanged(AgentRuntimeLimitsSnapshot snapshot)
    {
        _agentGate.UpdateLimit(snapshot.Agent.MaxConcurrentRequests);
        foreach (var pair in _clientGates)
            pair.Value.UpdateLimit(_limits.ForClient(pair.Key).MaxConcurrentRequests);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _limits.Changed -= OnLimitsChanged;
        _agentGate.Dispose();
        foreach (var gate in _clientGates.Values) gate.Dispose();
    }

    private sealed class CompositeLease(IDisposable clientLease, IDisposable agentLease) : IDisposable
    {
        private IDisposable? _clientLease = clientLease;
        private IDisposable? _agentLease = agentLease;

        public void Dispose()
        {
            Interlocked.Exchange(ref _agentLease, null)?.Dispose();
            Interlocked.Exchange(ref _clientLease, null)?.Dispose();
        }
    }
}
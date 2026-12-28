using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using MateMCP.Agent.Configuration;

namespace MateMCP.Agent.Relay;

internal sealed class RelayRequestScheduler : IAsyncDisposable
{
    private readonly Func<RelayRequest, CancellationToken, Task<RelayResponse>> _forward;
    private readonly Func<RelayResponse, CancellationToken, Task> _send;
    private readonly Action<Exception>? _onTransportFailure;
    private readonly DynamicConcurrencyGate _concurrency;
    private readonly ConcurrentDictionary<string, DynamicConcurrencyGate> _clientConcurrency = new(StringComparer.Ordinal);
    private readonly AgentRuntimeLimitsProvider? _runtimeLimits;
    private readonly int _fallbackClientLimit;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _lifetime;
    private readonly object _gate = new();
    private readonly Dictionary<string, Task> _inFlight = new(StringComparer.Ordinal);

    public RelayRequestScheduler(
        int maxConcurrency,
        Func<RelayRequest, CancellationToken, Task<RelayResponse>> forward,
        Func<RelayResponse, CancellationToken, Task> send,
        CancellationToken connectionToken,
        Action<Exception>? onTransportFailure = null,
        AgentRuntimeLimitsProvider? runtimeLimits = null)
    {
        if (maxConcurrency <= 0) throw new ArgumentOutOfRangeException(nameof(maxConcurrency));
        _forward = forward;
        _send = send;
        _onTransportFailure = onTransportFailure;
        _runtimeLimits = runtimeLimits;
        _fallbackClientLimit = maxConcurrency;
        _concurrency = new DynamicConcurrencyGate(runtimeLimits?.Current.Agent.MaxConcurrentRequests ?? maxConcurrency);
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(connectionToken);
        if (_runtimeLimits is not null) _runtimeLimits.Changed += OnLimitsChanged;
    }

    public int InFlightCount { get { lock (_gate) return _inFlight.Count; } }

    public bool TryQueue(RelayRequest request)
    {
        Task task;
        lock (_gate)
        {
            if (_lifetime.IsCancellationRequested || _inFlight.ContainsKey(request.Id)) return false;
            task = ProcessAsync(request);
            _inFlight.Add(request.Id, task);
        }
        _ = ObserveCompletionAsync(request.Id, task);
        return true;
    }

    public async Task DrainAsync()
    {
        while (true)
        {
            Task[] snapshot;
            lock (_gate) snapshot = _inFlight.Values.ToArray();
            if (snapshot.Length == 0) return;
            try { await Task.WhenAll(snapshot); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        await DrainAsync();
        if (_runtimeLimits is not null) _runtimeLimits.Changed -= OnLimitsChanged;
        _concurrency.Dispose();
        foreach (var gate in _clientConcurrency.Values) gate.Dispose();
        _lifetime.Dispose();
        _sendLock.Dispose();
    }

    private async Task ProcessAsync(RelayRequest request)
    {
        IDisposable? clientLease = null;
        IDisposable? agentLease = null;
        try
        {
            var clientKey = string.IsNullOrWhiteSpace(request.ClientKey) ? "local" : request.ClientKey;
            var clientGate = _clientConcurrency.GetOrAdd(
                clientKey,
                key => new DynamicConcurrencyGate(_runtimeLimits?.ForClient(key).MaxConcurrentRequests ?? _fallbackClientLimit));
            if (_runtimeLimits is not null)
                clientGate.UpdateLimit(_runtimeLimits.ForClient(clientKey).MaxConcurrentRequests);

            clientLease = await clientGate.AcquireAsync(_lifetime.Token);
            agentLease = await _concurrency.AcquireAsync(_lifetime.Token);

            RelayResponse response;
            try { response = await _forward(request, _lifetime.Token); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
            catch (Exception ex) { response = new RelayResponse(request.Id, 502, new(), null, ex.Message); }

            await _sendLock.WaitAsync(_lifetime.Token);
            try { await _send(response, _lifetime.Token); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _onTransportFailure?.Invoke(ex);
                _lifetime.Cancel();
            }
            finally { _sendLock.Release(); }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally
        {
            agentLease?.Dispose();
            clientLease?.Dispose();
        }
    }

    private void OnLimitsChanged(AgentRuntimeLimitsSnapshot snapshot)
    {
        _concurrency.UpdateLimit(snapshot.Agent.MaxConcurrentRequests);
        foreach (var pair in _clientConcurrency)
            pair.Value.UpdateLimit(_runtimeLimits!.ForClient(pair.Key).MaxConcurrentRequests);
    }

    private async Task ObserveCompletionAsync(string requestId, Task task)
    {
        try { await task; }
        finally
        {
            lock (_gate)
            {
                if (_inFlight.TryGetValue(requestId, out var current) && ReferenceEquals(current, task))
                    _inFlight.Remove(requestId);
            }
        }
    }
}

internal sealed record RelayRequest(
    string Id,
    string Method,
    string Path,
    Dictionary<string, string[]> Headers,
    string? BodyBase64,
    string? OperationId = null,
    string? ClientKey = null,
    string? ClientName = null)
{
    public string SessionId { get; init; } = ResolveSessionId(Headers);
    public bool HasVerifiedGrant { get; init; }

    private static string ResolveSessionId(Dictionary<string, string[]> headers)
    {
        if (headers.TryGetValue("Mcp-Session-Id", out var values))
        {
            var supplied = values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim();
            if (!string.IsNullOrWhiteSpace(supplied))
            {
                if (supplied.Length <= 128 && supplied.All(ch => ch is >= (char)0x21 and <= (char)0x7e))
                    return supplied;
                return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(supplied))).ToLowerInvariant();
            }
        }
        return "legacy";
    }
}

internal sealed record RelayResponse(string Id, int StatusCode, Dictionary<string, string[]> Headers, string? BodyBase64, string? Error);
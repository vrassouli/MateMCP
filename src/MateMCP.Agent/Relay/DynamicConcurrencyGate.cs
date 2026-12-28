namespace MateMCP.Agent.Relay;

internal sealed class DynamicConcurrencyGate : IDisposable
{
    private readonly object _gate = new();
    private readonly LinkedList<Waiter> _waiters = new();
    private int _limit;
    private int _active;
    private bool _disposed;

    public DynamicConcurrencyGate(int limit)
    {
        if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
        _limit = limit;
    }

    public Task<IDisposable> AcquireAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_active < _limit && _waiters.Count == 0)
            {
                _active++;
                return Task.FromResult<IDisposable>(new Lease(this));
            }
            var waiter = new Waiter(this, ct);
            waiter.Node = _waiters.AddLast(waiter);
            waiter.RegisterCancellation();
            return waiter.Task;
        }
    }

    public void UpdateLimit(int limit)
    {
        if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
        lock (_gate) { if (_disposed) return; _limit = limit; Drain_NoLock(); }
    }

    private void Cancel(Waiter waiter)
    {
        lock (_gate) { if (waiter.Node?.List == _waiters) _waiters.Remove(waiter.Node); waiter.TryCancel(); Drain_NoLock(); }
    }

    private void Release()
    {
        lock (_gate) { if (_active > 0) _active--; Drain_NoLock(); }
    }

    private void Drain_NoLock()
    {
        while (!_disposed && _active < _limit && _waiters.First is { } node)
        {
            _waiters.RemoveFirst();
            if (!node.Value.TryGrant()) continue;
            _active++;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            while (_waiters.First is { } node) { _waiters.RemoveFirst(); node.Value.TryDispose(); }
        }
    }

    private sealed class Lease(DynamicConcurrencyGate owner) : IDisposable
    {
        private DynamicConcurrencyGate? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
    }

    private sealed class Waiter
    {
        private readonly DynamicConcurrencyGate _owner;
        private readonly CancellationToken _ct;
        private readonly TaskCompletionSource<IDisposable> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenRegistration _registration;
        private int _state;
        public Waiter(DynamicConcurrencyGate owner, CancellationToken ct) { _owner = owner; _ct = ct; }
        public LinkedListNode<Waiter>? Node { get; set; }
        public Task<IDisposable> Task => _completion.Task;
        public void RegisterCancellation()
        {
            if (_ct.CanBeCanceled) _registration = _ct.Register(static state =>
            {
                var waiter = (Waiter)state!;
                waiter._owner.Cancel(waiter);
            }, this);
            if (_state != 0) _registration.Unregister();
        }
        public bool TryGrant()
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0) return false;
            _registration.Unregister();
            _completion.TrySetResult(new Lease(_owner));
            return true;
        }
        public void TryCancel()
        {
            if (Interlocked.CompareExchange(ref _state, 2, 0) != 0) return;
            _registration.Unregister();
            _completion.TrySetCanceled(_ct);
        }
        public void TryDispose()
        {
            if (Interlocked.CompareExchange(ref _state, 2, 0) != 0) return;
            _registration.Unregister();
            _completion.TrySetException(new ObjectDisposedException(nameof(DynamicConcurrencyGate)));
        }
    }
}
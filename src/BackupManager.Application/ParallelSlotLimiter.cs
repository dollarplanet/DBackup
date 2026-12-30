namespace BackupManager.Application;

/// <summary>
/// Limiter dengan batas yang dapat diubah saat runtime. Menjaga agar jumlah backup
/// yang benar-benar berjalan tidak melebihi batas global.
/// </summary>
public sealed class ParallelSlotLimiter
{
    private readonly object _gate = new();
    private readonly LinkedList<Waiter> _waiters = new();
    private int _limit;
    private int _inUse;

    public ParallelSlotLimiter(int limit)
    {
        _limit = Math.Max(1, limit);
    }

    public int Limit
    {
        get { lock (_gate) { return _limit; } }
    }

    public int InUse
    {
        get { lock (_gate) { return _inUse; } }
    }

    public void SetLimit(int limit)
    {
        limit = Math.Max(1, limit);
        lock (_gate)
        {
            _limit = limit;
            while (_inUse < _limit && _waiters.First is not null)
            {
                var node = _waiters.First;
                _waiters.RemoveFirst();
                var waiter = node.Value;
                if (waiter.Cancelled)
                {
                    continue;
                }

                _inUse++;
                waiter.Completion.TrySetResult(true);
            }
        }
    }

    public async Task AcquireAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Waiter? waiter = null;
        LinkedListNode<Waiter>? node = null;

        lock (_gate)
        {
            if (_waiters.Count == 0 && _inUse < _limit)
            {
                _inUse++;
                return;
            }

            waiter = new Waiter();
            node = _waiters.AddLast(waiter);
        }

        using var registration = ct.Register(() =>
        {
            lock (_gate)
            {
                if (node!.List is not null)
                {
                    _waiters.Remove(node);
                }

                waiter.Cancelled = true;
                waiter.Completion.TrySetCanceled(ct);
            }
        });

        try
        {
            await waiter.Completion.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                if (node!.List is not null)
                {
                    _waiters.Remove(node);
                }
            }

            throw;
        }
    }

    public void Release()
    {
        lock (_gate)
        {
            if (_inUse > 0)
            {
                _inUse--;
            }

            while (_inUse < _limit && _waiters.First is not null)
            {
                var node = _waiters.First;
                _waiters.RemoveFirst();
                var waiter = node.Value;
                if (waiter.Cancelled)
                {
                    continue;
                }

                _inUse++;
                waiter.Completion.TrySetResult(true);
            }
        }
    }

    private sealed class Waiter
    {
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Cancelled { get; set; }
    }
}

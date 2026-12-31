using System.IO.Pipes;
using System.Threading;
using Avalonia.Threading;

namespace BackupManager.App;

internal sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private Action? _onActivate;
    private bool _pendingActivation;

    private SingleInstance(Mutex mutex, string pipeName)
    {
        _mutex = mutex;
        _pipeName = pipeName;
        _ = Task.Run(ListenAsync);
    }

    public static SingleInstance? TryAcquire()
    {
        var suffix = Sanitize(Environment.UserName);
        var mutexName = $"DBackup.SingleInstance.{suffix}";
        var pipeName = $"DBackup.SingleInstance.{suffix}";
        var mutex = new Mutex(initiallyOwned: true, mutexName, out var createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            SignalExisting(pipeName);
            return null;
        }

        return new SingleInstance(mutex, pipeName);
    }

    public void Attach(Action onActivate)
    {
        bool invokeNow;
        lock (_gate)
        {
            _onActivate = onActivate;
            invokeNow = _pendingActivation;
            _pendingActivation = false;
        }

        if (invokeNow)
        {
            onActivate();
        }
    }

    private async Task ListenAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                var buffer = new byte[1];
                var read = await server.ReadAsync(buffer.AsMemory(0, 1), _cts.Token).ConfigureAwait(false);
                if (read > 0)
                {
                    RequestActivation();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                try
                {
                    await Task.Delay(250, _cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private void RequestActivation()
    {
        Action? action;
        lock (_gate)
        {
            action = _onActivate;
            if (action is null)
            {
                _pendingActivation = true;
            }
        }

        if (action is not null)
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    private static void SignalExisting(string pipeName)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                using var client = new NamedPipeClientStream(
                    ".",
                    pipeName,
                    PipeDirection.Out,
                    PipeOptions.CurrentUserOnly);
                client.Connect(200);
                client.WriteByte(1);
                client.Flush();
                return;
            }
            catch (Exception)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static string Sanitize(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "user";
        }

        return string.Create(value.Length, value, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var ch = source[i];
                span[i] = char.IsLetterOrDigit(ch) ? ch : '_';
            }
        });
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
        _mutex.Dispose();
    }
}

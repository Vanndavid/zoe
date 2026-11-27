using System.IO.Pipes;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Ensures only one desktop instance of Zoe runs per user session using a named mutex,
/// and lets a second launch ask the running instance to show its window over a named pipe.
/// </summary>
public sealed class SingleInstanceCoordinator : IAsyncDisposable, IDisposable
{
    public const string DefaultMutexName = @"Local\Zoe.SingleInstance";
    public const string DefaultPipeName = "Zoe.Activation";
    public const string ShowCommand = "show";

    private readonly string _mutexName;
    private readonly string _pipeName;
    private Mutex? _mutex;
    private CancellationTokenSource? _listenCts;
    private Task? _listenTask;
    private bool _disposed;

    public SingleInstanceCoordinator(
        string mutexName = DefaultMutexName,
        string pipeName = DefaultPipeName)
    {
        _mutexName = mutexName;
        _pipeName = pipeName;
    }

    public bool IsPrimary => _mutex is not null;

    /// <summary>
    /// Attempts to claim primary ownership of the single-instance mutex.
    /// Returns false when another instance already owns it.
    /// </summary>
    public bool TryAcquirePrimary()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_mutex is not null)
        {
            return true;
        }

        var mutex = new Mutex(initiallyOwned: true, _mutexName, out var createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            return false;
        }

        _mutex = mutex;
        return true;
    }

    /// <summary>
    /// Listens on the activation named pipe in the background and invokes
    /// <paramref name="onShowRequested"/> whenever a second instance sends <c>show</c>.
    /// </summary>
    public void StartListening(Action onShowRequested, ILogger? logger = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_listenTask is not null)
        {
            return;
        }

        _listenCts = new CancellationTokenSource();
        var token = _listenCts.Token;
        _listenTask = Task.Run(() => ListenLoopAsync(onShowRequested, logger, token), CancellationToken.None);
    }

    /// <summary>
    /// Connects to the primary instance's activation pipe and asks it to show its window.
    /// </summary>
    public bool TrySignalPrimary(TimeSpan? timeout = null)
    {
        var connectTimeoutMs = (int)(timeout ?? TimeSpan.FromSeconds(2)).TotalMilliseconds;

        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                _pipeName,
                PipeDirection.Out,
                PipeOptions.CurrentUserOnly);

            client.Connect(connectTimeoutMs);

            using var writer = new StreamWriter(client, Encoding.UTF8, leaveOpen: true)
            {
                AutoFlush = true
            };
            writer.WriteLine(ShowCommand);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_listenCts is not null)
        {
            await _listenCts.CancelAsync();

            if (_listenTask is not null)
            {
                try
                {
                    await _listenTask.WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch (Exception)
                {
                }
            }

            _listenCts.Dispose();
            _listenCts = null;
            _listenTask = null;
        }

        ReleaseMutexSafe();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_listenCts is not null)
        {
            _listenCts.Cancel();

            if (_listenTask is not null)
            {
                try
                {
                    _listenTask.Wait(TimeSpan.FromSeconds(2));
                }
                catch (Exception)
                {
                }
            }

            _listenCts.Dispose();
            _listenCts = null;
            _listenTask = null;
        }

        ReleaseMutexSafe();
    }

    private async Task ListenLoopAsync(Action onShowRequested, ILogger? logger, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(cancellationToken);

                using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                var message = await reader.ReadLineAsync(cancellationToken);

                if (string.Equals(message?.Trim(), ShowCommand, StringComparison.OrdinalIgnoreCase))
                {
                    onShowRequested();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Activation pipe listener encountered an error; continuing");
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private void ReleaseMutexSafe()
    {
        if (_mutex is null)
        {
            return;
        }

        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Mutex may be disposed from a different thread during shutdown; closing the handle still releases it.
        }
        finally
        {
            _mutex.Dispose();
            _mutex = null;
        }
    }
}

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace FileExplorer.Core.Models;

public sealed class TransferPause
{
    private readonly object _lock = new();
    private readonly Stopwatch _pausedTime = new();
    private CancellationTokenSource _pauseRequested = new();
    private TaskCompletionSource? _resumed;
    private volatile PauseEffect _currentFileEffect;

    public bool IsPaused
    {
        get
        {
            lock (_lock)
            {
                return _resumed != null;
            }
        }
    }

    public TimeSpan PausedTime
    {
        get
        {
            lock (_lock)
            {
                return _pausedTime.Elapsed;
            }
        }
    }

    public CancellationToken PauseRequested
    {
        get
        {
            lock (_lock)
            {
                return _pauseRequested.Token;
            }
        }
    }

    public PauseEffect CurrentFileEffect
    {
        get => _currentFileEffect;
        set => _currentFileEffect = value;
    }

    public bool FinishesCurrentFile
    {
        get
        {
            lock (_lock)
            {
                return _resumed != null && !_pauseRequested.IsCancellationRequested;
            }
        }
    }

    public void Pause(bool finishCurrentFile = false)
    {
        CancellationTokenSource pauseRequested;
        lock (_lock)
        {
            if (_resumed != null)
            {
                return;
            }

            _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _pausedTime.Start();
            pauseRequested = _pauseRequested;
        }

        if (!finishCurrentFile)
        {
            pauseRequested.Cancel();
        }
    }

    public void Resume()
    {
        TaskCompletionSource? resumed;
        lock (_lock)
        {
            resumed = _resumed;
            if (resumed == null)
            {
                return;
            }

            _resumed = null;
            _pausedTime.Stop();
            if (_pauseRequested.IsCancellationRequested)
            {
                _pauseRequested = new();
            }
        }

        resumed.TrySetResult();
    }

    public async Task WaitAsync(CancellationToken token)
    {
        while (true)
        {
            Task? resumed;
            lock (_lock)
            {
                resumed = _resumed?.Task;
            }

            if (resumed == null)
            {
                return;
            }

            await resumed.WaitAsync(token).ConfigureAwait(false);
        }
    }

    public void Wait(CancellationToken token)
    {
        WaitAsync(token).GetAwaiter().GetResult();
    }
}

using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGramFS.Services
{
    /// <summary>
    /// Лёгкий асинхронный шлюз паузы для фоновых воркеров без холостого опроса (busy-wait).
    /// При отсутствии паузы возвращает Task.CompletedTask без аллокаций.
    /// </summary>
    public sealed class AsyncPauseGate
    {
        private readonly object _lock = new();
        private volatile bool _isPaused;
        private TaskCompletionSource<bool>? _resumeTcs;

        public bool IsPaused => _isPaused;

        public void Pause()
        {
            lock (_lock)
            {
                if (_isPaused) return;
                _isPaused = true;
                _resumeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void Resume()
        {
            TaskCompletionSource<bool>? toComplete = null;
            lock (_lock)
            {
                if (!_isPaused) return;
                _isPaused = false;
                toComplete = _resumeTcs;
                _resumeTcs = null;
            }
            toComplete?.TrySetResult(true);
        }

        public void SetPaused(bool paused)
        {
            if (paused) Pause();
            else Resume();
        }

        public Task WaitIfPausedAsync(CancellationToken cancellationToken = default)
        {
            if (!_isPaused)
            {
                return Task.CompletedTask;
            }

            Task? waitTask;
            lock (_lock)
            {
                if (!_isPaused || _resumeTcs == null)
                {
                    return Task.CompletedTask;
                }
                waitTask = _resumeTcs.Task;
            }

            return cancellationToken.CanBeCanceled
                ? waitTask.WaitAsync(cancellationToken)
                : waitTask;
        }
    }
}

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace XboxDiscordPresence.Services
{
    /// <summary>
    /// Coordinates a single active polling loop with monotonic state generations, serialized poll execution,
    /// atomic rapid-refresh coalescing, Stop/Start overlap prevention, per-iteration exception recovery,
    /// and reference-counted shutdown draining that never disposes synchronization primitives while in use.
    /// </summary>
    public sealed class MonitoringLoopController : IDisposable
    {
        private readonly Func<bool, long, CancellationToken, Task> _pollCallback;
        private readonly Func<TimeSpan> _delayProvider;
        private readonly SemaphoreSlim _pollLock = new(1, 1);
        private readonly object _lifecycleLock = new();
        private readonly CancellationTokenSource _shutdownCts = new();
        private readonly TaskCompletionSource _allOperationsDrainedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private CancellationTokenSource? _activeLoopCts;
        private Task _activeLoopTask = Task.CompletedTask;
        private Task _activePollTask = Task.CompletedTask;
        private long _generation;
        private long _explicitInvalidationGeneration;
        private int _activeOperations;
        private bool _isMonitoring;
        private bool _pollRunning;
        private bool _pendingPoll;
        private bool _pendingForceResend;
        private bool _disposed;
        private bool _primitivesDisposed;

        // Deterministic test hook invoked between clearing _pollRunning under _lifecycleLock and releasing _pollLock
        internal Action? BeforePollLockReleaseForTest { get; set; }

        public event Action<Exception>? LoopErrorOccurred;

        public bool IsMonitoring
        {
            get { lock (_lifecycleLock) return _isMonitoring && !_disposed; }
        }

        public long CurrentGeneration => Interlocked.Read(ref _generation);

        public CancellationToken ShutdownToken
        {
            get { lock (_lifecycleLock) return _disposed ? new CancellationToken(canceled: true) : _shutdownCts.Token; }
        }

        public MonitoringLoopController(
            Func<bool, long, CancellationToken, Task> pollCallback,
            Func<TimeSpan> delayProvider)
        {
            _pollCallback = pollCallback;
            _delayProvider = delayProvider;
        }

        /// <summary>
        /// Explicitly invalidates both in-flight background polls and any queued serialized presence actions
        /// (e.g., on Sign Out, Clear Presence, or Account Switch).
        /// </summary>
        public long BumpGeneration()
        {
            Interlocked.Increment(ref _explicitInvalidationGeneration);
            return Interlocked.Increment(ref _generation);
        }

        public bool IsGenerationCurrent(long expectedGeneration, CancellationToken cancellationToken) =>
            !_disposed && !cancellationToken.IsCancellationRequested && Interlocked.Read(ref _generation) == expectedGeneration;

        /// <summary>
        /// Starts a single monitoring loop. If already running, returns false without spawning a competing loop.
        /// If a previous loop is still unwinding after a rapid Stop -> Start, the new loop waits for the prior
        /// loop/poll cleanly instead of dropping its initial poll.
        /// </summary>
        public bool Start(bool forceFirstPollResend = false)
        {
            Task previousLoop;
            CancellationTokenSource loopCts;
            TaskCompletionSource loopDoneTcs;

            lock (_lifecycleLock)
            {
                if (_disposed || _isMonitoring)
                    return false;

                Interlocked.Increment(ref _generation);
                _isMonitoring = true;
                _pendingPoll = false;
                _pendingForceResend = false;

                previousLoop = _activeLoopTask;
                loopCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
                loopDoneTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _activeLoopCts = loopCts;
                _activeOperations++;
                _activeLoopTask = loopDoneTcs.Task;
            }

            // Launch loop strictly OUTSIDE _lifecycleLock so synchronous callbacks/continuations never hold _lifecycleLock
            _ = RunLoopAsync(previousLoop, loopCts, forceFirstPollResend, loopDoneTcs);
            return true;
        }

        /// <summary>
        /// Stops the active monitoring loop, bumps the generation counter so any in-flight poll immediately
        /// aborts UI/Discord updates, and clears any queued refresh requests.
        /// </summary>
        public bool Stop()
        {
            lock (_lifecycleLock)
            {
                Interlocked.Increment(ref _generation);
                bool wasMonitoring = _isMonitoring;
                _isMonitoring = false;
                _pendingPoll = false;
                _pendingForceResend = false;
                var ctsToCancel = _activeLoopCts;
                _activeLoopCts = null;

                if (ctsToCancel != null)
                {
                    try { ctsToCancel.Cancel(); } catch (ObjectDisposedException) { }
                }

                return wasMonitoring;
            }
        }

        /// <summary>
        /// Atomically claims the active-poll slot if idle, or coalesces rapid burst requests into a single
        /// follow-up poll drained before the active poll releases its claim. Never silently drops a request
        /// across the lock-release boundary and never throws ObjectDisposedException on shutdown.
        /// </summary>
        public Task RequestImmediatePollAsync(bool forceDiscordResend)
        {
            CancellationToken token;
            TaskCompletionSource pollDoneTcs;

            lock (_lifecycleLock)
            {
                if (_disposed)
                    return Task.CompletedTask;

                if (_pollRunning)
                {
                    _pendingPoll = true;
                    if (forceDiscordResend)
                        _pendingForceResend = true;
                    return Task.CompletedTask;
                }

                _pollRunning = true;
                _activeOperations++;
                token = _activeLoopCts != null ? _activeLoopCts.Token : _shutdownCts.Token;
                pollDoneTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _activePollTask = pollDoneTcs.Task;
            }

            // Invoke strictly OUTSIDE _lifecycleLock so synchronous poll execution never holds _lifecycleLock
            return RunClaimedPollAsync(forceDiscordResend, pollDoneTcs, token);
        }

        /// <summary>
        /// Serializes an explicit ad-hoc user action (e.g., stats toggle, button edit, manual preview) against _pollLock.
        /// Generation changes from Start/Stop while waiting in the queue do NOT discard the user's explicit action;
        /// explicit invalidations via BumpGeneration() (Sign Out / Clear Presence) and shutdown still cancel it safely.
        /// </summary>
        public async Task RunSerializedAsync(Func<long, CancellationToken, Task> action)
        {
            CancellationToken token;
            long startInvalidation;

            lock (_lifecycleLock)
            {
                if (_disposed)
                    return;

                _activeOperations++;
                token = _shutdownCts.Token;
                startInvalidation = Interlocked.Read(ref _explicitInvalidationGeneration);
            }

            bool acquired = false;
            try
            {
                try
                {
                    await _pollLock.WaitAsync(token).ConfigureAwait(false);
                    acquired = true;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                if (_disposed || token.IsCancellationRequested ||
                    Interlocked.Read(ref _explicitInvalidationGeneration) != startInvalidation)
                {
                    return;
                }

                long expectedGeneration = Interlocked.Read(ref _generation);
                await action(expectedGeneration, token).ConfigureAwait(false);
            }
            finally
            {
                if (acquired)
                    SafeRelease(_pollLock);
                ReleaseOperation();
            }
        }

        private async Task RunLoopAsync(Task previousLoop, CancellationTokenSource cts, bool forceFirstPollResend, TaskCompletionSource loopDoneTcs)
        {
            var token = cts.Token;
            bool forceNext = forceFirstPollResend;

            Exception? fatalLoopError = null;
            try
            {
                // Ensure any previous canceled loop finishes exiting before this new loop begins (zero competing loops)
                if (!previousLoop.IsCompleted)
                {
                    try { await previousLoop.ConfigureAwait(false); } catch { }
                }

                while (!token.IsCancellationRequested)
                {
                    bool forceResend = forceNext;
                    forceNext = false;

                    try
                    {
                        await RunLoopIterationPollAsync(forceResend, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        // Recoverable per-iteration callback error — log and keep the monitoring loop alive
                        Debug.WriteLine($"[MonitoringLoopController] Per-iteration poll error (loop continuing): {ex}");
                        try { LoopErrorOccurred?.Invoke(ex); } catch { }
                    }

                    if (token.IsCancellationRequested)
                        break;

                    TimeSpan delay = _delayProvider();
                    if (delay < TimeSpan.FromMilliseconds(10))
                        delay = TimeSpan.FromMilliseconds(10);

                    try
                    {
                        await Task.Delay(delay, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Expected on Stop / Shutdown
            }
            catch (Exception ex)
            {
                fatalLoopError = ex;
                Debug.WriteLine($"[MonitoringLoopController] Unexpected loop termination: {ex}");
            }
            finally
            {
                lock (_lifecycleLock)
                {
                    if (ReferenceEquals(_activeLoopCts, cts))
                    {
                        _activeLoopCts = null;
                        _isMonitoring = false;
                    }
                }

                try { cts.Dispose(); } catch (ObjectDisposedException) { }
                loopDoneTcs.TrySetResult();
                ReleaseOperation();

                // Notify listeners AFTER _isMonitoring has been reset so UI/callers observe accurate state immediately
                if (fatalLoopError != null)
                {
                    try { LoopErrorOccurred?.Invoke(fatalLoopError); } catch { }
                }
            }
        }

        private async Task RunLoopIterationPollAsync(bool forceResend, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                Task? waitPoll = null;
                TaskCompletionSource? claimedPollTcs = null;

                lock (_lifecycleLock)
                {
                    if (_disposed || token.IsCancellationRequested)
                        return;

                    if (_pollRunning)
                    {
                        // Another immediate or unwinding poll currently holds the active-poll claim.
                        // Wait for it to finish cleanly so a Stop -> Start or forced first poll is never dropped.
                        waitPoll = _activePollTask;
                    }
                    else
                    {
                        _pollRunning = true;
                        _activeOperations++;
                        claimedPollTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        _activePollTask = claimedPollTcs.Task;
                    }
                }

                if (claimedPollTcs != null)
                {
                    await RunClaimedPollAsync(forceResend, claimedPollTcs, token).ConfigureAwait(false);
                    return;
                }

                if (waitPoll != null && !waitPoll.IsCompleted)
                {
                    try
                    {
                        await waitPoll.WaitAsync(token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        return;
                    }
                    catch
                    {
                        // Prior poll threw; loop around to re-check state and claim fresh poll
                    }
                }
            }
        }

        /// <summary>
        /// Executes a poll whose caller already atomically claimed _pollRunning = true and incremented _activeOperations.
        /// Guarantees _pollRunning is cleared under _lifecycleLock only when _pendingPoll is false, BEFORE releasing
        /// _pollLock, so any concurrent RequestImmediatePollAsync sees _pollRunning == false and queues on _pollLock.
        /// </summary>
        private async Task RunClaimedPollAsync(bool initialForceResend, TaskCompletionSource pollDoneTcs, CancellationToken token)
        {
            bool acquired = false;
            bool releasedRunningClaim = false;

            try
            {
                try
                {
                    await _pollLock.WaitAsync(token).ConfigureAwait(false);
                    acquired = true;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                bool forceResend = initialForceResend;
                while (!_disposed && !token.IsCancellationRequested)
                {
                    long expectedGeneration = Interlocked.Read(ref _generation);
                    await _pollCallback(forceResend, expectedGeneration, token).ConfigureAwait(false);

                    // Drain coalesced pending immediate refreshes atomically before clearing _pollRunning
                    lock (_lifecycleLock)
                    {
                        if (_pendingPoll && !_disposed && !token.IsCancellationRequested)
                        {
                            _pendingPoll = false;
                            forceResend = _pendingForceResend;
                            _pendingForceResend = false;
                            continue;
                        }

                        _pendingPoll = false;
                        _pendingForceResend = false;
                        _pollRunning = false;
                        releasedRunningClaim = true;
                        break;
                    }
                }

                BeforePollLockReleaseForTest?.Invoke();
            }
            finally
            {
                if (!releasedRunningClaim)
                {
                    lock (_lifecycleLock)
                    {
                        _pollRunning = false;
                        _pendingPoll = false;
                        _pendingForceResend = false;
                    }
                }

                if (acquired)
                    SafeRelease(_pollLock);

                pollDoneTcs.TrySetResult();
                ReleaseOperation();
            }
        }

        /// <summary>
        /// Cancels active monitoring and waits up to <paramref name="timeout"/> for in-flight operations to drain.
        /// Safe to call repeatedly; never disposes synchronization primitives while operations remain active
        /// (disposal completes automatically the instant the final in-flight operation unwinds).
        /// </summary>
        public async Task ShutdownAsync(TimeSpan timeout)
        {
            Task drainTask = BeginShutdown();
            if (drainTask.IsCompleted)
                return;

            try
            {
                using var delayCts = new CancellationTokenSource();
                Task delayTask = Task.Delay(timeout, delayCts.Token);
                Task completed = await Task.WhenAny(drainTask, delayTask).ConfigureAwait(false);
                if (ReferenceEquals(completed, drainTask))
                {
                    delayCts.Cancel();
                }
            }
            catch
            {
                // Best-effort bounded wait on shutdown
            }
        }

        public void Dispose()
        {
            _ = BeginShutdown();
        }

        private Task BeginShutdown()
        {
            bool disposeNow;
            Task drainTask;

            lock (_lifecycleLock)
            {
                if (!_disposed)
                {
                    _disposed = true;
                    _isMonitoring = false;
                    _pendingPoll = false;
                    _pendingForceResend = false;
                    Interlocked.Increment(ref _explicitInvalidationGeneration);
                    Interlocked.Increment(ref _generation);

                    try { _activeLoopCts?.Cancel(); } catch (ObjectDisposedException) { }
                    try { _shutdownCts.Cancel(); } catch (ObjectDisposedException) { }
                }

                disposeNow = _activeOperations == 0 && !_primitivesDisposed;
                if (disposeNow)
                {
                    _primitivesDisposed = true;
                    _allOperationsDrainedTcs.TrySetResult();
                }

                drainTask = _allOperationsDrainedTcs.Task;
            }

            if (disposeNow)
            {
                DisposePrimitives();
            }

            return drainTask;
        }

        private void ReleaseOperation()
        {
            bool disposeNow = false;
            lock (_lifecycleLock)
            {
                _activeOperations--;
                if (_disposed && _activeOperations == 0 && !_primitivesDisposed)
                {
                    _primitivesDisposed = true;
                    disposeNow = true;
                    _allOperationsDrainedTcs.TrySetResult();
                }
            }

            if (disposeNow)
            {
                DisposePrimitives();
            }
        }

        private void DisposePrimitives()
        {
            try { _shutdownCts.Dispose(); } catch (ObjectDisposedException) { }
            try { _pollLock.Dispose(); } catch (ObjectDisposedException) { }
        }

        private static void SafeRelease(SemaphoreSlim semaphore)
        {
            try { semaphore.Release(); } catch (ObjectDisposedException) { }
        }
    }
}

using System;
using System.Diagnostics;
using System.Threading;

namespace XboxDiscordPresence.Services
{
    /// <summary>
    /// Ensures only one instance of XboxDiscordPresence runs at a time.
    /// Launching a second instance signals the running instance to restore and focus its window.
    /// </summary>
    public sealed class SingleInstanceService : IDisposable
    {
        private const string DefaultMutexName = @"Local\XboxRichPresenceLocal_SingleInstance_v1";
        private const string DefaultActivateEventName = @"Local\XboxRichPresenceLocal_Activate_v1";

        private readonly string _mutexName;
        private readonly string _activateEventName;

        private Mutex? _mutex;
        private EventWaitHandle? _activateEvent;
        private CancellationTokenSource? _cts;
        private Thread? _waitThread;
        private bool _ownsMutex;
        private bool _disposed;

        public SingleInstanceService(string? customKeySuffix = null)
        {
            if (string.IsNullOrWhiteSpace(customKeySuffix))
            {
                _mutexName = DefaultMutexName;
                _activateEventName = DefaultActivateEventName;
            }
            else
            {
                _mutexName = $"{DefaultMutexName}_{customKeySuffix}";
                _activateEventName = $"{DefaultActivateEventName}_{customKeySuffix}";
            }
        }

        public bool TryAcquirePrimaryInstance(Action onSecondaryInstanceActivated)
        {
            _mutex = new Mutex(initiallyOwned: true, _mutexName, out bool createdNew);
            _ownsMutex = createdNew;

            if (!createdNew)
            {
                // Signal the already-running instance to bring its window to the front
                try
                {
                    if (EventWaitHandle.TryOpenExisting(_activateEventName, out var existingEvent))
                    {
                        using (existingEvent)
                        {
                            existingEvent.Set();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[SingleInstanceService] Signal warning: {ex.Message}");
                }
                return false;
            }

            try
            {
                _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, _activateEventName);
                _cts = new CancellationTokenSource();
                var token = _cts.Token;
                var activateEvent = _activateEvent;

                _waitThread = new Thread(() =>
                {
                    try
                    {
                        var handles = new WaitHandle[] { activateEvent, token.WaitHandle };
                        while (!token.IsCancellationRequested)
                        {
                            int idx = WaitHandle.WaitAny(handles);
                            if (idx == 0 && !token.IsCancellationRequested)
                            {
                                try
                                {
                                    onSecondaryInstanceActivated();
                                }
                                catch (Exception ex)
                                {
                                    Debug.WriteLine($"[SingleInstanceService] Activation callback warning: {ex.Message}");
                                }
                            }
                            else
                            {
                                break;
                            }
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                        // Shutdown race guarded cleanly
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[SingleInstanceService] Listener thread warning: {ex.Message}");
                    }
                })
                {
                    IsBackground = true,
                    Name = "SingleInstanceListener"
                };
                _waitThread.Start();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SingleInstanceService] Event registration warning: {ex.Message}");
            }

            return true;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            try { _cts?.Cancel(); } catch (Exception ex) { Debug.WriteLine($"[SingleInstanceService] Cancel warning: {ex.Message}"); }

            // Wait briefly for the background listener thread to exit WaitHandle.WaitAny BEFORE disposing handles
            if (_waitThread != null && _waitThread.IsAlive)
            {
                try { _waitThread.Join(500); } catch (Exception ex) { Debug.WriteLine($"[SingleInstanceService] Join warning: {ex.Message}"); }
            }
            _waitThread = null;

            try { _activateEvent?.Dispose(); } catch (Exception ex) { Debug.WriteLine($"[SingleInstanceService] Event dispose warning: {ex.Message}"); }
            try { _cts?.Dispose(); } catch (Exception ex) { Debug.WriteLine($"[SingleInstanceService] CTS dispose warning: {ex.Message}"); }

            if (_ownsMutex && _mutex != null)
            {
                try { _mutex.ReleaseMutex(); } catch (Exception ex) { Debug.WriteLine($"[SingleInstanceService] ReleaseMutex warning: {ex.Message}"); }
            }
            try { _mutex?.Dispose(); } catch (Exception ex) { Debug.WriteLine($"[SingleInstanceService] Mutex dispose warning: {ex.Message}"); }

            _mutex = null;
            _activateEvent = null;
            _cts = null;
            _ownsMutex = false;
        }
    }
}

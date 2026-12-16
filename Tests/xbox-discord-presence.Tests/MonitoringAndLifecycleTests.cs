using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using XboxDiscordPresence.Services;
using Xunit;

namespace XboxDiscordPresence.Tests
{
    public sealed class MonitoringAndLifecycleTests
    {
        [Fact]
        public async Task RapidRepeatedRefreshRequests_CoalesceWithoutOverlappingPolls()
        {
            int activePolls = 0;
            int maxConcurrentPolls = 0;
            int totalPolls = 0;
            var firstPollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirstPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var followUpCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var controller = new MonitoringLoopController(
                pollCallback: async (forceResend, _, ct) =>
                {
                    int concurrent = Interlocked.Increment(ref activePolls);
                    try
                    {
                        maxConcurrentPolls = Math.Max(maxConcurrentPolls, concurrent);
                        int runNum = Interlocked.Increment(ref totalPolls);
                        if (runNum == 1)
                        {
                            firstPollStarted.TrySetResult();
                            await releaseFirstPoll.Task.WaitAsync(ct);
                        }
                        else if (runNum == 2)
                        {
                            followUpCompleted.TrySetResult(forceResend);
                        }
                    }
                    finally
                    {
                        Interlocked.Decrement(ref activePolls);
                    }
                },
                delayProvider: () => TimeSpan.FromMinutes(5));

            // Fire 1st immediate poll (blocks on releaseFirstPoll)
            Task firstTask = controller.RequestImmediatePollAsync(forceDiscordResend: false);
            await firstPollStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Burst 10 rapid refresh requests while poll #1 is still in flight
            for (int i = 0; i < 10; i++)
            {
                await controller.RequestImmediatePollAsync(forceDiscordResend: i == 5);
            }

            releaseFirstPoll.SetResult();
            await firstTask.WaitAsync(TimeSpan.FromSeconds(2));
            bool followUpForceFlag = await followUpCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(1, maxConcurrentPolls);
            Assert.Equal(2, totalPolls); // 10 rapid clicks coalesced into exactly 1 follow-up poll
            Assert.True(followUpForceFlag); // forceDiscordResend=true was preserved across coalescing
        }

        [Fact]
        public async Task MonitoringCancelAndImmediateRestart_NeverCreatesCompetingLoopsOrDropsFirstPoll()
        {
            int activePolls = 0;
            int maxConcurrentPolls = 0;
            var firstPollEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondLoopForcedPollRan = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            long genBeforeRestart = 0;

            using var controller = new MonitoringLoopController(
                pollCallback: async (forceResend, generation, ct) =>
                {
                    int concurrent = Interlocked.Increment(ref activePolls);
                    try
                    {
                        maxConcurrentPolls = Math.Max(maxConcurrentPolls, concurrent);
                        if (generation == 1)
                        {
                            firstPollEntered.TrySetResult();
                            await Task.Delay(TimeSpan.FromSeconds(5), ct);
                        }
                        else if (forceResend && generation > genBeforeRestart)
                        {
                            secondLoopForcedPollRan.TrySetResult(generation);
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        // Cleanly canceled by Stop()
                    }
                    finally
                    {
                        Interlocked.Decrement(ref activePolls);
                    }
                },
                delayProvider: () => TimeSpan.FromSeconds(30));

            Assert.True(controller.Start());
            Assert.False(controller.Start()); // Duplicate Start() must NOT create a competing loop!

            await firstPollEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            genBeforeRestart = controller.CurrentGeneration;

            // Simulate Sign-Out -> Sign-In (Stop followed immediately by Start(forceFirstPollResend: true))
            Assert.True(controller.Stop());
            Assert.False(controller.IsMonitoring);
            Assert.True(controller.Start(forceFirstPollResend: true));
            Assert.True(controller.IsMonitoring);

            long secondGen = await secondLoopForcedPollRan.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(secondGen > genBeforeRestart);
            Assert.Equal(1, maxConcurrentPolls);

            await controller.ShutdownAsync(TimeSpan.FromSeconds(2));
            Assert.False(controller.IsMonitoring);
        }

        [Fact]
        public async Task SignOutWhileGamePollInFlight_InvalidatesStaleGenerationAndSignInResumesAutomatically()
        {
            var appliedGames = new List<string>();
            var pollEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowPollFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var postSignInApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool signedIn = true;

            MonitoringLoopController? controller = null;
            controller = new MonitoringLoopController(
                pollCallback: async (forceResend, generation, ct) =>
                {
                    if (generation == 1)
                    {
                        pollEntered.TrySetResult();
                        // Simulate slow HTTP response finishing AFTER user clicked Sign Out
                        await allowPollFinish.Task.WaitAsync(TimeSpan.FromSeconds(2));
                        if (!controller!.IsGenerationCurrent(generation, ct))
                            return; // Stale poll MUST NOT re-broadcast after Sign Out!

                        appliedGames.Add("StaleGameShouldNeverApply");
                    }
                    else if (signedIn && controller!.IsGenerationCurrent(generation, ct))
                    {
                        appliedGames.Add(forceResend ? "ResumedAfterSignIn:Forced" : "ResumedAfterSignIn");
                        postSignInApplied.TrySetResult();
                    }
                },
                delayProvider: () => TimeSpan.FromSeconds(30));

            using (controller)
            {
                controller.Start();
                await pollEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

                // User signs out while poll #1 is mid-flight
                bool wasMonitoring = controller.Stop();
                signedIn = false;
                allowPollFinish.SetResult();

                // User signs back in while game is still running
                signedIn = true;
                bool shouldResume = PresenceSelector.ShouldStartMonitoringAfterSignIn(
                    isCurrentlyMonitoring: controller.IsMonitoring,
                    wasMonitoringBeforeSignOut: wasMonitoring,
                    quietModeEnabled: false);
                Assert.True(shouldResume);

                controller.Start(forceFirstPollResend: true);
                await postSignInApplied.Task.WaitAsync(TimeSpan.FromSeconds(2));

                Assert.Single(appliedGames);
                Assert.Equal("ResumedAfterSignIn:Forced", appliedGames[0]);

                await controller.ShutdownAsync(TimeSpan.FromSeconds(2));
            }
        }

        [Fact]
        public async Task ShutdownWhileBackgroundPollIsActive_CancelsCleanlyAndSubsequentCallsNoOp()
        {
            var pollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pollCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var controller = new MonitoringLoopController(
                pollCallback: async (_, _, ct) =>
                {
                    pollStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(TimeSpan.FromMinutes(1), ct);
                    }
                    catch (OperationCanceledException)
                    {
                        pollCanceled.TrySetResult();
                    }
                },
                delayProvider: () => TimeSpan.FromSeconds(10));

            controller.Start();
            await pollStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Shutdown while active poll is blocked
            await controller.ShutdownAsync(TimeSpan.FromSeconds(2));
            await pollCanceled.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Post-shutdown operations must safely no-op without throwing ObjectDisposedException
            Assert.False(controller.Start());
            await controller.RequestImmediatePollAsync(forceDiscordResend: true);
            await controller.RunSerializedAsync((_, _) => Task.CompletedTask);
            Assert.True(controller.ShutdownToken.IsCancellationRequested);
        }

        [Fact]
        public async Task ImmediatePollArrivingAtLockReleaseBoundary_IsNeverLost()
        {
            int pollCount = 0;
            bool secondPollForceFlag = false;
            var hitBoundary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseBoundary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondPollDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var controller = new MonitoringLoopController(
                pollCallback: (forceResend, _, _) =>
                {
                    int n = Interlocked.Increment(ref pollCount);
                    if (n == 2)
                    {
                        secondPollForceFlag = forceResend;
                        secondPollDone.TrySetResult();
                    }
                    return Task.CompletedTask;
                },
                delayProvider: () => TimeSpan.FromMinutes(5));

            // Deterministically pause poll #1 right between clearing _pollRunning under _lifecycleLock and releasing _pollLock
            int boundaryHits = 0;
            controller.BeforePollLockReleaseForTest = () =>
            {
                if (Interlocked.Increment(ref boundaryHits) == 1)
                {
                    hitBoundary.TrySetResult();
                    releaseBoundary.Task.Wait(TimeSpan.FromSeconds(5));
                }
            };

            Task firstPoll = Task.Run(() => controller.RequestImmediatePollAsync(forceDiscordResend: false));
            await hitBoundary.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Fire immediate forced refresh RIGHT in the lock-release boundary window (while monitoring is stopped!)
            Task boundaryRefresh = controller.RequestImmediatePollAsync(forceDiscordResend: true);

            // Release poll #1 so it calls SafeRelease(_pollLock)
            releaseBoundary.SetResult();

            await Task.WhenAll(firstPoll, boundaryRefresh, secondPollDone.Task).WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(2, pollCount);
            Assert.True(secondPollForceFlag);
        }

        [Fact]
        public async Task RecoverableCallbackException_DoesNotKillMonitoringLoop()
        {
            int pollCount = 0;
            int errorsObserved = 0;
            var secondPollRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var controller = new MonitoringLoopController(
                pollCallback: (_, _, _) =>
                {
                    int n = Interlocked.Increment(ref pollCount);
                    if (n == 1)
                        throw new InvalidOperationException("Transient callback failure");

                    secondPollRan.TrySetResult();
                    return Task.CompletedTask;
                },
                delayProvider: () => TimeSpan.FromMilliseconds(15));

            controller.LoopErrorOccurred += _ => Interlocked.Increment(ref errorsObserved);

            Assert.True(controller.Start());
            await secondPollRan.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.True(controller.IsMonitoring);
            Assert.True(pollCount >= 2);
            Assert.Equal(1, errorsObserved);

            await controller.ShutdownAsync(TimeSpan.FromSeconds(2));
            Assert.False(controller.IsMonitoring);
        }

        [Fact]
        public async Task UnexpectedLoopTermination_ResetsIsMonitoringAndAllowsCleanRestart()
        {
            bool failDelay = true;
            var terminated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var restartedPollRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var controller = new MonitoringLoopController(
                pollCallback: (_, _, _) =>
                {
                    if (!failDelay)
                        restartedPollRan.TrySetResult();
                    return Task.CompletedTask;
                },
                delayProvider: () =>
                {
                    if (failDelay)
                        throw new InvalidOperationException("Unexpected delayProvider crash");
                    return TimeSpan.FromMinutes(5);
                });

            controller.LoopErrorOccurred += _ => terminated.TrySetResult();

            Assert.True(controller.Start());
            await terminated.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Wait briefly for the finally block to release _isMonitoring
            var spinDeadline = DateTime.UtcNow.AddSeconds(2);
            while (controller.IsMonitoring && DateTime.UtcNow < spinDeadline)
                await Task.Delay(5);

            Assert.False(controller.IsMonitoring);

            // Restart must now succeed cleanly instead of being permanently wedged
            failDelay = false;
            Assert.True(controller.Start(forceFirstPollResend: true));
            await restartedPollRan.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(controller.IsMonitoring);

            await controller.ShutdownAsync(TimeSpan.FromSeconds(2));
        }

        [Fact]
        public async Task ShutdownTimeoutWhilePollIgnoresCancellation_DoesNotDisposePollLockOrThrow()
        {
            var pollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStalledPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pollFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var controller = new MonitoringLoopController(
                pollCallback: async (_, _, _) =>
                {
                    pollStarted.TrySetResult();
                    // Simulate a stalled network call that ignores CancellationToken briefly
                    await releaseStalledPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    pollFinished.TrySetResult();
                },
                delayProvider: () => TimeSpan.FromSeconds(10));

            controller.Start();
            await pollStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Queue a RunSerializedAsync action that will wait on _pollLock while shutdown times out
            Task serializedAction = controller.RunSerializedAsync((_, _) => Task.CompletedTask);

            // ShutdownAsync times out BEFORE the stalled poll unwinds; must NOT prematurely dispose _pollLock!
            await controller.ShutdownAsync(TimeSpan.FromMilliseconds(30));

            // Calling ShutdownAsync repeatedly is safe and idempotent
            await controller.ShutdownAsync(TimeSpan.FromMilliseconds(10));

            // Release the stalled poll — its finally block must unwind cleanly with ZERO ObjectDisposedException
            releaseStalledPoll.SetResult();
            await pollFinished.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await serializedAction.WaitAsync(TimeSpan.FromSeconds(2));
        }

        [Fact]
        public async Task RunSerializedAsync_SurvivesLoopStartStopWhileWaiting_ButCancelsOnExplicitBumpGeneration()
        {
            var pollHoldingLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool userActionExecuted = false;
            bool invalidatedActionExecuted = false;

            using var controller = new MonitoringLoopController(
                pollCallback: async (_, _, _) =>
                {
                    pollHoldingLock.TrySetResult();
                    await releasePoll.Task.WaitAsync(TimeSpan.FromSeconds(5));
                },
                delayProvider: () => TimeSpan.FromMinutes(5));

            // 1. Background poll acquires _pollLock
            controller.Start();
            await pollHoldingLock.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // 2. User queues an explicit serialized action (e.g. Manual Broadcast / Stats toggle) while poll holds _pollLock
            Task userActionTask = controller.RunSerializedAsync((gen, ct) =>
            {
                Assert.True(controller.IsGenerationCurrent(gen, ct));
                userActionExecuted = true;
                return Task.CompletedTask;
            });

            // 3. User clicks Stop while waiting for _pollLock — explicit action must NOT be dropped!
            controller.Stop();
            releasePoll.SetResult();
            await userActionTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(userActionExecuted);

            // 4. Explicit BumpGeneration() (e.g., Sign Out / Clear Presence) while waiting MUST discard stale queued presence action
            var secondPollEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSecondPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var controller2 = new MonitoringLoopController(
                pollCallback: async (_, _, _) =>
                {
                    secondPollEntered.TrySetResult();
                    await releaseSecondPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));
                },
                delayProvider: () => TimeSpan.FromMinutes(5));

            Task p2 = controller2.RequestImmediatePollAsync(false);
            await secondPollEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Task stalePresenceAction = controller2.RunSerializedAsync((_, _) =>
            {
                invalidatedActionExecuted = true;
                return Task.CompletedTask;
            });

            controller2.BumpGeneration();
            releaseSecondPoll.SetResult();
            await Task.WhenAll(p2, stalePresenceAction).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(invalidatedActionExecuted);
        }
    }
}

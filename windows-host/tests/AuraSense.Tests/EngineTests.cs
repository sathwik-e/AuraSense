using AuraSense.Core;

namespace AuraSense.Tests;

public class EngineTests
{
    [Fact]
    public void FirstBindNeedsNoPasswordAndShowsInRange()
    {
        var rig = new Rig();
        Assert.Equal(Rig.PhoneId, rig.Settings.SelectedDeviceId);
        Assert.Equal(0, rig.Ui.PasswordPrompts);
        Assert.NotNull(rig.Authority.Record);
        rig.Hold(-50, 3);
        Assert.Equal(ProximityKind.UnlockedInRange, rig.Engine.ProximityState.Kind);
        Assert.True(rig.Engine.IsBoundDevicePresent);
    }

    [Fact]
    public void WalkingAwayLocksOnceAfterGracePeriod()
    {
        var rig = new Rig();
        rig.Hold(-50, 3);
        rig.Hold(-95, 8); // smoothed value falls below the lock threshold and the grace timer starts
        Assert.Equal(ProximityKind.GracePeriodCountdown, rig.Engine.ProximityState.Kind);
        Assert.Equal(0, rig.Platform.LockCalls);
        rig.Hold(-95, 20);
        Assert.Equal(1, rig.Platform.LockCalls);
        Assert.Equal(ProximityKind.LockedOutOfRange, rig.Engine.ProximityState.Kind);
        rig.Hold(-95, 60);
        Assert.Equal(1, rig.Platform.LockCalls); // once per departure
    }

    [Fact]
    public void ReturningDuringGraceCancelsTheLock()
    {
        var rig = new Rig();
        rig.Hold(-50, 3);
        rig.Hold(-95, 8);
        Assert.True(rig.Engine.IsGracePeriodActive);
        rig.Hold(-48, 6);
        Assert.False(rig.Engine.IsGracePeriodActive);
        rig.Time.AdvanceSeconds(30);
        Assert.Equal(0, rig.Platform.LockCalls);
        Assert.Contains(rig.Engine.ActivityLog, e => e.Kind == EventKind.GraceCancelled);
    }

    [Fact]
    public void TypingKeepsThePcUnlockedWhateverTheRadioSays()
    {
        var rig = new Rig();
        rig.Hold(-50, 3);
        rig.Platform.IdleSeconds = 2; // the user is typing
        rig.Hold(-95, 60);
        Assert.Equal(0, rig.Platform.LockCalls);
        Assert.Equal(ProximityKind.GracePeriodCountdown, rig.Engine.ProximityState.Kind);
        rig.Platform.IdleSeconds = 600;
        rig.Hold(-95, 20);
        Assert.Equal(1, rig.Platform.LockCalls);
    }

    [Fact]
    public void ApproachingTheLockedPcUnlocksIt()
    {
        var rig = new Rig();
        rig.Hold(-50, 3);
        rig.Hold(-95, 30);
        Assert.True(rig.Platform.Locked);
        rig.Hold(-48, 10);
        Assert.Equal(1, rig.Platform.UnlockCalls);
        Assert.False(rig.Platform.Locked);
        Assert.Equal(ProximityKind.UnlockedInRange, rig.Engine.ProximityState.Kind);
    }

    [Fact]
    public void ManualLockIsNotUndoneUntilTheDeviceLeavesAndReturns()
    {
        var rig = new Rig();
        rig.Hold(-50, 5);
        rig.Engine.TriggerManualLock();
        Assert.True(rig.Platform.Locked);
        rig.Hold(-50, 20);
        Assert.Equal(0, rig.Platform.UnlockCalls);
        Assert.Equal(ProximityKind.Paused, rig.Engine.ProximityState.Kind);
        rig.Hold(-95, 15); // leaves
        rig.Hold(-48, 10); // returns
        Assert.Equal(1, rig.Platform.UnlockCalls);
        Assert.False(rig.Platform.Locked);
    }

    [Fact]
    public void WinLWhileHereIsTreatedAsDeliberate()
    {
        var rig = new Rig();
        rig.Hold(-50, 5);
        rig.Platform.Locked = true;
        rig.Platform.IdleSeconds = 0.5; // a key press just happened
        rig.Engine.NoteUserInitiatedLock();
        rig.Platform.IdleSeconds = 600;
        rig.Hold(-50, 20);
        Assert.Equal(0, rig.Platform.UnlockCalls);
    }

    [Fact]
    public void IdleLockWhileHereIsUnlockedLikeOnMac()
    {
        var rig = new Rig();
        rig.Hold(-50, 5);
        rig.Platform.Locked = true; // screen timeout lock: no recent input
        rig.Engine.NoteUserInitiatedLock();
        rig.Hold(-50, 8);
        Assert.Equal(1, rig.Platform.UnlockCalls);
    }

    [Fact]
    public void TwoRejectedPasswordsSuspendAutoUnlock()
    {
        var rig = new Rig();
        rig.Hold(-50, 3);
        rig.Hold(-95, 30);
        rig.Platform.UnlockBehaviour = () => new UnlockOutcome(UnlockResultKind.Failed, "Windows rejected the saved password");
        rig.Hold(-48, 120);
        Assert.Equal(2, rig.Platform.UnlockCalls);
        Assert.True(rig.Engine.IsAutoUnlockSuspended);
        Assert.Equal(ProximityKind.Paused, rig.Engine.ProximityState.Kind);
        rig.Hold(-48, 120);
        Assert.Equal(2, rig.Platform.UnlockCalls);

        // Saving a new password re-enables it, and the prompt is shown once the user unlocks by hand.
        rig.Engine.NotePasswordChanged();
        Assert.False(rig.Engine.IsAutoUnlockSuspended);
        rig.Platform.Locked = false;
        rig.Engine.NoteSessionUnlocked();
        rig.Time.AdvanceSeconds(2);
        Assert.Equal(1, rig.Ui.RejectedPrompts);
    }

    [Fact]
    public void SkippedUnlockDoesNotCountAgainstThePassword()
    {
        var rig = new Rig();
        rig.Hold(-50, 3);
        rig.Hold(-95, 30);
        rig.Platform.UnlockBehaviour = () => new UnlockOutcome(UnlockResultKind.Skipped, "Lock screen not ready");
        rig.Hold(-48, 60);
        Assert.True(rig.Platform.UnlockCalls >= 3);
        Assert.False(rig.Engine.IsAutoUnlockSuspended);
    }

    [Fact]
    public void SignalLossLocksAfterTimeoutAndGrace()
    {
        var rig = new Rig();
        rig.Hold(-50, 3);
        rig.Time.AdvanceSeconds(31); // silence
        Assert.Equal(ProximityKind.GracePeriodCountdown, rig.Engine.ProximityState.Kind);
        rig.Time.AdvanceSeconds(16);
        Assert.Equal(1, rig.Platform.LockCalls);
        Assert.False(rig.Engine.IsBoundDevicePresent);
        Assert.Contains(rig.Engine.ActivityLog, e => e.Title == "Bound Device Signal Lost");
    }

    [Fact]
    public void NeverSeenDeviceNeverClaimsToBeInRange()
    {
        var rig = new Rig(bind: false);
        rig.Settings.SelectedDeviceId = "aep:never-seen";
        rig.Settings.SelectedDeviceName = "Ghost";
        rig.Engine.EvaluateProximityState();
        Assert.False(rig.Engine.IsBoundDevicePresent);
        Assert.Equal(ProximityKind.Paused, rig.Engine.ProximityState.Kind);
        rig.Time.AdvanceSeconds(33);
        Assert.Equal(ProximityKind.GracePeriodCountdown, rig.Engine.ProximityState.Kind);
    }

    [Fact]
    public void HysteresisGapIsAlwaysAtLeastSixDb()
    {
        var rig = new Rig();
        rig.Engine.UnlockThresholdRssi = -70;
        rig.Engine.LockThresholdRssi = -68;
        Assert.True(rig.Engine.UnlockThresholdRssi - rig.Engine.LockThresholdRssi >= ProximityEngine.MinimumHysteresisGapDb);
        rig.Engine.UnlockThresholdRssi = -80;
        Assert.True(rig.Engine.UnlockThresholdRssi - rig.Engine.LockThresholdRssi >= ProximityEngine.MinimumHysteresisGapDb);
    }

    [Fact]
    public void ChangingTheDeviceNeedsAFreshAuraUnlockThenThePassword()
    {
        var rig = new Rig();
        rig.Scanner.Emit("addr:AABBCCDDEEFF", -55, "Galaxy Watch");
        rig.Time.AdvanceSeconds(1.6); // the device list is published at most once a second
        var watch = rig.Engine.DiscoveredDevices.Single(d => d.Id == "addr:AABBCCDDEEFF");

        // No AuraSense unlock in the last two minutes: explain, don't prompt.
        Assert.False(rig.Engine.BindDeviceAsync(watch).Result);
        Assert.Equal(1, rig.Ui.Explanations);
        Assert.Equal(0, rig.Ui.PasswordPrompts);
        Assert.Equal(Rig.PhoneId, rig.Settings.SelectedDeviceId);

        // Lock, let AuraSense unlock it, then change within the window.
        rig.Hold(-50, 3);
        rig.Hold(-95, 30);
        rig.Hold(-48, 6);
        Assert.False(rig.Platform.Locked);
        Assert.True(rig.Engine.BindDeviceAsync(watch).Result);
        Assert.Equal(1, rig.Ui.PasswordPrompts);
        Assert.Equal("correct horse", rig.Authority.LastAuthPassword);
        Assert.Equal("addr:AABBCCDDEEFF", rig.Settings.SelectedDeviceId);
    }

    [Fact]
    public void CancelledPasswordKeepsTheOldDevice()
    {
        var rig = new Rig();
        rig.Platform.LastUnlock = rig.Time.Now;
        rig.Ui.PasswordToReturn = null;
        rig.Scanner.Emit("addr:AABBCCDDEEFF", -55, "Tag");
        rig.Time.AdvanceSeconds(1.6);
        var tag = rig.Engine.DiscoveredDevices.Single(d => d.Id == "addr:AABBCCDDEEFF");
        Assert.False(rig.Engine.BindDeviceAsync(tag).Result);
        Assert.Equal(Rig.PhoneId, rig.Settings.SelectedDeviceId);
    }

    [Fact]
    public void BindingEditedOutsideAuraSenseIsRestored()
    {
        var rig = new Rig();
        rig.Engine.LoadTrustedBinding(rig.Authority.Record);
        rig.Settings.SelectedDeviceId = "addr:ATTACKER";
        rig.Engine.EvaluateProximityState();
        Assert.Equal(Rig.PhoneId, rig.Settings.SelectedDeviceId);
        Assert.Contains(rig.Engine.ActivityLog, e => e.Title == "Trusted Device Setting Restored");
    }

    [Fact]
    public void SimulatedDeviceNeverDrivesLocking()
    {
        var rig = new Rig();
        rig.Hold(-50, 3);
        rig.Engine.IsSimulationMode = true;
        rig.Engine.SimulatedRssi = -99;
        Assert.Equal(-99, rig.Engine.TrackedDevice!.RawRssi);
        rig.Hold(-50, 40);
        Assert.Equal(0, rig.Platform.LockCalls);
    }

    [Fact]
    public void PauseStopsLockingUntilItExpires()
    {
        var rig = new Rig();
        rig.Hold(-50, 3);
        rig.Engine.PauseMonitoring(1);
        rig.Hold(-95, 40);
        Assert.Equal(0, rig.Platform.LockCalls);
        Assert.Equal(ProximityKind.Paused, rig.Engine.ProximityState.Kind);
        rig.Hold(-95, 50);
        Assert.Null(rig.Engine.PauseUntil);
        Assert.Equal(1, rig.Platform.LockCalls);
    }

    [Fact]
    public void DeskCalibrationOptimisesThresholdsFromRealSamples()
    {
        var rig = new Rig();
        rig.Engine.StartTenSecondDeskCalibration();
        var rnd = new Random(3);
        for (var i = 0; i < 40; i++)
        {
            rig.Scanner.Emit(Rig.PhoneId, -52 + rnd.Next(-2, 3));
            rig.Time.AdvanceSeconds(0.25);
        }
        Assert.False(rig.Engine.IsCalibratingDeskSignal);
        Assert.True(rig.Engine.HasNotedDeskRssi);
        Assert.InRange(rig.Engine.NotedDeskRssi, -54, -50);
        Assert.InRange(rig.Engine.UnlockThresholdRssi, -60, -46);
        Assert.True(rig.Engine.UnlockThresholdRssi - rig.Engine.LockThresholdRssi >= 16);
    }

    [Fact]
    public void CalibrationWithoutSignalChangesNothing()
    {
        var rig = new Rig();
        var before = rig.Engine.UnlockThresholdRssi;
        rig.Engine.StartTenSecondDeskCalibration();
        rig.Time.AdvanceSeconds(11);
        Assert.False(rig.Engine.IsCalibratingDeskSignal);
        Assert.Equal(before, rig.Engine.UnlockThresholdRssi);
        Assert.Contains("Calibration failed", rig.Engine.DeskCalibrationSummary);
    }

    [Theory]
    [InlineData(new double[] { -50, -50, -50, -51, -49, -50, -50, -51, -49, -50 }, -50, -54, -70, 0.38)]
    [InlineData(new double[] { -60, -66, -54, -62, -58, -64, -56, -60, -61, -59 }, -60, -66, -82, 0.30)]
    public void CalibrationMatchesTheMacFormula(double[] samples, int baseline, double unlock, double lockT, double alpha)
    {
        var r = DeskCalibration.Compute(samples);
        Assert.Equal(baseline, r.BaselineRssi);
        Assert.Equal(unlock, r.UnlockThreshold);
        Assert.Equal(lockT, r.LockThreshold);
        Assert.Equal(alpha, r.SmoothingFactor);
    }

    [Fact]
    public void KalmanFilterConvergesAndDampsSpikes()
    {
        var f = new KalmanRssiFilter(-50);
        for (var i = 0; i < 20; i++) f.Update(-50, 0.32);
        var spike = f.Update(-90, 0.32);
        Assert.InRange(spike, -75, -65); // one bad packet moves the estimate, but not to the edge
        for (var i = 0; i < 30; i++) f.Update(-90, 0.32);
        Assert.InRange(f.Estimate, -91, -88);
    }
}

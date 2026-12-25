using System;
using NoteRefreshRate.Core;
using Xunit;

namespace NoteRefreshRate.Tests;

public sealed class RefreshRateLadderTests
{
    [Theory]
    [InlineData(59.94, 60.0)]
    [InlineData(119.88, 120.0)]
    [InlineData(143.98, 144.0)]
    [InlineData(239.76, 240.0)]
    [InlineData(479.5, 480.0)]
    [InlineData(0.0, 60.0)]
    [InlineData(double.NaN, 60.0)]
    public void SnapNominalRefreshRate_SnapsStandardRates(double measured, double expected)
    {
        Assert.Equal(expected, RefreshRateLadder.SnapNominalRefreshRate(measured), 6);
    }

    [Fact]
    public void BuildOptions_120Hz_HalvesUntilBelow1Hz()
    {
        RefreshRateOption[] opts = RefreshRateLadder.BuildOptions(120.0);

        double[] expectedHz = { 120.0, 60.0, 30.0, 15.0, 7.5, 3.75, 1.875 };
        int[] expectedStrides = { 1, 2, 4, 8, 16, 32, 64 };

        Assert.Equal(expectedHz.Length, opts.Length);
        for (int i = 0; i < expectedHz.Length; i++)
        {
            Assert.Equal(expectedStrides[i], opts[i].Stride);
            Assert.Equal(expectedHz[i], opts[i].EffectiveHz, 6);
        }

        Assert.True(opts[0].IsNative);
        Assert.Equal(0.0, opts[0].TargetHzKey);
        Assert.Equal("Native (120Hz)", opts[0].FormatLabel(false));
        Assert.Equal("60Hz", opts[1].FormatLabel(false));
        Assert.Equal("1.875Hz (Session)", opts[^1].FormatLabel(true));
    }

    [Fact]
    public void BuildOptions_480Hz_FutureProofLadder()
    {
        RefreshRateOption[] opts = RefreshRateLadder.BuildOptions(480.0);

        double[] expectedHz = { 480.0, 240.0, 120.0, 60.0, 30.0, 15.0, 7.5, 3.75, 1.875 };
        Assert.Equal(expectedHz.Length, opts.Length);
        for (int i = 0; i < expectedHz.Length; i++)
        {
            Assert.Equal(1 << i, opts[i].Stride);
            Assert.Equal(expectedHz[i], opts[i].EffectiveHz, 6);
        }
    }

    [Fact]
    public void BuildOptions_60Hz_And_144Hz_StopBeforeSub1Hz()
    {
        RefreshRateOption[] opts60 = RefreshRateLadder.BuildOptions(60.0);
        Assert.Equal(6, opts60.Length); // 60, 30, 15, 7.5, 3.75, 1.875
        Assert.True(opts60[^1].EffectiveHz >= 1.0);
        Assert.True(opts60[^1].EffectiveHz / 2.0 < 1.0);

        RefreshRateOption[] opts144 = RefreshRateLadder.BuildOptions(144.0);
        Assert.Equal(8, opts144.Length); // 144, 72, 36, 18, 9, 4.5, 2.25, 1.125
        Assert.Equal(1.125, opts144[^1].EffectiveHz, 6);
        Assert.True(opts144[^1].EffectiveHz / 2.0 < 1.0);
    }

    [Fact]
    public void ResolveOptionIndex_MonitorUpgradePreservesExplicit60HzAndTracksNative()
    {
        RefreshRateOption[] opts120 = RefreshRateLadder.BuildOptions(120.0);
        RefreshRateOption[] opts480 = RefreshRateLadder.BuildOptions(480.0);

        // Native (0.0) always maps to index 0 (480 Hz on the upgraded monitor)
        Assert.Equal(0, RefreshRateLadder.ResolveOptionIndex(opts480, 0.0));

        // Explicit 60 Hz saved on a 120 Hz monitor maps to stride 8 (60 Hz) on a 480 Hz monitor
        int idx120 = RefreshRateLadder.ResolveOptionIndex(opts120, 60.0);
        Assert.Equal(2, opts120[idx120].Stride);

        int idx480 = RefreshRateLadder.ResolveOptionIndex(opts480, opts120[idx120].TargetHzKey);
        Assert.Equal(60.0, opts480[idx480].EffectiveHz, 6);
        Assert.Equal(8, opts480[idx480].Stride);

        // Saved 120 Hz on a downgraded 60 Hz monitor snaps cleanly to Native (60 Hz)
        RefreshRateOption[] opts60 = RefreshRateLadder.BuildOptions(60.0);
        Assert.Equal(0, RefreshRateLadder.ResolveOptionIndex(opts60, 120.0));
    }

    [Fact]
    public void FrameRateEstimator_LocksOnto120HzDespiteSceneLoadStalls()
    {
        const long freq = 10_000_000L; // 10 MHz QPC
        var est = new FrameRateEstimator(60.0);
        long t = 1_000_000L;
        est.RecordFrame(t, freq);

        // Simulate 30 frames at 119.88 Hz with occasional 250 ms scene-load stalls.
        long step120 = (long)Math.Round(freq / 119.88);
        for (int i = 0; i < 30; i++)
        {
            if (i == 5 || i == 17)
            {
                t += freq / 4; // 250 ms stall — must be ignored
                est.RecordFrame(t, freq);
            }
            t += step120;
            est.RecordFrame(t, freq);
        }

        Assert.True(est.HasMeasurement);
        Assert.Equal(120.0, est.NominalHz, 6);
    }
}

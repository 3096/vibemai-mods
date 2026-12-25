using System;
using PrecisionTiming.Core;
using Xunit;

namespace PrecisionTiming.Tests
{
    public sealed class StartupClockAlignerTests
    {
        const long Freq = 10_000_000L; // 100-ns QPC ticks

        [Fact]
        public void OneTimeAlignment_LocksSameBeat1VsyncPhase_Across120HzFrameBounceAndMovieHitch()
        {
            const double framePeriodMs = 1000.0 / 119.88012; // 8.34167 ms (standard 119.88 Hz)
            const double beat1ChartMsec = 2060.0;

            // Run A: StartPlay happened 2.9 ms before VSync; StartMusic fired early on
            // Frame 11 (91.8 ms); _gameMovie.Play(0) stalled Frame 1 for 2.0 VSync periods
            // (dropped 1 frame) before settling back onto VSync.
            double phaseRunA = SimulateRunAndMeasureBeat1VsyncPhase(
                framePeriodMs,
                beat1ChartMsec,
                startMusicFrameIndex: 11,
                preVSyncOffsetMs: 2.9,
                movieHitchExtraFrames: 1);

            // Run B: StartPlay happened 0.2 ms before VSync; StartMusic fired on
            // Frame 12 (100.1 ms); zero dropped frames during _gameMovie.Play(0).
            double phaseRunB = SimulateRunAndMeasureBeat1VsyncPhase(
                framePeriodMs,
                beat1ChartMsec,
                startMusicFrameIndex: 12,
                preVSyncOffsetMs: 0.2,
                movieHitchExtraFrames: 0);

            // Without StartupClockAligner these two runs differ by ~5.6 ms (e.g. 9.x ms vs 15 ms).
            // With StartupClockAligner, Beat 1 lands at the exact same VSync sub-frame phase (< 0.05 ms).
            Assert.InRange(Math.Abs(phaseRunA - phaseRunB), 0.0, 0.05);
        }

        static double SimulateRunAndMeasureBeat1VsyncPhase(
            double framePeriodMs,
            double beat1ChartMsec,
            int startMusicFrameIndex,
            double preVSyncOffsetMs,
            int movieHitchExtraFrames)
        {
            var aligner = new StartupClockAligner();
            aligner.OnStartPlay(0f);

            // VSync ticks occur at wallMs = k * framePeriodMs (k = 0, 1, 2, ...).
            // StartPlay(0f) happened at wallStartMs = -preVSyncOffsetMs (mid-frame before VSync 0).
            double wallStartMs = -preVSyncOffsetMs;
            float startGapMs = 0f;
            int snapCount = 0;

            int vSyncIdx = 0;
            for (int step = 0; step < 300; step++)
            {
                double wallMs = vSyncIdx * framePeriodMs;
                long qpcTicks = (long)Math.Round((wallMs + 1000.0) * (Freq / 1000.0));
                float chartMsec = (float)(wallMs - wallStartMs) + startGapMs;

                if (step == startMusicFrameIndex)
                {
                    aligner.OnMusicStarted(qpcTicks);
                    // Simulate _gameMovie.Play(0) dropping movieHitchExtraFrames VSyncs before next frame.
                    vSyncIdx += 1 + movieHitchExtraFrames;
                    continue;
                }

                if (aligner.TryComputeOneTimeAlignment(
                    chartMsec, qpcTicks, Freq,
                    out float deltaMs, out double detectedPeriodMs, out bool frameLocked))
                {
                    snapCount++;
                    Assert.True(frameLocked);
                    Assert.InRange(detectedPeriodMs, framePeriodMs - 0.02, framePeriodMs + 0.02);
                    startGapMs += deltaMs;
                    chartMsec += deltaMs;
                }

                // Check the first VSync frame where chartMsec >= beat1ChartMsec (what mktron VIS sees).
                if (chartMsec >= beat1ChartMsec)
                {
                    Assert.Equal(1, snapCount); // Aligned strictly once!
                    return chartMsec - beat1ChartMsec; // epsilon_1 in [0, framePeriodMs)
                }

                vSyncIdx++;
            }

            throw new InvalidOperationException("Simulation did not reach Beat 1.");
        }

        [Fact]
        public void MidSongSeek_SkipsStartupAlignment()
        {
            var aligner = new StartupClockAligner();
            aligner.OnStartPlay(15091f); // PracticeMode seek to 15.0s
            Assert.True(aligner.IsAligned);

            aligner.OnMusicStarted(10_000_000L);
            bool snapped = aligner.TryComputeOneTimeAlignment(
                15150f, 10_500_000L, Freq, out float delta, out _, out _);

            Assert.False(snapped);
            Assert.Equal(0f, delta);
        }

        [Fact]
        public void VariableUncappedFramerate_FallsBackToTimeLockedMusicOrigin()
        {
            var aligner = new StartupClockAligner();
            aligner.OnStartPlay(0f);

            // Music started early at chartMsec = 92.0 ms.
            long tMusic = 10_000_000L;
            aligner.OnMusicStarted(tMusic);

            // Feed wild variable frame intervals (3 ms, 14 ms, 5 ms, 19 ms...) up past FallbackAlignChartMs (360 ms).
            double[] wildDts = { 6.0, 14.0, 4.5, 18.0, 5.0, 16.5, 4.2, 21.0, 6.5, 17.0, 8.0, 22.0, 15.0, 19.0, 25.0, 30.0, 35.0, 15.0 };
            double elapsedMs = 0.0;
            int snaps = 0;
            float appliedDelta = 0f;
            bool wasFrameLocked = true;

            for (int i = 0; i < wildDts.Length; i++)
            {
                elapsedMs += wildDts[i];
                long ticks = tMusic + (long)Math.Round(elapsedMs * (Freq / 1000.0));
                float chartMs = 92.0f + (float)elapsedMs + appliedDelta;
                if (aligner.TryComputeOneTimeAlignment(chartMs, ticks, Freq, out float d, out _, out bool frameLocked))
                {
                    snaps++;
                    appliedDelta += d;
                    wasFrameLocked = frameLocked;
                }
            }

            Assert.Equal(1, snaps);
            Assert.False(wasFrameLocked);
            // Should shift 92.0 ms origin to 100.0 ms (+8.0 ms).
            Assert.InRange(appliedDelta, 7.95f, 8.05f);
        }
    }
}

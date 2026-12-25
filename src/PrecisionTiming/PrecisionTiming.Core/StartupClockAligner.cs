using System;

namespace PrecisionTiming.Core
{
    // Pure, one-time chart-start clock aligner.
    //
    // Why this exists:
    //   1) In Sinmai's GameProcess, NotesManager.StartPlay(0f) starts _stopwatch at
    //      t = 0, and ~92..100 ms later GameProcess calls _gameMovie.Play(0) and
    //      SoundManager.StartMusic() when (_startWait.ElapsedMilliseconds > 91).
    //   2) At 120 Hz (8.333 ms/frame), Frame 11 is 11 * 8.333 = 91.67 ms (91.76 ms
    //      at 119.88 Hz) — right on the integer 92.0 ms cutoff! Sub-ms jitter makes
    //      StartMusic() randomly fire on Frame 11 (~92 ms) or Frame 12 (~100 ms),
    //      shifting BGM by 8.33 ms relative to the chart.
    //   3) Starting video decode (_gameMovie.Play(0)) right after StartPlay(0f)
    //      often causes a variable 1-3 frame stall while _stopwatch is already
    //      ticking, randomizing the display's VSync phase across a full 1/FPS
    //      window (0..8.33 ms at 120 Hz) from run to run.
    //
    // Solution:
    //   Wait until StartMusic() has fired and the render loop has settled into
    //   steady frame cadence (~10 frames post-hitch, still > 1 second before Note 1),
    //   then snap the chart clock ONCE to:
    //       100.0 ms + round(elapsedSinceMusicStartMs / framePeriodMs) * framePeriodMs
    //   (matching the stock 60 Hz cabinet's Frame 6 = 100.0 ms BGM start AND locking
    //   the initial chart origin to the settled VSync frame phase), and never touch
    //   the chart clock again so audio and input free-run decoupled from render frames.
    public sealed class StartupClockAligner
    {
        public const double StockMusicStartChartMs = 100.0;
        public const float MaxStartupAlignChartMs = 450.0f;
        public const float FallbackAlignChartMs = 360.0f;
        public const float MaxAllowedCorrectionMs = 35.0f;

        const int SkipPostMusicFrames = 2;
        const int WindowSize = 8;
        const double MinSteadyFramePeriodMs = 3.5;  // up to ~285 Hz
        const double MaxSteadyFramePeriodMs = 25.0; // down to ~40 Hz
        const double MaxSteadySpreadMs = 1.25;

        readonly double[] _dtWindow = new double[WindowSize];
        readonly double[] _sortScratch = new double[WindowSize];

        bool _musicStarted;
        bool _aligned;
        long _musicStartTicks;
        long _prevFrameTicks;
        int _postMusicFrames;
        int _windowCount;
        int _windowWrite;

        public bool IsAligned { get { return _aligned; } }
        public bool HasMusicStarted { get { return _musicStarted; } }

        public void Reset()
        {
            _musicStarted = false;
            _aligned = false;
            _musicStartTicks = 0L;
            _prevFrameTicks = 0L;
            _postMusicFrames = 0;
            _windowCount = 0;
            _windowWrite = 0;
        }

        // Mid-song seeks (e.g., AquaMai PracticeMode calling StartPlay(seek + 91))
        // must not run the initial song-start snap.
        public void OnStartPlay(float msecStartGap)
        {
            Reset();
            if (msecStartGap > 1.0f)
            {
                _aligned = true;
            }
        }

        public void OnMusicStarted(long hostTicksNow)
        {
            if (_aligned) return;
            _musicStarted = true;
            _musicStartTicks = hostTicksNow;
            _prevFrameTicks = hostTicksNow;
            _postMusicFrames = 0;
            _windowCount = 0;
            _windowWrite = 0;
        }

        public bool TryComputeOneTimeAlignment(
            float chartMsecNow,
            long hostTicksNow,
            long hostTicksPerSec,
            out float deltaMsec,
            out double detectedFramePeriodMs,
            out bool snappedToFramePhase)
        {
            deltaMsec = 0f;
            detectedFramePeriodMs = 0.0;
            snappedToFramePhase = false;

            if (_aligned || !_musicStarted || hostTicksPerSec <= 0L)
            {
                return false;
            }

            if (chartMsecNow > MaxStartupAlignChartMs)
            {
                _aligned = true;
                return false;
            }

            double dtMs = (hostTicksNow - _prevFrameTicks) * 1000.0 / (double)hostTicksPerSec;
            _prevFrameTicks = hostTicksNow;

            if (dtMs <= 0.5 || dtMs > 100.0)
            {
                return false;
            }

            _postMusicFrames++;
            if (_postMusicFrames > SkipPostMusicFrames)
            {
                _dtWindow[_windowWrite] = dtMs;
                _windowWrite = (_windowWrite + 1) % WindowSize;
                if (_windowCount < WindowSize) _windowCount++;
            }

            bool windowFull = (_windowCount == WindowSize);
            bool steady = false;
            double medianDt = 0.0;

            if (windowFull)
            {
                for (int i = 0; i < WindowSize; i++) _sortScratch[i] = _dtWindow[i];
                Array.Sort(_sortScratch);
                medianDt = 0.5 * (_sortScratch[WindowSize / 2 - 1] + _sortScratch[WindowSize / 2]);
                // Trim single worst high/low outlier and check inner-6 spread.
                double innerSpread = _sortScratch[WindowSize - 2] - _sortScratch[1];
                steady = (medianDt >= MinSteadyFramePeriodMs
                    && medianDt <= MaxSteadyFramePeriodMs
                    && innerSpread <= MaxSteadySpreadMs);
            }

            if (!steady && chartMsecNow < FallbackAlignChartMs)
            {
                return false;
            }

            double elapsedSinceMusicMs = (hostTicksNow - _musicStartTicks) * 1000.0 / (double)hostTicksPerSec;
            if (elapsedSinceMusicMs < 0.0 || elapsedSinceMusicMs > 500.0)
            {
                _aligned = true;
                return false;
            }

            double targetChartMsec;
            if (steady)
            {
                double frames = Math.Round(elapsedSinceMusicMs / medianDt);
                targetChartMsec = StockMusicStartChartMs + frames * medianDt;
                detectedFramePeriodMs = medianDt;
                snappedToFramePhase = true;
            }
            else
            {
                targetChartMsec = StockMusicStartChartMs + elapsedSinceMusicMs;
                detectedFramePeriodMs = medianDt;
                snappedToFramePhase = false;
            }

            float correction = (float)(targetChartMsec - (double)chartMsecNow);
            _aligned = true;

            if (float.IsNaN(correction) || float.IsInfinity(correction) || Math.Abs(correction) > MaxAllowedCorrectionMs)
            {
                return false;
            }

            deltaMsec = correction;
            return true;
        }
    }
}

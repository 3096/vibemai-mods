using System;
using System.Collections.Generic;
using System.Globalization;

namespace NoteRefreshRate.Core
{
    public struct RefreshRateOption
    {
        public readonly int Stride;
        public readonly double EffectiveHz;

        public RefreshRateOption(int stride, double effectiveHz)
        {
            Stride = stride;
            EffectiveHz = effectiveHz;
        }

        public bool IsNative { get { return Stride <= 1; } }

        // Stored value in profiles: 0.0 means Native (auto-tracks future monitor upgrades).
        public double TargetHzKey { get { return IsNative ? 0.0 : EffectiveHz; } }

        public string FormatHz()
        {
            double rounded = Math.Round(EffectiveHz, 3);
            if (Math.Abs(rounded - Math.Round(rounded)) < 0.001)
            {
                return ((int)Math.Round(rounded)).ToString(CultureInfo.InvariantCulture) + "Hz";
            }
            return rounded.ToString("0.###", CultureInfo.InvariantCulture) + "Hz";
        }

        public string FormatLabel(bool isSessionOnly)
        {
            string hz = FormatHz();
            if (IsNative) return "Native (" + hz + ")";
            if (isSessionOnly) return hz + " (Session)";
            return hz;
        }
    }

    // Detects the actual running display/frame rate from QPC frame deltas,
    // snaps to standard nominal refresh rates (e.g. 119.88 -> 120, 479.5 -> 480),
    // and generates power-of-2 stride options down to >= 1 Hz.
    public static class RefreshRateLadder
    {
        public const double MinOptionHz = 1.0;

        static readonly double[] StandardRates = new double[]
        {
            60.0, 75.0, 90.0, 100.0, 120.0, 144.0, 165.0, 180.0,
            240.0, 300.0, 360.0, 480.0, 540.0, 600.0, 720.0, 960.0
        };

        public static double SnapNominalRefreshRate(double measuredHz)
        {
            if (double.IsNaN(measuredHz) || double.IsInfinity(measuredHz) || measuredHz <= 0.0)
            {
                return 60.0;
            }
            if (measuredHz < 30.0) measuredHz = 30.0;
            if (measuredHz > 2000.0) measuredHz = 2000.0;

            for (int i = 0; i < StandardRates.Length; i++)
            {
                double std = StandardRates[i];
                if (Math.Abs(measuredHz - std) / std <= 0.025)
                {
                    return std;
                }
            }
            return Math.Round(measuredHz);
        }

        public static RefreshRateOption[] BuildOptions(double nominalHz)
        {
            double baseHz = SnapNominalRefreshRate(nominalHz);
            var list = new List<RefreshRateOption>(12);
            int stride = 1;
            while (stride <= 4096)
            {
                double hz = baseHz / stride;
                if (stride > 1 && hz < MinOptionHz - 1e-6)
                {
                    break;
                }
                list.Add(new RefreshRateOption(stride, hz));
                stride *= 2;
            }
            return list.ToArray();
        }

        public static int ResolveOptionIndex(RefreshRateOption[] options, double savedTargetHz)
        {
            if (options == null || options.Length == 0) return 0;
            if (double.IsNaN(savedTargetHz) || double.IsInfinity(savedTargetHz) || savedTargetHz <= 0.0)
            {
                return 0; // Native
            }

            // If savedTargetHz is at or above the current display's native rate, select Native.
            if (savedTargetHz >= options[0].EffectiveHz * 0.975)
            {
                return 0;
            }

            int bestIdx = 0;
            double bestDist = double.MaxValue;
            double logTarget = Math.Log(savedTargetHz);
            for (int i = 0; i < options.Length; i++)
            {
                double dist = Math.Abs(Math.Log(options[i].EffectiveHz) - logTarget);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }
    }

    public sealed class FrameRateEstimator
    {
        const int WindowSize = 45;
        const int MinSamplesToLock = 20;
        const double MinValidDtMs = 0.4;  // 2500 Hz upper sanity bound
        const double MaxValidDtMs = 50.0; // 20 Hz lower bound (ignore scene-load stalls)

        readonly double[] _dtWindow = new double[WindowSize];
        readonly double[] _sortScratch = new double[WindowSize];
        int _count;
        int _write;
        long _lastTicks;
        double _nominalHz;
        bool _hasMeasurement;

        public FrameRateEstimator(double fallbackRefreshHz)
        {
            _nominalHz = RefreshRateLadder.SnapNominalRefreshRate(fallbackRefreshHz > 0.0 ? fallbackRefreshHz : 60.0);
        }

        public double NominalHz { get { return _nominalHz; } }
        public bool HasMeasurement { get { return _hasMeasurement; } }

        public void Reset()
        {
            _count = 0;
            _write = 0;
            _lastTicks = 0L;
            _hasMeasurement = false;
        }

        public void RecordFrame(long hostTicksNow, long hostTicksPerSec)
        {
            if (hostTicksPerSec <= 0L) return;
            if (_lastTicks == 0L)
            {
                _lastTicks = hostTicksNow;
                return;
            }

            double dtMs = (hostTicksNow - _lastTicks) * 1000.0 / (double)hostTicksPerSec;
            _lastTicks = hostTicksNow;

            if (dtMs < MinValidDtMs || dtMs > MaxValidDtMs) return;

            _dtWindow[_write] = dtMs;
            _write = (_write + 1) % WindowSize;
            if (_count < WindowSize) _count++;

            if (_count >= MinSamplesToLock)
            {
                for (int i = 0; i < _count; i++) _sortScratch[i] = _dtWindow[i];
                Array.Sort(_sortScratch, 0, _count);
                double medianDt = _sortScratch[_count / 2];
                if (medianDt > 0.0)
                {
                    _nominalHz = RefreshRateLadder.SnapNominalRefreshRate(1000.0 / medianDt);
                    _hasMeasurement = true;
                }
            }
        }
    }
}

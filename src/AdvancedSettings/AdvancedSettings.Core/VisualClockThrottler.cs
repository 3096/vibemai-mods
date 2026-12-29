using System;

namespace AdvancedSettings.Core
{
    // Pure, per-side visual clock latch for throttling moving playfield note positions
    // independently for 1P and 2P without affecting input judgment or audio timing.
    public sealed class VisualClockThrottler
    {
        public const int SideCount = 2;
        const float BackwardSeekThresholdMs = 25.0f;

        readonly int[] _stride = new int[SideCount] { 1, 1 };
        readonly float[] _latchedMsec = new float[SideCount];
        readonly float[] _pendingFrameAdd = new float[SideCount];
        readonly float[] _appliedFrameAdd = new float[SideCount];
        readonly bool[] _isUpdateFrame = new bool[SideCount] { true, true };

        long _frameIndex = -1L;
        float _prevRealMsec = float.NaN;
        bool _hasLatched;

        public void SetSideStride(int side, int stride)
        {
            if (side < 0 || side >= SideCount) return;
            _stride[side] = stride < 1 ? 1 : stride;
        }

        public int GetSideStride(int side)
        {
            if (side < 0 || side >= SideCount) return 1;
            return _stride[side];
        }

        public bool IsSideThrottled(int side)
        {
            return side >= 0 && side < SideCount && _stride[side] > 1;
        }

        public bool IsAnyThrottled()
        {
            return _stride[0] > 1 || _stride[1] > 1;
        }

        public void ResetSong()
        {
            _frameIndex = -1L;
            _prevRealMsec = float.NaN;
            _hasLatched = false;
            for (int s = 0; s < SideCount; s++)
            {
                _latchedMsec[s] = 0f;
                _pendingFrameAdd[s] = 0f;
                _appliedFrameAdd[s] = 0f;
                _isUpdateFrame[s] = true;
            }
        }

        public void OnFrameAdvance(float realCurrentMsec, float gameFrameAdd)
        {
            if (float.IsNaN(realCurrentMsec) || float.IsInfinity(realCurrentMsec)) return;
            if (float.IsNaN(gameFrameAdd) || float.IsInfinity(gameFrameAdd) || gameFrameAdd < 0f)
            {
                gameFrameAdd = 0f;
            }

            bool backwardSeek = _hasLatched
                && !float.IsNaN(_prevRealMsec)
                && (realCurrentMsec + BackwardSeekThresholdMs < _prevRealMsec);

            if (!_hasLatched || backwardSeek)
            {
                _frameIndex = 0L;
                _hasLatched = true;
                _prevRealMsec = realCurrentMsec;
                for (int s = 0; s < SideCount; s++)
                {
                    _latchedMsec[s] = realCurrentMsec;
                    _pendingFrameAdd[s] = 0f;
                    _appliedFrameAdd[s] = gameFrameAdd;
                    _isUpdateFrame[s] = true;
                }
                return;
            }

            _prevRealMsec = realCurrentMsec;
            _frameIndex++;

            for (int s = 0; s < SideCount; s++)
            {
                int st = _stride[s];
                _pendingFrameAdd[s] += gameFrameAdd;
                if (st <= 1 || (_frameIndex % st) == 0L)
                {
                    _latchedMsec[s] = realCurrentMsec;
                    _isUpdateFrame[s] = true;
                    _appliedFrameAdd[s] = _pendingFrameAdd[s];
                    _pendingFrameAdd[s] = 0f;
                }
                else
                {
                    _isUpdateFrame[s] = false;
                    _appliedFrameAdd[s] = 0f;
                }
            }
        }

        public bool TryGetLatchedMsec(int side, out float msec)
        {
            msec = 0f;
            if (side < 0 || side >= SideCount || !_hasLatched || _stride[side] <= 1)
            {
                return false;
            }
            msec = _latchedMsec[side];
            return true;
        }

        public bool TryGetStarFrameAdd(int side, out float frameAdd)
        {
            frameAdd = 0f;
            if (side < 0 || side >= SideCount || !_hasLatched || _stride[side] <= 1)
            {
                return false;
            }
            frameAdd = _appliedFrameAdd[side];
            return true;
        }

        public bool IsUpdateFrame(int side)
        {
            if (side < 0 || side >= SideCount) return true;
            return _isUpdateFrame[side];
        }
    }
}

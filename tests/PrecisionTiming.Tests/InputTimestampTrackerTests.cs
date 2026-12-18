using PrecisionTiming.Core;
using Xunit;

namespace PrecisionTiming.Tests
{
    public sealed class InputTimestampTrackerTests
    {
        [Fact]
        public void FrameBoundaryStraddle_Eliminates16msQuantizationJump()
        {
            var tracker = new InputTimestampTracker();
            var btn = new bool[2, 2, 8];
            var touch = new bool[2, 2, 34];

            // Hit 1 arrives 0.2 ms BEFORE the 1000.0 ms frame boundary -> seen in frame at 1000.0 ms.
            tracker.RecordButtonEdge(0, 0, 999.8f, InputTimestampSource.AdxHid);
            btn[1, 0, 0] = true;
            tracker.OnFrameShift(1000.0f, btn, touch); // enters frame1
            btn[1, 0, 0] = false;
            tracker.OnFrameShift(1016.667f, btn, touch); // shifts into frame0 (judged here)

            Assert.True(tracker.TryResolveButtonNote(0, 0, true, false, 0f, out float hit1Msec, out var src1));
            Assert.Equal(InputTimestampSource.AdxHid, src1);

            // Hit 2 arrives 0.2 ms AFTER the 1500.0 ms frame boundary -> caught on next frame (1516.667 ms).
            tracker.RecordButtonEdge(0, 0, 1500.2f, InputTimestampSource.AdxHid);
            tracker.OnFrameShift(1500.0f, btn, touch); // game hasn't seen it yet; edge must NOT be pruned
            btn[1, 0, 0] = true;
            tracker.OnFrameShift(1516.667f, btn, touch); // enters frame1
            btn[1, 0, 0] = false;
            tracker.OnFrameShift(1533.333f, btn, touch); // shifts into frame0

            Assert.True(tracker.TryResolveButtonNote(0, 0, true, false, 0f, out float hit2Msec, out var src2));
            Assert.Equal(InputTimestampSource.AdxHid, src2);

            // Stock 60 FPS would measure 1533.333 - 1016.667 = 516.667 ms (+16.67 ms jump).
            // Tracker preserves the true 500.4 ms physical delta.
            Assert.Equal(500.4f, hit2Msec - hit1Msec, 3);
            Assert.Equal(999.8f + InputTimestampTracker.StockMeanFrameDelayMs, hit1Msec, 3);
        }

        [Fact]
        public void RaceBetweenJvsPollAndFrameShift_PreservesEdgeForNextFrame()
        {
            var tracker = new InputTimestampTracker();
            var btn = new bool[2, 2, 8];
            var touch = new bool[2, 2, 34];

            // Async thread timestamps edge at 2000.1 ms, after JVS polled false for frame 2000.0 ms.
            tracker.RecordButtonEdge(0, 3, 2000.1f, InputTimestampSource.RawKeyboard);
            tracker.OnFrameShift(2000.0f, btn, touch); // game saw false

            // Next frame game sees true -> edge must still be popped from queue.
            btn[1, 0, 3] = true;
            tracker.OnFrameShift(2016.667f, btn, touch);
            btn[1, 0, 3] = false;
            tracker.OnFrameShift(2033.333f, btn, touch);

            Assert.True(tracker.TryResolveButtonNote(0, 3, true, false, -1.5f, out float effMsec, out var src));
            Assert.Equal(InputTimestampSource.RawKeyboard, src);
            Assert.Equal(2000.1f + InputTimestampTracker.StockMeanFrameDelayMs - 1.5f, effMsec, 3);
        }

        [Fact]
        public void StaleEdgesOlderThanMaxEdgeAge_ArePruned()
        {
            var tracker = new InputTimestampTracker();
            var btn = new bool[2, 2, 8];
            var touch = new bool[2, 2, 34];

            tracker.RecordButtonEdge(1, 2, 1000.0f, InputTimestampSource.AdxHid);
            // Advance > 80 ms without game seeing the button press.
            tracker.OnFrameShift(1100.0f, btn, touch);

            btn[1, 1, 2] = true;
            tracker.OnFrameShift(1116.667f, btn, touch);
            btn[1, 1, 2] = false;
            tracker.OnFrameShift(1133.333f, btn, touch);

            Assert.False(tracker.TryResolveButtonNote(1, 2, true, false, 0f, out _, out var src));
            Assert.Equal(InputTimestampSource.None, src);
        }

        [Fact]
        public void ButtonAndTouchA_PicksEarliestValidTimestamp()
        {
            var tracker = new InputTimestampTracker();
            var btn = new bool[2, 2, 8];
            var touch = new bool[2, 2, 34];

            tracker.RecordButtonEdge(0, 4, 3005.0f, InputTimestampSource.AdxHid);
            tracker.RecordTouchEdge(0, 4, 3001.2f, InputTimestampSource.SerialTouch);

            btn[1, 0, 4] = true;
            touch[1, 0, 4] = true;
            tracker.OnFrameShift(3016.667f, btn, touch);
            btn[1, 0, 4] = false;
            touch[1, 0, 4] = false;
            tracker.OnFrameShift(3033.333f, btn, touch);

            Assert.True(tracker.TryResolveButtonNote(0, 4, true, true, 0f, out float effMsec, out var src));
            Assert.Equal(InputTimestampSource.SerialTouch, src);
            Assert.Equal(3001.2f + InputTimestampTracker.StockMeanFrameDelayMs, effMsec, 3);
        }

        [Fact]
        public void TouchAreaC_PicksEarliestBetweenC1AndC2()
        {
            var tracker = new InputTimestampTracker();
            var btn = new bool[2, 2, 8];
            var touch = new bool[2, 2, 34];

            tracker.RecordTouchEdge(0, InputTimestampTracker.AreaC1, 4008.0f, InputTimestampSource.SerialTouch);
            tracker.RecordTouchEdge(0, InputTimestampTracker.AreaC2, 4003.5f, InputTimestampSource.SerialTouch);

            touch[1, 0, InputTimestampTracker.AreaC1] = true;
            touch[1, 0, InputTimestampTracker.AreaC2] = true;
            tracker.OnFrameShift(4016.667f, btn, touch);
            touch[1, 0, InputTimestampTracker.AreaC1] = false;
            touch[1, 0, InputTimestampTracker.AreaC2] = false;
            tracker.OnFrameShift(4033.333f, btn, touch);

            Assert.True(tracker.TryResolveTouchNote(0, InputTimestampTracker.AreaC1, isAreaC: true, 0f, out float effMsec, out var src));
            Assert.Equal(InputTimestampSource.SerialTouch, src);
            Assert.Equal(4003.5f + InputTimestampTracker.StockMeanFrameDelayMs, effMsec, 3);
        }

        [Fact]
        public void ShortTag_MapsAllSources()
        {
            Assert.Equal("HID", InputTimestampTracker.ShortTag(InputTimestampSource.AdxHid));
            Assert.Equal("TP", InputTimestampTracker.ShortTag(InputTimestampSource.SerialTouch));
            Assert.Equal("KB", InputTimestampTracker.ShortTag(InputTimestampSource.RawKeyboard));
            Assert.Equal("", InputTimestampTracker.ShortTag(InputTimestampSource.None));
        }
    }
}

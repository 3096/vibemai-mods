using NoteRefreshRate.Core;
using Xunit;

namespace NoteRefreshRate.Tests;

public sealed class VisualClockThrottlerTests
{
    [Fact]
    public void IndependentSides_1PNative_2P60HzOn120Hz()
    {
        var throttler = new VisualClockThrottler();
        throttler.SetSideStride(0, 1); // 1P = Native (120 Hz)
        throttler.SetSideStride(1, 2); // 2P = 60 Hz on 120 Hz

        const float dtMs = 1000f / 120f;
        const float frameAdd = 0.5f; // 60/120

        // Frame 0: initial latch
        throttler.OnFrameAdvance(1000f, frameAdd);
        Assert.False(throttler.TryGetLatchedMsec(0, out _));
        Assert.True(throttler.TryGetLatchedMsec(1, out float p2F0));
        Assert.Equal(1000f, p2F0, 3);
        Assert.True(throttler.IsUpdateFrame(1));
        Assert.True(throttler.TryGetStarFrameAdd(1, out float starF0));
        Assert.Equal(0.5f, starF0, 4);

        // Frame 1: 2P holds frame 0 timestamp and 0 star rotation
        throttler.OnFrameAdvance(1000f + dtMs, frameAdd);
        Assert.False(throttler.IsUpdateFrame(1));
        Assert.True(throttler.TryGetLatchedMsec(1, out float p2F1));
        Assert.Equal(1000f, p2F1, 3);
        Assert.True(throttler.TryGetStarFrameAdd(1, out float starF1));
        Assert.Equal(0f, starF1, 4);

        // Frame 2: 2P advances to frame 2 timestamp and releases accumulated 1.0 star rotation
        throttler.OnFrameAdvance(1000f + 2f * dtMs, frameAdd);
        Assert.True(throttler.IsUpdateFrame(1));
        Assert.True(throttler.TryGetLatchedMsec(1, out float p2F2));
        Assert.Equal(1000f + 2f * dtMs, p2F2, 3);
        Assert.True(throttler.TryGetStarFrameAdd(1, out float starF2));
        Assert.Equal(1.0f, starF2, 4);
    }

    [Fact]
    public void Stride4_AccumulatesExactStarRotationOverFullCycle()
    {
        var throttler = new VisualClockThrottler();
        throttler.SetSideStride(0, 4); // 30 Hz on 120 Hz

        const float dtMs = 1000f / 120f;
        const float frameAdd = 0.5f;

        float totalStarApplied = 0f;
        float totalStarNative = 0f;
        int updateFrames = 0;

        // Run 1 + 12 frames (3 full stride-4 cycles after frame 0)
        for (int f = 0; f <= 12; f++)
        {
            throttler.OnFrameAdvance(500f + f * dtMs, frameAdd);
            totalStarNative += frameAdd;
            Assert.True(throttler.TryGetStarFrameAdd(0, out float applied));
            totalStarApplied += applied;
            if (throttler.IsUpdateFrame(0)) updateFrames++;
        }

        Assert.Equal(4, updateFrames); // frames 0, 4, 8, 12
        Assert.Equal(totalStarNative, totalStarApplied, 4);
    }

    [Fact]
    public void BackwardSeek_ImmediatelyReLatchesBothSides()
    {
        var throttler = new VisualClockThrottler();
        throttler.SetSideStride(0, 8);
        throttler.SetSideStride(1, 16);

        throttler.OnFrameAdvance(5000f, 0.5f);
        throttler.OnFrameAdvance(5008.33f, 0.5f);
        Assert.False(throttler.IsUpdateFrame(0));
        Assert.False(throttler.IsUpdateFrame(1));

        // Practice mode jumps backward to 2000 ms
        throttler.OnFrameAdvance(2000f, 0.5f);
        Assert.True(throttler.IsUpdateFrame(0));
        Assert.True(throttler.IsUpdateFrame(1));
        Assert.True(throttler.TryGetLatchedMsec(0, out float p1));
        Assert.True(throttler.TryGetLatchedMsec(1, out float p2));
        Assert.Equal(2000f, p1, 3);
        Assert.Equal(2000f, p2, 3);
    }
}

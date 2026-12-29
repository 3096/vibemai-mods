using AdvancedSettings.Core;
using Xunit;

namespace AdvancedSettings.Tests;

public sealed class VisualClockThrottlerTests
{
    [Fact]
    public void IndependentSides_1PNative_2P60HzOn120Hz()
    {
        var throttler = new VisualClockThrottler();
        throttler.SetSideStride(0, 1);
        throttler.SetSideStride(1, 2);

        const float dtMs = 1000f / 120f;
        const float frameAdd = 0.5f;

        throttler.OnFrameAdvance(1000f, frameAdd);
        Assert.False(throttler.TryGetLatchedMsec(0, out _));
        Assert.True(throttler.TryGetLatchedMsec(1, out float p2F0));
        Assert.Equal(1000f, p2F0, 3);
        Assert.True(throttler.IsUpdateFrame(1));
        Assert.True(throttler.TryGetStarFrameAdd(1, out float starF0));
        Assert.Equal(0.5f, starF0, 4);

        throttler.OnFrameAdvance(1000f + dtMs, frameAdd);
        Assert.False(throttler.IsUpdateFrame(1));
        Assert.True(throttler.TryGetLatchedMsec(1, out float p2F1));
        Assert.Equal(1000f, p2F1, 3);
        Assert.True(throttler.TryGetStarFrameAdd(1, out float starF1));
        Assert.Equal(0f, starF1, 4);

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
        throttler.SetSideStride(0, 4);

        const float dtMs = 1000f / 120f;
        const float frameAdd = 0.5f;

        float totalStarApplied = 0f;
        float totalStarNative = 0f;
        int updateFrames = 0;

        for (int f = 0; f <= 12; f++)
        {
            throttler.OnFrameAdvance(500f + f * dtMs, frameAdd);
            totalStarNative += frameAdd;
            Assert.True(throttler.TryGetStarFrameAdd(0, out float applied));
            totalStarApplied += applied;
            if (throttler.IsUpdateFrame(0)) updateFrames++;
        }

        Assert.Equal(4, updateFrames);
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

        throttler.OnFrameAdvance(2000f, 0.5f);
        Assert.True(throttler.IsUpdateFrame(0));
        Assert.True(throttler.IsUpdateFrame(1));
        Assert.True(throttler.TryGetLatchedMsec(0, out float p1));
        Assert.True(throttler.TryGetLatchedMsec(1, out float p2));
        Assert.Equal(2000f, p1, 3);
        Assert.Equal(2000f, p2, 3);
    }
}

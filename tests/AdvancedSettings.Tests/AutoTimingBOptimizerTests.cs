using System;
using System.IO;
using AdvancedSettings.Core;
using Xunit;

namespace AdvancedSettings.Tests;

public sealed class AutoTimingBOptimizerTests
{
    const float FrameMs = AutoTimingBOptimizer.FrameMs;
    const float AdjMs = AutoTimingBOptimizer.JudgeAdjustMs;

    static RecordedNoteJudge MakeTap(int idx, float offsetFramesFromCenter)
    {
        return new RecordedNoteJudge
        {
            NoteIndex = idx,
            ScoreType = ScoreTypeId.Tap,
            Kind = NoteRecordKind.Standard,
            JudgeType = JudgeTypeId.Tap,
            InitialTiming = JudgeTimingId.Critical,
            RawDiffMs = AdjMs + offsetFramesFromCenter * FrameMs
        };
    }

    static RecordedNoteJudge MakeBreak(int idx, float offsetFramesFromCenter)
    {
        return new RecordedNoteJudge
        {
            NoteIndex = idx,
            ScoreType = ScoreTypeId.Break,
            Kind = NoteRecordKind.Standard,
            JudgeType = JudgeTypeId.Break,
            InitialTiming = JudgeTimingId.Critical,
            RawDiffMs = AdjMs + offsetFramesFromCenter * FrameMs
        };
    }

    [Fact]
    public void FindOptimal_ShiftsLatePlayerToAchieveFull101Percent()
    {
        // Player consistently hits +1.2 frames late across 8 Taps and 2 Breaks.
        // At Timing B = 0.0: Breaks are LatePerfect (2500+75) or LatePerfect2nd (2500+50) -> < 101%.
        // At Timing B = +1.2: Every Tap and Break is centered in Critical -> 101.0000% and max DX.
        var notes = new RecordedNoteJudge[10];
        for (int i = 0; i < 8; i++) notes[i] = MakeTap(i, 1.2f);
        notes[8] = MakeBreak(8, 1.2f);
        notes[9] = MakeBreak(9, 1.2f);

        uint allPerfectScore = 8u * 500u + 2u * 2500u; // 9000
        uint breakBonusScore = 2u * 100u;              // 200

        AutoTimingBResult res = AutoTimingBOptimizer.FindOptimal(
            notes,
            allPerfectScore,
            breakBonusScore,
            -2.0f,
            2.0f,
            0.1f,
            0.0f,
            FastLateRule.AllNonCritical);

        Assert.Equal(1.2f, res.BestFrame, 3);
        Assert.Equal(1010000, res.Best.AchievementInt);
        Assert.True(res.Best.AchievementInt > res.Baseline.AchievementInt);
        Assert.Equal(30u, res.Best.DxScore);
        Assert.Equal(0u, res.Best.Fast);
        Assert.Equal(0u, res.Best.Late);
        Assert.Equal(10u, res.Best.MaxCombo);
    }

    [Fact]
    public void FindOptimal_Maximizes101PercentOverRawMeanWhenBreakWeightsDominate()
    {
        // 4 Taps hit at +0.0 frames (well inside +/-3f Perfect window even at +1.0 -> 500 pts),
        // 1 Break hit at +1.5 frames (at 0.0 -> LatePerfect2nd 2500+50; at +1.5 -> Critical 2500+100!).
        // Optimal 101% score must prioritize centering the Break into Critical (+0.5% bonus gain)
        // while keeping all 4 Taps in Perfect (+/-3f)!
        var notes = new[]
        {
            MakeTap(0, 0.0f),
            MakeTap(1, 0.0f),
            MakeTap(2, 0.0f),
            MakeTap(3, 0.0f),
            MakeBreak(4, 1.5f)
        };

        uint allPerfectScore = 4u * 500u + 2500u; // 4500
        uint breakBonusScore = 100u;

        AutoTimingBResult res = AutoTimingBOptimizer.FindOptimal(
            notes,
            allPerfectScore,
            breakBonusScore,
            -2.0f,
            2.0f,
            0.1f,
            0.0f,
            FastLateRule.GreatGoodAndBreakPerfect);

        // At +0.5..+2.0 the Break becomes Critical (<= +1.0f inclusive -> 101.0000%).
        // Among those, +0.5..+0.9 keeps all 4 Taps in Critical too (DX = 15), and +0.5 is closest to the mean (+0.3).
        Assert.Equal(1010000, res.Best.AchievementInt);
        Assert.Equal(15u, res.Best.DxScore);
        Assert.Equal(0.5f, res.BestFrame, 3);
    }

    [Fact]
    public void EvaluateHold_AppliesReleasePenaltyToRejudgedHead()
    {
        // Hold duration 1000 ms (effective = 1000 - 300 = 700 ms).
        // Released 280 ms -> ceil(280 / 700 * 100) = 40% -> bucket 2 (<= 67%).
        // Head pressed at +2.5f: at Timing B = 0.0 -> LatePerfect2nd -> HoldJudgeParam[2][9] = LateGreat.
        // At Timing B = +2.0 -> head is +0.5f (Critical) -> HoldJudgeParam[2][7] = LateGreat.
        // Wait: if held cleanly (0 ms release, bucket 0):
        //   At Timing B = 0.0 -> head is +3.5f (LateGreat) -> HoldJudgeParam[0][10] = LateGreat (800).
        //   At Timing B = +2.0 -> head is +1.5f (LatePerfect) -> HoldJudgeParam[0][8] = LatePerfect (1000).
        var cleanHold = new RecordedNoteJudge
        {
            NoteIndex = 0,
            ScoreType = ScoreTypeId.Hold,
            Kind = NoteRecordKind.Hold,
            JudgeType = JudgeTypeId.Tap,
            HeadWasPressed = true,
            RawDiffMs = AdjMs + 3.5f * FrameMs,
            HoldTimeMs = 1000f,
            HoldReleaseTimeMs = 0f,
            BodyOn = true,
            IsTouchHold = false
        };

        Assert.Equal(JudgeTimingId.LateGreat, AutoTimingBOptimizer.EvaluateNote(cleanHold, 0.0f));
        Assert.Equal(JudgeTimingId.LatePerfect, AutoTimingBOptimizer.EvaluateNote(cleanHold, 2.0f));

        // Missed head stays TooLate regardless of candidate Timing B
        var missedHeadHold = cleanHold;
        missedHeadHold.HeadWasPressed = false;
        missedHeadHold.BodyOn = false;
        Assert.Equal(JudgeTimingId.TooLate, AutoTimingBOptimizer.EvaluateNote(missedHeadHold, 2.0f));
    }

    [Fact]
    public void EvaluateSlide_ClampsTooFastToFastGoodAndRespectsLastWaitMargin()
    {
        var slide = new RecordedNoteJudge
        {
            NoteIndex = 0,
            ScoreType = ScoreTypeId.Slide,
            Kind = NoteRecordKind.Slide,
            JudgeType = JudgeTypeId.SlideOut,
            RawDiffMs = -1000f, // Very early completion
            SlideLastWaitTimeMs = 100f
        };

        Assert.Equal(JudgeTimingId.FastGood, AutoTimingBOptimizer.EvaluateNote(slide, 0.0f));

        // Right inside Critical window (center at +50 ms)
        slide.RawDiffMs = AdjMs;
        Assert.Equal(JudgeTimingId.Critical, AutoTimingBOptimizer.EvaluateNote(slide, 0.0f));
    }

    [Fact]
    public void FixedUnpressedMiss_NeverTurnsIntoHit()
    {
        var notes = new[]
        {
            new RecordedNoteJudge
            {
                NoteIndex = 0,
                ScoreType = ScoreTypeId.Tap,
                Kind = NoteRecordKind.Fixed,
                InitialTiming = JudgeTimingId.TooLate
            }
        };

        AutoTimingBResult res = AutoTimingBOptimizer.FindOptimal(
            notes,
            500u,
            0u,
            -2.0f,
            2.0f,
            0.1f,
            0.4f,
            FastLateRule.GreatAndGood);

        Assert.Equal(0, res.OptimizableNoteCount);
        Assert.Equal(0.4f, res.BestFrame, 3);
        Assert.Equal(0, res.Best.AchievementInt);
    }

    [Fact]
    public void Store_PersistsAutoFlagLastTimingAndChartSpecificTimingsAcrossSessions()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "adv-atb-tests-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(tempDir, "auto_timing_b.txt");
        try
        {
            var store = new AutoTimingBStore();
            store.SetAutoEnabled(100001UL, true);
            store.RecordChartResult(100001UL, 854, 3, 0.4f);
            store.RecordChartResult(100001UL, 11023, 3, -0.3f);
            store.SaveFile(file);

            // Simulate next play session reload
            var reloaded = new AutoTimingBStore();
            reloaded.LoadFile(file);

            Assert.True(reloaded.GetAutoEnabled(100001UL, false));
            Assert.False(reloaded.GetAutoEnabled(999999UL, false));
            Assert.True(reloaded.TryGetLastTiming(100001UL, out float lastSaved));
            Assert.Equal(-0.3f, lastSaved, 3);
            Assert.False(reloaded.TryGetLastTiming(999999UL, out _));

            // Played chart uses its own saved timing
            float f854 = reloaded.ResolveTimingForChart(100001UL, 854, 3, out bool isChart854);
            Assert.True(isChart854);
            Assert.Equal(0.4f, f854, 3);

            // Different difficulty on same song is unplayed -> falls back to last played chart (-0.3)
            float f854Exp = reloaded.ResolveTimingForChart(100001UL, 854, 2, out bool isChartExp);
            Assert.False(isChartExp);
            Assert.Equal(-0.3f, f854Exp, 3);

            // Brand new song -> falls back to last played chart (-0.3)
            float fNew = reloaded.ResolveTimingForChart(100001UL, 55555, 3, out bool isChartNew);
            Assert.False(isChartNew);
            Assert.Equal(-0.3f, fNew, 3);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}

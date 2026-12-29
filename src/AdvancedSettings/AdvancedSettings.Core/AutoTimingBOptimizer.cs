using System;
using System.Collections.Generic;
using System.Globalization;

namespace AdvancedSettings.Core
{
    // Mirrors NoteScore.EScoreType verbatim.
    public enum ScoreTypeId
    {
        Tap = 0,
        Hold = 1,
        Slide = 2,
        Break = 3,
        Touch = 4,
        BreakBonus = 5,
        End = 6
    }

    // Mirrors NoteJudge.EJudgeType verbatim.
    public enum JudgeTypeId
    {
        Tap = 0,
        HoldOut = 1,
        SlideOut = 2,
        Touch = 3,
        ExTap = 4,
        Break = 5,
        End = 6
    }

    // Mirrors NoteJudge.ETiming verbatim.
    public enum JudgeTimingId
    {
        TooFast = 0,
        FastGood = 1,
        FastGreat3rd = 2,
        FastGreat2nd = 3,
        FastGreat = 4,
        FastPerfect2nd = 5,
        FastPerfect = 6,
        Critical = 7,
        LatePerfect = 8,
        LatePerfect2nd = 9,
        LateGreat = 10,
        LateGreat2nd = 11,
        LateGreat3rd = 12,
        LateGood = 13,
        TooLate = 14,
        End = 15
    }

    public enum NoteRecordKind
    {
        Fixed = 0,
        Standard = 1,
        Hold = 2,
        Slide = 3
    }

    // Mirrors the Fast/Late counting branches in GameScoreList.SetResult (by OptionDispjudgeID).
    public enum FastLateRule
    {
        GreatAndGood = 0,
        AllNonCritical = 1,
        GreatGoodAndBreakPerfect = 2,
        BreakOnlyNonCritical = 3
    }

    public struct RecordedNoteJudge
    {
        public int NoteIndex;
        public ScoreTypeId ScoreType;
        public NoteRecordKind Kind;
        public JudgeTypeId JudgeType;
        public JudgeTimingId InitialTiming;

        // Raw _fMsec passed into NoteJudge.GetJudgeTiming / GetSlideJudgeTiming BEFORE subtracting optionJudgeTiming.
        public float RawDiffMs;

        // Hold-specific fields (for HoldNote, BreakHoldNote, TouchHoldC).
        public bool HeadWasPressed;
        public float HoldTimeMs;
        public float HoldReleaseTimeMs;
        public bool BodyOn;
        public bool IsTouchHold;

        // Slide-specific fields (for SlideRoot, SlideFan).
        public float SlideLastWaitTimeMs;

        public bool IsOptimizable
        {
            get
            {
                if (Kind == NoteRecordKind.Standard || Kind == NoteRecordKind.Slide) return true;
                if (Kind == NoteRecordKind.Hold && HeadWasPressed) return true;
                return false;
            }
        }
    }

    public struct CandidateEvaluation
    {
        public float TimingFrame;
        public decimal Achievement;
        public int AchievementInt;
        public uint NormalScore;
        public uint BonusScore;
        public uint DxScore;
        public uint Combo;
        public uint MaxCombo;
        public uint Fast;
        public uint Late;
        public double SumSquaredErrorMs;
    }

    public sealed class AutoTimingBResult
    {
        public float BestFrame;
        public CandidateEvaluation Baseline;
        public CandidateEvaluation Best;
        public JudgeTimingId[] RejudgedTimings;
        public int OptimizableNoteCount;
    }

    // Pure-logic re-judging & scoring engine matching Sinmai's NoteJudge, NoteScore, and GameScoreList verbatim.
    public static class AutoTimingBOptimizer
    {
        public const float FrameMs = 16.666666f;
        public const float JudgeAdjustMs = 50.0f;
        public const float JudgeHoldHeadFrame = 50.0f + JudgeAdjustMs;
        public const float JudgeHoldTailFrame = 150.0f + JudgeAdjustMs;
        public const float JudgeTouchHoldHeadFrame = 200.0f + JudgeAdjustMs;
        public const float JudgeTouchHoldTailFrame = 150.0f + JudgeAdjustMs;

        static readonly float[][] JudgeParamTbl = BuildJudgeParamTable();

        static readonly int[] HoldJudgePercent = new int[] { 0, 33, 67, 95, 100 };

        static readonly JudgeTimingId[][] HoldJudgeParam = new JudgeTimingId[][]
        {
            new JudgeTimingId[]
            {
                JudgeTimingId.FastGood, JudgeTimingId.FastGreat, JudgeTimingId.FastGreat, JudgeTimingId.FastGreat, JudgeTimingId.FastGreat,
                JudgeTimingId.FastPerfect, JudgeTimingId.FastPerfect, JudgeTimingId.Critical, JudgeTimingId.LatePerfect, JudgeTimingId.LatePerfect,
                JudgeTimingId.LateGreat, JudgeTimingId.LateGreat, JudgeTimingId.LateGreat, JudgeTimingId.LateGreat, JudgeTimingId.LateGood
            },
            new JudgeTimingId[]
            {
                JudgeTimingId.FastGood, JudgeTimingId.FastGreat, JudgeTimingId.FastGreat, JudgeTimingId.FastGreat, JudgeTimingId.FastGreat,
                JudgeTimingId.FastPerfect, JudgeTimingId.FastPerfect, JudgeTimingId.LatePerfect, JudgeTimingId.LatePerfect, JudgeTimingId.LatePerfect,
                JudgeTimingId.LateGreat, JudgeTimingId.LateGreat, JudgeTimingId.LateGreat, JudgeTimingId.LateGreat, JudgeTimingId.LateGood
            },
            new JudgeTimingId[]
            {
                JudgeTimingId.FastGood, JudgeTimingId.FastGood, JudgeTimingId.FastGreat, JudgeTimingId.FastGreat, JudgeTimingId.FastGreat,
                JudgeTimingId.FastGreat, JudgeTimingId.FastGreat, JudgeTimingId.LateGreat, JudgeTimingId.LateGreat, JudgeTimingId.LateGreat,
                JudgeTimingId.LateGreat, JudgeTimingId.LateGreat, JudgeTimingId.LateGreat, JudgeTimingId.LateGood, JudgeTimingId.LateGood
            },
            new JudgeTimingId[]
            {
                JudgeTimingId.FastGood, JudgeTimingId.FastGood, JudgeTimingId.FastGood, JudgeTimingId.FastGood, JudgeTimingId.FastGood,
                JudgeTimingId.FastGood, JudgeTimingId.FastGood, JudgeTimingId.LateGood, JudgeTimingId.LateGood, JudgeTimingId.LateGood,
                JudgeTimingId.LateGood, JudgeTimingId.LateGood, JudgeTimingId.LateGood, JudgeTimingId.LateGood, JudgeTimingId.LateGood
            },
            new JudgeTimingId[]
            {
                JudgeTimingId.TooFast, JudgeTimingId.FastGood, JudgeTimingId.FastGood, JudgeTimingId.FastGood, JudgeTimingId.FastGood,
                JudgeTimingId.FastGood, JudgeTimingId.FastGood, JudgeTimingId.LateGood, JudgeTimingId.LateGood, JudgeTimingId.LateGood,
                JudgeTimingId.LateGood, JudgeTimingId.LateGood, JudgeTimingId.LateGood, JudgeTimingId.LateGood, JudgeTimingId.TooLate
            }
        };

        static readonly uint[][] JudgeScoreTbl = new uint[][]
        {
            new uint[] { 0u, 250u, 400u, 400u, 400u, 500u, 500u, 500u, 500u, 500u, 400u, 400u, 400u, 250u, 0u },
            new uint[] { 0u, 500u, 800u, 800u, 800u, 1000u, 1000u, 1000u, 1000u, 1000u, 800u, 800u, 800u, 500u, 0u },
            new uint[] { 0u, 750u, 1200u, 1200u, 1200u, 1500u, 1500u, 1500u, 1500u, 1500u, 1200u, 1200u, 1200u, 750u, 0u },
            new uint[] { 0u, 1000u, 1250u, 1500u, 2000u, 2500u, 2500u, 2500u, 2500u, 2500u, 2000u, 1500u, 1250u, 1000u, 0u },
            new uint[] { 0u, 250u, 400u, 400u, 400u, 500u, 500u, 500u, 500u, 500u, 400u, 400u, 400u, 250u, 0u },
            new uint[] { 0u, 30u, 40u, 40u, 40u, 50u, 75u, 100u, 75u, 50u, 40u, 40u, 40u, 30u, 0u }
        };

        static float[][] BuildJudgeParamTable()
        {
            float[][] rawFrames = new float[][]
            {
                new float[] { -9f, -6f, -5f, -4f, -3f, -2f, -1f, 0f, 1f, 2f, 3f, 4f, 5f, 6f, 9f },
                new float[] { -9f, -6f, -5f, -4f, -3f, -2f, -1f, 0f, 1f, 4f, 8f, 9f, 10f, 11f, 14f },
                new float[] { -36f, -26f, -22f, -18f, -14f, -14f, -14f, 0f, 14f, 14f, 14f, 16f, 22f, 26f, 36f },
                new float[] { -9f, -9f, -9f, -9f, -9f, -9f, -9f, 0f, 9f, 10.5f, 12f, 13f, 14f, 15f, 18f },
                new float[] { -9f, -9f, -9f, -9f, -9f, -9f, -9f, 0f, 9f, 9f, 9f, 9f, 9f, 9f, 9f },
                new float[] { -9f, -6f, -5f, -4f, -3f, -2f, -1f, 0f, 1f, 2f, 3f, 4f, 5f, 6f, 9f }
            };

            float[][] tbl = new float[rawFrames.Length][];
            for (int t = 0; t < rawFrames.Length; t++)
            {
                tbl[t] = new float[15];
                for (int i = 0; i < 15; i++)
                {
                    tbl[t][i] = rawFrames[t][i] * FrameMs + JudgeAdjustMs;
                }
            }
            return tbl;
        }

        public static string FormatTimingFrame(float frame)
        {
            if (float.IsNaN(frame) || float.IsInfinity(frame)) return "0.0";
            double r = Math.Round(frame, 1);
            if (Math.Abs(r) < 0.05) return "0.0";
            string s = r.ToString("0.0", CultureInfo.InvariantCulture);
            return r > 0.0 ? ("+" + s) : s;
        }

        public static JudgeTimingId EvaluateJudgeTiming(float rawDiffMs, float optionJudgeTimingFrame, JudgeTypeId type)
        {
            int ti = (int)type;
            if (ti < 0 || ti >= JudgeParamTbl.Length) ti = 0;
            float[] tbl = JudgeParamTbl[ti];

            float f = rawDiffMs - optionJudgeTimingFrame * FrameMs;
            if (type == JudgeTypeId.SlideOut)
            {
                f += JudgeAdjustMs;
            }

            if (f < tbl[0]) return JudgeTimingId.TooFast;
            if (f < tbl[1]) return JudgeTimingId.FastGood;
            if (f < tbl[2]) return JudgeTimingId.FastGreat3rd;
            if (f < tbl[3]) return JudgeTimingId.FastGreat2nd;
            if (f < tbl[4]) return JudgeTimingId.FastGreat;
            if (f < tbl[5]) return JudgeTimingId.FastPerfect2nd;
            if (f < tbl[6]) return JudgeTimingId.FastPerfect;
            if (f <= tbl[8]) return JudgeTimingId.Critical;
            if (f <= tbl[9]) return JudgeTimingId.LatePerfect;
            if (f <= tbl[10]) return JudgeTimingId.LatePerfect2nd;
            if (f <= tbl[11]) return JudgeTimingId.LateGreat;
            if (f <= tbl[12]) return JudgeTimingId.LateGreat2nd;
            if (f <= tbl[13]) return JudgeTimingId.LateGreat3rd;
            if (f <= tbl[14]) return JudgeTimingId.LateGood;
            return JudgeTimingId.TooLate;
        }

        public static JudgeTimingId EvaluateSlideJudgeTiming(
            float rawDiffMs,
            float optionJudgeTimingFrame,
            JudgeTypeId type,
            float lastWaitTimeForJudge)
        {
            float[] tbl = JudgeParamTbl[(int)JudgeTypeId.SlideOut];
            float halfMargin = lastWaitTimeForJudge / 4f;
            float lo = tbl[6] - halfMargin;
            float hi = tbl[8] + halfMargin;
            float min = tbl[0];
            float max = tbl[14];
            float check = rawDiffMs - optionJudgeTimingFrame * FrameMs;

            JudgeTimingId result;
            if (type == JudgeTypeId.SlideOut
                && lo <= check && check <= hi
                && min <= check && check <= max)
            {
                result = JudgeTimingId.Critical;
            }
            else
            {
                result = EvaluateJudgeTiming(rawDiffMs, optionJudgeTimingFrame, JudgeTypeId.SlideOut);
            }

            // Mirrors SlideRoot.Judge(): TooFast on a completed slide is clamped to FastGood.
            if (result == JudgeTimingId.TooFast)
            {
                result = JudgeTimingId.FastGood;
            }
            return result;
        }

        public static JudgeTimingId EvaluateHoldTotal(
            float holdTimeMs,
            float holdReleaseTimeMs,
            JudgeTimingId headTiming,
            bool bodyOn,
            bool isTouchHold)
        {
            int hi = (int)headTiming;
            if (hi < 0 || hi > 14) return JudgeTimingId.TooLate;

            float headGrace = isTouchHold ? JudgeTouchHoldHeadFrame : JudgeHoldHeadFrame;
            if (holdTimeMs <= headGrace + JudgeHoldTailFrame)
            {
                return headTiming;
            }

            float effectiveHoldTime = holdTimeMs - (headGrace + JudgeHoldTailFrame);
            if (!bodyOn)
            {
                return HoldJudgeParam[4][hi];
            }

            int pct = (int)Math.Ceiling((double)(holdReleaseTimeMs / effectiveHoldTime * 100f));
            if (pct > 100) pct = 100;
            if (pct < 0) pct = 0;

            for (int i = 0; i < HoldJudgePercent.Length; i++)
            {
                if (HoldJudgePercent[i] >= pct)
                {
                    return HoldJudgeParam[i][hi];
                }
            }
            return HoldJudgeParam[4][hi];
        }

        public static JudgeTimingId EvaluateNote(RecordedNoteJudge rec, float candidateFrame)
        {
            switch (rec.Kind)
            {
                case NoteRecordKind.Standard:
                    return EvaluateJudgeTiming(rec.RawDiffMs, candidateFrame, rec.JudgeType);

                case NoteRecordKind.Hold:
                {
                    JudgeTimingId head = rec.HeadWasPressed
                        ? EvaluateJudgeTiming(rec.RawDiffMs, candidateFrame, rec.JudgeType)
                        : JudgeTimingId.TooLate;
                    return EvaluateHoldTotal(
                        rec.HoldTimeMs,
                        rec.HoldReleaseTimeMs,
                        head,
                        rec.BodyOn,
                        rec.IsTouchHold);
                }

                case NoteRecordKind.Slide:
                    return EvaluateSlideJudgeTiming(
                        rec.RawDiffMs,
                        candidateFrame,
                        rec.JudgeType,
                        rec.SlideLastWaitTimeMs);

                default:
                    return rec.InitialTiming;
            }
        }

        public static uint GetNormalScore(ScoreTypeId scoreType, JudgeTimingId timing)
        {
            int st = (int)scoreType;
            int ti = (int)timing;
            if (st < 0 || st > 4 || ti < 0 || ti > 14) return 0u;
            return JudgeScoreTbl[st][ti];
        }

        public static uint GetBreakBonusScore(ScoreTypeId scoreType, JudgeTimingId timing)
        {
            if (scoreType != ScoreTypeId.Break) return 0u;
            int ti = (int)timing;
            if (ti < 0 || ti > 14) return 0u;
            return JudgeScoreTbl[(int)ScoreTypeId.BreakBonus][ti];
        }

        public static uint GetDeluxeScore(JudgeTimingId timing)
        {
            switch (timing)
            {
                case JudgeTimingId.Critical:
                    return 3u;
                case JudgeTimingId.FastPerfect2nd:
                case JudgeTimingId.FastPerfect:
                case JudgeTimingId.LatePerfect:
                case JudgeTimingId.LatePerfect2nd:
                    return 2u;
                case JudgeTimingId.FastGreat3rd:
                case JudgeTimingId.FastGreat2nd:
                case JudgeTimingId.FastGreat:
                case JudgeTimingId.LateGreat:
                case JudgeTimingId.LateGreat2nd:
                case JudgeTimingId.LateGreat3rd:
                    return 1u;
                default:
                    return 0u;
            }
        }

        public static void ClassifyFastLate(
            FastLateRule rule,
            ScoreTypeId scoreType,
            JudgeTimingId timing,
            out bool isFast,
            out bool isLate)
        {
            isFast = false;
            isLate = false;

            bool fastGreatGood = timing == JudgeTimingId.FastGood
                || timing == JudgeTimingId.FastGreat3rd
                || timing == JudgeTimingId.FastGreat2nd
                || timing == JudgeTimingId.FastGreat;
            bool lateGreatGood = timing == JudgeTimingId.LateGood
                || timing == JudgeTimingId.LateGreat
                || timing == JudgeTimingId.LateGreat2nd
                || timing == JudgeTimingId.LateGreat3rd;
            bool fastPerfect = timing == JudgeTimingId.FastPerfect2nd
                || timing == JudgeTimingId.FastPerfect;
            bool latePerfect = timing == JudgeTimingId.LatePerfect
                || timing == JudgeTimingId.LatePerfect2nd;

            switch (rule)
            {
                case FastLateRule.AllNonCritical:
                    isFast = fastGreatGood || fastPerfect;
                    isLate = lateGreatGood || latePerfect;
                    break;

                case FastLateRule.GreatGoodAndBreakPerfect:
                    isFast = fastGreatGood || (scoreType == ScoreTypeId.Break && fastPerfect);
                    isLate = lateGreatGood || (scoreType == ScoreTypeId.Break && latePerfect);
                    break;

                case FastLateRule.BreakOnlyNonCritical:
                    if (scoreType == ScoreTypeId.Break)
                    {
                        isFast = fastGreatGood || fastPerfect;
                        isLate = lateGreatGood || latePerfect;
                    }
                    break;

                default: // GreatAndGood
                    isFast = fastGreatGood;
                    isLate = lateGreatGood;
                    break;
            }
        }

        public static CandidateEvaluation EvaluateCandidate(
            RecordedNoteJudge[] notes,
            uint allPerfectScore,
            uint breakBonusScore,
            float candidateFrame,
            FastLateRule fastLateRule,
            JudgeTimingId[] outTimings)
        {
            CandidateEvaluation eval = default(CandidateEvaluation);
            eval.TimingFrame = candidateFrame;

            if (notes == null || notes.Length == 0)
            {
                return eval;
            }

            uint normalSum = 0u;
            uint bonusSum = 0u;
            uint dxSum = 0u;
            uint combo = 0u;
            uint maxCombo = 0u;
            uint fast = 0u;
            uint late = 0u;
            double sseMs = 0.0;

            double centerMs = candidateFrame * (double)FrameMs + (double)JudgeAdjustMs;

            for (int i = 0; i < notes.Length; i++)
            {
                RecordedNoteJudge rec = notes[i];
                JudgeTimingId timing = EvaluateNote(rec, candidateFrame);
                if (outTimings != null && i < outTimings.Length)
                {
                    outTimings[i] = timing;
                }

                if (rec.ScoreType == ScoreTypeId.End) continue;

                normalSum += GetNormalScore(rec.ScoreType, timing);
                bonusSum += GetBreakBonusScore(rec.ScoreType, timing);
                dxSum += GetDeluxeScore(timing);

                if (timing == JudgeTimingId.TooFast || timing == JudgeTimingId.TooLate)
                {
                    combo = 0u;
                }
                else
                {
                    combo++;
                    if (combo > maxCombo) maxCombo = combo;
                }

                bool isFast;
                bool isLate;
                ClassifyFastLate(fastLateRule, rec.ScoreType, timing, out isFast, out isLate);
                if (isFast) fast++;
                if (isLate) late++;

                // Track squared timing error for centering tie-breaks on pressed non-slide notes.
                if (rec.Kind == NoteRecordKind.Standard
                    || (rec.Kind == NoteRecordKind.Hold && rec.HeadWasPressed))
                {
                    double err = (double)rec.RawDiffMs - centerMs;
                    sseMs += err * err;
                }
            }

            decimal normalAch = 0m;
            decimal bonusAch = 0m;
            if (allPerfectScore != 0u)
            {
                normalAch = (decimal)normalSum / (decimal)allPerfectScore * 100.0m;
                if (breakBonusScore != 0u)
                {
                    bonusAch = (decimal)bonusSum / (decimal)breakBonusScore * 1.0m;
                }
            }

            eval.Achievement = normalAch + bonusAch;
            eval.AchievementInt = (int)(eval.Achievement * 10000m);
            eval.NormalScore = normalSum;
            eval.BonusScore = bonusSum;
            eval.DxScore = dxSum;
            eval.Combo = combo;
            eval.MaxCombo = maxCombo;
            eval.Fast = fast;
            eval.Late = late;
            eval.SumSquaredErrorMs = sseMs;
            return eval;
        }

        public static float[] BuildCandidateGrid(float minFrame, float maxFrame, float stepFrame)
        {
            if (float.IsNaN(minFrame) || float.IsInfinity(minFrame)) minFrame = -2.0f;
            if (float.IsNaN(maxFrame) || float.IsInfinity(maxFrame)) maxFrame = 2.0f;
            if (maxFrame < minFrame)
            {
                float tmp = minFrame;
                minFrame = maxFrame;
                maxFrame = tmp;
            }
            if (float.IsNaN(stepFrame) || float.IsInfinity(stepFrame) || stepFrame <= 0.001f)
            {
                stepFrame = 0.1f;
            }

            int steps = (int)Math.Floor(((double)maxFrame - (double)minFrame) / (double)stepFrame + 1e-6);
            if (steps < 0) steps = 0;
            if (steps > 4000) steps = 4000;

            var list = new List<float>(steps + 2);
            for (int i = 0; i <= steps; i++)
            {
                double val = Math.Round((double)minFrame + i * (double)stepFrame, 3);
                if (Math.Abs(val) < 1e-6) val = 0.0;
                list.Add((float)val);
            }
            return list.ToArray();
        }

        public static AutoTimingBResult FindOptimal(
            RecordedNoteJudge[] notes,
            uint allPerfectScore,
            uint breakBonusScore,
            float minFrame,
            float maxFrame,
            float stepFrame,
            float previousFrame,
            FastLateRule fastLateRule)
        {
            int optimizableCount = 0;
            if (notes != null)
            {
                for (int i = 0; i < notes.Length; i++)
                {
                    if (notes[i].IsOptimizable) optimizableCount++;
                }
            }

            CandidateEvaluation baseline = EvaluateCandidate(
                notes,
                allPerfectScore,
                breakBonusScore,
                previousFrame,
                fastLateRule,
                null);

            if (notes == null || notes.Length == 0 || optimizableCount == 0)
            {
                return new AutoTimingBResult
                {
                    BestFrame = previousFrame,
                    Baseline = baseline,
                    Best = baseline,
                    RejudgedTimings = new JudgeTimingId[notes != null ? notes.Length : 0],
                    OptimizableNoteCount = 0
                };
            }

            float[] candidates = BuildCandidateGrid(minFrame, maxFrame, stepFrame);
            bool hasBest = false;
            CandidateEvaluation bestEval = default(CandidateEvaluation);

            for (int i = 0; i < candidates.Length; i++)
            {
                float cand = candidates[i];
                CandidateEvaluation eval = EvaluateCandidate(
                    notes,
                    allPerfectScore,
                    breakBonusScore,
                    cand,
                    fastLateRule,
                    null);

                if (!hasBest || IsBetterCandidate(eval, bestEval, previousFrame))
                {
                    bestEval = eval;
                    hasBest = true;
                }
            }

            JudgeTimingId[] finalTimings = new JudgeTimingId[notes.Length];
            bestEval = EvaluateCandidate(
                notes,
                allPerfectScore,
                breakBonusScore,
                bestEval.TimingFrame,
                fastLateRule,
                finalTimings);

            return new AutoTimingBResult
            {
                BestFrame = bestEval.TimingFrame,
                Baseline = baseline,
                Best = bestEval,
                RejudgedTimings = finalTimings,
                OptimizableNoteCount = optimizableCount
            };
        }

        static bool IsBetterCandidate(CandidateEvaluation a, CandidateEvaluation b, float previousFrame)
        {
            // 1. Highest displayed/saved 101.0000% achievement integer.
            if (a.AchievementInt != b.AchievementInt)
            {
                return a.AchievementInt > b.AchievementInt;
            }

            // 2. Highest exact decimal achievement.
            if (a.Achievement != b.Achievement)
            {
                return a.Achievement > b.Achievement;
            }

            // 3. Highest DX score (more Critical Perfects when 101% score ties).
            if (a.DxScore != b.DxScore)
            {
                return a.DxScore > b.DxScore;
            }

            // 4. Lowest sum of squared timing error (centers the window on the player's hands).
            if (Math.Abs(a.SumSquaredErrorMs - b.SumSquaredErrorMs) > 1e-3)
            {
                return a.SumSquaredErrorMs < b.SumSquaredErrorMs;
            }

            // 5. Closest to previous timing, then closest to 0.0.
            float distPrevA = Math.Abs(a.TimingFrame - previousFrame);
            float distPrevB = Math.Abs(b.TimingFrame - previousFrame);
            if (Math.Abs(distPrevA - distPrevB) > 1e-4f)
            {
                return distPrevA < distPrevB;
            }

            return Math.Abs(a.TimingFrame) < Math.Abs(b.TimingFrame);
        }
    }
}

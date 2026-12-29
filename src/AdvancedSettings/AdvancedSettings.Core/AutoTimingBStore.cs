using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace AdvancedSettings.Core
{
    // File-backed per-UserID store for Judgement Timing B - Auto:
    //   - Auto mode enabled/disabled flag
    //   - Last played chart's optimal Timing B (persisted across sessions; used for unplayed charts)
    //   - Per-chart optimal Timing B keyed by (musicId, difficulty)
    public sealed class AutoTimingBStore
    {
        sealed class UserProfile
        {
            public bool HasEnabled;
            public bool AutoEnabled;
            public bool HasLastTiming;
            public float LastTimingFrame;
            public readonly Dictionary<string, float> ChartTimings = new Dictionary<string, float>(StringComparer.Ordinal);
        }

        readonly Dictionary<ulong, UserProfile> _users = new Dictionary<ulong, UserProfile>();

        public int UserCount { get { return _users.Count; } }

        public static string MakeChartKey(int musicId, int difficulty)
        {
            return musicId.ToString(CultureInfo.InvariantCulture)
                + "_"
                + difficulty.ToString(CultureInfo.InvariantCulture);
        }

        UserProfile GetOrCreate(ulong userId)
        {
            UserProfile profile;
            if (!_users.TryGetValue(userId, out profile))
            {
                profile = new UserProfile();
                _users[userId] = profile;
            }
            return profile;
        }

        public bool GetAutoEnabled(ulong userId, bool defaultValue)
        {
            if (userId == 0UL) return defaultValue;
            UserProfile profile;
            if (_users.TryGetValue(userId, out profile) && profile.HasEnabled)
            {
                return profile.AutoEnabled;
            }
            return defaultValue;
        }

        public void SetAutoEnabled(ulong userId, bool enabled)
        {
            if (userId == 0UL) return;
            UserProfile profile = GetOrCreate(userId);
            profile.HasEnabled = true;
            profile.AutoEnabled = enabled;
        }

        public bool TryGetLastTiming(ulong userId, out float frame)
        {
            frame = 0.0f;
            if (userId == 0UL) return false;
            UserProfile profile;
            if (_users.TryGetValue(userId, out profile) && profile.HasLastTiming)
            {
                frame = profile.LastTimingFrame;
                return true;
            }
            return false;
        }

        public float GetLastTiming(ulong userId)
        {
            float frame;
            return TryGetLastTiming(userId, out frame) ? frame : 0.0f;
        }

        public bool TryGetChartTiming(ulong userId, int musicId, int difficulty, out float frame)
        {
            frame = 0.0f;
            if (userId == 0UL || musicId <= 0) return false;
            UserProfile profile;
            if (!_users.TryGetValue(userId, out profile)) return false;
            return profile.ChartTimings.TryGetValue(MakeChartKey(musicId, difficulty), out frame);
        }

        // Resolves the Timing B frame to use for a chart:
        //   1. Chart-specific saved timing if available (isChartSpecific = true)
        //   2. Last played chart's timing across sessions (isChartSpecific = false)
        //   3. 0.0 if the player has no recorded play yet
        public float ResolveTimingForChart(ulong userId, int musicId, int difficulty, out bool isChartSpecific)
        {
            float saved;
            if (TryGetChartTiming(userId, musicId, difficulty, out saved))
            {
                isChartSpecific = true;
                return saved;
            }
            isChartSpecific = false;
            return GetLastTiming(userId);
        }

        public void RecordChartResult(ulong userId, int musicId, int difficulty, float optimalFrame)
        {
            if (userId == 0UL || float.IsNaN(optimalFrame) || float.IsInfinity(optimalFrame)) return;
            float clean = (float)Math.Round(optimalFrame, 3);
            if (Math.Abs(clean) < 1e-5f) clean = 0.0f;

            UserProfile profile = GetOrCreate(userId);
            profile.HasLastTiming = true;
            profile.LastTimingFrame = clean;
            if (musicId > 0)
            {
                profile.ChartTimings[MakeChartKey(musicId, difficulty)] = clean;
            }
        }

        public void LoadFile(string path)
        {
            _users.Clear();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;

                string key = line.Substring(0, eq).Trim();
                string val = line.Substring(eq + 1).Trim();

                // Expected key formats:
                //   u.<UserID>.enabled=true|false
                //   u.<UserID>.last=<float>
                //   u.<UserID>.chart.<musicId>_<difficulty>=<float>
                if (!key.StartsWith("u.", StringComparison.Ordinal)) continue;
                string rest = key.Substring(2);
                int dot1 = rest.IndexOf('.');
                if (dot1 <= 0) continue;

                ulong uid;
                if (!ulong.TryParse(rest.Substring(0, dot1), NumberStyles.Integer, CultureInfo.InvariantCulture, out uid)
                    || uid == 0UL)
                {
                    continue;
                }

                string field = rest.Substring(dot1 + 1);
                if (field == "enabled")
                {
                    bool enabled;
                    if (bool.TryParse(val, out enabled))
                    {
                        SetAutoEnabled(uid, enabled);
                    }
                }
                else if (field == "last")
                {
                    float frame;
                    if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out frame)
                        && !float.IsNaN(frame) && !float.IsInfinity(frame))
                    {
                        UserProfile profile = GetOrCreate(uid);
                        profile.HasLastTiming = true;
                        profile.LastTimingFrame = frame;
                    }
                }
                else if (field.StartsWith("chart.", StringComparison.Ordinal))
                {
                    string chartKey = field.Substring("chart.".Length);
                    float frame;
                    if (chartKey.Length > 0
                        && float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out frame)
                        && !float.IsNaN(frame) && !float.IsInfinity(frame))
                    {
                        UserProfile profile = GetOrCreate(uid);
                        profile.ChartTimings[chartKey] = frame;
                    }
                }
            }
        }

        public void SaveFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var userIds = new List<ulong>(_users.Keys);
            userIds.Sort();

            var sb = new StringBuilder();
            sb.AppendLine("# AdvancedSettings Judgement Timing B - Auto per-player store");
            sb.AppendLine("# Format: u.<UserID>.enabled=true|false, u.<UserID>.last=<frames>, u.<UserID>.chart.<musicId>_<diff>=<frames>");

            for (int i = 0; i < userIds.Count; i++)
            {
                ulong uid = userIds[i];
                UserProfile p = _users[uid];
                string prefix = "u." + uid.ToString(CultureInfo.InvariantCulture) + ".";

                if (p.HasEnabled)
                {
                    sb.Append(prefix).Append("enabled=").AppendLine(p.AutoEnabled ? "true" : "false");
                }
                if (p.HasLastTiming)
                {
                    sb.Append(prefix).Append("last=").AppendLine(p.LastTimingFrame.ToString("0.###", CultureInfo.InvariantCulture));
                }

                if (p.ChartTimings.Count > 0)
                {
                    var chartKeys = new List<string>(p.ChartTimings.Keys);
                    chartKeys.Sort(StringComparer.Ordinal);
                    for (int c = 0; c < chartKeys.Count; c++)
                    {
                        string ck = chartKeys[c];
                        sb.Append(prefix).Append("chart.").Append(ck).Append('=')
                            .AppendLine(p.ChartTimings[ck].ToString("0.###", CultureInfo.InvariantCulture));
                    }
                }
            }

            string tmp = path + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), Encoding.UTF8);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            File.Move(tmp, path);
        }
    }
}

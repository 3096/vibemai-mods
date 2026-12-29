using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace AdvancedSettings.Core
{
    // File-backed per-UserID store for persisted note refresh rate preferences.
    // Stores targetHz (0.0 = Native) so upgrading a monitor (e.g. 120 Hz -> 480 Hz)
    // keeps explicit choices like 60 Hz at 60 Hz while Native tracks the new display.
    // Very low prank rates (< MinPersistedHz) stay session-only and are not written.
    public sealed class RefreshProfileStore
    {
        readonly Dictionary<ulong, double> _profiles = new Dictionary<ulong, double>();

        public int Count { get { return _profiles.Count; } }

        public static bool ShouldPersist(double targetHz, double minPersistedHz)
        {
            if (double.IsNaN(targetHz) || double.IsInfinity(targetHz)) return false;
            if (targetHz <= 0.0) return true; // Native always persists (clears prior explicit rate)
            if (minPersistedHz <= 0.0) return true;
            return targetHz >= (minPersistedHz - 1e-6);
        }

        public double GetOrNative(ulong userId)
        {
            if (userId == 0UL) return 0.0;
            double hz;
            return _profiles.TryGetValue(userId, out hz) ? hz : 0.0;
        }

        public void Set(ulong userId, double targetHz)
        {
            if (userId == 0UL) return;
            if (double.IsNaN(targetHz) || double.IsInfinity(targetHz) || targetHz <= 0.0)
            {
                _profiles.Remove(userId);
            }
            else
            {
                _profiles[userId] = targetHz;
            }
        }

        public void LoadFile(string path)
        {
            _profiles.Clear();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;

                ulong uid;
                double hz;
                string k = line.Substring(0, eq).Trim();
                string v = line.Substring(eq + 1).Trim();
                if (ulong.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out uid)
                    && uid != 0UL
                    && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out hz)
                    && !double.IsNaN(hz) && !double.IsInfinity(hz) && hz > 0.0)
                {
                    _profiles[uid] = hz;
                }
            }
        }

        public void SaveFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var keys = new List<ulong>(_profiles.Keys);
            keys.Sort();

            var sb = new StringBuilder();
            sb.AppendLine("# AdvancedSettings Note Refresh Rate per-player preferences (UserID=TargetHz; Native is omitted)");
            for (int i = 0; i < keys.Count; i++)
            {
                ulong uid = keys[i];
                double hz = _profiles[uid];
                sb.Append(uid.ToString(CultureInfo.InvariantCulture));
                sb.Append('=');
                sb.AppendLine(hz.ToString("0.###", CultureInfo.InvariantCulture));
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

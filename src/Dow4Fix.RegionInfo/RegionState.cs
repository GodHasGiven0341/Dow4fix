using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace Dow4Fix.RegionInfo
{
    /// <summary>
    /// Everything the plugin knows, in plain managed data. Written from game threads (ping worker, lobby connection),
    /// read by the overlay on the main thread. All access goes through <see cref="Sync"/>. No game objects are kept here.
    /// </summary>
    internal static class RegionState
    {
        internal static readonly object Sync = new object();

        // Latest ping averages (region key -> ms), as the game's own PingWorker reports them.
        private static string[] _keys = Array.Empty<string>();
        private static int[] _ms = Array.Empty<int>();
        private static long _pingsAt;              // Stopwatch timestamp of the last update, 0 = never
        private static bool _firstPingsLogged;

        // Server chosen by the lobby server at the last match start.
        private static string _chosenRegion;
        private static DateTime _chosenAtLocal;
        private static int _chosenPingMs = -1;

        // Hidden lobby-browser Ping column.
        internal static int LobbyPingSets, LobbyPingNonEmpty;
        private static readonly List<string> LobbyPingSamples = new List<string>();

        // ---------- ping averages ----------

        /// <summary>Store a snapshot of the game's ping averages. Called with values copied off the game dictionary.</summary>
        internal static void StorePings(List<string> keys, List<int> ms)
        {
            if (keys == null || keys.Count == 0) return;
            string first = null;
            lock (Sync)
            {
                _keys = keys.ToArray();
                _ms = ms.ToArray();
                _pingsAt = Stopwatch.GetTimestamp();
                if (!_firstPingsLogged) { _firstPingsLogged = true; first = FormatPingsNoLock(); }
            }
            if (first != null) Plugin.L.LogInfo("[region] first ping results from the game: " + first);
        }

        internal static bool HasPings { get { lock (Sync) return _keys.Length > 0; } }

        internal static double PingsAgeSec
        {
            get { lock (Sync) return _pingsAt == 0 ? double.MaxValue : (Stopwatch.GetTimestamp() - _pingsAt) / (double)Stopwatch.Frequency; }
        }

        /// <summary>Snapshot of (display name, ms) pairs, sorted lowest ping first; ms &lt; 0 = no answer.</summary>
        internal static List<KeyValuePair<string, int>> PingList()
        {
            var list = new List<KeyValuePair<string, int>>();
            lock (Sync)
                for (int i = 0; i < _keys.Length; i++) list.Add(new KeyValuePair<string, int>(_keys[i], Usable(_ms[i]) ? _ms[i] : -1));
            list.Sort((a, b) =>
            {
                if (a.Value < 0 && b.Value < 0) return string.CompareOrdinal(a.Key, b.Key);
                if (a.Value < 0) return 1;
                if (b.Value < 0) return -1;
                return a.Value.CompareTo(b.Value);
            });
            return list;
        }

        internal static bool AllTimedOut
        {
            get
            {
                lock (Sync)
                {
                    if (_keys.Length == 0) return false;
                    for (int i = 0; i < _ms.Length; i++) if (Usable(_ms[i])) return false;
                    return true;
                }
            }
        }

        /// <summary>Average ping in ms counts as a real measurement (the game may use 0, negative or huge values for "none").</summary>
        internal static bool Usable(int ms) => ms > 0 && ms < 9000;

        internal static int PingFor(string regionKey)
        {
            if (string.IsNullOrEmpty(regionKey)) return -1;
            lock (Sync)
                for (int i = 0; i < _keys.Length; i++)
                    if (string.Equals(_keys[i], regionKey, StringComparison.OrdinalIgnoreCase)) return Usable(_ms[i]) ? _ms[i] : -1;
            return -1;
        }

        internal static string FormatPings()
        {
            lock (Sync) return FormatPingsNoLock();
        }

        private static string FormatPingsNoLock()
        {
            if (_keys.Length == 0) return "(none yet)";
            var sb = new StringBuilder();
            for (int i = 0; i < _keys.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(_keys[i]).Append('=').Append(Usable(_ms[i]) ? _ms[i] + "ms" : "no answer (" + _ms[i] + ")");
            }
            return sb.ToString();
        }

        // ---------- server choice ----------

        internal static void SetChosen(string region)
        {
            int ping = PingFor(region);
            lock (Sync)
            {
                _chosenRegion = region;
                _chosenAtLocal = DateTime.Now;
                _chosenPingMs = ping;
            }
        }

        internal static bool TryGetChosen(out string region, out DateTime atLocal, out int pingMs)
        {
            lock (Sync)
            {
                region = _chosenRegion;
                atLocal = _chosenAtLocal;
                pingMs = _chosenPingMs;
                return region != null;
            }
        }

        // ---------- hidden lobby ping column ----------

        internal static void NoteLobbyPing(string value)
        {
            bool log = false;
            lock (Sync)
            {
                LobbyPingSets++;
                if (!string.IsNullOrEmpty(value))
                {
                    LobbyPingNonEmpty++;
                    if (LobbyPingSamples.Count < 8 && !LobbyPingSamples.Contains(value)) { LobbyPingSamples.Add(value); log = true; }
                }
            }
            if (log) Plugin.L.LogInfo("[region] hidden lobby-browser Ping column received a value: \"" + value + "\"");
        }

        internal static string LobbyColumnSummary()
        {
            lock (Sync)
                return "hidden lobby Ping column: set " + LobbyPingSets + " times, " + LobbyPingNonEmpty + " non-empty" +
                       (LobbyPingSamples.Count > 0 ? " (examples: " + string.Join(" | ", LobbyPingSamples) + ")" : "");
        }

        // ---------- names ----------

        /// <summary>Readable name for a region key such as "us-central1". Unknown keys are shown as they are.</summary>
        internal static string Name(string key)
        {
            if (string.IsNullOrEmpty(key)) return "?";
            string k = key.ToLowerInvariant();
            switch (k)
            {
                case "us-east4": return "US East (Virginia)";
                case "us-east1": return "US East (S. Carolina)";
                case "us-east5": return "US East (Ohio)";
                case "us-central1": return "US Central (Iowa)";
                case "us-south1": return "US South (Texas)";
                case "us-west1": return "US West (Oregon)";
                case "us-west2": return "US West (Los Angeles)";
                case "europe-west1": return "Europe (Belgium)";
                case "europe-west3": return "Europe (Frankfurt)";
                case "europe-west4": return "Europe (Netherlands)";
                case "asia-east2": return "Asia (Hong Kong)";
                case "asia-east1": return "Asia (Taiwan)";
                case "asia-northeast1": return "Asia (Tokyo)";
                case "asia-southeast1": return "Asia (Singapore)";
                case "australia-southeast1": return "Australia (Sydney)";
                case "southamerica-east1": return "S. America (São Paulo)";
            }
            if (k.StartsWith("us-")) return "US " + key.Substring(3);
            if (k.StartsWith("europe")) return "Europe " + key;
            if (k.StartsWith("asia")) return "Asia " + key;
            if (k.StartsWith("australia")) return "Australia " + key;
            return key;
        }

        /// <summary>Short label for the one-line ping strip.</summary>
        internal static string Short(string key)
        {
            if (string.IsNullOrEmpty(key)) return "?";
            string k = key.ToLowerInvariant();
            if (k.StartsWith("us-east")) return "US-E";
            if (k.StartsWith("us-central")) return "US-C";
            if (k.StartsWith("us-west")) return "US-W";
            if (k.StartsWith("us-south")) return "US-S";
            if (k.StartsWith("europe")) return "EU";
            if (k.StartsWith("asia")) return "ASIA";
            if (k.StartsWith("australia")) return "AUS";
            if (k.StartsWith("southamerica")) return "SA";
            return key.Length > 8 ? key.Substring(0, 8) : key;
        }
    }
}

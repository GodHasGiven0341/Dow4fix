using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;

namespace Dow4Fix.RegionInfo
{
    /// <summary>
    /// Tiny Unity component, added once on BepInEx's own persistent object. Unity calls Update() and OnGUI() on it.
    /// All logic lives in <see cref="RegionUi"/> so this class only has the two methods Unity looks for.
    /// </summary>
    public sealed class RegionOverlay : MonoBehaviour
    {
        public RegionOverlay(IntPtr ptr) : base(ptr) { }

        private void Update() { RegionUi.Tick(); }

        private void OnGUI() { RegionUi.Draw(); }
    }

    /// <summary>Builds and draws the panel. Everything here only reads <see cref="RegionState"/>.</summary>
    internal static class RegionUi
    {
        private const int Width = 640, LineH = 20, Pad = 6, SegW = 96, PrefixW = 58;

        private static bool _visible = true;
        private static bool _disabled;
        private static int _drawErrors;
        private static KeyCode _toggle = KeyCode.F8;
        private static bool _toggleParsed;

        private static long _lastPoll, _lastBuild;
        private static readonly List<KeyValuePair<string, int>> Segs = new List<KeyValuePair<string, int>>();
        private static string _serverLine = "", _warnLine = null, _hint = "";

        private static double SecSince(long ts) => ts == 0 ? double.MaxValue : (Stopwatch.GetTimestamp() - ts) / (double)Stopwatch.Frequency;

        internal static void Tick()
        {
            if (_disabled) return;
            try
            {
                if (SecSince(_lastPoll) >= 2.0) { _lastPoll = Stopwatch.GetTimestamp(); PingPatches.Poll(); }
                if (SecSince(_lastBuild) >= 0.5) { _lastBuild = Stopwatch.GetTimestamp(); Build(); }
            }
            catch (Exception e) { Fail(e); }
        }

        private static void Build()
        {
            Segs.Clear();
            Segs.AddRange(RegionState.PingList());

            if (RegionState.TryGetChosen(out var region, out var at, out var ping))
                _serverLine = "Last match server:  " + RegionState.Name(region) +
                              "   your ping " + (ping > 0 ? ping + " ms" : "unknown") + "   (" + at.ToString("HH:mm") + ")";
            else
                _serverLine = "Match server:  shown here when a match starts";

            _warnLine = null;
            if (RegionState.AllTimedOut)
                _warnLine = "No server region answers your game's ping. Connection problem: restart router/PC before playing online.";
            else if (!RegionState.HasPings)
                _warnLine = PingPatches.Worker == null ? "Waiting for the game to start measuring (open Multiplayer)..." : "Measuring...";

            if (!_toggleParsed)
            {
                _toggleParsed = true;
                if (!Enum.TryParse(Plugin.ToggleKey.Value, true, out _toggle)) _toggle = KeyCode.F8;
            }
            _hint = _toggle + " hides";
        }

        internal static void Draw()
        {
            if (_disabled) return;
            try { Draw_Body(); }
            catch (Exception e) { Fail(e); }
        }

        private static void Draw_Body()
        {
            Event ev = Event.current;
            if (ev != null && ev.type == EventType.KeyDown && ev.keyCode == _toggle) _visible = !_visible;
            if (!_visible) return;

            int lines = 2 + (_warnLine != null ? 1 : 0);
            float h = Pad * 2 + lines * LineH;
            float x = Plugin.OverlayX.Value >= 0 ? Plugin.OverlayX.Value : (Screen.width - Width) / 2f;
            float y = Plugin.OverlayY.Value;

            Color old = GUI.color;
            GUI.color = new Color(1f, 1f, 1f, 0.85f);
            GUI.Box(new Rect(x, y, Width, h), "");

            float ly = y + Pad;
            GUI.color = Color.white;
            GUI.Label(new Rect(x + Pad, ly, PrefixW, LineH), "Ping");
            float sx = x + Pad + PrefixW;
            for (int i = 0; i < Segs.Count && sx + SegW <= x + Width; i++)
            {
                int ms = Segs[i].Value;
                GUI.color = ms < 0 ? new Color(0.6f, 0.6f, 0.6f, 1f)
                          : ms < 70 ? new Color(0.45f, 1f, 0.45f, 1f)
                          : ms < 130 ? new Color(1f, 0.9f, 0.35f, 1f)
                          : new Color(1f, 0.45f, 0.4f, 1f);
                GUI.Label(new Rect(sx, ly, SegW, LineH), RegionState.Short(Segs[i].Key) + " " + (ms < 0 ? "--" : ms + "ms"));
                sx += SegW;
            }
            GUI.color = new Color(0.7f, 0.7f, 0.7f, 1f);
            GUI.Label(new Rect(x + Width - 74, ly, 70, LineH), _hint);

            ly += LineH;
            GUI.color = Color.white;
            GUI.Label(new Rect(x + Pad, ly, Width - Pad * 2, LineH), _serverLine);

            if (_warnLine != null)
            {
                ly += LineH;
                GUI.color = RegionState.AllTimedOut ? new Color(1f, 0.45f, 0.4f, 1f) : new Color(0.8f, 0.8f, 0.8f, 1f);
                GUI.Label(new Rect(x + Pad, ly, Width - Pad * 2, LineH), _warnLine);
            }
            GUI.color = old;
        }

        private static void Fail(Exception e)
        {
            _drawErrors++;
            if (_drawErrors == 1) Plugin.L.LogWarning("[region] on-screen panel error (will retry): " + e);
            if (_drawErrors >= 5)
            {
                _disabled = true;
                Plugin.L.LogWarning("[region] on-screen panel turned off after repeated errors; region info is still logged.");
            }
        }
    }
}

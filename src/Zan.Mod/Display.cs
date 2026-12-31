using System;
using System.Collections.Generic;
using System.Linq;

using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;
using ZAN.Client;
using ZAN.Windows;

namespace ZAN.Mod
{
    /// <summary>The ping display and the network stats window. Costs nothing while both are off.</summary>
    internal sealed class Display
    {
        private const float Width = 380, Inner = Width - 2 * WindowContent.Pad, GraphHeight = 70, Row = WindowContent.Row, Pad = WindowContent.Pad;
        private static readonly Color32 Dim = WindowContent.Dim, White = WindowContent.White, Good = WindowContent.Good, Fair = WindowContent.Fair, Bad = WindowContent.Bad;

        private readonly ZanCore core;
        private readonly ConfigEntry<bool> ping, stats;
        private readonly ConfigEntry<KeyCode> pingKey, statsKey;
        private readonly ZeepWindow pingWindow, statsWindow;
        private WindowContent w;
        private float y;

        public Display(ConfigFile config, ZanCore core, ManualLogSource log)
        {
            this.core = core;
            ping = config.Bind("2. Display", "Show ping", false, "Shows your ping to the ZAN relay on screen.");
            stats = config.Bind("2. Display", "Show network stats", false, "Shows a window with connection details and a graph of the last minute.");
            // KeyCode, because the game's mod settings menu can't change a KeyboardShortcut.
            pingKey = config.Bind("2. Display", "Ping key", KeyCode.F5, "Key that shows or hides your ping.");
            statsKey = config.Bind("2. Display", "Network stats key", KeyCode.F6, "Key that shows or hides the network stats.");
            const string about = " 0, 0 is the top left of the screen and 1, 1 the bottom right. You can also drag it while the cursor shows.";
            ConfigEntry<Vector2> pingPlace = config.Bind("2. Display", "Ping position", Vector2.zero, "Where your ping shows." + about);
            ConfigEntry<Vector2> statsPlace = config.Bind("2. Display", "Network stats position", Vector2.zero, "Where the network stats show." + about);
            ConfigEntry<bool> reset = config.Bind("2. Display", "Reset window positions", false, "[Button] Puts your ping and the network stats back where they were at first.");
            reset.SettingChanged += (_, __) => { pingPlace.Value = (Vector2)pingPlace.DefaultValue; statsPlace.Value = (Vector2)statsPlace.DefaultValue; };
            // The stats include the ping.
            pingWindow = new ZeepWindow("ZAN ping", pingPlace, 0.25f, () => ping.Value && !stats.Value, FillPing, log);
            statsWindow = new ZeepWindow("ZAN network stats", statsPlace, 0.5f, () => stats.Value, FillStats, log);
        }

        public void Update()
        {
            Toggle(pingKey, ping);
            Toggle(statsKey, stats);
        }

        private static void Toggle(ConfigEntry<KeyCode> key, ConfigEntry<bool> show)
        {
            if (!Input.GetKeyDown(key.Value)) return;
            show.Value = !show.Value;
            if (show.Value && !ZeepWindow.Available) PlayerManager.Instance.messenger.LogError("ZAN needs ZeepSDK to show its windows", 5);
        }

        public void Remove() { pingWindow.Remove(); statsWindow.Remove(); }

        private static Color32 PingColor(int ms) => ms < 0 ? Dim : ms < 80 ? Good : ms < 160 ? Fair : Bad;

        private void FillPing(WindowContent content)
        {
            if (core.Connection == ZanConnection.Idle) return;
            string text = core.Ping >= 0 ? "ZAN " + core.Ping + " ms" : core.Connection == ZanConnection.Connected ? "ZAN ..." : "ZAN " + core.Connection.ToString().ToLowerInvariant();
            content.Width = 12 + WindowContent.CharWidth * Math.Max(10, text.Length);
            content.Height = 20;
            content.Text(6, 1.5f, content.Width - 12, text, PingColor(core.Ping));
        }

        private void Line(string name, string value, Color32? color = null)
        {
            w.Text(Pad, y, Inner, name, Dim);
            w.Text(Pad + 90, y, Inner - 90, value, color ?? White);
            y += Row;
        }

        private void Pair(string left, string right, Color32 color)
        {
            w.Text(Pad, y, Inner, left, color);
            w.Text(Pad, y, Inner, right, color, true);
            y += Row;
        }

        private static string Size(double bytes) => bytes < 1000 ? $"{bytes:0} B" : bytes < 1_000_000 ? $"{bytes / 1000:0.0} KB" : $"{bytes / 1_000_000:0.0} MB";

        private void FillStats(WindowContent content)
        {
            w = content;
            y = Pad;
            NetStats s = core.Stats;
            bool connected = core.Connection == ZanConnection.Connected;
            w.Text(Pad, y, Inner, "Zeepkist Advanced Networking", White);
            y += Row;
            Line("Connection", connected ? core.Transport : core.Connection.ToString(), connected ? Good : Dim);
            if (core.RefusedBecause != null) Line("Reason", core.RefusedBecause, Bad);
            Line("Ping", core.Ping < 0 ? "-" : core.Ping + " ms", PingColor(core.Ping));
            Line("Jitter", s.Jitter + " ms");
            Line("Lost pings", s.LossPercent + "%", s.LossPercent == 0 ? White : s.LossPercent < 5 ? Fair : Bad);
            y += 4;

            PingGraph(s);
            DataGraph(s);

            Pair("Mods", "in / out per second", Dim);
            foreach (var mod in s.Mods.OrderBy(m => m.Key)) Pair(mod.Key, Size(mod.Value.InPerSecond) + " / " + Size(mod.Value.OutPerSecond), White);
            List<IZanRoom> rooms = core.Rooms.ToList();
            w.Text(Pad, y, Inner, rooms.Count == 0 ? "No rooms" : "Rooms", Dim);
            y += Row;
            foreach (IZanRoom room in rooms)
            {
                string who = room.State != ZanRoomState.Joined ? room.State.ToString().ToLowerInvariant()
                    : room.PlayerCount + (room.PlayerCount == 1 ? " player" : " players") + (room.IsPaused ? ", paused" : room.IsHost ? ", you are host" : "");
                Pair(core.ModOf(room) + (room.Name == "" ? "" : " / " + room.Name), who, White);
            }
            w.Width = Width;
            w.Height = y + Pad;
        }

        /// <summary>Returns where the graph's area starts. The newest second is at the right edge.</summary>
        private float Graph()
        {
            float top = y;
            w.Fill(Pad, top, Inner, GraphHeight, WindowContent.Shade);
            y += GraphHeight + 6;
            return top;
        }

        private static float SlotX(int index, int count) => Pad + Inner - (count - index) * Inner / NetStats.History;

        private void Bar(float x, float width, float top, float height, Color32 color) { if (height > 0) w.Fill(x, top + GraphHeight - height, width, height, color); }

        private void PingGraph(NetStats s)
        {
            int most = Math.Max(50, (int)Math.Ceiling(s.Seconds.Select(v => v.Ping).DefaultIfEmpty(0).Max() / 50.0) * 50);
            Pair("Ping, last minute (red: lost)", most + " ms", Dim);
            float top = Graph(), width = Inner / NetStats.History - 1;
            for (int i = 0; i < s.Seconds.Count; i++)
            {
                int value = s.Seconds[i].Ping;
                if (value == -2) continue;
                Bar(SlotX(i, s.Seconds.Count), width, top, value < 0 ? GraphHeight : Mathf.Max(2, GraphHeight * value / most), value < 0 ? Bad : PingColor(value));
            }
        }

        private void DataGraph(NetStats s)
        {
            int most = Math.Max(1000, s.Seconds.Select(v => Math.Max(v.BytesIn, v.BytesOut)).DefaultIfEmpty(0).Max());
            NetStats.Second last = s.Seconds.Count > 0 ? s.Seconds[s.Seconds.Count - 1] : default;
            w.Text(Pad, y, Inner, "Data", Dim);
            w.Text(Pad + 90, y, 120, $"in {Size(last.BytesIn)}/s", WindowContent.Blue);
            w.Text(Pad + 200, y, 120, $"out {Size(last.BytesOut)}/s", WindowContent.Orange);
            w.Text(Pad, y, Inner, Size(most), Dim, true);
            y += Row;
            float top = Graph(), half = (Inner / NetStats.History - 1) / 2;
            for (int i = 0; i < s.Seconds.Count; i++)
            {
                float x = SlotX(i, s.Seconds.Count);
                Bar(x, half, top, GraphHeight * s.Seconds[i].BytesIn / most, WindowContent.Blue);
                Bar(x + half, half, top, GraphHeight * s.Seconds[i].BytesOut / most, WindowContent.Orange);
            }
        }
    }
}

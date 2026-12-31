using System;
using System.Collections.Generic;
using System.Linq;

using BepInEx.Configuration;
using UnityEngine;
using ZAN.Client;

namespace ZAN.Mod
{
    public enum Corner { TopLeft, TopRight, BottomLeft, BottomRight }

    /// <summary>The ping display and the network stats window. Costs nothing while both are off.</summary>
    internal sealed class Display
    {
        private const float Width = 330, GraphHeight = 70, Row = 17, Pad = 8;

        private static readonly Color Back = new Color(0.07f, 0.08f, 0.1f, 0.88f), Dim = new Color(0.62f, 0.66f, 0.72f), Good = new Color(0.36f, 0.8f, 0.48f),
            Fair = new Color(0.95f, 0.76f, 0.3f), Bad = new Color(0.95f, 0.36f, 0.34f), In = new Color(0.36f, 0.65f, 0.98f), Out = new Color(0.95f, 0.6f, 0.3f);

        private readonly ZanCore core;
        private readonly ConfigEntry<bool> ping, stats;
        private readonly ConfigEntry<Corner> corner;
        private readonly ConfigEntry<KeyCode> pingKey, statsKey;
        private GUIStyle left, right;
        private float y, x;

        public Display(ConfigFile config, ZanCore core)
        {
            this.core = core;
            ping = config.Bind("2. Display", "Show ping", false, "Shows your ping to the ZAN relay on screen.");
            stats = config.Bind("2. Display", "Show network stats", false, "Shows a window with connection details and a graph of the last minute.");
            corner = config.Bind("2. Display", "Position", Corner.TopLeft, "Where the ping and the network stats show.");
            // KeyCode, because the game's mod settings menu can't change a KeyboardShortcut.
            pingKey = config.Bind("2. Display", "Ping key", KeyCode.ScrollLock, "Key that shows or hides your ping.");
            statsKey = config.Bind("2. Display", "Network stats key", KeyCode.PageUp, "Key that shows or hides the network stats.");
        }

        public void Update()
        {
            if (Input.GetKeyDown(pingKey.Value)) ping.Value = !ping.Value;
            if (Input.GetKeyDown(statsKey.Value)) stats.Value = !stats.Value;
        }

        public void Draw()
        {
            if (!ping.Value && !stats.Value || Event.current.type != EventType.Repaint) return;
            if (left == null)
            {
                left = new GUIStyle(GUI.skin.label) { fontSize = 12, padding = new RectOffset(), margin = new RectOffset(), wordWrap = false, clipping = TextClipping.Clip, alignment = TextAnchor.MiddleLeft };
                left.normal.textColor = Color.white;
                right = new GUIStyle(left) { alignment = TextAnchor.MiddleRight };
            }
            Matrix4x4 before = GUI.matrix;
            float scale = Mathf.Max(1, Screen.height / 1080f);
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1));
            if (stats.Value) DrawStats(Screen.width / scale, Screen.height / scale); else DrawPing(Screen.width / scale, Screen.height / scale);
            GUI.matrix = before;
        }

        private Rect Place(float width, float height, float screenWidth, float screenHeight)
        {
            bool atLeft = corner.Value == Corner.TopLeft || corner.Value == Corner.BottomLeft, atTop = corner.Value == Corner.TopLeft || corner.Value == Corner.TopRight;
            return new Rect(atLeft ? 10 : screenWidth - width - 10, atTop ? 10 : screenHeight - height - 10, width, height);
        }

        private static void Fill(Rect area, Color color) => GUI.DrawTexture(area, Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0, color, 0, 0);

        private static Color PingColor(int ms) => ms < 0 ? Dim : ms < 80 ? Good : ms < 160 ? Fair : Bad;

        private void Text(Rect area, string text, Color color, bool atRight = false)
        {
            GUIStyle style = atRight ? right : left;
            style.normal.textColor = color;
            style.Draw(area, text, false, false, false, false);
        }

        private void Line(string name, string value, Color? color = null)
        {
            Text(new Rect(x, y, Width - 2 * Pad, Row), name, Dim);
            Text(new Rect(x + 90, y, Width - 2 * Pad - 90, Row), value, color ?? Color.white);
            y += Row;
        }

        private void DrawPing(float screenWidth, float screenHeight)
        {
            if (core.Connection == ZanConnection.Idle) return;
            string text = core.Ping >= 0 ? "ZAN " + core.Ping + " ms" : core.Connection == ZanConnection.Connected ? "ZAN ..." : "ZAN " + core.Connection.ToString().ToLowerInvariant();
            Rect box = Place(100, 20, screenWidth, screenHeight);
            Fill(box, Back);
            Text(new Rect(box.x + 6, box.y, box.width - 12, box.height), text, PingColor(core.Ping));
        }

        private static string Size(double bytes) => bytes < 1000 ? $"{bytes:0} B" : bytes < 1_000_000 ? $"{bytes / 1000:0.0} KB" : $"{bytes / 1_000_000:0.0} MB";

        private void DrawStats(float screenWidth, float screenHeight)
        {
            NetStats s = core.Stats;
            List<KeyValuePair<string, NetStats.ModUse>> mods = s.Mods.OrderBy(m => m.Key).ToList();
            List<IZanRoom> rooms = core.Rooms.ToList();
            string refused = core.RefusedBecause;
            float height = 2 * Pad + 6 * Row + 2 * (GraphHeight + Row + 6) + (mods.Count + 1) * Row + (rooms.Count + 1) * Row + (refused == null ? 0 : Row);
            Rect box = Place(Width, height, screenWidth, screenHeight);
            Fill(box, Back);
            x = box.x + Pad; y = box.y + Pad;

            Text(new Rect(x, y, Width - 2 * Pad, Row), "Zeepkist Advanced Networking", Color.white);
            y += Row;
            Line("Connection", core.Connection == ZanConnection.Connected ? core.Transport : core.Connection.ToString(), core.Connection == ZanConnection.Connected ? Good : Dim);
            if (refused != null) Line("Reason", refused, Bad);
            Line("Ping", core.Ping < 0 ? "-" : core.Ping + " ms", PingColor(core.Ping));
            Line("Jitter", s.Jitter + " ms");
            Line("Lost pings", s.LossPercent + "%", s.LossPercent == 0 ? Color.white : s.LossPercent < 5 ? Fair : Bad);
            NetStats.Second last = s.Seconds.Count > 0 ? s.Seconds[s.Seconds.Count - 1] : default;
            Line("Data", $"in {Size(last.BytesIn)}/s, out {Size(last.BytesOut)}/s");

            PingGraph(s);
            DataGraph(s);

            Text(new Rect(x, y, Width - 2 * Pad, Row), "Mods, in and out per second", Dim); y += Row;
            foreach (var mod in mods)
            {
                Text(new Rect(x, y, Width - 2 * Pad - 130, Row), mod.Key, Color.white);
                Text(new Rect(x, y, Width - 2 * Pad, Row), Size(mod.Value.InPerSecond) + " / " + Size(mod.Value.OutPerSecond), Color.white, true);
                y += Row;
            }
            Text(new Rect(x, y, Width - 2 * Pad, Row), rooms.Count == 0 ? "No rooms" : "Rooms", Dim); y += Row;
            foreach (IZanRoom room in rooms)
            {
                string who = room.State != ZanRoomState.Joined ? room.State.ToString().ToLowerInvariant()
                    : room.PlayerCount + (room.PlayerCount == 1 ? " player" : " players") + (room.IsPaused ? ", paused" : room.IsHost ? ", you are host" : "");
                Text(new Rect(x, y, Width - 2 * Pad - 130, Row), core.ModOf(room) + (room.Name == "" ? "" : " / " + room.Name), Color.white);
                Text(new Rect(x, y, Width - 2 * Pad, Row), who, Color.white, true);
                y += Row;
            }
        }

        private Rect GraphBox(string title, string scale)
        {
            Text(new Rect(x, y, Width - 2 * Pad, Row), title, Dim);
            Text(new Rect(x, y, Width - 2 * Pad, Row), scale, Dim, true);
            y += Row;
            var area = new Rect(x, y, Width - 2 * Pad, GraphHeight);
            Fill(area, new Color(1, 1, 1, 0.05f));
            y += GraphHeight + 6;
            return area;
        }

        /// <summary>The newest second is at the right edge.</summary>
        private static float SlotX(Rect area, int index, int count, out float width)
        {
            width = area.width / NetStats.History;
            return area.xMax - (count - index) * width;
        }

        private void PingGraph(NetStats s)
        {
            int top = Math.Max(50, (int)Math.Ceiling(s.Seconds.Select(v => v.Ping).DefaultIfEmpty(0).Max() / 50.0) * 50);
            Rect area = GraphBox("Ping, last minute (red: lost)", top + " ms");
            for (int i = 0; i < s.Seconds.Count; i++)
            {
                int value = s.Seconds[i].Ping;
                if (value == -2) continue;
                float left = SlotX(area, i, s.Seconds.Count, out float width);
                float h = value < 0 ? area.height : Mathf.Max(2, area.height * value / top);
                Fill(new Rect(left, area.yMax - h, width - 1, h), value < 0 ? Bad : PingColor(value));
            }
        }

        private void DataGraph(NetStats s)
        {
            int top = Math.Max(1000, s.Seconds.Select(v => Math.Max(v.BytesIn, v.BytesOut)).DefaultIfEmpty(0).Max());
            Rect area = GraphBox("Data per second (blue: in, orange: out)", Size(top));
            for (int i = 0; i < s.Seconds.Count; i++)
            {
                float left = SlotX(area, i, s.Seconds.Count, out float width), half = (width - 1) / 2;
                float inHeight = area.height * s.Seconds[i].BytesIn / top, outHeight = area.height * s.Seconds[i].BytesOut / top;
                Fill(new Rect(left, area.yMax - inHeight, half, inHeight), In);
                Fill(new Rect(left + half, area.yMax - outHeight, half, outHeight), Out);
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;
using Imui.Core;
using Imui.IO.Events;
using UnityEngine;
using ZeepSDK.UI;

namespace ZAN.Windows
{
    /// <summary>
    /// What a window shows, from the top left. Doesn't touch ZeepSDK, so it is safe to use when that isn't installed.
    /// The look is fixed on purpose: these windows don't follow the player's ZeepSDK theme.
    /// </summary>
    internal sealed class WindowContent
    {
        public const float Row = 17, Pad = 8, TextSize = 12, CharWidth = 7.2f; // the font gives every character the same width

        public static readonly Color32 Back = new Color32(18, 20, 26, 224), Shade = new Color32(255, 255, 255, 13), White = new Color32(255, 255, 255, 255),
            Dim = new Color32(158, 168, 184, 255), Good = new Color32(92, 204, 122, 255), Fair = new Color32(242, 194, 77, 255), Bad = new Color32(242, 92, 87, 255),
            Blue = new Color32(92, 166, 250, 255), Orange = new Color32(242, 153, 77, 255);

        public struct Item
        {
            public Rect Area;
            public Color32 Color;
            /// <summary>Null for a filled rectangle.</summary>
            public string Text;
            /// <summary>0 is left, 1 is right.</summary>
            public float Align;
        }

        public readonly List<Item> Items = new List<Item>();
        public float Width, Height;

        public void Clear() { Items.Clear(); Width = Height = 0; }
        public void Fill(float x, float y, float width, float height, Color32 color) => Items.Add(new Item { Area = new Rect(x, y, width, height), Color = color });
        public void Text(float x, float y, float width, string text, Color32 color, bool atRight = false) =>
            Items.Add(new Item { Area = new Rect(x, y, width, Row), Color = color, Text = text, Align = atRight ? 1 : 0 });
    }

    /// <summary>
    /// A small window in the game's own UI system, which ZeepSDK offers to mods. It shows while driving, never takes the keyboard,
    /// and can be dragged whenever the cursor shows. Its place is saved.
    /// </summary>
    internal sealed class ZeepWindow
    {
        private readonly string name;
        private readonly Func<bool> visible;
        private readonly Action<WindowContent> fill;
        private readonly float refresh;
        private readonly ConfigEntry<Vector2> place;
        private readonly ManualLogSource log;
        private readonly WindowContent content = new WindowContent();
        private object drawer;
        private float nextFill;
        private bool broken;

        /// <param name="place">Where it is: 0, 0 is the top left corner of the screen and 1, 1 the bottom right.</param>
        /// <param name="refresh">Seconds between new contents. In between it only draws them again.</param>
        public ZeepWindow(string name, ConfigEntry<Vector2> place, float refresh, Func<bool> visible, Action<WindowContent> fill, ManualLogSource log)
        {
            this.name = name; this.place = place; this.refresh = refresh; this.visible = visible; this.fill = fill; this.log = log;
            if (!Available) return;
            try { drawer = Add(this); }
            catch (Exception e) { Break(e); }
        }

        /// <summary>Without ZeepSDK there are no windows, and everything else works.</summary>
        public static bool Available => Chainloader.PluginInfos.ContainsKey("ZeepSDK");

        /// <summary>Shows the newest numbers in the next frame.</summary>
        public void Refresh() => nextFill = 0;

        public void Remove()
        {
            if (drawer == null) return;
            try { Take(drawer); } catch (Exception) { } // the game is closing
            drawer = null;
        }

        // Apart from the rest, because these fail to load when ZeepSDK is missing or changed.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object Add(ZeepWindow window) { var drawer = new Drawer(window); UIApi.AddZeepGUIDrawer(drawer); return drawer; }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Take(object drawer) => UIApi.RemoveZeepGUIDrawer((Drawer)drawer);

        private void Break(Exception e)
        {
            broken = true;
            log.LogError($"The window \"{name}\" is switched off until the game restarts: {e}");
        }

        private sealed class Drawer : IZeepGUIDrawer
        {
            private const int Order = 1; // under real windows, such as the mod settings
            private const float Margin = 10;
            private readonly ZeepWindow window;
            private bool dragging;
            private Vector2 corner;

            public Drawer(ZeepWindow window) => this.window = window;

            /// <summary>ZeepSDK doesn't catch errors, so one here would stop every other mod's windows too.</summary>
            public void OnZeepGUI(ImGui gui)
            {
                if (window.broken) return;
                try
                {
                    if (window.visible()) Draw(gui);
                    else { dragging = false; window.nextFill = 0; }
                }
                catch (Exception e) { window.Break(e); }
            }

            private void Draw(ImGui gui)
            {
                WindowContent content = window.content;
                if (Time.unscaledTime >= window.nextFill)
                {
                    window.nextFill = Time.unscaledTime + window.refresh;
                    content.Clear();
                    window.fill(content);
                }
                if (content.Items.Count == 0) return;

                // y goes up here.
                Vector2 screen = gui.Canvas.ScreenSize;
                var free = new Vector2(Mathf.Max(1, screen.x - content.Width - 2 * Margin), Mathf.Max(1, screen.y - content.Height - 2 * Margin));
                if (!dragging) corner = new Vector2(Mathf.Clamp01(window.place.Value.x) * free.x, Mathf.Clamp01(window.place.Value.y) * free.y);
                gui.Canvas.PushOrder(Order);
                try
                {
                    Drag(gui, free, screen);
                    float left = Margin + corner.x, top = screen.y - Margin - corner.y;
                    gui.Canvas.Rect(new ImRect(left, top - content.Height, content.Width, content.Height), WindowContent.Back);
                    foreach (WindowContent.Item item in content.Items)
                    {
                        var area = new ImRect(left + item.Area.x, top - item.Area.yMax, item.Area.width, item.Area.height);
                        if (item.Text == null) { gui.Canvas.Rect(area, item.Color); continue; }
                        var settings = new ImTextSettings(WindowContent.TextSize, item.Align, 0.5f);
                        gui.Canvas.Text(item.Text, item.Color, area, in settings);
                    }
                }
                finally { gui.Canvas.PopOrder(); }
            }

            private void Drag(ImGui gui, Vector2 free, Vector2 screen)
            {
                uint id = gui.GetControlId(window.name);
                // Without a cursor it must not take clicks from the game.
                if (!Cursor.visible) { if (dragging) Drop(gui, free); return; }
                gui.RegisterControl(id, new ImRect(Margin + corner.x, screen.y - Margin - corner.y - window.content.Height, window.content.Width, window.content.Height));
                ImMouseEvent mouse = gui.Input.MouseEvent;
                if (!dragging)
                {
                    if (mouse.Type != ImMouseEventType.Down && mouse.Type != ImMouseEventType.BeginDrag || !mouse.LeftButton || !gui.IsControlHovered(id)) return;
                    dragging = true;
                    gui.SetActiveControl(id, ImControlFlag.Draggable);
                }
                else if (!gui.IsControlActive(id) || mouse.Type == ImMouseEventType.Up) { Drop(gui, free); return; }
                if (mouse.Type == ImMouseEventType.BeginDrag || mouse.Type == ImMouseEventType.Drag)
                    corner = new Vector2(Mathf.Clamp(corner.x + mouse.Delta.x, 0, free.x), Mathf.Clamp(corner.y - mouse.Delta.y, 0, free.y));
                if (mouse.Type != ImMouseEventType.None) gui.Input.UseMouseEvent();
            }

            private void Drop(ImGui gui, Vector2 free)
            {
                dragging = false;
                if (gui.IsControlActive(gui.GetControlId(window.name))) gui.ResetActiveControl();
                window.place.Value = new Vector2(corner.x / free.x, corner.y / free.y);
            }
        }
    }
}

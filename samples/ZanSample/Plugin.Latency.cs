using System;
using System.Collections.Generic;
using System.Linq;

using BepInEx.Configuration;
using UnityEngine;
using ZAN;

namespace ZanSample
{
    /// <summary>
    /// Measures how long the other players' updates take: to the relay, waiting there, to this player, and until the car is on screen.
    /// PCs don't agree on the time, so everything is measured on <see cref="IZanService.ServerTime"/>, the relay's clock.
    /// </summary>
    public partial class Plugin
    {
        private const byte StampStream = 2;
        private const float LogEvery = 10, LogEveryWhenHidden = 60;

        private readonly Dictionary<ulong, Latency> latencies = new Dictionary<ulong, Latency>();
        private ConfigEntry<bool> showLatency;
        private ConfigEntry<KeyCode> latencyKey;
        private float nextStamp, lastLatencyLog, nextLatencyText;
        private GUIStyle leftText, rightText;
        private List<string[]> latencyRows = new List<string[]>();

        private void SetupLatency()
        {
            showLatency = Config.Bind("Latency", "Show latency test", false, "Shows how long the other players' updates take to reach the relay and you.");
            latencyKey = Config.Bind("Latency", "Latency test key", KeyCode.PageUp, "Shows or hides the latency test.");
            room.LatestReceived += OnStamp;
            room.PlayerLeft += player => latencies.Remove(player);
            room.Closed += _ => latencies.Clear();
        }

        private void UpdateLatency()
        {
            if (Input.GetKeyDown(latencyKey.Value)) { showLatency.Value = !showLatency.Value; nextLatencyText = 0; }
            if (Time.unscaledTime - lastLatencyLog < (showLatency.Value ? LogEvery : LogEveryWhenHidden)) return;
            lastLatencyLog = Time.unscaledTime;
            foreach (var other in latencies)
                if (other.Value.HasSamples) zan.Log($"latency from {NameOf(other.Key)} ({other.Key}), now/average/worst of the last {Latency.Window} s in ms: "
                    + string.Join(", ", other.Value.Rows(Zan.Service.ServerTimeError).Select(r => $"{r[0]} {r[1]}/{r[2]}/{r[3]} {r[4]}")));
        }

        /// <summary>
        /// Once a second, what this game's own clock says and what the relay's clock says. With it the others can tell when each
        /// car update was sent, without making those larger.
        /// </summary>
        private void SendStamp()
        {
            if (room.PlayerCount < 2 || Time.unscaledTime < nextStamp || Zan.Service.ServerTimeError < 0) return;
            nextStamp = Time.unscaledTime + 1;
            room.SendLatest(StampStream, new ZanWriter(14).Long(Zan.Service.ServerTime).Float(Time.unscaledTime).UShort((ushort)Mathf.Min(Zan.Service.ServerTimeError, ushort.MaxValue)).ToArray());
        }

        private void OnStamp(ZanMessage message)
        {
            if (message.Type != StampStream || message.Data.Length != 14 || Zan.Service.ServerTimeError < 0) return;
            ZanReader r = message.Reader();
            long sent = r.Long();
            float gameTime = r.Float();
            int error = r.UShort();
            // Other players can send anything.
            if (float.IsNaN(gameTime) || float.IsInfinity(gameTime) || sent < message.ServerTime - 60_000 || sent > message.ServerTime + 60_000) return;
            if (!latencies.TryGetValue(message.SenderSteamId, out Latency latency)) latencies[message.SenderSteamId] = latency = new Latency();
            latency.Stamp(message, sent, gameTime, error);
        }

        private string[] LatencyHeader(string name) => new[] { name, "now", "average", "worst", "accuracy" };

        private void DrawLatency(float top)
        {
            if (!showLatency.Value || Event.current.type != EventType.Repaint) return;
            if (leftText == null)
            {
                leftText = new GUIStyle(GUI.skin.label) { fontSize = 13, padding = new RectOffset(), margin = new RectOffset(), wordWrap = false, alignment = TextAnchor.MiddleLeft };
                leftText.normal.textColor = Color.white;
                rightText = new GUIStyle(leftText) { alignment = TextAnchor.MiddleRight };
            }
            // Numbers that change every frame can't be read.
            if (Time.unscaledTime >= nextLatencyText) { nextLatencyText = Time.unscaledTime + 0.5f; latencyRows = LatencyText(); }

            const float width = 480, row = 18, pad = 10;
            Matrix4x4 before = GUI.matrix;
            float scale = Mathf.Max(1, Screen.height / 1080f);
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1));
            var box = new Rect((Screen.width / scale - width) / 2, top / scale + 10, width, 2 * pad + row * latencyRows.Count);
            GUI.DrawTexture(box, Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0, new Color(0.07f, 0.08f, 0.1f, 0.88f), 0, 0);
            float y = box.y + pad;
            foreach (string[] line in latencyRows)
            {
                leftText.Draw(new Rect(box.x + pad, y, width - 2 * pad, row), line[0], false, false, false, false);
                for (int i = 1; i < line.Length; i++) rightText.Draw(new Rect(box.x + 150 + 65 * i, y, 60, row), line[i], false, false, false, false);
                y += row;
            }
            GUI.matrix = before;
        }

        private List<string[]> LatencyText()
        {
            var rows = new List<string[]> { new[] { $"Latency test, last {Latency.Window} seconds, in ms ({latencyKey.Value} hides this)" } };
            if (room.State != ZanRoomState.Joined) rows.Add(new[] { "Not in a room" });
            else if (Zan.Service.ServerTimeError < 0) rows.Add(new[] { "Working out the relay's clock" });
            else if (room.PlayerCount < 2) rows.Add(new[] { "Nobody else here has this mod" });
            else if (latencies.Count == 0) rows.Add(new[] { "Waiting for the others. They need sample 0.2.3 or later" });
            foreach (var other in latencies)
            {
                rows.Add(new[] { "" });
                rows.Add(LatencyHeader("From " + NameOf(other.Key)));
                rows.AddRange(other.Value.Rows(Zan.Service.ServerTimeError));
            }
            if (latencies.Count > 0 && realtime.Value) rows.Add(new[] { $"On screen includes {smoothing.Value} ms of smoothing" });
            return rows;
        }
    }

    /// <summary>The measured times of one other player.</summary>
    internal sealed class Latency
    {
        public const int Window = 10;

        /// <summary>One step of the way, in milliseconds, over the last seconds.</summary>
        private sealed class Step
        {
            private readonly Queue<(float at, double ms)> samples = new Queue<(float, double)>();
            private double last;

            public void Add(double ms) { last = ms; samples.Enqueue((Time.unscaledTime, ms)); Trim(); }
            public bool Any { get { Trim(); return samples.Count > 0; } }
            private void Trim() { while (samples.Count > 0 && Time.unscaledTime - samples.Peek().at > Window) samples.Dequeue(); }

            public string[] Row(string name, int accuracy) => Any
                ? new[] { name, $"{last:0}", $"{samples.Average(s => s.ms):0}", $"{samples.Max(s => s.ms):0}", "±" + accuracy }
                : new[] { name, "-", "-", "-", "" };
        }

        private readonly Step toRelay = new Step(), atRelay = new Step(), toMe = new Step(), received = new Step(), onScreen = new Step();
        // Add this to the sender's own clock, in milliseconds, to get the relay's.
        private double toRelayClock;
        private int senderError;
        private float lastCar = float.MinValue;

        public bool HasSamples => received.Any;

        public void Stamp(ZanMessage message, long sent, float gameTime, int error)
        {
            toRelayClock = sent - gameTime * 1000.0;
            senderError = error;
            // While the player drives, the car updates say it better: there are more of them.
            if (Time.unscaledTime - lastCar > 1) Measure(message, sent);
        }

        public void Car(ZanMessage message, float gameTime)
        {
            lastCar = Time.unscaledTime;
            Measure(message, gameTime * 1000.0 + toRelayClock);
        }

        private void Measure(ZanMessage message, double sent)
        {
            toRelay.Add(message.ServerTime - sent);
            atRelay.Add(message.ServerSentTime - message.ServerTime);
            toMe.Add(message.ReceivedTime - message.ServerSentTime);
            received.Add(message.ReceivedTime - sent);
        }

        /// <summary>The car is now drawn as it was at this moment of the sender's clock.</summary>
        public void Shown(float gameTime)
        {
            // When a player stops driving, the last position stays for a moment. That isn't latency.
            if (Time.unscaledTime - lastCar < 0.3f) onScreen.Add(Zan.Service.ServerTime - (gameTime * 1000.0 + toRelayClock));
        }

        public IEnumerable<string[]> Rows(int myError)
        {
            yield return toRelay.Row("Sent to relay", senderError);
            yield return atRelay.Row("Waits at relay", 1);
            yield return toMe.Row("Relay to you", myError);
            yield return received.Row("Received after", senderError + myError);
            yield return onScreen.Row("On screen after", senderError + myError);
        }
    }
}

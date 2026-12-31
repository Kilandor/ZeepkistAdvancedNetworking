using System.Collections.Generic;
using System.Linq;

using BepInEx.Configuration;
using UnityEngine;
using ZAN;
using ZAN.Windows;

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
        private float nextStamp, lastLatencyLog;
        private ZeepWindow latencyList;

        private void SetupLatency()
        {
            showLatency = Config.Bind("Latency", "Show latency test", false, "Shows a list of the other players, with how many milliseconds their updates take to the server, to you, and until you see them. A ! means late or lost updates. BepInEx/ZAN.log has more numbers.");
            latencyKey = Config.Bind("Latency", "Latency test key", KeyCode.PageUp, "Shows or hides the latency test.");
            latencyPlace = Config.Bind("Latency", "Position", new Vector2(0.25f, 0), "Where the list is" + PositionHelp);
            latencyList = new ZeepWindow("ZAN sample latency", latencyPlace, 0.5f, () => showLatency.Value, FillLatency, Logger);
            room.LatestReceived += OnStamp;
            room.PlayerLeft += player => latencies.Remove(player);
            room.Closed += _ => latencies.Clear();
        }

        private void UpdateLatency()
        {
            Toggle(latencyKey, showLatency);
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

        /// <summary>One line for each other player, the slowest first.</summary>
        private void FillLatency(WindowContent content)
        {
            const int most = 16;
            const float name = 140, column = 54;
            // Players with an older version send cars, but nothing to measure with.
            var players = latencies.Keys.Union(cars.Keys).Select(id => (id, times: latencies.TryGetValue(id, out Latency latency) ? latency : null))
                .OrderByDescending(p => p.times?.ToMe ?? -1).ThenBy(p => p.id).ToList();
            content.Width = 2 * WindowContent.Pad + name + 3 * column;
            float y = WindowContent.Pad;
            void Line(string first, string relay, string me, string seen, Color32 color)
            {
                content.Text(WindowContent.Pad, y, name, first, color);
                content.Text(WindowContent.Pad + name, y, column, relay, color, true);
                content.Text(WindowContent.Pad + name + column, y, column, me, color, true);
                content.Text(WindowContent.Pad + name + 2 * column, y, column, seen, color, true);
                y += WindowContent.Row;
            }
            Line("Player (ms)", "Server", "You", "Seen", WindowContent.Dim);
            foreach (var (id, times) in players.Take(most))
            {
                string who = NameOf(id);
                if (who.Length > 16) who = who.Substring(0, 15) + "…";
                bool trouble = times != null && times.Trouble;
                Line(who, Number(times?.ToRelay), Number(times?.ToMe), Number(times?.OnScreen), trouble ? WindowContent.Fair : WindowContent.White);
                if (trouble) content.Text(WindowContent.Pad + name - 10, y - WindowContent.Row, 20, "!", WindowContent.Bad);
            }
            if (players.Count > most) Line($"and {players.Count - most} more", "", "", "", WindowContent.Dim);
            if (players.Count == 0) Line(room.State == ZanRoomState.Joined ? "Nobody else here has this mod" : "Not in a room", "", "", "", WindowContent.Dim);
            content.Height = y + WindowContent.Pad;
        }

        private static string Number(double? ms) => ms == null ? "-" : ms.Value.ToString("0");
    }

    /// <summary>The measured times of one other player.</summary>
    internal sealed class Latency
    {
        public const int Window = 10;
        private const float Recently = 2, LongGap = 0.1f, Pause = 1, Late = 50;

        /// <summary>One step of the way, in milliseconds, over the last seconds.</summary>
        private sealed class Step
        {
            private readonly Queue<(float at, double ms)> samples = new Queue<(float, double)>();
            private double last;

            public void Add(double ms) { last = ms; samples.Enqueue((Time.unscaledTime, ms)); Trim(); }
            public bool Any { get { Trim(); return samples.Count > 0; } }
            private void Trim() { while (samples.Count > 0 && Time.unscaledTime - samples.Peek().at > Window) samples.Dequeue(); }

            public double? Recent(float seconds)
            {
                double sum = 0; int count = 0;
                foreach (var s in samples) if (Time.unscaledTime - s.at <= seconds) { sum += s.ms; count++; }
                return count == 0 ? (double?)null : sum / count;
            }

            public string[] Row(string name, int accuracy) => Any
                ? new[] { name, $"{last:0}", $"{samples.Average(s => s.ms):0}", $"{samples.Max(s => s.ms):0}", "±" + accuracy }
                : new[] { name, "-", "-", "-", "" };
        }

        private readonly Step toRelay = new Step(), atRelay = new Step(), toMe = new Step(), received = new Step(), onScreen = new Step();
        // Add this to the sender's own clock, in milliseconds, to get the relay's.
        private double toRelayClock;
        private int senderError;
        private float lastCar = float.MinValue, lastCarSent, lastTrouble = float.MinValue;

        /// <summary>Averages of the last moments: until the relay had it, until this player had it, until it was on screen.</summary>
        public double? ToRelay => toRelay.Recent(Recently);
        public double? ToMe => received.Recent(Recently);
        public double? OnScreen => onScreen.Recent(Recently);
        /// <summary>Updates came late or not at all just now.</summary>
        public bool Trouble => Time.unscaledTime - lastTrouble < Recently;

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
            // Updates leave 25 times per second. A long gap in when they were sent means some got lost, unless the player stopped driving.
            float gap = gameTime - lastCarSent;
            lastCarSent = gameTime;
            double took = message.ReceivedTime - (gameTime * 1000.0 + toRelayClock);
            if (gap > LongGap && gap < Pause || received.Any && took > received.Recent(Window) + Late) lastTrouble = Time.unscaledTime;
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

#if DEVLAUNCHER
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using DevLauncher;
using UnityEngine;
using ZAN;
using ZAN.Windows;

namespace ZanSample
{
    /// <summary>Commands for automatic tests in the game. Not needed in a normal mod.</summary>
    public partial class Plugin
    {
        private readonly List<string> events = new List<string>();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RegisterTestCommands()
        {
            room.Joined += () => events.Add("joined");
            room.Closed += r => events.Add("closed " + r);
            room.Paused += () => events.Add("paused");
            room.Resumed += () => events.Add("resumed");
            room.PlayerJoined += p => events.Add("in " + p);
            room.PlayerLeft += p => events.Add("out " + p);
            Zan.Service.ConnectionChanged += c => events.Add("connection " + c);
            DevLauncherApi.RegisterCommand("zansample.state", m => new
            {
                connection = Zan.Service.Connection.ToString(), ping = Zan.Service.Ping, status = zan.Status.ToString(), room = room.State.ToString(),
                players = room.PlayerCount, isHost = room.IsHost, host = room.HostSteamId.ToString(), paused = room.IsPaused, total = Total, cars = DescribeCars(), events = events.ToArray()
            });
            DevLauncherApi.RegisterCommand("zansample.count", m => { Count(1); return null; });
            DevLauncherApi.RegisterCommand("zansample.realtime", m => { realtime.Value = (bool)m["on"]; return null; }, "on");
            // Fake players never drive, so their ghost stays hidden until it gets a first position.
            DevLauncherApi.RegisterCommand("zansample.wake", m => { foreach (OtherCar c in cars.Values) c.Ghost.Reset(c.GamePosition, c.Ghost.ghostModel.transform.rotation); return null; });
            DevLauncherApi.RegisterCommand("zansample.drawothers", m => { GameSettingsScriptableObject game = PlayerManager.Instance.instellingen.Settings; bool was = game.online_drawOthers; game.online_drawOthers = (bool)m["on"]; return new { was }; }, "on");
            // Gives fake players the game's own position updates too, two seconds late, like a real player's.
            DevLauncherApi.RegisterCommand("zansample.gamefeed", m => { room.LatestReceived += GameFeed; return null; });
            DevLauncherApi.RegisterCommand("zansample.latency", m => { showLatency.Value = (bool)m["on"]; var c = new WindowContent(); FillLatency(c); return c.Items.Where(i => i.Text != null).GroupBy(i => i.Area.y).Select(g => string.Join(" | ", g.Select(i => i.Text))).ToArray(); }, "on");
            DevLauncherApi.RegisterCommand("zansample.box", m => { showBox.Value = (bool)m["on"]; return null; }, "on");
            // Moves every window of a mod away and presses its reset button, like the mod settings do.
            DevLauncherApi.RegisterCommand("zansample.resetwindows", m =>
            {
                var all = BepInEx.Bootstrap.Chainloader.PluginInfos[(string)m["mod"]].Instance.Config;
                var places = all.Select(e => e.Value).OfType<BepInEx.Configuration.ConfigEntry<UnityEngine.Vector2>>().ToArray();
                foreach (var p in places) p.Value = new UnityEngine.Vector2(0.4f, 0.6f);
                var button = (BepInEx.Configuration.ConfigEntry<bool>)all.Single(e => e.Key.Key == "Reset window positions").Value;
                string moved = string.Join(" ", places.Select(p => p.Value));
                button.Value = !button.Value;
                return new { moved, after = string.Join(" ", places.Select(p => p.Definition.Key + " " + p.Value)) };
            }, "mod");
            // What the game itself hears when a player goes into photo mode or comes back.
            DevLauncherApi.RegisterCommand("zansample.photomode", m =>
            {
                foreach (OtherCar c in cars.Values) c.Ghost.ZeepkistStateChanged(new ZeepkistNetworking.PlayerZeepkistStatePacket { Time = ZeepkistClient.NetworkClientManager.Instance.ServerTime.Time, IsPhotoMode = (bool)m["on"] });
                return null;
            }, "on");
            DevLauncherApi.RegisterCommand("zansample.shown", m => cars.Values.Select(c => new { car = c.Ghost.ghostModel.gameObject.activeSelf, camera = c.Ghost.cameraManModel.gameObject.activeSelf, photoMode = c.Ghost.isPhotoMode }).ToArray());
            DevLauncherApi.RegisterCommand("zansample.trace", async m => await Trace((float)m["seconds"]), "seconds");
            DevLauncherApi.RegisterCommand("zansample.announce", m => room.SetListing(new ZanWriter().String("sample").ToArray()).ToString());
            DevLauncherApi.RegisterCommand("zansample.listings", async m => (object)(await zan.GetListingsAsync()).Select(l => new { l.LobbyId, players = l.PlayerCount, text = l.Reader().String() }).ToArray());
            DevLauncherApi.RegisterCommand("zansample.leavelobby", m => { FindObjectOfType<PhotonZeepkist>().DisconnectFromZeepkistRoom(); return null; });
            DevLauncherApi.RegisterCommand("zansample.joinlisting", async m => (object)zan.JoinLobby((await zan.GetListingsAsync()).FirstOrDefault()));
            DevLauncherApi.RegisterCommand("zansample.show", m =>
            {
                BepInEx.Configuration.ConfigFile config = BepInEx.Bootstrap.Chainloader.PluginInfos["com.kilandor.zan"].Instance.Config;
                config.TryGetEntry("2. Display", "Show ping", out BepInEx.Configuration.ConfigEntry<bool> ping);
                config.TryGetEntry("2. Display", "Show network stats", out BepInEx.Configuration.ConfigEntry<bool> stats);
                config.TryGetEntry("1. General", "Enabled", out BepInEx.Configuration.ConfigEntry<bool> on);
                ping.Value = (bool)m["ping"]; stats.Value = (bool)m["stats"]; on.Value = (bool)m["enabled"];
                return null;
            }, "ping", "stats", "enabled");
        }

        private async void GameFeed(ZanMessage message)
        {
            if (!CarPose.TryRead(message, out CarPose pose) || !cars.TryGetValue(message.SenderSteamId, out OtherCar car) || car.Ghost == null) return;
            await Task.Delay(2000);
            Vector3 turn = pose.Rotation.eulerAngles;
            car.Ghost.UpdatePosition(new ZeepkistNetworking.PlayerZeepkistPositionPacket
            {
                SentTime = ZeepkistClient.NetworkClientManager.Instance.ServerTime.Time,
                TransformState = new ZeepkistNetworking.NetworkTransformState
                {
                    PositionX = pose.Position.x, PositionY = pose.Position.y, PositionZ = pose.Position.z, RotAngleX = turn.x, RotAngleY = turn.y, RotAngleZ = turn.z,
                    HasPositionX = true, HasPositionY = true, HasPositionZ = true, HasRotAngleX = true, HasRotAngleY = true, HasRotAngleZ = true
                }
            });
        }

        /// <summary>How evenly the first other car moves on screen, frame by frame.</summary>
        private async Task<object> Trace(float seconds)
        {
            OtherCar car = cars.Values.First();
            Transform model = car.Ghost.ghostModel.transform;
            var speeds = new List<float>();
            Vector3 last = model.position;
            float until = Time.unscaledTime + seconds;
            while (Time.unscaledTime < until)
            {
                await Task.Yield();
                if (Time.unscaledDeltaTime <= 0) continue;
                speeds.Add(Vector3.Distance(model.position, last) / Time.unscaledDeltaTime);
                last = model.position;
            }
            speeds.RemoveAt(0);
            float average = speeds.Average();
            TryGetMyCar(out CarPose mine);
            return new
            {
                frames = speeds.Count, average, slowest = speeds.Min(), fastest = speeds.Max(), uneven = Mathf.Sqrt(speeds.Average(s => (s - average) * (s - average))),
                shown = model.gameObject.activeInHierarchy, at = model.position.ToString(), game = car.GamePosition.ToString(), myCar = mine.Position.ToString(), toMyCar = Vector3.Distance(model.position, mine.Position)
            };
        }
    }
}
#endif

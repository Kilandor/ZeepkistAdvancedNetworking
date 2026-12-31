#if DEVLAUNCHER
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using DevLauncher;
using ZAN;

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
                players = room.PlayerCount, isHost = room.IsHost, host = room.HostSteamId.ToString(), paused = room.IsPaused, total = Total, position = positions.Select(p => p.Key + ": " + p.Value).FirstOrDefault(), events = events.ToArray()
            });
            DevLauncherApi.RegisterCommand("zansample.count", m => { Count(1); return null; });
            DevLauncherApi.RegisterCommand("zansample.position", m => { SendPosition(1, 2, 3); return null; });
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
    }
}
#endif

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Configuration;
using Steamworks;
using UnityEngine;
using ZAN.Client;
using ZeepkistClient;
using LobbyType = ZeepkistNetworking.LobbyType;

namespace ZAN.Mod
{
    /// <summary>Connects the game to the client core: Steam login, which lobby, whose turn as host, and the displays.</summary>
    [BepInPlugin(Id, "ZeepkistAdvancedNetworking", Version)]
    [BepInDependency("ZeepSDK", BepInDependency.DependencyFlags.SoftDependency)] // only for the windows
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Id = "com.kilandor.zan", Version = "0.1.4";

        private ZanCore core;
        private ConfigEntry<bool> on;
        private Display display;
        private LogFile log;
        private float nextLobbyCheck;

        private void Awake()
        {
            on = Config.Bind("1. General", "Enabled", true, "Lets mods that use ZAN connect to its relay. Off: those mods act as if nobody else is there.");
            ConfigEntry<string> server = Config.Bind("1. General", "Relay address", "https://zan.zeepkist.kilandor.com", "Only change this for testing. Needs a restart.");
            ConfigEntry<bool> onlyWebSocket = Config.Bind("1. General", "Never use UDP", false, "Only use the slower fallback connection. Try this when the connection keeps dropping. Needs a restart.");
            log = new LogFile(Path.Combine(Paths.BepInExRootPath, "ZAN.log"));
            log.Write($"Zeepkist Advanced Networking {Version}, relay {server.Value}{(on.Value ? "" : ", switched off")}{(onlyWebSocket.Value ? ", never UDP" : "")}");
            core = new ZanCore(new ClientOptions
            {
                Server = server.Value, Version = Version, OnlyWebSocket = onlyWebSocket.Value,
                GetTicket = GetTicket, Identify = Identify, JoinLobby = JoinLobby, Detail = log.Write,
                Info = text => { Logger.LogInfo(text); log.Write(text); }, Warn = text => { Logger.LogWarning(text); log.Write("Warning: " + text); }
            });
            core.Enabled = on.Value;
            on.SettingChanged += (_, __) => { core.Enabled = on.Value; log.Write(on.Value ? "Switched on" : "Switched off"); };
            display = new Display(Config, core, Logger);
            Zan.Service = core;
            ZeepkistNetwork.ConnectedToGameServer += CheckLobbyNow;
            ZeepkistNetwork.DisconnectedFromGameServer += LeftLobby;
        }

        private void CheckLobbyNow() => nextLobbyCheck = 0;
        private void LeftLobby(string reason) => nextLobbyCheck = 0;

        private void Update()
        {
            // The game has no event for the first host of a lobby, so this looks a few times per second.
            if (Time.unscaledTime >= nextLobbyCheck)
            {
                nextLobbyCheck = Time.unscaledTime + 0.25f;
                // CurrentLobby keeps the old lobby after leaving, LobbyType doesn't.
                bool inLobby = ZeepkistNetwork.LobbyType == LobbyType.Game && ZeepkistNetwork.CurrentLobby != null;
                core.SetLobby(inLobby ? ZeepkistNetwork.CurrentLobby.ID : null, inLobby ? ZeepkistNetwork.PlayerList.FirstOrDefault(p => p.isHost)?.SteamID ?? 0 : 0);
            }
            core.Pump();
            display.Update();
        }

        private void OnDestroy()
        {
            ZeepkistNetwork.ConnectedToGameServer -= CheckLobbyNow;
            ZeepkistNetwork.DisconnectedFromGameServer -= LeftLobby;
            display?.Remove();
            core?.Dispose();
            log?.Write("Closed");
            log?.Dispose();
        }

        /// <summary>The ticket proves to the relay who this is. It is bound to "zan", so nobody can use it anywhere else.</summary>
        private static async Task<(byte[], IDisposable)> GetTicket()
        {
            if (!SteamClient.IsValid) return (null, null);
            AuthTicket ticket = await SteamUser.GetAuthTicketForWebApiAsync("zan");
            return (ticket?.Data, ticket);
        }

        private static (string, string, string) Identify(object plugin)
        {
            if (!(plugin is BaseUnityPlugin mod)) throw new ArgumentException("Pass your BepInEx plugin, normally \"this\".", nameof(plugin));
            string hash = "";
            try
            {
                using (var sha = SHA256.Create())
                using (FileStream file = File.OpenRead(mod.Info.Location))
                    hash = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
            }
            catch (Exception) { } // only used to notice changed files, so it may be missing
            return (mod.Info.Metadata.GUID, mod.Info.Metadata.Version.ToString(), hash);
        }

        private bool JoinLobby(string id)
        {
            LobbyManager menu = ZeepkistNetwork.LobbyType == LobbyType.Master ? FindObjectOfType<LobbyManager>() : null;
            if (menu == null) return false;
            menu.JoinRoom(id);
            return true;
        }
    }
}

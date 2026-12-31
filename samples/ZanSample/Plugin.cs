using System.Linq;

using BepInEx;
using BepInEx.Configuration;
using UnityEngine;
using ZAN;
using ZAN.Windows;

namespace ZanSample
{
    /// <summary>
    /// A small ZAN mod: every player counts with a key, the lobby's host keeps the total, and late joiners see it at once.
    /// Plugin.Cars.cs shows the other players' cars in realtime, and Plugin.Latency.cs measures how long updates take.
    /// </summary>
    [BepInPlugin("com.kilandor.zansample", "ZanSample", "0.2.4")]
    [BepInDependency("com.kilandor.zan", "0.1.3")]
    [BepInDependency("ZeepSDK", BepInDependency.DependencyFlags.SoftDependency)] // only for the windows
    [BepInDependency("DevLauncher", BepInDependency.DependencyFlags.SoftDependency)]
    public partial class Plugin : BaseUnityPlugin
    {
        // Your own numbers for your own messages. ZAN never looks at them.
        private const ushort CountMessage = 1;
        private const string PositionHelp = ". 0, 0 is the top left of the screen and 1, 1 the bottom right. You can also drag it while the cursor shows.";

        private IZanMod zan;
        private IZanRoom room;
        private bool noKey;
        private ConfigEntry<bool> showBox;
        private ZeepWindow box;
        private ConfigEntry<KeyCode> countKey, boxKey;
        private ConfigEntry<Vector2> boxPlace, latencyPlace;

        private void Awake()
        {
            // The key is a setting here because this is a sample. A real mod has its key in the code.
            ConfigEntry<string> key = Config.Bind("General", "Key", BuiltInKey(), "The key you were given for this mod. Leave it empty to use the default.");
            // Older versions saved an empty key.
            if (string.IsNullOrWhiteSpace(key.Value)) key.Value = (string)key.DefaultValue;
            countKey = Config.Bind("General", "Count key", KeyCode.F8, "Adds one to the total everyone sees.");
            showBox = Config.Bind("General", "Show box", false, "Shows the box with the total and the other players' cars.");
            boxKey = Config.Bind("General", "Box key", KeyCode.Home, "Shows or hides the box.");
            boxPlace = Config.Bind("General", "Box position", new Vector2(0.5f, 0), "Where the box is" + PositionHelp);
            Config.Bind("General", "Reset window positions", false, "[Button] Puts the box and the latency test back where they were at first.").SettingChanged += (_, __) =>
            {
                boxPlace.Value = (Vector2)boxPlace.DefaultValue;
                latencyPlace.Value = (Vector2)latencyPlace.DefaultValue;
            };
            box = new ZeepWindow("ZAN sample", boxPlace, 0.25f, () => showBox.Value, FillBox, Logger);
            noKey = string.IsNullOrWhiteSpace(key.Value);
            zan = Zan.Register(this, key.Value.Trim());
            zan.StatusChanged += () => OnStatus();

            // Joins now or as soon as the player is in a lobby and the relay answers, and again in every next lobby.
            room = zan.JoinRoom(new ZanRoomOptions { HostMode = ZanHostMode.GameHost, EveryLobby = true });
            room.Joined += () => Logger.LogInfo(room.PlayerCount == 1 ? "Nobody else here has this mod yet." : $"{room.PlayerCount} players have this mod.");
            room.Closed += reason => Logger.LogInfo("Out of the room: " + reason);
            room.HostChanged += () => newTotal = null;
            room.HostChanged += () => Logger.LogInfo(room.IsHost ? "I keep the total now." : "The host is " + room.HostSteamId);
            room.Paused += () => Logger.LogInfo("Waiting: the lobby's host doesn't have this mod.");
            room.MessageReceived += OnMessage;
            room.StateChanged += name => { if (newTotal == Total) newTotal = null; };
            room.StateChanged += name => Logger.LogInfo("The total is " + Total);
            SetupCars();
            SetupLatency();
#if DEVLAUNCHER
            if (BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey("DevLauncher")) RegisterTestCommands();
#endif
        }

        private void OnDestroy() { box?.Remove(); latencyList?.Remove(); }

        private static void Toggle(ConfigEntry<KeyCode> key, ConfigEntry<bool> show)
        {
            if (!Input.GetKeyDown(key.Value)) return;
            show.Value = !show.Value;
            if (show.Value && !ZeepWindow.Available) PlayerManager.Instance.messenger.LogError("ZAN sample needs ZeepSDK to show its windows", 5);
        }

        /// <summary>A player who isn't told why nothing happens thinks the mod is broken.</summary>
        private void OnStatus()
        {
            Logger.LogInfo($"ZAN says: {zan.Status} {zan.StatusMessage}");
            if (zan.Status == ZanModStatus.Refused) PlayerManager.Instance.messenger.LogError(WhyRefused, 10);
        }

        private static string BuiltInKey()
        {
            foreach (System.Reflection.AssemblyMetadataAttribute data in typeof(Plugin).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false))
                if (data.Key == "ZanKey") return data.Value;
            return "";
        }

        private string WhyRefused => noKey ? "ZAN sample has no key. Paste it in Zeep Settings > ZanSample > Key and restart the game." : "ZAN sample can't connect: " + zan.StatusMessage;

        private int Total => room.GetState("total") is byte[] data ? new ZanReader(data).Int() : 0;

        private void Update()
        {
            Toggle(boxKey, showBox);
            if (Input.GetKeyDown(realtimeKey.Value))
            {
                realtime.Value = !realtime.Value;
                PlayerManager.Instance.messenger.Log("Realtime cars: " + (realtime.Value ? "on" : "off"), 2);
            }
            UpdateLatency();
            if (room.State != ZanRoomState.Joined || room.IsPaused) return;
            if (Input.GetKeyDown(countKey.Value)) { Count(1); box.Refresh(); }
            SendCar();
            SendStamp();
        }

        private void FillBox(WindowContent content)
        {
            string text = zan.Status == ZanModStatus.Refused ? WhyRefused : room.State != ZanRoomState.Joined ? "Not in a room" : room.IsPaused ? "Waiting for the lobby's host to have this mod"
                : $"Total {Total} ({countKey.Value} adds one), {room.PlayerCount} players, " + (room.IsHost ? "you are host" : "host " + NameOf(room.HostSteamId));
            string[] lines = ("ZAN sample. " + text + DescribeCars()).Split('\n');
            content.Width = 2 * WindowContent.Pad + WindowContent.CharWidth * lines.Max(l => l.Length);
            content.Height = 2 * WindowContent.Pad + WindowContent.Row * lines.Length;
            for (int i = 0; i < lines.Length; i++)
                content.Text(WindowContent.Pad, WindowContent.Pad + i * WindowContent.Row, content.Width, lines[i], i == 0 ? WindowContent.White : WindowContent.Dim);
        }

        /// <summary>Only the host hears this, adds it up, and stores the result for everyone.</summary>
        private void Count(int amount)
        {
            if (room.IsHost) Add(amount);
            else room.Send(CountMessage, new ZanWriter().Int(amount).ToArray(), ZanTarget.Host);
        }

        private void OnMessage(ZanMessage message)
        {
            // Other players can send anything, so check before using it.
            if (message.Type != CountMessage || !room.IsHost || message.Data.Length != 4) return;
            int amount = message.Reader().Int();
            if (amount == 1) Add(amount);
        }

        /// <summary>What the host already sent. The room's state follows a moment later, and two players can count in between.</summary>
        private int? newTotal;

        private void Add(int amount)
        {
            int next = (newTotal ?? Total) + amount;
            if (room.SetState("total", new ZanWriter().Int(next).ToArray()) == ZanSendResult.Sent) newTotal = next;
        }
    }
}

using BepInEx;
using BepInEx.Configuration;
using UnityEngine;
using ZAN;

namespace ZanSample
{
    /// <summary>
    /// A small ZAN mod: every player counts with a key, the lobby's host keeps the total, and late joiners see it at once.
    /// Plugin.Cars.cs shows the other players' cars in realtime, and Plugin.Latency.cs measures how long updates take.
    /// </summary>
    [BepInPlugin("com.kilandor.zansample", "ZanSample", "0.2.3")]
    [BepInDependency("com.kilandor.zan", "0.1.3")]
    [BepInDependency("DevLauncher", BepInDependency.DependencyFlags.SoftDependency)]
    public partial class Plugin : BaseUnityPlugin
    {
        // Your own numbers for your own messages. ZAN never looks at them.
        private const ushort CountMessage = 1;

        private IZanMod zan;
        private IZanRoom room;
        private bool noKey;
        private ConfigEntry<bool> showBox;
        private ConfigEntry<KeyCode> countKey, boxKey;

        private void Awake()
        {
            // The key is a setting here because this is a sample. A real mod has its key in the code.
            ConfigEntry<string> key = Config.Bind("General", "Key", BuiltInKey(), "The key you were given for this mod. Leave it empty to use the default.");
            // Older versions saved an empty key.
            if (string.IsNullOrWhiteSpace(key.Value)) key.Value = (string)key.DefaultValue;
            countKey = Config.Bind("General", "Count key", KeyCode.F8, "Adds one to the total everyone sees.");
            showBox = Config.Bind("General", "Show box", false, "Shows the box with the total and the other players' cars at the top of the screen.");
            boxKey = Config.Bind("General", "Box key", KeyCode.Home, "Shows or hides the box.");
            noKey = string.IsNullOrWhiteSpace(key.Value);
            zan = Zan.Register(this, key.Value.Trim());
            zan.StatusChanged += () => OnStatus();

            // Joins now or as soon as the player is in a lobby and the relay answers, and again in every next lobby.
            room = zan.JoinRoom(new ZanRoomOptions { HostMode = ZanHostMode.GameHost, EveryLobby = true });
            room.Joined += () => Logger.LogInfo(room.PlayerCount == 1 ? "Nobody else here has this mod yet." : $"{room.PlayerCount} players have this mod.");
            room.Closed += reason => Logger.LogInfo("Out of the room: " + reason);
            room.HostChanged += () => Logger.LogInfo(room.IsHost ? "I keep the total now." : "The host is " + room.HostSteamId);
            room.Paused += () => Logger.LogInfo("Waiting: the lobby's host doesn't have this mod.");
            room.MessageReceived += OnMessage;
            room.StateChanged += name => Logger.LogInfo("The total is " + Total);
            SetupCars();
            SetupLatency();
#if DEVLAUNCHER
            if (BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey("DevLauncher")) RegisterTestCommands();
#endif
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
            if (Input.GetKeyDown(boxKey.Value)) showBox.Value = !showBox.Value;
            if (Input.GetKeyDown(realtimeKey.Value))
            {
                realtime.Value = !realtime.Value;
                PlayerManager.Instance.messenger.Log("Realtime cars: " + (realtime.Value ? "on" : "off"), 2);
            }
            UpdateLatency();
            if (room.State != ZanRoomState.Joined || room.IsPaused) return;
            if (Input.GetKeyDown(countKey.Value)) Count(1);
            SendCar();
            SendStamp();
        }

        private void OnGUI()
        {
            DrawLatency(showBox.Value ? DrawBox() : 0);
        }

        private float DrawBox()
        {
            string text = zan.Status == ZanModStatus.Refused ? WhyRefused : room.State != ZanRoomState.Joined ? "Not in a room" : room.IsPaused ? "Waiting for the lobby's host to have this mod"
                : $"Total {Total} ({countKey.Value} adds one), {room.PlayerCount} players, " + (room.IsHost ? "you are host" : "host " + room.HostSteamId);
            text = "ZAN sample. " + text + DescribeCars();
            var box = new Rect(Screen.width / 2 - 260, 10, 520, 10 + 16 * text.Split('\n').Length);
            GUI.Box(box, text);
            return box.yMax;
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

        private void Add(int amount) => room.SetState("total", new ZanWriter().Int(Total + amount).ToArray());
    }
}

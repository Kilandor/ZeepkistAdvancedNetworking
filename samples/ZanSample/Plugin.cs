using BepInEx;
using BepInEx.Configuration;
using ZAN;

namespace ZanSample
{
    /// <summary>
    /// The smallest useful ZAN mod: every player counts, the lobby's host keeps the total, and late joiners see it at once.
    /// </summary>
    [BepInPlugin("com.kilandor.zansample", "ZanSample", "0.1.0")]
    [BepInDependency("com.kilandor.zan")]
    [BepInDependency("DevLauncher", BepInDependency.DependencyFlags.SoftDependency)]
    public partial class Plugin : BaseUnityPlugin
    {
        // Your own numbers for your own messages. ZAN never looks at them.
        private const ushort CountMessage = 1;
        private const byte PositionStream = 0;

        private IZanMod zan;
        private IZanRoom room;

        private void Awake()
        {
            // The key comes from the config here because this is a sample. A real mod has its key in the code.
            ConfigEntry<string> key = Config.Bind("General", "Key", "", "The key you were given for this mod.");
            zan = Zan.Register(this, key.Value);
            zan.StatusChanged += () => Logger.LogInfo($"ZAN says: {zan.Status} {zan.StatusMessage}");

            // Joins now or as soon as the player is in a lobby and the relay answers, and again in every next lobby.
            room = zan.JoinRoom(new ZanRoomOptions { HostMode = ZanHostMode.GameHost, EveryLobby = true });
            room.Joined += () => Logger.LogInfo(room.PlayerCount == 1 ? "Nobody else here has this mod yet." : $"{room.PlayerCount} players have this mod.");
            room.Closed += reason => Logger.LogInfo("Out of the room: " + reason);
            room.HostChanged += () => Logger.LogInfo(room.IsHost ? "I keep the total now." : "The host is " + room.HostSteamId);
            room.Paused += () => Logger.LogInfo("Waiting: the lobby's host doesn't have this mod.");
            room.MessageReceived += OnMessage;
            room.StateChanged += name => Logger.LogInfo("The total is " + Total);
            room.LatestReceived += OnPosition;
#if DEVLAUNCHER
            if (BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey("DevLauncher")) RegisterTestCommands();
#endif
        }

        private int Total => room.GetState("total") is byte[] data ? new ZanReader(data).Int() : 0;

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

        private void SendPosition(float x, float y, float z) => room.SendLatest(PositionStream, new ZanWriter().Float(x).Float(y).Float(z).ToArray());

        private void OnPosition(ZanMessage message)
        {
            if (message.Data.Length != 12) return;
            ZanReader r = message.Reader();
            lastPosition = $"{message.SenderSteamId}: {r.Float()}, {r.Float()}, {r.Float()}";
        }

        private string lastPosition;
    }
}

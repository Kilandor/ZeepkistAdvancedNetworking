using System.Collections.Generic;
using System.Linq;

using BepInEx;
using BepInEx.Configuration;
using UnityEngine;
using ZAN;

namespace ZanSample
{
    /// <summary>
    /// A small ZAN mod: every player counts with a key, the lobby's host keeps the total, and late joiners see it at once.
    /// Everyone also sends where their camera is, and sees how far away the others are.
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
        private ConfigEntry<KeyboardShortcut> countKey;
        private readonly Dictionary<ulong, Vector3> positions = new Dictionary<ulong, Vector3>();
        private float nextPosition;

        private void Awake()
        {
            // The key comes from the config here because this is a sample. A real mod has its key in the code.
            ConfigEntry<string> key = Config.Bind("General", "Key", "", "The key you were given for this mod.");
            countKey = Config.Bind("General", "Count key", new KeyboardShortcut(KeyCode.F8), "Adds one to the total everyone sees.");
            zan = Zan.Register(this, key.Value);
            zan.StatusChanged += () => Logger.LogInfo($"ZAN says: {zan.Status} {zan.StatusMessage}");

            // Joins now or as soon as the player is in a lobby and the relay answers, and again in every next lobby.
            room = zan.JoinRoom(new ZanRoomOptions { HostMode = ZanHostMode.GameHost, EveryLobby = true });
            room.Joined += () => Logger.LogInfo(room.PlayerCount == 1 ? "Nobody else here has this mod yet." : $"{room.PlayerCount} players have this mod.");
            room.Closed += reason => { positions.Clear(); Logger.LogInfo("Out of the room: " + reason); };
            room.HostChanged += () => Logger.LogInfo(room.IsHost ? "I keep the total now." : "The host is " + room.HostSteamId);
            room.Paused += () => Logger.LogInfo("Waiting: the lobby's host doesn't have this mod.");
            room.MessageReceived += OnMessage;
            room.StateChanged += name => Logger.LogInfo("The total is " + Total);
            room.LatestReceived += OnPosition;
            room.PlayerLeft += player => positions.Remove(player);
#if DEVLAUNCHER
            if (BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey("DevLauncher")) RegisterTestCommands();
#endif
        }

        private int Total => room.GetState("total") is byte[] data ? new ZanReader(data).Int() : 0;

        private void Update()
        {
            if (room.State != ZanRoomState.Joined || room.IsPaused) return;
            if (countKey.Value.IsDown()) Count(1);
            if (Time.unscaledTime < nextPosition || Camera.main == null) return;
            nextPosition = Time.unscaledTime + 0.1f;
            Vector3 at = Camera.main.transform.position;
            SendPosition(at.x, at.y, at.z);
        }

        private void OnGUI()
        {
            string text = room.State != ZanRoomState.Joined ? "Not in a room" : room.IsPaused ? "Waiting for the lobby's host to have this mod"
                : $"Total {Total} ({countKey.Value} adds one), {room.PlayerCount} players, " + (room.IsHost ? "you are host" : "host " + room.HostSteamId);
            if (Camera.main != null) foreach (var other in positions) text += $"\n{other.Key}: {Vector3.Distance(other.Value, Camera.main.transform.position):0} m away";
            GUI.Box(new Rect(Screen.width / 2 - 260, 10, 520, 26 + 16 * positions.Count), "ZAN sample. " + text);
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

        private void SendPosition(float x, float y, float z) => room.SendLatest(PositionStream, new ZanWriter().Float(x).Float(y).Float(z).ToArray());

        private void OnPosition(ZanMessage message)
        {
            if (message.Data.Length != 12) return;
            ZanReader r = message.Reader();
            positions[message.SenderSteamId] = new Vector3(r.Float(), r.Float(), r.Float());
        }
    }
}

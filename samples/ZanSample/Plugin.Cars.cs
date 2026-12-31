using System.Collections.Generic;

using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using ZAN;
using ZeepkistClient;

namespace ZanSample
{
    /// <summary>Sends where this player's car is, and moves the game's ghosts of the others to where they really are.</summary>
    public partial class Plugin
    {
        private const byte CarStream = 1;
        private const float SendEvery = 0.04f;

        private static Plugin instance;
        private readonly Dictionary<ulong, OtherCar> cars = new Dictionary<ulong, OtherCar>();
        private ConfigEntry<bool> realtime;
        private ConfigEntry<int> smoothing;
        private ConfigEntry<KeyboardShortcut> realtimeKey;
        private float nextSend;

        private void SetupCars()
        {
            instance = this;
            realtime = Config.Bind("Cars", "Realtime", true, "Shows other players with this mod where they are now. Off shows the game's normal ghosts, which are behind.");
            realtimeKey = Config.Bind("Cars", "Realtime key", new KeyboardShortcut(KeyCode.F9), "Switches between realtime and the game's normal ghosts.");
            smoothing = Config.Bind("Cars", "Smoothing", 100, new ConfigDescription("Milliseconds that other cars are shown late to move smoothly. Lower is closer to realtime, but can shake.", new AcceptableValueRange<int>(0, 500)));
            room.LatestReceived += OnCar;
            room.PlayerLeft += player => cars.Remove(player);
            room.Closed += _ => cars.Clear();
            new Harmony("com.kilandor.zansample").PatchAll(typeof(GhostPatch));
        }

        private void SendCar()
        {
            if (room.PlayerCount < 2 || Time.unscaledTime < nextSend) return;
            nextSend = Mathf.Max(nextSend + SendEvery, Time.unscaledTime);
            if (TryGetMyCar(out CarPose pose)) room.SendLatest(CarStream, pose.ToArray());
        }

        /// <summary>No car while loading or flying around as a camera. The others then see the game's normal ghost.</summary>
        private static bool TryGetMyCar(out CarPose pose)
        {
            pose = default;
            GameMaster master = PlayerManager.Instance == null ? null : PlayerManager.Instance.currentMaster;
            if (master == null || master.isPhotoMode || master.carSetups.Count == 0 || master.carSetups[0] == null) return false;
            SetupCar car = master.carSetups[0];
            bool crashed = car.characterDamage.IsDead();
            Transform at = crashed ? car.deadRagdollTop : car.transform;
            pose = new CarPose { Time = Time.unscaledTime, Position = at.position, Rotation = at.rotation, Crashed = crashed };
            return true;
        }

        private void OnCar(ZanMessage message)
        {
            if (message.Type != CarStream || !CarPose.TryRead(message, out CarPose pose)) return;
            if (!cars.TryGetValue(message.SenderSteamId, out OtherCar car)) cars[message.SenderSteamId] = car = new OtherCar();
            car.Add(pose, Time.unscaledTime);
        }

        private bool TryGetPose(OtherCar car, out CarPose pose) => car.TryGet(Time.unscaledTime, smoothing.Value / 1000f, out pose);

        private string DescribeCars()
        {
            string text = $"\nRealtime cars: {(realtime.Value ? "on" : "off, these are the game's ghosts")} ({realtimeKey.Value} switches)";
            if (cars.Count > 0 && !PlayerManager.Instance.instellingen.Settings.online_drawOthers) text += "\nOther players are hidden in the game's online settings";
            foreach (var other in cars)
            {
                string name = ZeepkistNetwork.TryGetPlayer(other.Key, out ZeepkistNetworkPlayer player) ? player.GetUserNameNoTag() : other.Key.ToString();
                if (!TryGetPose(other.Value, out CarPose pose)) { text += $"\n{name}: not driving"; continue; }
                if (Camera.main != null) text += $"\n{name}: {Vector3.Distance(pose.Position, Camera.main.transform.position):0} m away";
                if (other.Value.Ghost != null) text += $", the game's ghost is {Vector3.Distance(pose.Position, other.Value.GamePosition):0.0} m off";
            }
            return text;
        }

        /// <summary>
        /// The game keeps moving its ghosts as always. Afterwards the ghost gets the realtime position, and before the next frame
        /// the game gets its own position back, so switching realtime off shows exactly what the game would show.
        /// </summary>
        [HarmonyPatch(typeof(NetworkedZeepkistGhost), "Update")]
        private static class GhostPatch
        {
            private static bool Find(NetworkedZeepkistGhost ghost, out OtherCar car)
            {
                car = null;
                return instance != null && ghost.player != null && ghost.player != ZeepkistNetwork.LocalPlayer && instance.cars.TryGetValue(ghost.player.SteamID, out car);
            }

            private static void Prefix(NetworkedZeepkistGhost __instance)
            {
                if (!Find(__instance, out OtherCar car) || !car.Moved || car.Ghost != __instance) return;
                car.Moved = false;
                __instance.ghostModel.transform.SetPositionAndRotation(car.GamePosition, car.GameRotation);
            }

            private static void Postfix(NetworkedZeepkistGhost __instance)
            {
                if (!Find(__instance, out OtherCar car)) return;
                Transform model = __instance.ghostModel.transform;
                car.Ghost = __instance;
                car.GamePosition = model.position;
                car.GameRotation = model.rotation;
                if (!instance.realtime.Value || !instance.TryGetPose(car, out CarPose pose)) return;
                car.Moved = true;
                model.SetPositionAndRotation(pose.Position, pose.Rotation);
                __instance.cameraManModel.transform.SetPositionAndRotation(pose.Position, pose.Rotation);
                // The game learns this late too. Its next update of the ghost puts its own values back.
                __instance.isDead = pose.Crashed;
                __instance.isPhotoMode = false;
            }
        }
    }
}

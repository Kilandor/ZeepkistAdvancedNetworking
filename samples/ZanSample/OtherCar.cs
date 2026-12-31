using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using ZAN;
using ZeepkistNetworking;

namespace ZanSample
{
    /// <summary>One moment of a car, as it travels between players.</summary>
    internal struct CarPose
    {
        public const int Size = 33;
        /// <summary>The sender's own clock, in seconds.</summary>
        public float Time;
        public Vector3 Position;
        public Quaternion Rotation;
        public bool Crashed;

        public byte[] ToArray() => new ZanWriter(Size).Float(Time).Float(Position.x).Float(Position.y).Float(Position.z)
            .Float(Rotation.x).Float(Rotation.y).Float(Rotation.z).Float(Rotation.w).Bool(Crashed).ToArray();

        /// <summary>Other players can send anything, so this says no to everything that isn't a normal position.</summary>
        public static bool TryRead(ZanMessage message, out CarPose pose)
        {
            pose = default;
            if (message.Data.Length != Size) return false;
            ZanReader r = message.Reader();
            var n = new float[8];
            for (int i = 0; i < n.Length; i++)
            {
                n[i] = r.Float();
                if (float.IsNaN(n[i]) || Mathf.Abs(n[i]) > 1e7f) return false;
            }
            var rotation = new Quaternion(n[4], n[5], n[6], n[7]);
            if (Mathf.Abs(Quaternion.Dot(rotation, rotation) - 1) > 0.1f) return false;
            pose = new CarPose { Time = n[0], Position = new Vector3(n[1], n[2], n[3]), Rotation = rotation.normalized, Crashed = r.Bool() };
            return true;
        }
    }

    /// <summary>
    /// Where another player's car is now. Updates arrive 25 times a second and never exactly on time, so the car is shown a moment
    /// late, between two known positions. Without that it would shake.
    /// </summary>
    internal sealed class OtherCar
    {
        private const float GoneAfter = 1, GuessAhead = 0.2f, JumpDistance = 15;

        private readonly List<CarPose> poses = new List<CarPose>();
        private float clockDifference, shownDifference, lastArrival, lastShown;

        // The game's own ghost, and how the game itself had it.
        public NetworkedZeepkistGhost Ghost;
        public Vector3 GamePosition;
        private Quaternion gameRotation;
        private bool gameDead, gamePhotoMode, moved;
        private int waiting;
        private CarPose? next;

        // Changes of the crashed and photo mode states that the game received and will show a bit later.
        private static readonly AccessTools.FieldRef<NetworkedZeepkistGhost, GhostRingBuffer<PlayerZeepkistStatePacket>> Changes =
            AccessTools.FieldRefAccess<NetworkedZeepkistGhost, GhostRingBuffer<PlayerZeepkistStatePacket>>("TrackedStates");

        /// <summary>
        /// Call this before the game updates the ghost, with the realtime pose if there is one. The game starts by choosing between
        /// the car and the photo mode model, so it needs the realtime state here. It moves the ghost afterwards, from its own position.
        /// </summary>
        public void BeforeUpdate(NetworkedZeepkistGhost ghost, CarPose? pose)
        {
            if (Ghost == ghost) GiveBack();
            Ghost = ghost;
            next = pose;
            gameDead = ghost.isDead;
            gamePhotoMode = ghost.isPhotoMode;
            waiting = Changes(ghost).Count;
            if (pose != null) SetState(pose.Value);
        }

        /// <summary>Call this after the game updated the ghost.</summary>
        public void AfterUpdate()
        {
            GamePosition = Ghost.ghostModel.transform.position;
            gameRotation = Ghost.ghostModel.transform.rotation;
            if (next == null) return;
            // The game only sets these when it handles a change. Otherwise they are still the realtime ones.
            if (Changes(Ghost).Count < waiting)
            {
                gameDead = Ghost.isDead;
                gamePhotoMode = Ghost.isPhotoMode;
            }
            moved = true;
            Ghost.ghostModel.transform.SetPositionAndRotation(next.Value.Position, next.Value.Rotation);
            Ghost.cameraManModel.transform.SetPositionAndRotation(next.Value.Position, next.Value.Rotation);
            SetState(next.Value);
        }

        private void SetState(CarPose pose)
        {
            Ghost.isDead = pose.Crashed;
            Ghost.isPhotoMode = false;
        }

        /// <summary>
        /// Gives the ghost back to the game as it was. The game sets "crashed" and "photo mode" only once, when they change,
        /// so without this it would never show that a player went into photo mode.
        /// </summary>
        public void GiveBack()
        {
            if (!moved) return;
            moved = false;
            if (Ghost == null) return;
            Ghost.ghostModel.transform.SetPositionAndRotation(GamePosition, gameRotation);
            Ghost.isDead = gameDead;
            Ghost.isPhotoMode = gamePhotoMode;
        }

        public void Add(CarPose pose, float now)
        {
            float difference = now - pose.Time;
            if (now - lastArrival > GoneAfter) { poses.Clear(); clockDifference = shownDifference = difference; }
            lastArrival = now;
            // The fastest message tells best how far the clocks are apart. The slow part follows when the connection changes.
            clockDifference = difference < clockDifference ? difference : Mathf.Lerp(clockDifference, difference, 0.01f);
            if (poses.Count > 0 && pose.Time <= poses[poses.Count - 1].Time) return;
            poses.Add(pose);
            if (poses.Count > 30) poses.RemoveAt(0);
        }

        /// <summary>The pose has the moment it shows, on the sender's clock.</summary>
        public bool TryGet(float now, float delay, out CarPose pose)
        {
            pose = default;
            if (poses.Count == 0 || now - lastArrival > GoneAfter) return false;
            // Correct the clock by at most a tenth of the time that passed, so the car runs slightly faster or slower instead of jumping.
            shownDifference = Mathf.MoveTowards(shownDifference, clockDifference, (now - lastShown) * 0.1f);
            lastShown = now;
            float time = now - shownDifference - delay;
            int next = poses.FindIndex(p => p.Time > time);
            if (next == 0) { pose = poses[0]; return true; }
            if (next > 0) { pose = Between(poses[next - 1], poses[next], time); return true; }

            // Nothing newer yet: carry on in the same direction for a moment, then wait.
            pose = poses[poses.Count - 1];
            if (poses.Count < 2) return true;
            CarPose before = poses[poses.Count - 2];
            if (IsJump(before, pose)) return true;
            Vector3 speed = (pose.Position - before.Position) / (pose.Time - before.Time);
            float ahead = Mathf.Min(time - pose.Time, GuessAhead);
            pose.Position += speed * ahead;
            pose.Time += ahead;
            return true;
        }

        private static CarPose Between(CarPose a, CarPose b, float time)
        {
            if (IsJump(a, b)) return a; // back to the start: don't fly across the level
            float t = (time - a.Time) / (b.Time - a.Time);
            a.Position = Vector3.Lerp(a.Position, b.Position, t);
            a.Rotation = Quaternion.Slerp(a.Rotation, b.Rotation, t);
            a.Time = time;
            return a;
        }

        private static bool IsJump(CarPose a, CarPose b) => a.Crashed != b.Crashed || (a.Position - b.Position).sqrMagnitude > JumpDistance * JumpDistance;
    }
}

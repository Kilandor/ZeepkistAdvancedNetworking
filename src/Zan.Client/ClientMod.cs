using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ZAN.Protocol;

namespace ZAN.Client
{
    internal sealed class ClientMod : IZanMod
    {
        private sealed class ListingRequest { public uint Number; public long Until; public TaskCompletionSource<IReadOnlyList<ZanListing>> Answer; }

        private static readonly IReadOnlyList<ZanListing> None = new ZanListing[0];

        public readonly ZanCore Core;
        public readonly byte Slot;
        private readonly string version, hash, key;
        private bool sent;
        public readonly List<ClientRoom> Rooms = new List<ClientRoom>();
        private readonly List<ListingRequest> requests = new List<ListingRequest>();
        internal Bucket Messages, Latest, Bytes;

        public string Id { get; }
        public ZanModStatus Status { get; private set; }
        public string StatusMessage { get; private set; }
        public ZanLimits Limits { get; private set; }
        public event Action StatusChanged;

        public ClientMod(ZanCore core, byte slot, string id, string version, string hash, string key)
        {
            Core = core; Slot = slot; Id = id; this.version = version; this.hash = hash; this.key = key;
        }

        public void Log(string text) => Core.Options.Detail(Id + ": " + text);

        /// <summary>Whether this mod is a reason to be connected.</summary>
        public bool NeedsRelay => requests.Count > 0 || (Core.LobbyId != "" && Status != ZanModStatus.Refused && Rooms.Any(r => r.State != ZanRoomState.Closed && !r.SitsOut));

        public IZanRoom JoinRoom(ZanRoomOptions options = null)
        {
            options = options ?? new ZanRoomOptions();
            string name = options.Name ?? "";
            if (name.Length > 64) throw new ArgumentException("Room names have 64 characters at most.");
            ClientRoom open = Rooms.Find(r => r.Name == name);
            if (open != null) return open;
            var room = new ClientRoom(this, name, options);
            Rooms.Add(room);
            return room;
        }

        public Task<IReadOnlyList<ZanListing>> GetListingsAsync()
        {
            if (!Core.Enabled) return Task.FromResult(None);
            var request = new ListingRequest { Until = ZanCore.Now + 10_000, Answer = new TaskCompletionSource<IReadOnlyList<ZanListing>>() };
            requests.Add(request);
            Core.Need();
            return request.Answer.Task;
        }

        public bool JoinLobby(ZanListing listing) => !string.IsNullOrEmpty(listing?.LobbyId) && Core.Options.JoinLobby(listing.LobbyId);

        public void NewSession() { sent = answered = false; }

        public void SessionLost()
        {
            NewSession();
            foreach (ListingRequest request in requests) request.Number = 0;
            foreach (ClientRoom room in Rooms.ToArray()) room.SessionLost();
        }

        public void WhileOnline()
        {
            if (!sent)
            {
                sent = true;
                Core.SendReliable(0, new ZanWriter().Byte((byte)Op.OpenMod).Byte(Slot).String(key).String(Id).String(version).String(hash), Id);
            }
            if (Status != ZanModStatus.Accepted || !answered) return;
            foreach (ListingRequest request in requests)
            {
                if (request.Number != 0) continue;
                request.Number = Core.NextRequest();
                Core.SendReliable(0, new ZanWriter().Byte((byte)Op.GetListings).UInt(request.Number).Byte(Slot), Id);
            }
            foreach (ClientRoom room in Rooms) room.WhileOnline();
        }

        private bool answered;

        public void Answered(ZanReader r)
        {
            string problem = r.String();
            ZanModStatus before = Status;
            string messageBefore = StatusMessage;
            Status = problem == null ? ZanModStatus.Accepted : ZanModStatus.Refused;
            StatusMessage = problem;
            bool first = !answered;
            answered = true;
            if (problem == null)
            {
                ZanLimits old = Limits;
                Limits = new ZanLimits
                {
                    RoomPlayers = r.Int(), MessagesPerSecond = r.Int(), LatestPerSecond = r.Int(), BytesPerSecond = r.Int(), MessageBytes = r.Int(),
                    StateBytes = r.Int(), ListingBytes = r.Int(), LatestBytes = Wire.MaxLatest
                };
                // The relay goes on counting when it repeats its answer, so this side has to as well.
                bool same = !first && old != null && old.MessagesPerSecond == Limits.MessagesPerSecond && old.LatestPerSecond == Limits.LatestPerSecond
                    && old.BytesPerSecond == Limits.BytesPerSecond && old.StateBytes == Limits.StateBytes && old.MessageBytes == Limits.MessageBytes;
                if (!same)
                {
                    Messages = new Bucket(Limits.MessagesPerSecond);
                    Latest = new Bucket(Limits.LatestPerSecond);
                    Bytes = new Bucket(Limits.BytesPerSecond, atLeast: Math.Max(Limits.StateBytes, Limits.MessageBytes) + 1024);
                }
            }
            else Core.Options.Warn($"{Id} {version} was refused by the relay: {problem}");
            if (Status == before && StatusMessage == messageBefore) return;
            Raise(StatusChanged);
        }

        public bool ListingsArrived(uint number, ZanReader r)
        {
            ListingRequest request = requests.Find(x => x.Number == number);
            if (request == null) return false;
            var list = new List<ZanListing>();
            for (uint left = r.Packed(); left > 0; left--)
                list.Add(new ZanListing { LobbyId = r.String(), RoomName = r.String(), HostSteamId = r.ULong(), PlayerCount = (int)r.Packed(), IsPaused = r.Bool(), Data = r.Bytes() });
            requests.Remove(request);
            request.Answer.TrySetResult(list);
            return true;
        }

        public void Tick(long now)
        {
            foreach (ListingRequest late in requests.Where(x => now > x.Until || Status == ZanModStatus.Refused || !Core.Enabled).ToArray())
            {
                requests.Remove(late);
                late.Answer.TrySetResult(None);
            }
            foreach (ClientRoom room in Rooms) room.Tick(now);
        }

        internal void Raise(Action handlers)
        {
            if (handlers == null) return;
            foreach (Action handler in handlers.GetInvocationList()) Core.Safely(Id, handler);
        }

        internal void Raise<T>(Action<T> handlers, T value)
        {
            if (handlers == null) return;
            foreach (Action<T> handler in handlers.GetInvocationList()) Core.Safely(Id, () => handler(value));
        }
    }
}

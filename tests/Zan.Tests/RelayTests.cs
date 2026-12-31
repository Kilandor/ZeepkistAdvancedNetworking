using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Xunit;
using ZAN;
using ZAN.Server;

namespace Zan.Tests;

public class RelayTests
{
    private static byte[] B(string s) => System.Text.Encoding.UTF8.GetBytes(s);

    [Theory]
    [InlineData(false, "UDP")]
    [InlineData(true, "WebSocket")]
    public async Task MessagesReachTheRightPlayers(bool ws, string transport)
    {
        await using World w = await World.Start();
        Player a = w.Add(1, onlyWebSocket: ws).Join(ZanHostMode.AnyPlayer), b = w.Add(2, onlyWebSocket: ws), c = w.Add(3, onlyWebSocket: ws);
        await w.Until(() => a.Room.IsHost, "first player is host");
        Assert.Equal(1, a.Room.PlayerCount);
        b.Join(); c.Join();
        await w.Together(a, b, c);
        Assert.Equal(transport, a.Core.Transport);
        Assert.False(b.Room.IsHost);
        await w.Until(() => a.Events.Contains("in 2") && a.Events.Contains("in 3"), "the host knows who is there");
        Assert.DoesNotContain(b.Events, e => e.StartsWith("in")); // others are not told

        Assert.Equal(ZanSendResult.Sent, a.Say("all"));
        await w.Until(() => b.Got == "1:all" && c.Got == "1:all", "everyone got it");
        b.Say("host", ZanTarget.Host); b.Say("three", ZanTarget.Player(3));
        await w.Until(() => a.Got == "2:host" && c.Got == "1:all,2:three", "host and private messages");

        Assert.Equal(ZanSendResult.NotHost, b.Room.SetGroups(2, 1));
        a.Room.SetGroups(3, ZanTarget.GroupMask(4));
        await w.Until(() => c.Room.MyGroups == 16, "group set");
        a.Say("group", ZanTarget.Group(4));
        await w.Until(() => c.Got.EndsWith("1:group"), "group message");
        b.Say("end");
        await w.Until(() => a.Got.EndsWith("end") && c.Got.EndsWith("end"), "all done");
        Assert.Equal("1:all", b.Got);
        a.Room.SendLatest(1, B("pos")); b.Room.SendLatest(1, B("for host"), ZanTarget.Host);
        await w.Until(() => b.Latest.Count == 1 && c.Latest.Count == 1 && a.Latest.Count == 1, "positions");
        await w.For(1.5);
        Assert.Single(c.Latest);
        Assert.All(w.Players, p => Assert.InRange(p.Core.Ping, 0, 200));
    }

    [Fact]
    public async Task EveryStepOfAMessageCanBeTimed()
    {
        await using World w = await World.Start(badUdp: true);
        w.Udp.DelayToServer = w.Udp.DelayToClient = 60;
        Player a = w.Add(1).Join(), b = w.Add(2).Join();
        Assert.Equal(-1, a.Core.ServerTimeError);
        await w.Together(a, b);
        await w.Until(() => w.Players.All(p => p.Core.ServerTimeError >= 0), "clock known");
        await w.For(3);
        foreach (Player p in w.Players)
        {
            Assert.InRange(p.Core.ServerTimeError, 60, 100);
            Assert.InRange(p.Core.ServerTime - Relay.Now, -20, 20); // here both really have the same clock
        }
        for (int i = 0; i < 20; i++) { a.Room.SendLatest(1, new ZanWriter().Long(a.Core.ServerTime).ToArray()); await w.For(0.05); }
        a.Room.Send(1, new ZanWriter().Long(a.Core.ServerTime).ToArray());
        await w.Until(() => b.Latest.Count > 10 && b.Messages.Count == 1, "arrived");
        Assert.InRange(b.Latest.Average(m => m.ServerTime - m.Reader().Long()), 55, 100);
        Assert.InRange(b.Latest.Average(m => m.ServerSentTime - m.ServerTime), 0, 40);
        Assert.InRange(b.Latest.Average(m => m.ReceivedTime - m.ServerSentTime), 55, 100);
        Assert.InRange(b.Messages[0].ReceivedTime - b.Messages[0].Reader().Long(), 110, 220);
        a.Mod.Log("hello");
        Assert.Contains(a.Log, l => l == World.ModId + ": hello");
    }

    [Fact]
    public async Task LogsTellWhatHappened()
    {
        await using World w = await World.Start();
        Directory.CreateDirectory(Path.Combine(w.Settings.DataFolder, "logs"));
        Player a = w.Add(1).Join(ZanHostMode.AnyPlayer);
        await w.Together(a); // so it is always the host
        Player b = w.Add(2).Join(), c = w.Add(3, key: "", version: "1.0\nfake line").Join();
        await w.Together(a, b);
        b.Room.SendLatest(1, B("pos"));
        await w.Until(() => a.Latest.Count == 1, "position");
        await w.For(3.5);
        b.Room.SendLatest(1, B("pos"));
        await w.Until(() => a.Latest.Count == 2, "position after a pause");
        b.Core.SetLobby(null, 0);
        await w.Until(() => a.Room.PlayerCount == 1, "left");
        string client = string.Join("\n", a.Log), server = await w.PlayerLog("1 connected over UDP", "2 joined test.mod in lobby-1, 2 players, host 1", "2 sent the first position-like update",
            "2 left test.mod in lobby-1, 1 players remain. Sent 2", "3 uses test.mod 1.0 fake line, refused: This key doesn't exist. (no key set)");
        foreach (string line in new[] { "Online over UDP", "player 2 is here", "first update from 2 on stream 1", "no updates from 2 on stream 1 for 3 s", "are back after", "player 2 left", "got 2 updates from 2" })
            Assert.Contains(line, client);
        Assert.DoesNotContain("127.0.0.1", server);
        Assert.Contains(c.Log, l => l.Contains("doesn't exist"));
    }

    [Fact]
    public void OldPlayerLogsAreDeleted()
    {
        string folder = Path.Combine(Path.GetTempPath(), "zan-tests", Guid.NewGuid().ToString("N")), logs = Path.Combine(folder, "logs");
        Directory.CreateDirectory(logs);
        string File(int daysAgo) => Path.Combine(logs, $"players-{DateTime.UtcNow.AddDays(-daysAgo):yyyy-MM-dd}.log");
        foreach (int days in new[] { 6, 7, 30 }) System.IO.File.WriteAllText(File(days), "x");
        using (var log = new PlayerLog(folder, 7, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)) log.Write("hello");
        Assert.True(System.IO.File.Exists(File(0)) && System.IO.File.Exists(File(6)));
        Assert.False(System.IO.File.Exists(File(7)) || System.IO.File.Exists(File(30)));
        Directory.Delete(folder, true);
    }

    [Fact]
    public async Task RoomsOfOtherLobbiesModsAndNamesStayApart()
    {
        await using World w = await World.Start();
        string other = Store.NewKey();
        w.Store.Data.Mods.Add(new ModRecord { Id = "other.mod", Approved = true, Keys = [other] });
        w.Store.Save();
        await Task.Delay(1500);
        Player a = w.Add(1).Join(), b = w.Add(2).Join(), c = w.Add(3, "lobby-2").Join(), d = w.Add(4, id: "other.mod", key: other).Join(), e = w.Add(5).Join(name: "second");
        await w.Until(() => w.Players.All(p => p.Room.State == ZanRoomState.Joined) && a.Room.PlayerCount == 2, "all joined");
        a.Say("x"); c.Say("y"); d.Say("z"); e.Say("w");
        await w.Until(() => b.Got == "1:x", "arrived");
        await w.For(0.3);
        Assert.Equal(["", "1:x", "", "", ""], w.Players.Select(p => p.Got));
    }

    [Fact]
    public async Task LateJoinersGetStateAndLatestValues()
    {
        await using World w = await World.Start();
        Player a = w.Add(1).Join(ZanHostMode.AnyPlayer);
        await w.Until(() => a.Room.IsHost, "host");
        a.Room.SetState("map", B("one")); a.Room.SetState("map", B("two")); a.Room.SetState("gone", B("x")); a.Room.SetState("gone", null);
        a.Room.SendLatest(3, B("here"));
        await w.Until(() => a.Room.GetState("map")?.Length == 3 && a.Room.StateKeys.Count == 1, "own state comes back");
        await w.For(1.6); // past the repeats
        Player b = w.Add(2).Join();
        await w.Until(() => b.Room.GetState("map") != null, "state");
        Assert.Equal("two", System.Text.Encoding.UTF8.GetString(b.Room.GetState("map")));
        await w.Until(() => b.Latest.Any(m => m.Type == 3 && m.SenderSteamId == 1 && m.Data.Length == 4), "a value sent before joining");
        Assert.Equal(ZanSendResult.NotHost, b.Room.SetState("map", B("no")));
        await w.For(1.5);
        Assert.Single(b.Latest);
    }

    [Fact]
    public async Task HostModes()
    {
        await using World w = await World.Start();
        Player a = w.Add(1).Join(ZanHostMode.AnyPlayer, transfer: true);
        await w.Until(() => a.Room.IsHost, "host");
        Player b = w.Add(2).Join(ZanHostMode.AnyPlayer, transfer: true);
        await w.Together(a, b);
        a.Room.SetState("k", B("v"));
        a.Room.Leave();
        await w.Until(() => b.Room.IsHost && b.Room.PlayerCount == 1, "transfer");
        Assert.DoesNotContain("in 1", b.Events);
        Assert.NotNull(b.Room.GetState("k"));
        Assert.Equal(["joined", "host 1", "closed Left"], a.Events.Where(e => !e.StartsWith("in")));

        Player c = w.Add(3, "l2").Join(ZanHostMode.AnyPlayer);
        await w.Until(() => c.Room.IsHost, "host");
        Player d = w.Add(4, "l2").Join(ZanHostMode.AnyPlayer);
        await w.Together(c, d);
        c.Core.SetLobby(null, 0);
        await w.Until(() => d.Events.Contains("closed HostLeft") && c.Events.Contains("closed LeftLobby"), "closed without transfer");
    }

    [Fact]
    public async Task FollowsTheGameHostAndPauses()
    {
        await using World w = await World.Start();
        Player a = w.Add(1).Join(ZanHostMode.GameHost, pauseLimit: 2);
        await w.Until(() => a.Room.IsHost, "opened by the game host");
        Player b = w.Add(2).Join(ZanHostMode.GameHost, pauseLimit: 2), c = w.Add(3).Join(ZanHostMode.GameHost, pauseLimit: 2);
        await w.Together(a, b, c);
        await w.Until(() => a.Room.IsHost && !b.Room.IsPaused, "game host is host");
        Assert.DoesNotContain("resumed", a.Events);

        c.Core.SetLobby(World.Lobby, 3); // one client alone claims something else
        await w.For(0.5);
        Assert.True(a.Room.IsHost);
        c.Core.SetLobby(World.Lobby, 1);

        foreach (Player p in w.Players) p.Core.SetLobby(World.Lobby, 99); // someone without the mod
        await w.Until(() => w.Players.All(p => p.Room.IsPaused && p.Room.HostSteamId == 0), "paused");
        b.Say("still works");
        await w.Until(() => a.Got == "2:still works", "message while paused");
        foreach (Player p in w.Players) p.Core.SetLobby(World.Lobby, 2);
        await w.Until(() => b.Room.IsHost && !a.Room.IsPaused, "resumed");
        Assert.Contains("resumed", a.Events);
        foreach (Player p in w.Players) p.Core.SetLobby(World.Lobby, 99);
        await w.Until(() => w.Players.All(p => p.Events.Contains("closed PauseLimit")), "pause limit");
    }

    [Fact]
    public async Task ListingsAreReadableOutsideALobbyAndDisappear()
    {
        await using World w = await World.Start(s => { s.LostAfterSeconds = 1; s.ForgetAfterSeconds = 3; });
        Player a = w.Add(1).Join(ZanHostMode.GameHost), reader = w.Add(9, null);
        await w.Until(() => a.Room.IsHost, "host");
        a.Room.SetListing(B("co-op"));
        await w.For(0.2);
        async Task<IReadOnlyList<ZanListing>> Read() { var t = reader.Mod.GetListingsAsync(); await w.Until(() => t.IsCompleted, "answer"); return t.Result; }
        ZanListing l = Assert.Single(await Read());
        Assert.Equal(("lobby-1", 1ul, 1, false, "co-op"), (l.LobbyId, l.HostSteamId, l.PlayerCount, l.IsPaused, System.Text.Encoding.UTF8.GetString(l.Data)));
        Assert.True(reader.Mod.JoinLobby(l));
        Assert.Equal("lobby-1", reader.AskedLobby);
        a.Core.SetLobby(World.Lobby, 99);
        await w.For(0.2);
        Assert.True(Assert.Single(await Read()).IsPaused);
        w.Players.Remove(a);
        a.Core.Dispose();
        await w.For(0.5);
        Assert.Empty(await Read());
    }

    [Fact]
    public async Task KeysVersionsAndBans()
    {
        await using World w = await World.Start();
        Player ok = w.Add(1).Join(), wrong = w.Add(2, key: "zan_nope").Join(), stolen = w.Add(3, id: "copy.cat").Join(), old = w.Add(4, version: "0.9").Join();
        await w.Until(() => ok.Room.State == ZanRoomState.Joined && old.Room.State == ZanRoomState.Joined, "joined");
        await w.Until(() => wrong.Mod.Status == ZanModStatus.Refused && stolen.Mod.Status == ZanModStatus.Refused, "refused");
        Assert.Contains("another mod", stolen.Mod.StatusMessage);
        Assert.Contains("copy.cat", File.ReadAllText(Path.Combine(w.Settings.DataFolder, "warnings.log")));

        w.Store.FindMod(World.ModId).BlockedVersions.Add("0.9");
        w.Store.Data.Bans.Add(new BanRecord { SteamId = 1, Reason = "test" });
        w.Store.Save();
        await w.Until(() => old.Events.Contains("closed Refused") && ok.Core.Connection == ZanConnection.Refused, "applied while running");
        Player again = w.Add(1).Join();
        await w.Until(() => again.Core.Connection == ZanConnection.Refused, "banned at the door");
        Assert.Contains("test", again.Core.RefusedBecause);

        w.Store.Data.Mods.Add(new ModRecord { Id = "late", Keys = ["zan_late"], Expires = DateTime.UtcNow.AddDays(-1) });
        w.Store.Save();
        await w.For(1.5);
        Player expired = w.Add(8, id: "late", key: "zan_late").Join();
        await w.Until(() => expired.Mod.Status == ZanModStatus.Refused, "expired");
    }

    [Fact]
    public async Task LimitsHoldOnTheClientAndRoomsFillUp()
    {
        await using World w = await World.Start(s => { s.ApprovedLimits.MessagesPerSecond = 10; s.ApprovedLimits.MessageBytes = 100; s.ApprovedLimits.RoomPlayers = 2; });
        Player a = w.Add(1).Join(), b = w.Add(2).Join();
        await w.Together(a, b);
        Assert.Equal(ZanSendResult.TooLarge, a.Room.Send(1, new byte[101]));
        var results = Enumerable.Range(0, 50).Select(i => a.Say("m" + i)).ToList();
        int sent = results.Count(r => r == ZanSendResult.Sent);
        Assert.InRange(sent, 15, 25);
        Assert.Equal(ZanSendResult.TooFast, results[^1]);
        await w.Until(() => b.Messages.Count == sent, "everything accepted arrives");
        Player c = w.Add(3).Join();
        await w.Until(() => c.Events.Contains("closed RoomFull"), "full");
    }

    [Fact]
    public async Task FallsBackWhenUdpIsBlocked()
    {
        await using World w = await World.Start(badUdp: true);
        w.Udp.Blocked = true;
        Player a = w.Add(1).Join();
        await w.Until(() => a.Room.State == ZanRoomState.Joined, "joined");
        Assert.Equal("WebSocket", a.Core.Transport);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task NothingIsLostWhenUdpDies(int loss)
    {
        await using World w = await World.Start(badUdp: true);
        w.Udp.LossPercent = loss;
        Player a = w.Add(1).Join(), b = w.Add(2).Join();
        await w.Together(a, b);
        Assert.Equal("UDP", a.Core.Transport);
        int sent = 0;
        for (int i = 0; i < 200; i++)
        {
            if (i == 60) w.Udp.Blocked = true;
            if (a.Say(sent.ToString()) == ZanSendResult.Sent) sent++;
            a.Room.SendLatest(0, BitConverter.GetBytes(i));
            await w.For(0.05);
        }
        await w.Until(() => b.Messages.Count >= sent, "all messages", 15);
        await w.For(0.5);
        Assert.Equal(200, sent);
        Assert.Equal(Enumerable.Range(0, sent).Select(i => "1:" + i), b.Got.Split(','));
        Assert.Equal("WebSocket", b.Core.Transport);
        Assert.Equal(1, b.Events.Count(e => e == "joined")); // the mod never noticed
        Assert.DoesNotContain(b.Events, e => e.StartsWith("out"));
        var numbers = b.Latest.Select(m => BitConverter.ToInt32(m.Data)).ToList();
        Assert.Equal(numbers.Distinct().Order(), numbers);
        Assert.Equal(199, numbers[^1]);
        Assert.False(File.Exists(Path.Combine(w.Settings.DataFolder, "warnings.log")));
    }

    [Fact]
    public async Task ARelayRestartPutsEverythingBack()
    {
        await using World w = await World.Start();
        Player a = w.Add(1).Join(ZanHostMode.AnyPlayer, transfer: true);
        await w.Until(() => a.Room.IsHost, "host");
        Player b = w.Add(2).Join(ZanHostMode.AnyPlayer, transfer: true);
        await w.Together(a, b);
        a.Room.SetState("round", B("4")); a.Room.SetGroups(2, 2); a.Room.SetListing(B("list"));
        await w.Until(() => b.Room.GetState("round") != null && b.Room.MyGroups == 2, "set");
        await w.RestartServer();
        await w.Until(() => a.Events.Count(e => e == "joined") == 2 && b.Events.Count(e => e == "joined") == 2, "rejoined", 40);
        await w.Until(() => a.Room.IsHost && b.Room.HostSteamId == 1 && b.Room.GetState("round") != null && b.Room.MyGroups == 2, "same host, state and groups", 5);
        var list = b.Mod.GetListingsAsync();
        await w.Until(() => list.IsCompleted, "listings");
        Assert.Single(list.Result);
    }

    [Fact]
    public async Task ARestartPutsMoreBackThanFitsAtOnce()
    {
        await using World w = await World.Start(s => { s.ApprovedLimits.MessagesPerSecond = 40; s.JoinsPerMinutePerIp = 1000; });
        Player a = w.Add(1).Join(ZanHostMode.AnyPlayer, transfer: true);
        await w.Until(() => a.Room.IsHost, "host");
        var atJoined = new List<int> { 0 };
        a.Room.Joined += () => atJoined.Add(a.Room.GetState("big") == null ? -1 : a.Room.StateKeys.Count);
        var big = new byte[a.Mod.Limits.StateBytes - 3 - 200 * 5 - 4]; // 4 more for "newer"
        await w.Until(() => a.Room.SetState("big", big) == ZanSendResult.Sent, "the largest possible value");
        int next = 0;
        await w.Until(() => { while (next < 200 && a.Room.SetState("k" + next.ToString("000"), B("v")) == ZanSendResult.Sent) next++; return next == 200 && a.Room.StateKeys.Count == 201; }, "all set", 20);
        await w.Until(() => a.Room.SetListing(B("list")) == ZanSendResult.Sent, "listed");
        await w.For(0.2);
        await w.RestartServer();
        await w.Until(() => a.Events.Count(e => e == "joined") == 2, "rejoined", 40);
        Assert.Equal([0, 201], atJoined); // readable before the mod hears that it joined
        await w.Until(() => a.Room.SetState("k199", B("newer")) == ZanSendResult.Sent, "the mod can still send", 3);
        Player b = w.Add(2).Join(ZanHostMode.AnyPlayer, transfer: true);
        await w.Until(() => b.Room.StateKeys.Count == 201, "everything is back", 20);
        await w.Until(() => b.Room.GetState("k199")?.Length == 5, "what changed meanwhile stays");
        Assert.Equal(big.Length, b.Room.GetState("big").Length);
        var list = b.Mod.GetListingsAsync();
        await w.Until(() => list.IsCompleted, "listings");
        Assert.Single(await list);
        Assert.DoesNotContain(a.Log, l => l.Contains("dropped"));
    }

    [Fact]
    public async Task WhoComesBackLaterDoesNotUndoChanges()
    {
        await using World w = await World.Start();
        Player a = w.Add(1).Join(ZanHostMode.AnyPlayer, transfer: true);
        await w.Until(() => a.Room.IsHost, "host");
        Player b = w.Add(2).Join(ZanHostMode.AnyPlayer, transfer: true);
        await w.Together(a, b);
        foreach (string key in new[] { "x", "y", "z" }) a.Room.SetState(key, B("old"));
        a.Room.SetListing(B("old"));
        await w.Until(() => b.Room.StateKeys.Count == 3, "all set");
        w.Players.Remove(a); // it stands still meanwhile
        await w.RestartServer();
        await w.Until(() => b.Room.IsHost && b.Events.Count(e => e == "joined") == 2, "the other one is back", 40);
        await w.For(0.3);
        b.Room.SetState("x", null); b.Room.SetState("y", B("new")); b.Room.SetListing(B("new"));
        await w.Until(() => b.Room.StateKeys.Count == 2 && b.Room.GetState("y").Length == 3 && b.Room.GetState("y")[0] == (byte)'n', "changed");
        bool sawDeleted = false;
        a.Room.HostChanged += () => sawDeleted |= a.Room.GetState("x") != null;
        w.Players.Add(a);
        await w.Until(() => a.Room.IsHost && a.Events.Count(e => e == "joined") == 2, "the host is back", 40);
        await w.For(0.5);
        foreach (Player p in new[] { a, b })
        {
            Assert.Equal(["y", "z"], p.Room.StateKeys.Order());
            Assert.Equal(B("new"), p.Room.GetState("y"));
        }
        Assert.False(sawDeleted);
        var list = b.Mod.GetListingsAsync();
        await w.Until(() => list.IsCompleted, "listings");
        Assert.Equal(B("new"), Assert.Single(await list).Data);
    }

    [Fact]
    public async Task OnlyTheRealHostGetsTheRoomBack()
    {
        await using World w = await World.Start();
        Player a = w.Add(1).Join(ZanHostMode.AnyPlayer, transfer: true);
        await w.Until(() => a.Room.IsHost, "host");
        Player b = w.Add(2).Join(ZanHostMode.AnyPlayer, transfer: true), c = w.Add(3).Join(ZanHostMode.AnyPlayer, transfer: true);
        await w.Together(a, b, c);
        w.Players.Remove(a); w.Players.Remove(c);
        await w.RestartServer();
        await w.Until(() => b.Room.IsHost && b.Events.Count(e => e == "joined") == 2, "someone else is host meanwhile", 40);
        await w.RestartServer(); // must not make that one the real host
        await w.Until(() => b.Room.IsHost && b.Events.Count(e => e == "joined") == 3, "once more", 40);
        c.Room.GetType().GetProperty("HostSteamId").SetValue(c.Room, 3UL); // a changed client that says it was the host
        w.Players.Add(c);
        await w.Until(() => c.Events.Count(e => e == "joined") == 2 && c.Room.PlayerCount == 2, "the cheater is back", 40);
        await w.For(0.5);
        Assert.True(b.Room.IsHost);
        Assert.Equal(2UL, c.Room.HostSteamId);
        w.Players.Add(a);
        await w.Until(() => a.Room.IsHost && a.Events.Count(e => e == "joined") == 2 && b.Room.HostSteamId == 1, "the real host is back", 40);
        // From now on it passes on as always.
        a.Room.Leave();
        await w.Until(() => b.Room.IsHost && c.Room.HostSteamId == 2, "passed on");
    }

    [Theory]
    [InlineData(true), InlineData(false)]
    public async Task AHostWhoLeavesDuringARestartPassesOn(bool transfer)
    {
        await using World w = await World.Start(s => s.HostReturnSeconds = 2);
        Player a = w.Add(1).Join(ZanHostMode.AnyPlayer, transfer);
        await w.Until(() => a.Room.IsHost, "host");
        Player b = w.Add(2).Join(ZanHostMode.AnyPlayer, transfer);
        await w.Together(a, b);
        a.Room.SetState("k", B("v"));
        await w.Until(() => b.Room.GetState("k") != null, "set");
        w.Players.Remove(a);
        await w.RestartServer();
        await w.Until(() => b.Room.IsHost && b.Events.Count(e => e == "joined") == 2, "back", 40);
        if (!transfer)
        {
            await w.Until(() => b.Events.Contains("closed HostLeft"), "closed, like when the host leaves", 5);
            return;
        }
        await w.For(3.5);
        w.Players.Add(a);
        await w.Until(() => a.Events.Count(e => e == "joined") == 2, "the old host is back too late", 40);
        await w.For(0.3);
        Assert.Equal(2UL, a.Room.HostSteamId);
        Assert.NotNull(b.Room.GetState("k"));
    }

    [Fact]
    public async Task SomeoneNewFirstAfterARestartDoesNotKeepTheRoomOpen()
    {
        await using World w = await World.Start(s => { s.HostReturnSeconds = 8; s.JoinsPerMinutePerIp = 1000; });
        Player a = w.Add(1).Join(ZanHostMode.AnyPlayer);
        await w.Until(() => a.Room.IsHost, "host");
        Player b = w.Add(2).Join(ZanHostMode.AnyPlayer);
        await w.Together(a, b);
        await w.For(1.2); // the hosts are written once a second
        w.Players.Remove(a); w.Players.Remove(b);
        await w.RestartServer();
        Player c = w.Add(3).Join(ZanHostMode.AnyPlayer);
        await w.Until(() => c.Room.IsHost, "someone new opens the room");
        w.Players.Add(b);
        await w.Until(() => b.Events.Count(e => e == "joined") == 2, "the other one is back", 7);
        await w.Until(() => b.Events.Contains("closed HostLeft") && c.Events.Contains("closed HostLeft"), "closed", 15);
    }

    [Theory]
    [InlineData(0), InlineData(-5), InlineData(1000000)]
    public async Task NoPausedRoomStaysForever(int asked)
    {
        await using World w = await World.Start(s => { s.PauseLimitSeconds = asked > 0 ? 1000 : 1; s.MaxPauseLimitSeconds = asked > 0 ? 1 : 1000; });
        Player a = w.Add(1, gameHost: 99).Join(ZanHostMode.GameHost, pauseLimit: asked);
        await w.Until(() => a.Room.IsPaused, "paused");
        await w.Until(() => a.Events.Contains("closed PauseLimit"), "closed", 5);
        Assert.Equal(ZanRoomState.Closed, a.Room.State);
    }

    [Fact]
    public async Task ARoomForEveryLobbyComesBackWithItsHost()
    {
        await using World w = await World.Start(s => { s.JoinsPerMinutePerIp = 1000; s.PauseLimitSeconds = 1; });
        Player Every(Player p) => p.Join(ZanHostMode.GameHost, every: true);
        int Joined(Player p) => p.Events.Count(e => e == "joined");
        Player a = Every(w.Add(1)), b = Every(w.Add(2));
        await w.Until(() => a.Room.IsHost && b.Room.PlayerCount == 2, "together");
        void Host(ulong id) { foreach (Player p in w.Players) p.Core.SetLobby(World.Lobby, id); }
        Host(99);
        await w.Until(() => w.Players.All(p => p.Events.Contains("closed PauseLimit")), "closed");
        await w.For(2.5);
        Assert.All(w.Players, p => Assert.Equal((1, ZanRoomState.Waiting), (Joined(p), p.Room.State))); // doesn't open again by itself

        Host(2); // one of them becomes the host
        await w.Until(() => b.Room.IsHost && a.Room.State == ZanRoomState.Joined && a.Room.HostSteamId == 2 && a.Room.PlayerCount == 2, "both back");
        Assert.Equal((2, 2), (Joined(a), Joined(b)));

        Host(4);
        await w.Until(() => w.Players.All(p => p.Events.Count(e => e == "closed PauseLimit") == 2), "closed again");
        Player d = Every(w.Add(4, gameHost: 4)); // the host only comes to the relay now
        await w.Until(() => d.Room.IsHost && w.Players.All(p => p.Room.PlayerCount == 3), "everyone back");
    }

    [Fact]
    public async Task AListingSurvivesAPauseAndARestart()
    {
        await using World w = await World.Start(s => s.JoinsPerMinutePerIp = 1000);
        Player a = w.Add(1).Join(ZanHostMode.GameHost);
        await w.Until(() => a.Room.IsHost, "host");
        a.Room.SetListing(B("list"));
        await w.For(0.3);
        a.Core.SetLobby(World.Lobby, 99);
        await w.Until(() => a.Room.IsPaused, "paused");
        a.Core.SetLobby(World.Lobby, 1);
        await w.Until(() => a.Room.IsHost && !a.Room.IsPaused, "host again");
        await w.RestartServer();
        await w.Until(() => a.Events.Count(e => e == "joined") == 2 && a.Room.IsHost, "back", 40);
        await w.For(0.5);
        var list = a.Mod.GetListingsAsync();
        await w.Until(() => list.IsCompleted, "listings");
        Assert.Single(await list);
    }

    [Fact]
    public async Task ARoomWithoutAHostCantBeListed()
    {
        await using World w = await World.Start();
        Player a = w.Add(1).Join(), b = w.Add(2).Join();
        await w.Together(a, b);
        Assert.Equal(ZanSendResult.NotHost, a.Room.SetListing(B("x")));
        // A changed client that sends it anyway.
        a.Room.GetType().GetField("hostMode", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).SetValue(a.Room, ZanHostMode.AnyPlayer);
        a.Room.GetType().GetProperty("HostSteamId").SetValue(a.Room, 1UL);
        Assert.Equal(ZanSendResult.Sent, a.Room.SetListing(B("x")));
        await w.For(0.3);
        var list = b.Mod.GetListingsAsync();
        await w.Until(() => list.IsCompleted, "listings");
        Assert.Empty(await list);
    }

    [Theory]
    [InlineData(true), InlineData(false)]
    public async Task AnOldHostsListingStaysReplaced(bool hostAgain)
    {
        await using World w = await World.Start(s => s.JoinsPerMinutePerIp = 1000);
        Player a = w.Add(1).Join(ZanHostMode.GameHost), b = w.Add(2).Join(ZanHostMode.GameHost);
        await w.Until(() => a.Room.IsHost && b.Room.PlayerCount == 2, "together");
        async Task<string> Listing() { var list = b.Mod.GetListingsAsync(); await w.Until(() => list.IsCompleted, "listings"); return string.Join(",", (await list).Select(l => System.Text.Encoding.UTF8.GetString(l.Data))); }
        a.Room.SetListing(B("old"));
        await w.For(0.3);
        foreach (Player p in w.Players) p.Core.SetLobby(World.Lobby, 2);
        await w.Until(() => b.Room.IsHost && a.Room.HostSteamId == 2, "another host");
        b.Room.SetListing(B("new"));
        await w.For(0.3);
        Assert.Equal("new", await Listing());
        if (hostAgain)
        {
            foreach (Player p in w.Players) p.Core.SetLobby(World.Lobby, 1);
            await w.Until(() => a.Room.IsHost, "the first host again");
        }
        await w.RestartServer();
        await w.Until(() => w.Players.All(p => p.Events.Count(e => e == "joined") == 2) && (hostAgain ? a : b).Room.IsHost, "back", 40);
        await w.For(0.5);
        Assert.Equal(hostAgain ? "" : "new", await Listing());
    }

    [Fact]
    public async Task ARemovedModsLastUsageCounts()
    {
        await using World w = await World.Start();
        Player a = w.Add(1).Join(), b = w.Add(2).Join();
        await w.Together(a, b);
        for (int i = 0; i < 5; i++) a.Say("hi");
        await w.Until(() => b.Messages.Count == 5, "messages");
        var relay = (Relay)typeof(ZanServer).GetField("relay", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(w.Server);
        Assert.Null(await relay.Change(d => { d.Mods.Clear(); return null; }));
        foreach (string id in new[] { World.ModId, History.Everything }) Assert.InRange((await relay.Usage(id, 1)).Sum(u => u.Messages), 5, 100);
    }

    [Fact]
    public async Task ANewHostFinishesWhatTheOldOneStartedToRestore()
    {
        await using World w = await World.Start(s => { s.ApprovedLimits.MessagesPerSecond = 20; s.JoinsPerMinutePerIp = 1000; });
        Player a = w.Add(1).Join(), b = w.Add(2).Join();
        foreach (Player p in new[] { a, b }) { p.Room.Leave(); p.Join(ZanHostMode.GameHost); }
        await w.Until(() => a.Room.IsHost && b.Room.PlayerCount == 2, "together");
        int next = 0;
        await w.Until(() => { while (next < 100 && a.Room.SetState("k" + next.ToString("00"), B("v")) == ZanSendResult.Sent) next++; return b.Room.StateKeys.Count == 100; }, "all set", 20);
        a.Room.SetListing(B("list"));
        await w.For(0.3);
        int joined = b.Events.Count(e => e == "joined");
        await w.RestartServer();
        await w.Until(() => b.Events.Count(e => e == "joined") > joined && b.Room.StateKeys.Count > 0, "partly back", 40);
        Assert.InRange(b.Room.StateKeys.Count, 1, 90);
        a.Core.SetLobby(null, 0);
        b.Core.SetLobby(World.Lobby, 2);
        Player c = w.Add(3, gameHost: 2).Join(ZanHostMode.GameHost);
        await w.Until(() => c.Room.StateKeys.Count == 100 && b.Room.IsHost, "all of it is back", 20);
    }

    [Fact]
    public async Task OldGroupsDoNotReplaceWhatAnotherHostChose()
    {
        await using World w = await World.Start(s => s.JoinsPerMinutePerIp = 1000);
        Player a = w.Add(1).Join(ZanHostMode.GameHost), b = w.Add(2).Join(ZanHostMode.GameHost), c = w.Add(3).Join(ZanHostMode.GameHost);
        await w.Until(() => a.Room.IsHost && c.Room.PlayerCount == 3, "together");
        a.Room.SetGroups(3, 2);
        await w.Until(() => c.Room.MyGroups == 2, "set");
        await w.RestartServer();
        foreach (Player p in w.Players) p.Core.SetLobby(World.Lobby, 2);
        await w.Until(() => w.Players.All(p => p.Events.Count(e => e == "joined") == 2) && b.Room.IsHost && b.Room.PlayerCount == 3, "back with another host", 40);
        b.Room.SetGroups(3, 4);
        await w.Until(() => c.Room.MyGroups == 4, "changed");
        b.Room.SetGroups(3, 0);
        await w.Until(() => c.Room.MyGroups == 0, "none");
        foreach (Player p in w.Players) p.Core.SetLobby(World.Lobby, 1);
        await w.Until(() => a.Room.IsHost, "the first host again");
        await w.For(0.5);
        Assert.Equal(0u, c.Room.MyGroups);
    }

    [Fact]
    public async Task ManyDeletedKeysDoNotBringAnOldOneBack()
    {
        await using World w = await World.Start(s => { s.ApprovedLimits.MessagesPerSecond = 400; s.JoinsPerMinutePerIp = 1000; });
        Player a = w.Add(1).Join(ZanHostMode.AnyPlayer, transfer: true);
        await w.Until(() => a.Room.IsHost, "host");
        Player b = w.Add(2).Join(ZanHostMode.AnyPlayer, transfer: true);
        await w.Together(a, b);
        a.Room.SetState("x", B("old"));
        await w.Until(() => b.Room.StateKeys.Count == 1, "set");
        w.Players.Remove(a); // it stands still meanwhile
        await w.RestartServer();
        await w.Until(() => b.Room.IsHost && b.Events.Count(e => e == "joined") == 2, "the other one is back", 40);
        await w.For(0.3);
        b.Room.SetState("x", null);
        int next = 0;
        await w.Until(() => { while (next < 1000 && b.Room.SetState("k" + next, null) == ZanSendResult.Sent) next++; return next == 1000; }, "many deleted", 20);
        await w.Until(() => b.Room.SetState("last", B("v")) == ZanSendResult.Sent, "sent");
        await w.Until(() => b.Room.GetState("last") != null, "all arrived");
        w.Players.Add(a);
        await w.Until(() => a.Room.IsHost && a.Events.Count(e => e == "joined") == 2, "the host is back", 40);
        await w.For(0.5);
        foreach (Player p in new[] { a, b }) Assert.Equal(["last"], p.Room.StateKeys);
    }

    [Fact]
    public async Task ARestoredKeyThatNoLongerFitsDisappearsAgain()
    {
        await using World w = await World.Start(s => { s.ApprovedLimits.MessagesPerSecond = 400; s.JoinsPerMinutePerIp = 1000; });
        Player a = w.Add(1).Join(ZanHostMode.AnyPlayer);
        await w.Until(() => a.Room.IsHost, "host");
        int next = 0;
        await w.Until(() => { while (next < 1000 && a.Room.SetState("k" + next.ToString("000"), B("v")) == ZanSendResult.Sent) next++; return a.Room.StateKeys.Count == 1000; }, "all set", 20);
        a.Room.Joined += () => a.Room.SetState("extra", B("v"));
        await w.RestartServer();
        await w.Until(() => a.Events.Count(e => e == "joined") == 2, "rejoined", 40);
        Player b = w.Add(2).Join(ZanHostMode.AnyPlayer);
        await w.Until(() => b.Room.GetState("extra") != null && b.Room.StateKeys.Count == 1000 && a.Room.StateKeys.Count == 1000, "both agree", 40);
        await w.For(0.5);
        Assert.Equal(b.Room.StateKeys.Order(), a.Room.StateKeys.Order());
    }

    [Fact]
    public async Task AnIncompleteHelloDoesNotKeepAConnectionOpen()
    {
        await using World w = await World.Start();
        Player a = w.Add(1, onlyWebSocket: true).Join();
        await w.Until(() => a.Room.State == ZanRoomState.Joined, "joined");
        using var socket = new System.Net.WebSockets.ClientWebSocket();
        await socket.ConnectAsync(new Uri(w.Server.HttpUrl.Replace("http", "ws") + "/api/ws"), default);
        byte[] hello = new byte[9]; // the number of a session, without its token
        hello[0] = (byte)ZAN.Protocol.Frame.Hello;
        BitConverter.TryWriteBytes(hello.AsSpan(1), (ulong)typeof(ZAN.Client.ZanCore).GetField("sessionId", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(a.Core));
        await socket.SendAsync(hello, System.Net.WebSockets.WebSocketMessageType.Binary, true, default);
        var closed = Task.Run(async () => { try { while ((await socket.ReceiveAsync(new byte[100], default)).MessageType != System.Net.WebSockets.WebSocketMessageType.Close) { } } catch (System.Net.WebSockets.WebSocketException) { } });
        await w.Until(() => closed.IsCompleted, "closed", 13);
        Assert.Equal(ZanRoomState.Joined, a.Room.State);
    }

    [Fact]
    public async Task WithoutAHostEveryoneGetsTheirGroupsBack()
    {
        await using World w = await World.Start();
        Player a = w.Add(1).Join(), b = w.Add(2).Join();
        await w.Together(a, b);
        a.Room.SetGroups(1, 1); b.Room.SetGroups(2, 2);
        await w.Until(() => a.Room.MyGroups == 1 && b.Room.MyGroups == 2, "set");
        await w.RestartServer();
        await w.Until(() => a.Events.Count(e => e == "joined") == 2 && b.Events.Count(e => e == "joined") == 2, "rejoined", 40);
        await w.Until(() => a.Room.MyGroups == 1 && b.Room.MyGroups == 2, "groups are back", 5);
        a.Say("to two", ZanTarget.Groups(2));
        await w.Until(() => b.Got == "1:to two", "message");
    }

    [Fact]
    public async Task LeavingAndJoiningAgainAtOnceWorks()
    {
        await using World w = await World.Start(badUdp: true);
        w.Udp.LossPercent = 20;
        Player a = w.Add(1).Join(), b = w.Add(2).Join();
        await w.Until(() => a.Room.PlayerCount == 2 && b.Room.PlayerCount == 2, "together", 30);
        for (int i = 0; i < 15; i++)
        {
            a.Room.Leave();
            a.Join();
            await w.Until(() => a.Room.State == ZanRoomState.Joined && a.Room.PlayerCount == 2, "back in", 20);
        }
        await w.For(1);
        Assert.Equal(ZanRoomState.Joined, a.Room.State);
        Assert.DoesNotContain("closed Refused", a.Events);
        Assert.Equal(2, b.Room.PlayerCount);
    }

    [Fact]
    public void ABrokenModsFileIsNeverReplaced()
    {
        string folder = Path.Combine(Path.GetTempPath(), "zan-tests", Guid.NewGuid().ToString("N")), file = Path.Combine(folder, "mods.json");
        Store server = new(folder), other = new(folder);
        Assert.Null(other.Change(d => { d.Mods.Add(new ModRecord { Id = "one" }); return null; }));
        Assert.Equal("no", server.Change(_ => "no"));
        Assert.NotNull(server.FindMod("one")); // a refused change still sees what others did
        File.WriteAllText(file, "{ \"Mods\": [");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));
        Assert.Contains("can't be read", server.Change(d => { d.Mods.Clear(); return null; }));
        Assert.Equal("{ \"Mods\": [", File.ReadAllText(file));
        Assert.NotNull(server.FindMod("one"));
        other.Save();
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(10));
        Parallel.For(0, 20, i => Assert.Null(new Store(folder).Change(d => { d.Mods.Add(new ModRecord { Id = "p" + i }); return null; })));
        Assert.Null(server.Change(_ => null));
        Assert.Equal(21, server.Data.Mods.Count);
        Directory.Delete(folder, true);
    }

    [Fact]
    public async Task ALostPlayerLeavesAndCanComeBack()
    {
        await using World w = await World.Start(s => { s.LostAfterSeconds = 2; s.ForgetAfterSeconds = 60; });
        Player a = w.Add(1).Join(), b = w.Add(2).Join();
        await w.Together(a, b);
        b.Say("hi");
        await w.Until(() => a.Messages.Count == 1, "message");
        // A crash: no goodbye.
        w.Players.Remove(b);
        b.Core.GetType().GetField("link", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(b.Core).GetType().GetMethod("Close").Invoke(
            b.Core.GetType().GetField("link", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(b.Core), null);
        await w.Until(() => a.Room.PlayerCount == 1 && a.Events.Contains("out 2"), "left after a while", 15);
        Player again = w.Add(2).Join();
        await w.Together(a, again);
    }

    [Fact]
    public async Task ALostPlayerGetsItsGroupsBack()
    {
        await using World w = await World.Start(s => { s.LostAfterSeconds = 2; s.ForgetAfterSeconds = 60; });
        Player a = w.Add(1).Join(), b = w.Add(2).Join();
        await w.Together(a, b);
        b.Room.SetGroups(2, 2);
        await w.Until(() => b.Room.MyGroups == 2, "set");
        w.Players.Remove(b); // it loses its connection and stands still for a while
        object link = b.Core.GetType().GetField("link", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(b.Core);
        link.GetType().GetMethod("Close").Invoke(link, null);
        await w.Until(() => a.Room.PlayerCount == 1, "left after a while", 15);
        w.Players.Add(b);
        // Closing it here doesn't count as losing it, so say so.
        b.Core.GetType().GetMethod("LinkFailed", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(b.Core, null);
        await w.Until(() => b.Events.Count(e => e == "joined") == 2, "back", 20);
        await w.For(0.5);
        Assert.Equal(2u, b.Room.MyGroups);
        a.Say("to two", ZanTarget.Groups(2));
        await w.Until(() => b.Got == "1:to two", "message");
    }

    [Fact]
    public async Task StartingTheGameAgainDoesNotCountTwice()
    {
        await using World w = await World.Start(s => s.SessionsPerIp = 1);
        Player before = w.Add(1).Join();
        await w.Until(() => before.Room.State == ZanRoomState.Joined, "joined");
        Player again = w.Add(1).Join();
        await w.Until(() => again.Room.State == ZanRoomState.Joined, "joined again", 1.5);
    }

    [Fact]
    public async Task StrangersGetNoAnswer()
    {
        await using World w = await World.Start();
        Player a = w.Add(1).Join();
        await w.Until(() => a.Room.State == ZanRoomState.Joined, "joined");
        using var udp = new UdpClient();
        udp.Connect(IPAddress.Loopback, w.Server.UdpPort);
        for (int i = 0; i < 500; i++) udp.Send(RandomNumberGenerator.GetBytes(i % 100 + 1));
        await w.For(0.5);
        Assert.Equal(0, udp.Available);
        Assert.Equal(ZanConnection.Connected, a.Core.Connection);

        using var http = new HttpClient();
        foreach (byte[] body in new[] { new byte[0], [1, 0], [9, 9, 9], [1, 0, 0, 5, 1, 2, 3, 4] })
        {
            byte[] answer = await (await http.PostAsync(w.Server.HttpUrl + "/api/join", new ByteArrayContent(body))).Content.ReadAsByteArrayAsync();
            Assert.NotEqual(0, answer[0]);
        }
        // A test login that came through a web server is not local.
        var forwarded = new HttpRequestMessage(HttpMethod.Post, w.Server.HttpUrl + "/api/join") { Content = new ByteArrayContent(new ZanWriter().UShort(1).String("").Bytes(B("test:5")).ToArray()) };
        forwarded.Headers.Add("X-Forwarded-For", "8.8.8.8");
        Assert.NotEqual(0, (await (await http.SendAsync(forwarded)).Content.ReadAsByteArrayAsync())[0]);
    }

    [Fact]
    public async Task ModsAreToldWhenARelayIsMissing()
    {
        await using World w = await World.Start();
        string old = w.Settings.HttpUrl;
        await w.Server.DisposeAsync();
        Player a = w.Add(1).Join();
        var list = a.Mod.GetListingsAsync();
        await w.Until(() => a.Core.Connection == ZanConnection.Offline, "offline");
        Assert.Equal(ZanSendResult.NotJoined, a.Say("x"));
        await w.Until(() => list.IsCompleted, "empty list", 12);
        Assert.Empty(list.Result);
        await w.StartServer();
        await w.Until(() => a.Room.State == ZanRoomState.Joined, "joins by itself", 40);
    }

    [Fact]
    public async Task EveryLobbyRoomsFollowThePlayer()
    {
        await using World w = await World.Start();
        Player a = w.Add(1).Join(every: true), once = w.Add(2).Join();
        await w.Together(a, once);
        foreach (Player p in w.Players) p.Core.SetLobby("lobby-2", 1);
        await w.Until(() => a.Events.Count(e => e == "joined") == 2, "in the next lobby");
        Assert.Equal(ZanRoomState.Closed, once.Room.State);
        a.Core.Enabled = false;
        await w.For(0.2);
        Assert.Equal(ZanConnection.Idle, a.Core.Connection);
        a.Core.Enabled = true;
        await w.Until(() => a.Room.State == ZanRoomState.Joined, "switched back on");
    }
}

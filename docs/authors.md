# Using ZAN in your mod

1. Reference `Zan.Api.dll`. Don't ship it: players get it with the ZAN mod.
2. Sign in on the relay's web page (`/panel/`), add your mod and copy its key.
3. Depend on ZAN and register with that key.

```csharp
[BepInDependency("com.kilandor.zan")]
public class Plugin : BaseUnityPlugin
{
    private void Awake()
    {
        IZanMod zan = Zan.Register(this, "zan_your_key");
        IZanRoom room = zan.JoinRoom(new ZanRoomOptions { EveryLobby = true });
        room.MessageReceived += m => Logger.LogInfo($"{m.SenderSteamId} sent {m.Reader().String()}");
        room.Joined += () => room.Send(1, new ZanWriter().String("hello").ToArray());
    }
}
```

A key belongs to one mod: your plugin's GUID has to match it. Dev keys work for 30 days with low limits. Ask for approval on the same page once your mod is ready for players. The key stays the same.

## Good to know

- Everything runs on Unity's main thread, and nothing throws when the relay is down. Rooms join by themselves once it is back.
- `room.PlayerCount == 1` right after `Joined` means nobody else in the lobby has your mod.
- The relay checks sender Steam IDs with Steam. The contents come from another player's PC, so check them.
- `Zan.Service.ServerTime` is a clock all players share, and `ServerTimeError` says how far it can be off. Messages carry when the relay got them, sent them on, and when they arrived.
- `IZanMod.Log` writes to `BepInEx/ZAN.log`, which helps when players report connection problems.
- After a relay restart, ZAN joins again and puts back state, groups and the listing. `Joined` then fires a second time. A listing that another host replaced meanwhile does not come back, so set it again when you become host.
- In `AnyPlayer` rooms, someone else is host after such a restart until the old host is back. Without `HostTransfer`, the room closes when that takes longer than a minute.

## Ways to send

| Use | For |
|---|---|
| `Send` | Events. Always arrive, in order |
| `SendLatest` | Positions and other things that are soon out of date. Only the newest value counts |
| `SetState` | Settings and scores. Players who join later get them too |
| `SetListing` | Announcing a session to players in other lobbies, read with `GetListingsAsync`. Only for rooms with a host |

`Send` and `SendLatest` can go to everyone, the host, one player or groups. The relay sends nothing to anyone else.

A listing holds the lobby's ID, and that is enough to join, also when the lobby is private. ZAN passes on every listing as it is. If private lobbies should stay out, check `ZeepkistNetwork.CurrentLobby.IsPublic` first, and use `ZeepkistNetwork.LobbyVisibilityChanged` to remove the listing with `SetListing(null)` when the host changes it. Like every send it can be refused, for example with `TooFast`: try again until it returns `Sent`.

## Who is host

| `HostMode` | Meaning |
|---|---|
| `None` | Everyone is equal |
| `AnyPlayer` | The first player in the room. With `HostTransfer` another player takes over when the host leaves, otherwise the room closes |
| `GameHost` | The lobby's own host. The room is paused while that player doesn't have your mod, and closes after 10 minutes of that. Change it with `PauseLimitSeconds`, up to an hour. With `EveryLobby` it starts again once a host with your mod is there |

## Limits

Per player and mod. `IZanMod.Limits` has the real values, and `Send` tells you when you go over them.

| | Dev key | Approved |
|---|---|---|
| Players in a room | 8 | 64 |
| `Send` per second | 20 | 60 |
| `SendLatest` per second | 30 | 60 |
| Data per second | 16 KB | 64 KB |
| One message | 4 KB | 16 KB |
| One `SendLatest` value | 512 bytes | 512 bytes |
| All state of a room | 16 KB | 128 KB |

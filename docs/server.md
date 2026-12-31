# Running a relay

Needs a Steam Web API key in the environment variable `ZAN_STEAM_KEY`. Never put it in a file in this repo.

The server runs as a Docker image. This builds it into a file, without needing Docker:

```
dotnet publish src/Zan.Server -c Release --os linux --arch x64 --no-self-contained -t:PublishContainer -p:ContainerArchiveOutputPath=zan-server.tar.gz
```

Mount a folder on `/data`, and use the host's network so UDP reaches the server directly.

- Settings are in `appsettings.json`, or environment variables such as `Zan__UdpPort`. A paused room closes after `Zan__PauseLimitSeconds` (default 600), and mods can ask for up to `Zan__MaxPauseLimitSeconds` (default 3600).
- Players use UDP (port 443 by default). The join and the fallback use HTTPS: put a web server with a certificate in front of `HttpUrl`, and let it pass WebSockets on `/api/ws` and set `X-Forwarded-For`. HestiaCP hides the `Upgrade` header by default, so nginx needs `proxy_pass_header Upgrade;` there.
- `mods.json` in the data folder holds mods, keys and bans, `hosts.json` who hosts each room right now (Steam IDs), `warnings.log` everything unusual, and `stats.json` the usage.
- `logs/players-<date>.log` in the data folder holds who connected, joined and left, and why, in UTC and without addresses. `Zan__LogDays` sets how many days are kept (default 7, 0 for none). Players have the same from their side in `BepInEx/ZAN.log`.
- `docker exec zan dotnet zan-server.dll help` lists the commands for mods, keys, limits and bans. They work while the server runs.

## The web page

Mod authors sign in with Steam at `/panel/`, get a key for their mod and ask for approval. Admins also see players, lobbies, traffic and warnings there, and manage mods, limits and bans. It stays off until these are set:

| Environment variable | Value |
|---|---|
| `Zan__PublicUrl` | The address people open, such as `https://zan.example.com` |
| `Zan__Admins` | Steam IDs of the admins, separated by commas. Can't be changed on the page |

- The web server in front has to pass on `/`, `/panel/` and `/api/`.
- `usage.jsonl` in the data folder keeps 90 days of usage per hour, and `admin.log` what admins changed.
- A warning is raised for a wrong key or mod ID, a changed file, limits, an unusual amount of data in an hour, and more than `HighTrafficMbit` (default 250) for the whole relay.

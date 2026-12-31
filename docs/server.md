# Running a relay

Needs a Steam Web API key in the environment variable `ZAN_STEAM_KEY`. Never put it in a file in this repo.

The server runs as a Docker image. This builds it into a file, without needing Docker:

```
dotnet publish src/Zan.Server -c Release --os linux --arch x64 --no-self-contained -t:PublishContainer -p:ContainerArchiveOutputPath=zan-server.tar.gz
```

Mount a folder on `/data`, and use the host's network so UDP reaches the server directly.

- Settings are in `appsettings.json`, or environment variables such as `Zan__UdpPort`.
- Players use UDP (port 443 by default). The join and the fallback use HTTPS: put a web server with a certificate in front of `HttpUrl`, and let it pass WebSockets on `/api/ws` and set `X-Forwarded-For`. HestiaCP hides the `Upgrade` header by default, so nginx needs `proxy_pass_header Upgrade;` there.
- `mods.json` in the data folder holds mods, keys and bans, `warnings.log` everything unusual, and `stats.json` the usage.
- `logs/players-<date>.log` in the data folder holds who connected, joined and left, and why, in UTC and without addresses. `Zan__LogDays` sets how many days are kept (default 7, 0 for none). Players have the same from their side in `BepInEx/ZAN.log`.
- `docker exec zan dotnet zan-server.dll help` lists the commands for mods, keys, limits and bans. They work while the server runs.

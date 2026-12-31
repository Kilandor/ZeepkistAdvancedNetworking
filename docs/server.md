# Running a relay

Needs a Steam Web API key in the environment variable `ZAN_STEAM_KEY`. Never put it in a file in this repo.

```
dotnet publish src/Zan.Server -c Release
```

- Settings are in `appsettings.json`, or environment variables such as `Zan__UdpPort`.
- Players use UDP (port 443 by default). The join and the fallback use HTTPS: put a web server with a certificate in front of `HttpUrl`, and let it pass WebSockets on `/api/ws` and set `X-Forwarded-For`.
- `data/mods.json` holds mods, keys and bans, `data/warnings.log` everything unusual, and `data/stats.json` the usage.
- `zan-server help` lists the commands for mods, keys, limits and bans. They work while the server runs.

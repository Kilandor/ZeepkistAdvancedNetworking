using ZAN.Server;

if (args.Length > 0 && !args[0].StartsWith('-')) return CommandLine.Run(args);
await using var server = new ZanServer(args);
await server.StartAsync();
await server.WaitAsync();
return 0;

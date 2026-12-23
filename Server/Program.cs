using Common;
using Simulation;
using System.Runtime.InteropServices;

namespace Server
{
    /// <summary>
    /// Dedicated simulation server: hosts one match over WebSockets, with an admin console on standard input, and with Rooms
    /// in its configuration the public rooms (the web client, the Discord activity, the admins' page).
    /// Usage: Server [--config server.json] [--port N] [--tls]
    /// --tls serves wss:// with a certificate next to the configuration (self-signed and created on first use); clients pin
    /// its fingerprint, which the server prints
    /// </summary>
    public static class Program
    {
        public static async Task<int> Main(string[] args)
        {
            // The status lines may show names outside the console's code page (players name themselves)
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            string? Option(string name) => Array.IndexOf(args, name) is int i && i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
            string path = Option("--config") ?? "server.json";

            // A first start writes a configuration with an admin token, shown once
            ServerConfig config;
            if (File.Exists(path))
            {
                config = ServerConfig.Load(path);
            }
            else
            {
                // Whoever watches this match sees every hand, so watching needs a token by default
                config = new ServerConfig { BindAddress = "0.0.0.0", AllowAnonymousSpectators = false };
                string adminToken = config.AddToken(Role.Admin, null, "First admin").token;
                config.Save(path);
                Console.WriteLine($"Wrote {Path.GetFullPath(path)} with a new admin token (shown once): {adminToken}");
            }
            if (Option("--port") is string port) config = config with { Port = int.Parse(port) };
            if (args.Contains("--tls") && config.CertificatePath == null)
            {
                config = config with { CertificatePath = Path.ChangeExtension(Path.GetFullPath(path), ".pfx") };
                config.Save(path);
            }

            using Match match = new Match(new GameState(MapGenerator.GenerateRandomClassic(), 4), [SeatKind.Human, SeatKind.Human, SeatKind.Human, SeatKind.Human]);
            match.Start();
            ServerConsole console = new ServerConsole(match, config, path);
            await using SimulationServer server = await SimulationServer.StartAsync(match, config, path);
            console.Server = server;

            // Without the server's own match (ServeMatch off) only the rooms answer, so no match address is named
            Console.WriteLine(config.ServeMatch
                ? $"Lanzenbrecher server listening on {(server.Secure ? "wss" : "ws")}://{config.BindAddress}:{server.Port}{Protocol.Path}. Type help for the commands."
                : $"Lanzenbrecher server listening on {config.BindAddress}:{server.Port}, without its own match. Type help for the commands.");
            if (server.CertificateFingerprint is string fingerprint)
                Console.WriteLine($"Certificate fingerprint (clients enter it to trust this server): {fingerprint}");
            if (server.Rooms != null)
                Console.WriteLine($"Rooms open at http://{config.BindAddress}:{server.Port}/{(config.Rooms!.PublicUrl is string url ? $" (invite links to {url})" : "")}, the admins' page at /admin.");
            // Behind a local proxy (cloudflared) the visitors' connections are encrypted up to the proxy on this machine
            if (config.AllowRemoteAdmins && !server.Secure && !config.BehindLocalProxy)
                Console.WriteLine("Warning: admins may log in from other computers without TLS, so their token travels in plain text. Start with --tls.");
            else if (!config.AllowRemoteAdmins)
                Console.WriteLine("Admins log in from this computer only (AllowRemoteAdmins in the configuration, best together with --tls).");
            using CancellationTokenSource stop = new();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                stop.Cancel();
            };
            // SIGTERM (systemd, docker stop, kill) stops the server the same way
            using PosixSignalRegistration terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
            {
                context.Cancel = true;
                stop.Cancel();
            });

            while (!stop.IsCancellationRequested)
            {
                string? line = await Task.Run(Console.ReadLine, stop.Token).WaitAsync(stop.Token).ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : null);
                if (line == null)
                {
                    // Standard input ended (nohup, setsid, systemd, docker without -i): the server goes on without its
                    // console until it is stopped
                    if (!stop.IsCancellationRequested)
                    {
                        Console.WriteLine("Standard input ended: the console is closed, the server runs until Ctrl+C or SIGTERM.");
                        await Task.Delay(Timeout.Infinite, stop.Token).ContinueWith(_ => { });
                    }
                    break;
                }
                if (line.Trim().Equals("quit", StringComparison.OrdinalIgnoreCase)) break;
                string output = console.Execute(line);
                if (output.Length > 0) Console.WriteLine(output);
            }

            Console.WriteLine("Stopping.");
            return 0;
        }
    }
}

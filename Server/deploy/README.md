# Running the public server

The Server hosts the public rooms (`Rooms` in its configuration): the web client at `/`, a room's link at `/CODE`, the lobby and the games at `/room`, the admins' page at `/admin`, and the Discord activity's sign-in at `/api/discord/token`. Visitors reach it through a Cloudflare Tunnel, so the machine opens no port: cloudflared on the same machine passes `https://play.example.org` on to the server on `127.0.0.1`.

## Files
- `lanzenbrecher-play.service`: the systemd unit, as its own user, with a lower priority than other work on the machine and caps: eight cores' worth of CPU time (`CPUQuota`), memory reclaimed from 10G and never past 12G, and no swap.
- `server.example.json`: the configuration to start from.

## Setup
1. A system user and its folders:
   ```
   sudo useradd --system --home /var/lib/lanzenbrecher --create-home --shell /usr/sbin/nologin lanzenbrecher
   sudo install -d -o root -g root -m 755 /opt/lanzenbrecher
   ```
2. The program, built self-contained for Linux, copied to `/opt/lanzenbrecher` (with its `wwwroot`):
   ```
   dotnet publish Server/Server.csproj -c Release -r linux-x64 --self-contained -o publish
   sudo cp -r publish/. /opt/lanzenbrecher/
   ```
3. The configuration: `server.example.json` as `/var/lib/lanzenbrecher/server.json` (owned by `lanzenbrecher`, mode 600, since it holds the Discord secrets), with the public host name in `WebHosts` and `PublicUrl`. `ServeMatch` is off there: the server's own match (`/match`, `/web`) stays off the internet, only the rooms are public. An admin token: start the server once in a terminal as its user (`sudo -u lanzenbrecher /opt/lanzenbrecher/Server --config /var/lib/lanzenbrecher/server.json`), type `token admin`, keep the token it prints, then `quit`. The admins' page asks for it.
4. The tunnel: in Cloudflare's Zero Trust dashboard a tunnel with a public host name (e.g. `play.example.org`) to `http://127.0.0.1:17080`, and cloudflared installed as a service with the tunnel's token (`sudo cloudflared service install TOKEN`). `BehindLocalProxy` in the configuration makes the server take the visitors' addresses from cloudflared's headers, which it trusts only from this machine: the lockouts after wrong codes or tokens, and the rule that admins log in from elsewhere only with `AllowRemoteAdmins`, then see the visitor instead of cloudflared. With `AllowRemoteAdmins` the admin token works from anywhere, so put Cloudflare Access (Zero Trust, an application for `/admin` and `/api/admin/*` that lets in only your own e-mail) in front of those paths as well.
5. The service:
   ```
   sudo cp lanzenbrecher-play.service /etc/systemd/system/
   sudo systemctl daemon-reload
   sudo systemctl enable --now lanzenbrecher-play
   journalctl -u lanzenbrecher-play -f
   ```

## The value net
The bots search with the value net next to the program. `LANZENBRECHER_INFERENCE` in the unit picks where it runs: `cpu` (the default there) needs nothing and leaves the GPU to other work. `cuda` needs cuDNN 9 for CUDA 13: copy its `lib` folder (from NVIDIA's `nvidia-cudnn-cu13` package) to `/opt/lanzenbrecher/cudnn/lib` and turn on the `LD_LIBRARY_PATH` line of the unit. The bots of the rooms are the fair ones (MCTS Easy, Medium and Hard), which see what a player sees.

## The rooms' games on disk
The server writes every room's game to `MatchLog` in `Rooms`, a folder beside the configuration (`matches` by default, `null` for none): the seats and the result, the save file with every move, and in a file of its own who played it (the names and the room's code). That last file is deleted `PlayerDataDays` (30 by default) after the game's end, the rest stays until you delete it. The admins' page lists the games. A public server's privacy notice has to say so.

## Further options
- `Rooms.BotLevels` holds the bot levels the hosts may pick (`PIMCEasy`, `PIMCMedium`, `PIMCHard`) and `Rooms.Paused` stops new rooms and games. The admins' page sets both.
- `WebDebug` turns on the page's switches for tests (`?selftest` and others) for a test server. Leave it off on a public one, where a link could then play a visitor's seat at random.

## The Discord activity
In the Discord Developer Portal: an app owned by a developer team, `https://127.0.0.1` as its OAuth2 redirect, Activities turned on, the URL mapping `/` to the public host name (without `https://`), the platforms ticked under Activities, and a bot for the app (its token checks that a user is in an activity instance). Then `Rooms.Discord` in the configuration with the app's ID, its secret and the bot's token, and a restart. Until Discord's docs say otherwise, only members of the developer team can launch an activity that isn't distributed, so friends join the team for now.

## Updates
The page's scripts are served under a path named after their content (`/v/BUILD/...`), so a browser (or Discord's proxy, which drops the page's own cache headers) never mixes two versions. Stop the server before copying a new build over it, start it after: `sudo systemctl stop lanzenbrecher-play`, then `sudo cp -r publish/. /opt/lanzenbrecher/`, then `sudo systemctl start lanzenbrecher-play`. Linux refuses to overwrite the running program ("Text file busy"), and the libraries replaced under a running server break it until it restarts. Games running at that moment end.

The build is self-contained: it carries its own .NET runtime, which the system's updates never touch. So publish a new release after each of Microsoft's monthly patch days (the second Tuesday), built with the newest .NET 10 SDK, whose runtime the release then carries. The admins' page shows the .NET version the running server has.

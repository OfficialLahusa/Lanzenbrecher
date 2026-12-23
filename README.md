<p align="center"><img src="Website/img/og.jpg" alt="Lanzenbrecher: settle, trade and build against bots and friends" width="840"></p>

# Lanzenbrecher

Lanzenbrecher (= lance-breaker) is a simulator and AI agent sandbox for the rules of the board game CATAN, featuring ML-based and handcrafted agents, a parallelized dataset generator, and save file serialization.

The quickest way to try it is in the browser at [play.lanzenbrecher.de](https://play.lanzenbrecher.de), with friends and bots and nothing to install. There is also a standalone desktop [client](#client), which adds analysis and board editing, and a standalone [server](#server), which hosts matches for the client and the games in the browser. Read more at [lanzenbrecher.de](https://lanzenbrecher.de).

![Playing against three bots late in a game, with a winning settlement in hand.](screenshot-client.png)

*The desktop client: a human player (Orange) is one settlement away from beating three MCTS bots.*

![Watching a bot choose where to build a road in Spectate mode: win chances, its search as a heat map on the board and its candidate moves.](screenshot-spectate.png)

*Watching four bots in the desktop client's Spectate mode: Blue decides where to build a road. The heat map shows how its search divides its time between the spots, and the panels show its candidate moves and everyone's win chances.*

## Structure
The codebase is divided into several projects:
- **Agents:** Implementation of various game playing agents/bots and their underlying models.
- **Bridges:** Adapters to Catanatron, JSettlers and StacSettlers under the GPL, which let bots of different engines meet in one game over the Open Seat Protocol. They are kept separate from the rest of the code (see License).
- **Arena:** Duel CLI for comparing agents: mirror duels of two MCTS agents (every map played twice with the sides swapped) with an Elo estimate and an SPRT that stops once one side is clearly stronger, and table duels of one agent against three others. It also tunes the options of an agent's search (SPSA). Outside agents take seats over the Open Seat Protocol.
- **Client:** Simulator GUI frontend enabling manual and automatic playouts, detailed game analysis, board editing, simulator configuration and state saving/loading.
- **Common:** Simulator library containing game data structures, transactional action system (undo/redo), move legality validation, YAML serialization, and map generation.
- **DatasetCollector:** High-performance dataset generator CLI for large-scale simulation datasets.
- **DatasetProcessing:** Formatting tool for the conversion of simulator save files into feature vectors and grouped train/val/test splitting.
- **OpenSeat:** Lanzenbrecher's side of the Open Seat Protocol: its own Open Seat Agent (open hand or fair), the replay harness that checks another referee's games against Lanzenbrecher's rules, and the relay that shows them in the client, as save files or live.
- **SelfPlayCollector:** Self-play data generator CLI: many games played at once by MCTS on one value net, recording positions with the search's values and visits, and every game as a save file.
- **Server:** Dedicated simulation server: hosts a match over WebSockets with token-based roles and an admin console, and the public rooms of the browser, the Discord activity and the client's online games.
- **Simulation:** The game as an authoritative match (history, undo, edits, agents playing their seats) with an event stream that clients follow, the WebSocket protocol, the server and the in-process and remote clients.
- **Tests:** The C# tests, and in `Tests/Python` those of the dataset, training and picture tools.
- **tools:** The scripts that draw the project's icons and pictures and build the website.
- **Web:** The web client: the game in the browser (canvas and plain JavaScript modules, no build step), the rooms' lobby and the Discord activity. `npm test` runs the tests of its logic, and Discord's SDK is vendored into `Web/vendor` with `npm ci --ignore-scripts` and `npm run vendor`.
- **Website:** The landing page of lanzenbrecher.de, static and without scripts, deployed from main as the static assets of a Cloudflare Worker (`wrangler.jsonc`).

## Client
The client starts with a menu: play on this computer, play online in the public rooms (open a game and send its code, or enter a friend's), host a game or join one. The browser version is for playing and watching games. The desktop client has three modes, switched at the top left (or with F1-F3):
- **Play:** Each seat is a human or an agent, and humans see only their own hand. The legal spots light up on the board, and you trade with the bank or the other players.
- **Spectate:** Agents play every seat, and you can pause and step back and forth through the moves. The eval bar shows each player's win chances, and the heat map shows which moves the agent on turn favors.
- **Edit:** Place and remove pieces, move the robber and hand out cards for any player. Every edit can be undone and redone.

Games run in a match that the client hosts in its own process. Menu > Host or join a game opens it to others or joins a match on a server as player, admin, agent bridge or spectator. Hosting gives each human seat a token and starts on this computer only, without anonymous watchers, optionally with TLS. The chip in the top bar shows where the match runs. Leaving a server keeps playing the game locally. Admins of a hosted match (the hosting client, or an admin connected to a server) get an admin panel: who plays each seat and the agents' playback, the connections with kick, tokens (created and shown once, listed and revoked) and the server's options.

Keys: In Play mode Space rolls or ends the turn, 1-3 pick road, settlement and city, 4 buys a development card, T trades and Esc cancels. In Spectate mode Space starts and pauses, Left and Right step through the moves. Ctrl+Z and Ctrl+Y undo and redo outside Play mode, and F12 saves a screenshot.

The developer tools (menu) hold map generation, rendering switches, agent budgets and playouts. Command line: `--scene NAME [--seed N]` starts in a preset situation (setup, main, road, city, roll, discard, robber, victim, trade, offer, tradeanswer, tradepick, devcards, plenty, monopoly, newgame, save, developer, curtain, hotseatbot, spectate, edit, end, hand, rolls, banktrade, endgame, midgame), `--size WIDTHxHEIGHT` sets the window size, `--screenshot FILE --after SECONDS` saves a screenshot and quits, `--selftest GAMES` plays games through the UI's move and edit paths and checks undo and redo, and `--host PORT` (or `localhost:PORT`) or `--join ADDRESS --name N --role player|spectator|admin|agent --seat S --token T --fingerprint F` host or join a game (the token can also come from the `LANZENBRECHER_TOKEN` environment variable), `--online SERVER [--code CODE] [--name N]` opens a game in a server's public rooms or joins the one with that code, `--menu [PAGE]` starts on a page of the menu (local, online, host, join, settings), and `--network` and `--admin [TAB]` open the network window and the admin panel.

## Server
`Server [--config server.json] [--port N] [--tls]` hosts one match at `ws://HOST:PORT/match` (default port 17017). The first start writes `server.json` with an admin token that is printed once. Tokens have 256 random bits and are only stored as SHA-256 hashes. The console on standard input shows the status and the connections and manages tokens (`token player 2 Ann`, `token admin`, `token spectator`, `token agent 3`, `tokens`, `revoke ID`), sets seats (`seat 1 hard`), starts games (`newgame medium medium medium human`), pauses the agents, closes connections (`kick ID`) and switches anonymous watching (`spectators on|off`). The command `help` lists everything. Clients join with the token of their role. The protocol is JSON over WebSockets with game states and moves as the save files' YAML, and client and server refuse each other with a message if their protocol versions differ. `--tls` serves `wss://` with a self-signed certificate next to the configuration and prints its SHA-256 fingerprint, which clients enter to trust it. Admins log in from the server's own computer only unless `AllowRemoteAdmins` is set in the configuration (best with TLS). Addresses with repeated wrong tokens are locked out for a while, browser pages can't open the match's own connection, and messages and connections are limited. Anonymous watching is off by default, since spectators receive every hand. Players and agent bridges only get their seat's view (stolen cards and drawn development cards of others stay hidden).

With `Rooms` in its configuration the server also hosts public games in the browser: a visitor opens a game at `/`, sends its link (`/K7QX4`) to friends, and bots play the empty seats. The same rooms work as a Discord activity and in the client (Play online). `/admin` lists every room for the server's admins. [Server/deploy](Server/deploy/README.md) describes running it behind a Cloudflare Tunnel.

## Open Seat Protocol
The Open Seat Protocol (OSP) lets a bot of any CATAN engine play a seat under the referee of any other: one JSON object per line over the bot's standard input and output, with the board in SGN coordinates and the rules as options of each game. Lanzenbrecher's agents play under Catanatron's referee, as a robot inside JSettlers' server and in StacSettlers' simulation. Catanatron's bots play in Lanzenbrecher's matches and duels, and against JSettlers' robots on their server, there without trades between players and with every hand open to Catanatron's bots. JSettlers' and StacSettlers' own bots have no adapter for other referees. The messages are in [Bridges/PROTOCOL.md](Bridges/PROTOCOL.md), the ruleset options in [Bridges/RULESET.md](Bridges/RULESET.md), the adapters in [Bridges](Bridges/README.md).

## Neural Network
The ML-based agents and the client's analysis share one neural network, an ONNX file hosted at [Lahusa/lanzenbrecher-state-value-net](https://huggingface.co/Lahusa/lanzenbrecher-state-value-net). It gives three outputs for a state:
- **Win chances:** one logit per player, whose softmax is each player's probability of winning. The search scores its leaves with them, and the client's eval bar shows them.
- **Placements:** per player, the logits of finishing first to fourth. The search can add the expected placement to its value with a weight (`PlacementWeight`).
- **Policy:** one query per move type. A move's logit is the query of its type times the embeddings of its tokens (its type and the places, player and resources it names), and the softmax over the legal moves gives the search its priors (PUCT) and the client's heat map the net's view when no search runs.

The model card describes the inputs, the outputs and each published net. The build downloads the net into `Agents/Artifacts/` when it is missing and verifies its checksum (disable with `-p:DownloadStateValueNet=false`). The deployed model is set by `StateValueNetModel` in `Agents/Agents.csproj`. Next to it, `StateValueNetSearch` names the search settings the bots play with: `default` or a settings file in `Agents/Search/` tuned for that net, which names the net's SHA-256 (the build checks it). The Arena and the Open Seat Agent take the same choice in every call (`search:` and `--search`).

## Credits
Developed by Lasse Huber-Saffer. Since 2026, development has been supported by AI coding assistants. The design, decisions and review are my own.

Based upon "CATAN", a creation and design of Klaus Teuber and property of CATAN GmbH.

Built with [.NET](https://dotnet.microsoft.com/), [SFML.Net](https://www.sfml-dev.org/), [Dear ImGui](https://github.com/ocornut/imgui) ([ImGui.NET](https://github.com/ImGuiNET/ImGui.NET) with [ImGuiSFML](https://www.nuget.org/packages/Saffron.Util.ImGuiSFML/1.3.0/)), [ONNX Runtime](https://onnxruntime.ai/) and [YamlDotNet](https://github.com/YamlDotNet/YamlDotNet). The nets are trained with [PyTorch](https://pytorch.org/) and [Lightning](https://lightning.ai/).

Icons are provided by [Game-Icons.net](https://game-icons.net/) as [CC BY 3.0](https://creativecommons.org/licenses/by/3.0/): 
- "backup", "cash", "folded-paper", "galleon", "hourglass", "pine-tree", "stone-crafting", "uncertainty", "wheat" by Lorc
- "bank", "brick-pile", "cactus", "castle", "check-mark", "confirmed", "dice-six-faces-one", "dice-six-faces-two", "dice-six-faces-three", "dice-six-faces-four", "dice-six-faces-five", "dice-six-faces-six", "house", "next-button", "polar-star", "robber", "rolled-cloth", "scroll-quill", "sheep", "sickle", "stone-path", "stone-pile", "thumb-down", "thumb-up", "village", "wood-pile" by Delapouite
- "cancel" by sbed
- "mounted-knight" by Skoll, also in the project's icon (modified: recolored, scaled and framed on a hex tile)

## License
All rights reserved (see [LICENSE](LICENSE)), except the adapters to other CATAN engines in [Bridges](Bridges/), which are licensed under the GNU General Public License v3.0 or later because they build on GPL-licensed engines. They talk to Lanzenbrecher only across a process boundary.

## Disclaimer
CATAN is a trademark of CATAN GmbH. This project is an independent, non-commercial simulator of the game's rules for research on game-playing agents. It is not affiliated with, endorsed or sponsored by CATAN GmbH or CATAN Studio. It contains no official CATAN artwork, logos or rule texts: the graphics are the project's own or the icons credited above.

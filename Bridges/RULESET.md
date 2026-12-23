# Ruleset options (OSP)

The rules of an Open Seat Protocol game (see `PROTOCOL.md`) are a set of options. A preset names a common set, and
`before` carries the preset plus every option whose value differs from it:

```
"ruleset": {"preset": "standard", "player_trading": "none", "victory_points": 12}
```

- Every option has a default that matches the rulebook. A new option gets one too, so agents written before it keep
  playing the `standard` preset.
- An agent names the presets it can play in its handshake (`rulesets`). A referee sends an agent only games of a
  preset it named, and the agent turns a game down at `before` if it can't play one of its options.
- Values are JSON strings, numbers or booleans as listed; an option the agent doesn't know is one it doesn't play.

## Presets

- **`standard`**: the rulebook of the base game for 3 or 4 players. Every option at its default.
- **`catanatron`**: the rules of Catanatron's engine (commit `ecf9311`), as its referee plays them.
- JSettlers 2.6.10 and StacSettlers (a fork of JSettlers 1.1.13) have no preset: their games are `standard` with the
  options in the last two columns below.

| Option | `standard` | `catanatron` | JSettlers 2.6.10 | StacSettlers |
|---|---|---|---|---|
| `victory_points` | 10 | 10 | 10 | 10 |
| `discard_limit` | 7 | 7 | 7 | 7 |
| `player_trading` | `rulebook` | `none` | `first_accept`, `none` with game option NT | `first_accept` with Trades=true (its agents trade among themselves in chat; our seat declines every offer, or with -Dosp.trade_in_chat trades with them in chat), `none` with Trades=false |
| `counteroffers` | `true` | `false` | `true` | `true` with -Dosp.trade_in_chat, else no trades for our seat |
| `bank_shortage` | `rulebook` | `nobody` | `unlimited` | `unlimited` |
| `win_timing` | `own_turn` | `any_time` | `own_turn`, by Largest Army only after the robber moved | `own_turn`, by Largest Army only after the robber moved |
| `robber_victims` | `adjacent` | `with_cards` | `with_cards` | `with_cards` |
| `bank_rates` | `all` | `best_only` | `best_only` | `all` |
| `road_building` | `optional` | `forced` | `forced` | `forced` |
| `turn_limit` | none | 1000 | none | none (its config's NoTurns unset) |
| `offer_limit` | none | none (no trading) | none | 10 with -Dosp.trade_in_chat, else no trades for our seat (its Stac agents keep their own limit) |

The JSettlers column comes from replaying 100 random JSettlers games through Lanzenbrecher's rules (`Recorder` and
`OpenSeat replay`). Its `unlimited` bank and its Largest Army timing are what its engine does, not values an agent
can ask for; its robot names the bank in the ruleset, so an agent that can't play it turns the game down.

The StacSettlers column comes from reading its engine (JSettlers 1.1.13's `SOCGame` in StacSettlers @8185c5e) and from
its recorder's random games, whose every move passes the checks StacSettlers' server makes (`Recorder`,
`test_stacsettlers_game`): it pays every production and Year of Plenty without a bank; it robs only players holding a
resource card; it trades 4:1 with the bank always and 3:1 or 2:1 at the player's harbors (`canMakeBankTrade` takes
each, so not only the best rate, unlike JSettlers 2); a Road Building card gives two roads only with two roads left and
two places for them and its roads can't be given up; a player wins only on their own turn (`checkForWinner` looks at
the player on turn), and a knight that brings Largest Army and the points ends the game once the robber has moved.
Replaying Stac agents' games through Lanzenbrecher's rules (`record.py`, games without trades between players, and
`OpenSeat replay`) shows the same two differences and no other: 20 games, 6311 moves, 4 games diverged, 3 by the
Largest Army's timing and 1 by the bank, whose missing limit also lets Year of Plenty and bank trades take a resource
of which the hands hold all 19. Later moves of a diverged game aren't compared, so a rarer difference may still hide
there. Its server also takes a second
setup road anywhere its player could build one, not only next to the settlement just placed; our robot keeps to the
rulebook there, the Stac agents did too in the replayed games.

## Options

- **`victory_points`** (number, default 10): the points a player needs to win.
- **`discard_limit`** (number, default 7): when a 7 is rolled, every player with more resource cards than this
  discards half of them, rounded down. The discards come one seat after another from the lowest, each as one decision
  (a card set).
- **`player_trading`**: trades between players.
  - `rulebook` (default): the player on turn trades with the others after the roll. An offer gives at least one card
    and asks for at least one, never the same resource on both sides; it goes to some or all other players, who
    accept, decline or counter in seat order, and the offerer then trades with one who accepted, or withdraws.
  - `first_accept`: as JSettlers plays them. The player on turn offers as under `rulebook`, but the addressed players
    answer in any order, the first accept trades at once and closes the offer, a counteroffer stands until the offerer
    takes it or the offer closes, and the offerer may take one or withdraw while others are still asked (see
    PROTOCOL.md, trades between players).
  - `none`: only trades with the bank and the harbors.
- **`counteroffers`** (boolean, default `true`): whether a player may answer an offer with one of their own terms
  (not with `player_trading` `none`).
- **`bank_shortage`**: a production the bank can't pay in full.
  - `rulebook` (default): nobody gets the short resource, unless a single player is owed it; that player gets what is
    left.
  - `nobody`: nobody gets the short resource.
  - `unlimited`: there is no resource bank; every production is paid. The state's `bank` counts each resource as 19
    less what the hands hold and stops at 0, also when the hands hold more.
- **`win_timing`**: when the points win.
  - `own_turn` (default): a player wins during their own turn, as soon as they hold the points.
  - `any_time`: a player wins as soon as they hold the points, also on another player's turn.
- **`robber_victims`**: whom the robber may steal from.
  - `adjacent` (default): any player with a building at the robber's hex, even one without cards (nothing is stolen).
  - `with_cards`: only such players who hold a resource card; without one, the robber moves without a victim.
- **`bank_rates`**: which trade rates a player may use with the bank.
  - `all` (default): every rate the player has, 4:1 also next to a harbor.
  - `best_only`: only the best rate the player has for each resource.
- **`road_building`**: the Road Building card.
  - `optional` (default): the two roads can be placed or given up.
  - `forced`: both roads are placed if there is room; the card can be played only with a road left and a place for
    it.
- **`turn_limit`** (number or none, default none): after this many player turns the game ends as a draw.
- **`offer_limit`** (number or none, default none): the trade offers a player may make per turn (not with
  `player_trading` `none`).

How long an agent may think is no rule of the game: it is the game's budget in `before` (see `PROTOCOL.md`).

## Who plays what

| | Presets | Options it sets or follows |
|---|---|---|
| Lanzenbrecher as referee (client, server, Arena) | `standard` | sets `player_trading` (`rulebook`, `none`), `victory_points`, `discard_limit` and `offer_limit` (10 unless set otherwise); the rest at the default |
| Lanzenbrecher's agent (`OpenSeat agent`) | `standard`, `catanatron` | follows `robber_victims`, `bank_rates` and `road_building` by narrowing its legal moves; takes the referee's bank, hands and Longest Road where its own rules would differ |
| Catanatron's referee (`drive.py`) | `catanatron` | |
| Catanatron's agent (`open_seat_agent.py`) | `standard`, `catanatron` | rebuilds its game from the referee's state at each decision; takes every option but `player_trading` `first_accept` |
| JSettlers' server with our robot | `standard` | sends `player_trading` `first_accept` with `offer_limit` null (`none` with game option NT), `bank_shortage` `unlimited`, `bank_rates` `best_only`, `robber_victims` `with_cards`, `road_building` `forced` |
| StacSettlers' simulation with our robot | `standard` | sends `player_trading` `first_accept` (Trades=true, its agents' trades as offers and accepts; with -Dosp.trade_in_chat also `offer_limit` 10) or `none`, `bank_shortage` `unlimited`, `robber_victims` `with_cards`, `road_building` `forced` |

## Conditions of the games against other engines

The win rates of Lanzenbrecher's nets against other engines (on the state value net's model card) come from 400 games per
engine, one of Lanzenbrecher's agents against three of the other engine's bots.

Lanzenbrecher's agent plays one seat with 5,000 new iterations per decision and no time limit, in batches of 256, with the
net in FP32 and default search settings (c 1.414, pt 1, f 0.1). It only uses what its seat may know. The other engine is
the referee, so its rules apply.

| | Lanzenbrecher | Catanatron AlphaBeta | JSettlers | StacSettlers |
|---|---|---|---|---|
| Version | this repository | `ecf9311`, depth 2 | 2.6.10, smart robots | `8185c5e` |
| Its bots see | set per match | every hand | their own hand | their own hand |
| Trades between players | optional, answers in seat order, at most 10 offers per turn | none | yes, the first accept trades, at most 10 offers per turn from our seat | yes, in chat, at most 10 offers per turn from our seat |
| Bank runs short | nobody gets the resource, but a single player owed it gets the rest | nobody gets the resource | can't happen, unlimited | can't happen, unlimited |
| Win by Largest Army | at once | at once | after the robber has moved | after the robber has moved |
| Win on another player's turn | no | possible | no | no |
| Longest Road up to another player's settlement | the last piece counts | doesn't count | counts | counts |
| Robber can target | any player with a building there | only players with cards | only players with cards | only players with cards |
| Bank trades | every rate | best rate only | best rate only | every rate |
| Road Building card | roads can be given up | both must be built if possible | both must be built if possible | both must be built |
| Game limit | 300 rounds in the Arena | 1,000 turns | none | none |
| Games of aru1cjq2 in seats 1 to 4 | not applicable | 100 each | 111, 120, 81, 88 | 96, 97, 89, 118 |
| Incidents with aru1cjq2 | not applicable | none | 28 trade answers came too late | 1 move stalled |

Computing time is not equal in these games. Against JSettlers, Lanzenbrecher's agent used about 61 s of CPU time per game
plus the GPU, and each robot about 0.3 s.

The next table shows games with aru1cjq2 on one CPU core. Against Catanatron the time is about equal, which favors
Lanzenbrecher, because Catanatron is written in Python and Lanzenbrecher in C#. Against JSettlers without trades only the
search takes about as long as a robot. Once the robots trade, the agent needs clearly more time than they do.

| Opponents | Lanzenbrecher's agent | Games | Win rate (95% interval) | Time per game, agent / each bot |
|---|---|---|---|---|
| 3 Catanatron AlphaBeta (depth 2) | hidden hands, 160 iterations | 400 | 73.2% (68.7 to 77.4) | 2.8 s / 2.5 s |
| 3 Catanatron AlphaBeta (depth 2) | open hands, 160 iterations | 400 | 79.5% (75.3 to 83.2) | 2.7 s / 2.5 s |
| 3 JSettlers smart robots, no trades | 2 iterations | 400 | 72.0% (67.4 to 76.2) | search 0.20 s, whole program 0.53 s / 0.16 s |
| 3 JSettlers smart robots, the robots trade | 2 iterations, declines every offer | 400 | 63.8% (58.9 to 68.3) | whole program 1.3 s / 0.33 s |
| 3 JSettlers smart robots, everyone trades | 1 iteration | 200 | 76.5% (70.2 to 81.8) | whole program 5.9 s / 0.32 s |

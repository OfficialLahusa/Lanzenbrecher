// The rooms' rules as the page needs them, apart from the page itself: codes as typed or taken from a link, the guest's
// secret, and what the lobby offers the member whose page it is (which seats they can take, what the host can do). Mirrors
// RoomCodes and Room on the server. No DOM, so node --test checks it (Web/test).

export const CodeAlphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";
export const CodeLength = 5;
export const SeatCount = 4;
export const MaxNameLength = 24;

// The rooms' art: the landing page's own board and emblem, which the server hands out under /img (Simulation.csproj). In
// the Discord activity every request goes through Discord's proxy
export function roomArt(discord) {
  const prefix = discord ? "/.proxy" : "";
  return { board: `${prefix}/img/board.webp`, emblem: `${prefix}/img/emblem.png` };
}

// The code in a text as typed (either case, spaces around it), or null if it isn't one
export function normalizeCode(text) {
  const code = String(text ?? "").trim().toUpperCase();
  return code.length === CodeLength && [...code].every((c) => CodeAlphabet.includes(c)) ? code : null;
}

// A game's link in Discord: it launches the activity wherever it is clicked and hands it the code (custom_id), so the
// activity's users join that game. Null without the app's ID or a code
export function discordLink(clientId, code) {
  const game = normalizeCode(code);
  return /^\d{1,30}$/.test(String(clientId ?? "")) && game ? `https://discord.com/activities/${clientId}?custom_id=${game}` : null;
}

// A step of Discord's sign-in that has to end in time: Discord's frame may never answer (it answers the SDK's handshake
// once per frame, so a reloaded page waits for good). Its value or its own error, or after ms an error naming the step
export function within(promise, ms, step) {
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error(`Discord didn't answer (${step}). Close the activity and start it again.`)), ms);
    Promise.resolve(promise).then(
      (value) => { clearTimeout(timer); resolve(value); },
      (error) => { clearTimeout(timer); reject(error); });
  });
}

// What each seat panel shows about its player during a game: for one who left, the whole seconds until a bot takes the
// seat (the turn's grace while the game waits on that seat, as the server's DesiredSeats), 0 once the bot plays. room: the
// room's view received at receivedAt (ms, the page's clock), acting: the seat the game waits on (-1 for none)
export function seatPresence(room, receivedAt, waiting, now, decision = null) {
  return room.seats.map((s, seat) => {
    if (!s) return null;
    if (!s.connected && s.goneFor != null) {
      // A bot that took the seat keeps it until they return, whoever the game waits on now
      if (s.botPlays) return { name: s.name, botIn: 0 };
      const gone = s.goneFor + (now - receivedAt) / 1000;
      const grace = waiting.includes(seat) ? room.graces.turn : room.graces.game;
      return { name: s.name, botIn: Math.max(0, Math.ceil(grace - gone)) };
    }
    // A player who is there and whom the game waits on: the decision time left (from the position's start), then the bot
    if (decision?.seconds > 0 && s.connected && waiting.includes(seat))
      return { name: s.name, decideIn: Math.max(0, Math.ceil(decision.seconds - (now - decision.since) / 1000)) };
    return null;
  });
}

// What the seat panels show of it, to tell whether a frame would show anything else: another second, someone else
export const presenceKey = (presence) => presence?.map((p) => (p ? `${p.name}/${p.decideIn ?? ""}/${p.botIn ?? ""}` : "")).join("|") ?? "";

// The notice of a room about to close for want of anything happening, counting down from its view, or null
export function staleNotice(room, receivedAt, now) {
  if (room.closesIn == null) return null;
  const left = Math.max(0, Math.ceil(room.closesIn - (now - receivedAt) / 1000));
  return `Nothing has happened here for a while. This game closes in ${clock(left)} unless someone keeps it open.`;
}

// The decision times a host may set, with their labels (Room.DecisionTimes)
export const decisionLabels = [[0, "No limit"], [15, "15 s"], [30, "30 s"], [60, "1 min"], [120, "2 min"]];

// A room's code and link while the code is hidden (the setting the network chip's click toggles): its characters as stars
export const maskedCode = (code, hidden) => (hidden ? "*".repeat(code.length) : code);
export const maskedLink = (link, code, hidden) => (hidden && link.endsWith(code) ? link.slice(0, link.length - code.length) + maskedCode(code, true) : link);

// Whether a room's code shows as stars: by the setting, never in a public game, whose code the start pages list anyway
// (RoomCodes.Hidden)
export const codeHidden = (setting, isPublic) => setting && isPublic !== true;

// The lobby's title and link with the code shown or hidden, and its button's label (none in a public game, which has
// nothing to hide)
export function lobbyCode(room, link, setting) {
  const hidden = codeHidden(setting, room.public);
  return { title: `Game #${maskedCode(room.code, hidden)}`, link: maskedLink(link, room.code, hidden), toggle: room.public === true ? null : setting ? "Show code" : "Hide code" };
}

// What the start page says when the server refused a new game because the guest hosts one already (its code, hidden as the
// setting says): the page then offers to close that game for a new one, or to go back to it
export const hostingNotice = (code, hidden) => `You already host game #${maskedCode(code, hidden)}. Closing it ends it for everyone in it.`;

// A public game on the start page: how many sit, its bots and the players' decision time (the server sends no names)
export function openGameText(game) {
  const time = decisionLabels.find(([seconds]) => seconds === (game.decisionTime ?? 0))?.[1] ?? "No limit";
  const seated = game.seated > 0 ? `${game.seated} of 4 seats taken.` : "Nobody sits yet.";
  return `${seated} Bots: ${levelLabel(game.bots)}. Decision time for players: ${time}.`;
}

// The network chip's text with a room's code hidden: "Game #K3TSD" as "Game #*****"
export const chipText = (network, hidden) => (hidden ? network.replace(/#(\S+)/, (_, code) => `#${"*".repeat(code.length)}`) : network);

const clock = (seconds) => `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, "0")}`;

// The seat panel's line for it (the name is the panel's title already), and the phone's short one
export function presenceText(presence) {
  if (presence.decideIn !== undefined) return presence.decideIn > 0 ? `Time to decide ${clock(presence.decideIn)}` : "Out of time, a bot finishes the turn";
  return presence.botIn <= 0 ? "Bot plays until they return" : `Left, bot takes over in ${clock(presence.botIn)}`;
}

export function presenceShort(presence) {
  if (presence.decideIn !== undefined) return presence.decideIn > 0 ? `${clock(presence.decideIn)} left` : "Out of time";
  return presence.botIn <= 0 ? "Bot plays" : `Left ${clock(presence.botIn)}`;
}

// The text Discord's share dialog sends with a game's link: a seat to take while the lobby has room, otherwise a game to
// watch
export function inviteText(room) {
  if (room.phase !== "lobby") return `Watch my Lanzenbrecher game live (${room.code}).`;
  const free = room.seats.filter((s) => s == null).length;
  if (free === 0) return `Come watch my Lanzenbrecher game (${room.code}), the table is full.`;
  return `Take a seat at my Lanzenbrecher table! ${free} seat${free === 1 ? "" : "s"} free, bots play the rest. (game ${room.code})`;
}

// The game an activity was launched for (the custom_id of its link), or null: links made in Discord's developer portal
// carry other ids, and most launches none
export const linkedCode = (customId) => normalizeCode(customId);

// A new secret that brings a guest back to their seat: 24 random bytes as URL-safe base64, 32 characters
export function newSecret(randomBytes) {
  let binary = "";
  for (const byte of randomBytes(24)) binary += String.fromCharCode(byte);
  return btoa(binary).replaceAll("+", "-").replaceAll("/", "_").replace(/=+$/, "");
}

// A name as the server keeps it: no control or formatting characters, at most 24 characters
export function cleanName(text) {
  const clean = [...String(text ?? "")].filter((c) => !/[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]/u.test(c)).join("").trim();
  return [...clean].slice(0, MaxNameLength).join("").trim();
}

export const levelLabel = (level) => (level ? level[0].toUpperCase() + level.slice(1) : "");

// What the lobby shows its member: the seats with who sits there and what the member can do about each, the watchers, the
// host's controls and a line on what happens next
export function lobbyModel(room) {
  const you = room.you;
  // An admin watching unseen: the lobby to look at, nothing to do in it
  const unseen = room.unseen === true;
  const isHost = !unseen && room.host === you;
  const lobby = room.phase === "lobby";
  const everyone = [...room.seats.filter(Boolean), ...room.watchers];
  const hostName = everyone.find((m) => m.member === room.host)?.name ?? null;
  const mySeat = room.seats.findIndex((s) => s?.member === you);
  const seated = room.seats.filter(Boolean).length;
  const seats = room.seats.map((s, seat) => ({
    seat,
    member: s?.member ?? null,
    name: s?.name ?? null,
    connected: s?.connected ?? false,
    discord: s?.discord ?? false,
    you: s != null && s.member === you,
    open: s == null,
    canTake: s == null && lobby && !unseen,
    canKick: isHost && s != null && s.member !== you,
  }));
  const watchers = room.watchers.map((w) => ({ ...w, you: w.member === you, canKick: isHost && w.member !== you }));
  // The server's admins can pause new games (to spare the machine): the lobby stays, its start waits
  const paused = room.paused === true;
  let status;
  if (unseen) status = "You watch unseen. Nobody here sees you.";
  else if (!lobby) status = "The game is running.";
  else if (paused) status = "Maintenance mode: no new games for now. Please wait or check back later.";
  else if (isHost) status = seated > 0 ? "Start when everyone is in. Empty seats get bots." : "Take a seat to start a game.";
  else status = `Waiting for ${hostName ?? "the host"} to start.`;
  return {
    unseen,
    isHost,
    hostName,
    mySeat: mySeat >= 0 ? mySeat : null,
    seats,
    watchers,
    canWatch: mySeat >= 0 && lobby,
    canStart: isHost && lobby && seated > 0 && !paused,
    status,
  };
}

// The end screen's way on, as the client's (DrawRoomEndButtons): in a room the host takes everyone back to the lobby and
// the others wait for that; without a room a new game is the admin's, from the C# client or the server's console
export function endChoice(room) {
  if (!room) return { label: "Rematch (new map)", enabled: false, note: null };
  const host = room.host === room.you;
  return { label: "Back to the lobby", enabled: host, note: host ? null : "The host takes everyone back to the lobby." };
}

// The room's button under the board (the way back to the lobby) shows after a game once its end screen is closed
export const endBar = (ended, dismissed) => ended && dismissed;

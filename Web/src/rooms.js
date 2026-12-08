// The public rooms on the page: the start page (a new game, or a game's code), a room's link (/K7QX4), the Discord activity,
// then the room's lobby and its game. The screens around the game are HTML in the client's colors and fonts (the client
// has no lobby to match). The game is the canvas, shown while one runs. Every name comes from a visitor, so names are only
// ever set as text, never as HTML.

import { createGame, showMessage } from "./main.js";
import { normalizeCode, newSecret, cleanName, lobbyModel, levelLabel, MaxNameLength, CodeLength, discordLink, linkedCode, inviteText, endBar, roomArt, decisionLabels, staleNotice,
  openGameText, lobbyCode, hostingNotice } from "./roomlogic.js";
import { loadSettings, saveSettings } from "./settings.js";
import { connectDiscord, signInWithDiscord, shareGame } from "./discord.js";
import { createChat, opensChat, rectToCss, Tabs } from "./chat.js";
import { UIState } from "./input.js";
import { createMapPicker } from "./mappicker.js";
import { randomSeed } from "./mapgen.js";
import { roomAddress } from "./debug.js";

const SeatNames = ["Blue", "Red", "Green", "Orange"];
const SeatFill = ["rgb(0, 0, 255)", "rgb(255, 0, 0)", "rgb(0, 255, 0)", "rgb(255, 165, 0)"];
const SeatOnFill = ["#fff", "#fff", "rgb(40, 30, 0)", "rgb(40, 30, 0)"];
const SeatText = ["rgb(111, 140, 255)", "rgb(255, 96, 96)", "rgb(62, 240, 62)", "rgb(254, 168, 1)"];
const NameKey = "lanzenbrecher.name", SecretKey = "lanzenbrecher.guest";

// The client's menu (GameScreen.Menu.cs): its panel, buttons, toggles and the mode switch's segments
const Style = `
canvas[hidden] { display: none !important; }
.rooms { position: fixed; inset: 0; overflow-y: auto; display: flex; align-items: flex-start; justify-content: center;
  padding: calc(40px + var(--discord-safe-area-inset-top, env(safe-area-inset-top, 0px))) 12px
           calc(40px + var(--discord-safe-area-inset-bottom, env(safe-area-inset-bottom, 0px)));
  color: rgb(201, 214, 245); font: 15px "OS Regular", system-ui, sans-serif;
  background: linear-gradient(rgba(8, 25, 76, 0.64), rgba(8, 25, 76, 0.76)), var(--board) center / cover no-repeat rgb(8, 25, 75); }
.rooms[hidden] { display: none; }
.rooms .panel { width: min(560px, 100%); background: rgba(15, 33, 86, 0.98); border: 2px solid rgb(68, 96, 159); border-radius: 16px;
  box-shadow: 0 0 28px rgba(68, 96, 159, 0.45); padding: 24px 28px 28px; }
.rooms h1 { font: 36px "OS ExtraBold", system-ui, sans-serif; color: #fff; text-align: center; margin: 6px 0 4px; }
.rooms h2 { font: 22px "OS Bold", system-ui, sans-serif; color: #fff; margin: 0 0 6px; letter-spacing: 0.5px; }
.rooms .lead { color: rgb(159, 176, 216); margin: 0 0 22px; }
.rooms .center { text-align: center; }
.rooms .brand { font: 15px "OS SemiBold", system-ui, sans-serif; color: rgb(111, 128, 168); margin-bottom: 10px; }
.rooms .brand img { width: 22px; height: 22px; vertical-align: -6px; margin-right: 7px; }
.rooms .emblem { display: block; width: 96px; height: 96px; margin: 0 auto 2px; filter: drop-shadow(0 4px 6px rgba(0, 0, 0, 0.5)); }
.rooms label { display: block; font: 15px "OS SemiBold", system-ui, sans-serif; color: rgb(201, 214, 245); margin: 14px 0 6px; }
.rooms input { width: 100%; box-sizing: border-box; background: rgb(26, 44, 99); border: 1px solid rgb(68, 96, 159); border-radius: 12px;
  color: #fff; font: 17px "OS SemiBold", system-ui, sans-serif; padding: 10px 14px; outline: none; }
.rooms input:focus { border-color: rgb(127, 162, 255); }
.rooms input.code { text-transform: uppercase; letter-spacing: 4px; font-family: "OS Bold", system-ui, sans-serif; }
.rooms button { background: rgb(26, 44, 99); border: 2px solid rgb(68, 96, 159); border-radius: 12px; color: #fff;
  font: 15px "OS Bold", system-ui, sans-serif; padding: 8px 16px; cursor: pointer; }
.rooms button:hover:not(:disabled) { filter: brightness(1.12); }
.rooms button:disabled { opacity: 0.42; cursor: default; }
.rooms button.primary { background: rgb(42, 91, 215); border-color: rgb(127, 162, 255); font-size: 17px; padding: 11px 22px; }
.rooms button.wide { width: 100%; margin-top: 18px; }
.rooms button.small { font-size: 13px; padding: 4px 10px; border-radius: 9px; }
.rooms button.danger { background: transparent; border-color: rgb(150, 70, 80); color: rgb(255, 170, 170); }
.rooms .row { display: flex; gap: 10px; align-items: center; }
.rooms .row > input { flex: 1; min-width: 0; }
.rooms .invite.two { flex-wrap: wrap; }
.rooms .invite.two > input { flex-basis: 100%; }
.rooms .invite.two > button { flex: 1 1 auto; white-space: nowrap; }
.rooms .or { display: flex; align-items: center; gap: 12px; color: rgb(111, 128, 168); margin: 24px 0 4px; }
.rooms .or::before, .rooms .or::after { content: ""; flex: 1; border-top: 1px solid rgb(44, 69, 136); }
.rooms .error { color: rgb(255, 150, 150); min-height: 20px; margin-top: 10px; }
.rooms .notice { background: rgba(255, 226, 122, 0.08); border: 1px solid rgb(176, 150, 70); border-radius: 12px; padding: 12px 16px;
  margin: 0 0 8px; }
.rooms .notice-title { font: 16px "OS Bold", system-ui, sans-serif; color: rgb(255, 226, 122); margin-bottom: 4px; }
.rooms .notice p { margin: 0; color: rgb(214, 222, 245); line-height: 1.45; }
.rooms .foot { margin-top: 22px; text-align: center; color: rgb(111, 128, 168); }
.rooms .legal { margin-top: 14px; text-align: center; color: rgb(111, 128, 168); font-size: 13px; }
.rooms a { color: rgb(127, 162, 255); }
.rooms .section { font: 13px "OS Bold", system-ui, sans-serif; color: rgb(111, 128, 168); text-transform: uppercase; letter-spacing: 0.8px;
  margin: 22px 0 8px; }
.rooms .seat { display: flex; align-items: center; gap: 12px; min-height: 44px; border-top: 1px solid rgb(44, 69, 136); padding: 4px 0; flex-wrap: wrap; }
.rooms .seat:first-of-type { border-top: none; }
.rooms .disc { width: 26px; height: 26px; border-radius: 50%; display: inline-flex; align-items: center; justify-content: center;
  font: 15px "OS Bold", system-ui, sans-serif; flex: none; }
.rooms .color { font: 15px "OS SemiBold", system-ui, sans-serif; width: 58px; flex: none; }
.rooms .who { flex: 1; min-width: 120px; display: flex; align-items: center; gap: 8px; overflow: hidden; }
.rooms .who .name { color: #fff; font: 15px "OS SemiBold", system-ui, sans-serif; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.rooms .muted { color: rgb(159, 176, 216); }
.rooms .faint { color: rgb(111, 128, 168); }
.rooms .tag { font: 12px "OS SemiBold", system-ui, sans-serif; border: 1px solid rgb(44, 69, 136); background: rgb(26, 44, 99); border-radius: 999px;
  padding: 1px 8px; color: rgb(201, 214, 245); flex: none; }
.rooms .dot { width: 9px; height: 9px; border-radius: 50%; flex: none; }
.rooms .segments { display: inline-flex; background: rgb(15, 33, 86); border: 1px solid rgb(44, 69, 136); border-radius: 19px; padding: 3px; gap: 2px; }
.rooms .segments button { border: none; border-radius: 15px; background: transparent; color: rgb(159, 176, 216); padding: 6px 18px; }
.rooms .segments button.active { background: rgb(255, 165, 0); color: rgb(58, 38, 0); }
.rooms .controls-stack { display: flex; flex-direction: column; gap: 10px; }
.rooms .control-column { display: flex; flex-direction: column; align-items: flex-start; gap: 6px; margin-top: 8px; }
.rooms .segments { flex-wrap: wrap; }
.rooms .controls { display: flex; gap: 14px; align-items: center; flex-wrap: wrap; justify-content: space-between; margin-top: 8px; }
.rooms .toggle { display: inline-flex; gap: 8px; align-items: center; cursor: pointer; color: rgb(201, 214, 245); margin: 0; font-family: "OS Regular", system-ui, sans-serif; }
.rooms .toggle input { width: 18px; height: 18px; accent-color: rgb(42, 91, 215); }
.rooms .title-row { display: flex; align-items: center; gap: 12px; }
.rooms .title-row h2 { margin: 0; }
.rooms .open-game { display: flex; align-items: center; gap: 12px; border-top: 1px solid rgb(44, 69, 136); padding: 8px 0; }
.rooms .open-game:first-of-type { border-top: none; }
.rooms .open-game .what { flex: 1; min-width: 0; }
.rooms .open-game .game-code { color: #fff; font: 16px "OS Bold", system-ui, sans-serif; letter-spacing: 1px; }
@media (max-width: 480px) {
  .rooms .panel { padding: 18px 16px 22px; }
  .rooms .emblem { width: 72px; height: 72px; }
  .rooms .color { display: none; }
  .rooms .seat { gap: 10px; }
}
.room-extra { position: fixed; left: 50%; transform: translateX(-50%); bottom: calc(18px + var(--discord-safe-area-inset-bottom, 0px)); display: flex; gap: 10px;
  align-items: center; font: 15px "OS SemiBold", system-ui, sans-serif; color: rgb(201, 214, 245); background: rgba(15, 33, 86, 0.96);
  border: 2px solid rgb(68, 96, 159); border-radius: 14px; padding: 8px 12px; }
.room-extra[hidden] { display: none; }
.room-extra button.quiet { background: rgb(26, 44, 99); border-color: rgb(68, 96, 159); }
.save-box { position: fixed; z-index: 30; left: 50%; top: 50%; transform: translate(-50%, -50%); width: min(560px, 92vw); box-sizing: border-box;
  background: rgba(15, 33, 86, 0.99); border: 2px solid rgb(68, 96, 159); border-radius: 16px; padding: 18px 20px; color: rgb(201, 214, 245);
  font: 15px "OS Regular", system-ui, sans-serif; display: flex; flex-direction: column; gap: 10px; }
.save-box .save-title { font: 18px "OS Bold", system-ui, sans-serif; color: #fff; }
.save-box p { margin: 0; color: rgb(159, 176, 216); }
.save-box textarea { height: 180px; background: rgb(11, 28, 79); color: rgb(201, 214, 245); border: 1px solid rgb(44, 69, 136); border-radius: 10px;
  font: 12px ui-monospace, monospace; padding: 8px; resize: none; }
.save-box .row { display: flex; gap: 10px; justify-content: flex-end; }
.save-box button { background: rgb(26, 44, 99); border: 2px solid rgb(68, 96, 159); border-radius: 12px; color: #fff; font: 15px "OS Bold", system-ui, sans-serif;
  padding: 7px 16px; cursor: pointer; }
.save-box button.primary { background: rgb(42, 91, 215); border-color: rgb(127, 162, 255); }
.room-extra button { background: rgb(42, 91, 215); border: 2px solid rgb(127, 162, 255); border-radius: 12px; color: #fff; font: 15px "OS Bold", system-ui, sans-serif;
  padding: 7px 16px; cursor: pointer; }
`;

// An element with its class and text, and its children
function el(tag, className, text, ...children) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined && text !== null) node.textContent = String(text);
  for (const child of children) if (child) node.append(child);
  return node;
}

// The emblem at a size, for the start page above the name and beside it on the other screens (drawn at 480, so sharp up
// to three times 160)
function emblem(ctx, size, className = null) {
  const img = el("img", className);
  img.src = ctx.art.emblem;
  img.width = size;
  img.height = size;
  img.alt = "";
  return img;
}

// The name above a screen with the emblem beside it
const brand = (ctx, className = "brand center") => el("div", className, null, emblem(ctx, 22), "Lanzenbrecher");

// A link to another site: a new tab in a browser, inside the activity Discord's own prompt (its frame opens no pages)
function outLink(ctx, text, url) {
  const link = el("a", null, text);
  link.href = url;
  link.target = "_blank";
  link.rel = "noopener";
  if (ctx.discord) link.addEventListener("click", (event) => {
    event.preventDefault();
    ctx.sdk?.commands.openExternalLink({ url }).catch(() => {});
  });
  return link;
}

// The imprint, the privacy notice and the terms of service (the last two in English, as the game), under every screen of
// the rooms
function legalLinks(ctx) {
  return el("div", "legal", null, outLink(ctx, "Impressum", "https://lanzenbrecher.de/impressum"), ", ",
    outLink(ctx, "Privacy", "https://lanzenbrecher.de/privacy"), ", ", outLink(ctx, "Terms", "https://lanzenbrecher.de/terms"));
}

// A button that copies a text. Without the clipboard (some frames don't allow it) the text goes into the field, selected to
// copy by hand
function copyButton(label, text, field) {
  const copy = button(label, async () => {
    try {
      await navigator.clipboard.writeText(text);
      copy.textContent = "Copied";
    } catch {
      field.value = text;
      field.focus();
      copy.textContent = "Selected";
    }
  });
  return copy;
}

function button(label, onClick, className = "", disabled = false) {
  const b = el("button", className, label);
  b.type = "button";
  b.disabled = disabled;
  b.addEventListener("click", onClick);
  return b;
}

// The browser's storage may be off (or missing in Discord's frame): then nothing is kept
function browserStorage() {
  try {
    return window.localStorage;
  } catch {
    return null;
  }
}

// The room's code shown or hidden, through the game's settings once a game exists (which keep it), else kept here
function toggleCode(ctx) {
  UIState.hideCode = !UIState.hideCode;
  if (UIState.settingsChanged) UIState.settingsChanged();
  else saveSettings(browserStorage(), { ...loadSettings(browserStorage()), hideCode: UIState.hideCode });
  showRoom(ctx);
}

function stored(key) {
  try {
    return localStorage.getItem(key);
  } catch {
    return null;
  }
}

function store(key, value) {
  try {
    localStorage.setItem(key, value);
  } catch {
    // Kept for this visit only
  }
}

// The guest's secret, made once per browser: it brings a reload (or a closed tab) back to the same seat
function guestSecret() {
  let secret = stored(SecretKey);
  if (!secret || !/^[A-Za-z0-9_-]{16,128}$/.test(secret)) {
    secret = newSecret((n) => crypto.getRandomValues(new Uint8Array(n)));
    store(SecretKey, secret);
  }
  return secret;
}

export function startRooms(canvas, config, discord) {
  const style = document.createElement("style");
  style.textContent = Style;
  document.head.append(style);
  const root = el("div", "rooms");
  const extra = el("div", "room-extra");
  extra.hidden = true;
  document.body.append(root, extra);
  canvas.hidden = true;
  // A room's link may ask to watch instead of taking a seat (?watch), or carry an admin's ticket to watch unseen
  const query = new URLSearchParams(location.search);
  const ctx = { canvas, config, discord, root, extra, game: null, socket: null, room: null, link: null, sdk: null,
    watch: query.has("watch"), ticket: query.get("ticket") };
  ctx.art = roomArt(Boolean(discord));
  // Whether the room's code is hidden (the game's setting, which its network chip and the lobby toggle), kept in the browser
  UIState.hideCode = loadSettings(browserStorage()).hideCode;
  // The room's chat: a section of the lobby, a panel over the game; Enter opens it (unless something else takes the keys)
  ctx.chat = createChat((text) => send(ctx, { type: "chat", text }));
  // The map of a new game (a random seed at first), and the room's map in the lobby (the host's to change)
  ctx.newMap = { seed: randomSeed(), centerDesert: false };
  ctx.lobbyMap = null;
  ctx.ui = { menu: false, dialog: false };
  window.addEventListener("keydown", (event) => {
    // From the page itself or the game's canvas only: Enter on a button, a link or a field is theirs
    const target = event.target;
    const free = target === document.body || target === document.documentElement || target instanceof HTMLCanvasElement;
    const typing = target instanceof Element && Boolean(target.closest("input, textarea, [contenteditable]"));
    const inGame = ctx.root.hidden && ctx.game?.latest && ctx.room?.phase === "playing";
    if (!free || !ctx.room || !opensChat(event, { typing, ...(inGame ? ctx.ui : { menu: false, dialog: false }) })) return;
    if (inGame && UIState.tabs) {
      // The log window's chat tab (on a phone its sheet opens), its field taking the keys once it is laid out
      event.preventDefault();
      UIState.tabs = Tabs.show(UIState.tabs, "chat");
      UIState.logOpen = true;
      ctx.focusChat = true;
      ctx.game.redraw();
    } else if (ctx.chat.focus()) event.preventDefault();
  });
  root.style.setProperty("--board", `url("${ctx.art.board}")`);
  window.lanzenbrecher = { ...(window.lanzenbrecher ?? {}), rooms: ctx };
  const name = stored(NameKey);
  if (discord) startDiscord(ctx);
  // A room's link with a name known from before goes straight in (a reload, or the next game with the same friends)
  // An admin's link to watch unseen (its ticket, good once) goes straight in, without a name
  else if (config.room && ctx.ticket) openRoom(ctx, { type: "hello", room: config.room, ticket: ctx.ticket }, (m) => showUnseenOver(ctx, config.room, m));
  // A page that watched unseen (reloaded, or its connection gone): a watch link works once, so it doesn't go in as anyone
  else if (config.room && query.has("unseen")) showUnseenOver(ctx, config.room);
  else if (config.room && name) openRoom(ctx, { type: "hello", room: config.room, name, secret: guestSecret(), watch: ctx.watch }, (m) => showJoin(ctx, config.room, m));
  else if (config.room) showJoin(ctx, config.room);
  else showStart(ctx);
}

function screen(ctx, ...children) {
  ctx.root.hidden = false;
  ctx.root.replaceChildren(el("div", "panel", null, ...children));
}

function nameField(id) {
  const input = el("input");
  input.id = id;
  input.maxLength = MaxNameLength;
  input.autocomplete = "nickname";
  input.placeholder = "Your name";
  input.value = stored(NameKey) ?? "";
  return input;
}

function takeName(input) {
  const name = cleanName(input.value);
  if (name) store(NameKey, name);
  return name;
}

// A new game, or a game's code. hosting: the code of a game the guest hosts already, when the server refused a new one for
// it: then the page asks whether to close that game and open the new one, or to go back to it
function showStart(ctx, message = "", hosting = null) {
  const name = nameField("room-name");
  const code = el("input", "code");
  code.maxLength = CodeLength;
  code.placeholder = "Code";
  code.autocapitalize = "characters";
  code.spellcheck = false;
  const error = el("div", "error", hosting ? hostingNotice(hosting, UIState.hideCode) : message);
  const back = (m, h) => showStart(ctx, m, h);
  // The game hosted already: closed for a new one (the hello names it), or joined again
  const hosted = hosting
    ? el("div", "row", null,
      button("Close it, new game", () => openRoom(ctx, { type: "hello", create: true, replace: hosting, name: takeName(name), secret: guestSecret(), map: ctx.newMap }, back)),
      button("Back to it", () => openRoom(ctx, { type: "hello", room: hosting, name: takeName(name), secret: guestSecret() }, back), "primary"))
    : null;
  // In maintenance mode (the admins paused new games) the page says so first: no new games, joining one still works
  const maintenance = ctx.config.maintenance === true;
  const create = button("New game", () => openRoom(ctx, { type: "hello", create: true, name: takeName(name), secret: guestSecret(), map: ctx.newMap }, back),
    "primary wide", maintenance);
  // The map before the game opens: its seed, a random one, the desert, and the preview the page draws by itself
  const picker = createMapPicker(ctx.newMap, (map) => (ctx.newMap = map));
  const join = () => {
    const room = normalizeCode(code.value);
    if (!room) {
      error.textContent = "A game's code has five letters and digits, like K7QX4.";
      return;
    }
    openRoom(ctx, { type: "hello", room, name: takeName(name), secret: guestSecret() }, back);
  };
  code.addEventListener("keydown", (event) => event.key === "Enter" && join());
  const about = outLink(ctx, "What is Lanzenbrecher?", "https://lanzenbrecher.de");
  // The public games with a free seat, shown only while there are some (asked again now and then while this page shows)
  const open = el("div");
  if (!ctx.discord) followOpenGames(ctx, open, name);
  screen(ctx,
    emblem(ctx, 96, "emblem"),
    el("h1", null, "Lanzenbrecher"),
    el("p", "lead center", "Play against strong bots, alone or with friends."),
    maintenance ? maintenanceNotice() : null,
    el("label", null, "Your name"), name,
    el("label", null, "Map"), picker.element,
    create,
    el("div", "or", "or join a game"),
    el("div", "row", null, code, button("Join", join)),
    error,
    hosted,
    open,
    el("div", "foot", null, about), legalLinks(ctx));
}

const OpenGamesEvery = 15000;

// The open games under the start page's join row: asked for at once and every few seconds while the element is on the
// page, nothing shown while there are none (or the server doesn't answer)
async function followOpenGames(ctx, open, name) {
  let games = [];
  try {
    const response = await fetch("/api/rooms/public", { cache: "no-store" });
    if (response.ok) games = (await response.json()).games ?? [];
  } catch {
    games = [];
  }
  // The start page was left meanwhile
  if (!open.isConnected) return;
  open.replaceChildren(...(games.length === 0 ? [] : [el("div", "or", "or take a seat in an open game"),
    ...games.map((game) => el("div", "open-game", null,
      el("div", "what", null, el("div", "game-code", `Game #${game.code}`), el("div", "muted", openGameText(game))),
      button("Join", () => openRoom(ctx, { type: "hello", room: game.code, name: takeName(name), secret: guestSecret() }, (m) => showStart(ctx, m)))))]));
  setTimeout(() => {
    if (open.isConnected) followOpenGames(ctx, open, name);
  }, OpenGamesEvery);
}

// A room's link: a name, then in
function showJoin(ctx, room, message = "") {
  const name = nameField("room-name");
  const join = () => openRoom(ctx, { type: "hello", room, name: takeName(name), secret: guestSecret(), watch: ctx.watch }, (m) => showJoin(ctx, room, m));
  name.addEventListener("keydown", (event) => event.key === "Enter" && join());
  const elsewhere = el("a", null, "Open a new game instead");
  elsewhere.href = "/";
  screen(ctx,
    brand(ctx),
    el("h1", null, `Game #${room}`),
    el("p", "lead center", "Pick the name the others will see."),
    el("label", null, "Your name"), name,
    button("Join", join, "primary wide"),
    el("div", "error", message),
    el("div", "foot", null, elsewhere), legalLinks(ctx));
  name.focus();
}

// Into the activity's room. The page is never reloaded inside Discord: its frame answers the SDK's handshake only once,
// so the connection stays for the page's life and a sign-in is used again (Connect again, Try again). A room that refuses
// a sign-in used again gets one fresh sign-in before the page gives up.
async function startDiscord(ctx, fresh = false) {
  screen(ctx, brand(ctx), el("p", "lead center", "Signing in through Discord..."));
  try {
    if (!ctx.config.discordClientId) throw new Error("This server has no Discord activity.");
    ctx.sdk ??= await connectDiscord(ctx.config.discordClientId);
    const reused = !fresh && ctx.discordSignIn != null;
    if (!reused) ctx.discordSignIn = await signInWithDiscord(ctx.config.discordClientId, ctx.sdk);
    const signedIn = ctx.discordSignIn;
    // Launched by a game's link: the server brings this activity's users into that game, if it is still open
    const discord = { accessToken: signedIn.accessToken, instanceId: signedIn.instanceId };
    const linked = linkedCode(signedIn.customId);
    if (linked) discord.room = linked;
    openRoom(ctx, { type: "hello", discord }, (m) => (reused ? startDiscord(ctx, true) : showFailure(ctx, m)));
  } catch (error) {
    showFailure(ctx, error.message ?? String(error));
  }
}

// Once more after a failure or a closed room: inside Discord without reloading the page (see startDiscord)
function again(ctx) {
  if (ctx.discord) startDiscord(ctx);
  else location.reload();
}

function showFailure(ctx, message) {
  screen(ctx, brand(ctx),
    el("h2", "center", ctx.config.maintenance === true ? "Maintenance mode" : "Can't open the game"), el("p", "lead center", message),
    button("Try again", () => again(ctx), "primary wide"));
}

// The notice while the admins paused new games: the server's machine is needed for other work for a while
function maintenanceNotice() {
  return el("div", "notice", null,
    el("div", "notice-title", "Maintenance mode"),
    el("p", null, "The server is busy with other work, so new games are paused for now. Running games go on, and you can still join one by its code. Please check back later."));
}

function send(ctx, message) {
  if (ctx.socket?.readyState === WebSocket.OPEN) ctx.socket.send(JSON.stringify(message));
}

// The room's connection: the hello, then the room's views (the lobby) and the game's views until it closes. back shows
// the screen the hello came from again, with the reason the server refused it.
function openRoom(ctx, hello, back) {
  const prefix = ctx.discord ? "/.proxy" : "";
  const socket = new WebSocket(`${location.protocol === "https:" ? "wss" : "ws"}://${location.host}${prefix}/room`);
  ctx.socket = socket;
  // The room's chat starts over: its recent lines come again after the hello
  ctx.chat.clear();
  let joined = false, reason = null, hosting = null;
  screen(ctx, brand(ctx), el("p", "lead center", "Connecting..."));
  socket.addEventListener("open", () => socket.send(JSON.stringify(hello)));
  socket.addEventListener("message", (event) => {
    const data = JSON.parse(event.data);
    switch (data.type) {
      case "joined":
        joined = true;
        ctx.link = data.link;
        // The link of the room in the address bar, to share and to come back to (Discord's frame keeps its own); an admin's
        // ticket is used up, so it leaves the address
        if (!ctx.discord) {
          // Nothing else a link brought stays in the address (debug.js): a reload comes back to the room as it is
          const address = roomAddress(data.code, ctx);
          if (location.pathname + location.search !== address) history.replaceState(null, "", address);
        }
        break;
      case "room":
        // Taken: the server sends the next view only now
        socket.send(JSON.stringify({ type: "seen" }));
        ctx.room = data.room;
        ctx.roomAt = performance.now();
        ctx.game?.room(data.room);
        ctx.chat.setReadOnly(data.room.unseen === true, "You watch unseen, so you can't chat.");
        // Back in the lobby: the last game's views are done, the next game shows once its own first view is here
        if (data.room.phase === "lobby") ctx.nextGame = true;
        showRoom(ctx);
        break;
      case "chat":
        ctx.chat.add(data.messages ?? [], data.backlog === true);
        // During the game, lines that come while the chat tab isn't in sight mark it (the recent lines of a newcomer don't)
        if (UIState.tabs && ctx.room?.phase === "playing" && data.backlog !== true) {
          UIState.tabs = Tabs.chatLines(UIState.tabs, (data.messages ?? []).length, ctx.chat.inSight);
          ctx.game?.redraw();
        }
        break;
      case "save":
        deliverSave(ctx, data.name, data.text);
        break;
      case "view":
        socket.send(JSON.stringify({ type: "seen" }));
        if (!ctx.game) {
          ctx.game = createGame(ctx.canvas, (move) => send(ctx, { type: "move", move }), (what) => send(ctx, { type: "room", do: what }), () => askSave(ctx));
          ctx.game.onEndScreen = () => showRoom(ctx);
          // The log window has the chat as a second tab in the room's games
          UIState.tabs = Tabs.initial();
          // The chat over the chat tab's body where the frame drew it, out of the way while the menu, a dialog or the end
          // screen lies over the game (they take the clicks)
          ctx.game.onFrame = (view, dpr, ui) => {
            ctx.ui = ui;
            if (ctx.room?.phase !== "playing" || !ctx.root.hidden) return;
            if (ui.menu || ui.dialog || ui.end) ctx.chat.hide();
            else ctx.chat.place(UIState.chatRect ? rectToCss(UIState.chatRect, dpr) : null);
            // Enter's focus for the field in the frame it asked for, dropped where that frame has no chat to show
            if (ctx.focusChat) {
              ctx.chat.focus();
              ctx.focusChat = false;
            }
          };
          if (ctx.room) ctx.game.room(ctx.room);
        }
        ctx.nextGame = false;
        ctx.game.view(data.view);
        showRoom(ctx);
        break;
      case "error":
        if (ctx.game && ctx.room?.phase === "playing") ctx.game.refused(data.message);
        else showMessage(data.message, { passing: true });
        break;
      case "ErrorEvent":
        reason = data.message;
        // A new game refused because the guest hosts one already: its code, for the start page's choice
        hosting = normalizeCode(data.hosting ?? "") ?? null;
        break;
      case "ClosedEvent":
        reason = data.reason;
        break;
    }
  });
  socket.addEventListener("close", () => {
    ctx.socket = null;
    if (!joined) {
      back(reason ?? "The server can't be reached right now.", hosting);
      return;
    }
    ctx.game?.setActive(false);
    ctx.extra.hidden = true;
    ctx.chat.hide();
    showGone(ctx, reason ?? "The connection to the game closed.");
  });
}

// The ended game's save file: asked for from the server, which sends it once the game has ended
function askSave(ctx) {
  send(ctx, { type: "save" });
  showMessage("Getting the game's save file...", { passing: true });
}

// The save file as a download, or where a frame allows no downloads (Discord's) in a box to copy from
function deliverSave(ctx, name, text) {
  showMessage("");
  if (!ctx.discord) {
    const url = URL.createObjectURL(new Blob([text], { type: "application/x-yaml" }));
    const link = el("a");
    link.href = url;
    link.download = name;
    document.body.append(link);
    link.click();
    link.remove();
    setTimeout(() => URL.revokeObjectURL(url), 10000);
    showMessage(`Saved as ${name}. Open it in the C# client with Load game.`, { passing: true });
    return;
  }
  document.querySelector(".save-box")?.remove();
  const box = el("div", "save-box");
  const area = el("textarea");
  area.readOnly = true;
  area.value = text;
  const copy = button("Copy", async () => {
    area.select();
    let copied = false;
    try {
      await navigator.clipboard.writeText(text);
      copied = true;
    } catch {
      copied = document.execCommand?.("copy") === true;
    }
    copy.textContent = copied ? "Copied" : "Select all and copy it";
  }, "primary");
  const close = button("Close", () => box.remove());
  box.append(el("div", "save-title", "The game's save file"),
    el("p", null, `Copy it into a file named ${name} and open it in the C# client with Load game.`), area, el("div", "row", null, copy, close));
  document.body.append(box);
}

// The end of watching unseen (a ticket used or refused): a new look needs a new link from the admin page
function showUnseenOver(ctx, code, reason = null) {
  if (!ctx.discord) history.replaceState(null, "", `/${code}?unseen`);
  const fresh = el("a", null, "Open a new game");
  fresh.href = "/";
  screen(ctx, brand(ctx), el("h2", "center", `Game #${code}`),
    el("p", "lead center", reason ?? "You watched this game unseen. A watch link works once: for another look, open a new one from the admin page."),
    el("div", "foot", null, fresh));
}

function showGone(ctx, reason) {
  clearInterval(ctx.staleTimer);
  const fresh = el("a", null, "Open a new game");
  fresh.href = "/";
  screen(ctx, brand(ctx), el("h2", "center", ctx.room ? `Game #${ctx.room.code}` : "The game"),
    el("p", "lead center", reason), button("Connect again", () => again(ctx), "primary wide"),
    ctx.discord ? null : el("div", "foot", null, fresh));
}

// The lobby while the room is in it, the game while one runs (with the host's way back once it has ended)
function showRoom(ctx) {
  const room = ctx.room;
  if (!room) return;
  if (room.phase === "lobby") {
    ctx.game?.setActive(false);
    ctx.extra.hidden = true;
    showLobby(ctx);
    return;
  }
  if (!ctx.game?.latest || ctx.nextGame) {
    ctx.game?.setActive(false);
    ctx.chat.hide();
    screen(ctx, brand(ctx), el("p", "lead center", "The game is starting..."));
    return;
  }
  ctx.root.hidden = true;
  ctx.game.setActive(true);
  clearInterval(ctx.staleTimer);
  const ended = ctx.game.latest.end != null;
  const isHost = room.host === room.you;
  // Under the board once the end screen is closed (the end screen has the same way on)
  ctx.extra.hidden = !endBar(ended, ctx.game.endDismissed);
  if (ended) {
    // A quiet room's notice under the board, counting down, with the way to keep it open (not for an unseen admin)
    const text = () => staleNotice(room, ctx.roomAt ?? performance.now(), performance.now());
    const closing = text() ? el("span", null, text()) : null;
    if (closing) ctx.staleTimer = setInterval(() => (closing.textContent = text() ?? ""), 1000);
    ctx.extra.replaceChildren(...[isHost
      ? button("Back to the lobby", () => send(ctx, { type: "room", do: "lobby" }))
      : el("span", null, "The host takes everyone back to the lobby for the next game."), button("Save game", () => askSave(ctx), "quiet"),
      closing, closing && !room.unseen ? button("Keep it open", () => send(ctx, { type: "room", do: "keep" }), "quiet") : null].filter(Boolean));
  }
}

// The notice of a quiet room about to close, counting down each second, with the way to keep it open (null without one)
function staleBox(ctx) {
  clearInterval(ctx.staleTimer);
  const text = () => (ctx.room ? staleNotice(ctx.room, ctx.roomAt ?? performance.now(), performance.now()) : null);
  if (!text()) return null;
  const line = el("p", null, text());
  ctx.staleTimer = setInterval(() => (line.textContent = text() ?? ""), 1000);
  const keep = ctx.room.unseen ? null : button("Keep it open", () => send(ctx, { type: "room", do: "keep" }), "small");
  return el("div", "notice", null, el("div", "notice-title", "This game is about to close"), line, keep ? el("div", "row", null, keep) : null);
}

function showLobby(ctx) {
  const room = ctx.room;
  const model = lobbyModel(room);
  const command = (what, extra = {}) => send(ctx, { type: "room", do: what, ...extra });

  // The link to share, copied with a click. In Discord also Discord's share dialog with a link that opens the activity in
  // this game, and in a browser that link to copy, where the server has the activity
  const link = el("input");
  link.readOnly = true;
  const webLink = room.link ?? ctx.link ?? "";
  // A public game's code shows anyway: the start pages list it
  const code = lobbyCode(room, webLink, UIState.hideCode);
  link.value = code.link;
  link.addEventListener("focus", () => link.select());
  const inDiscord = !ctx.discord ? discordLink(ctx.config.discordClientId, room.code) : null;
  const second = ctx.sdk ? button("Share in Discord", () => shareGame(ctx.sdk, room.code, inviteText(ctx.room)))
    : inDiscord ? copyButton("Copy Discord link", inDiscord, link) : null;
  // With a second button the link takes a line of its own and the buttons share the next, so the link stays readable
  // on a phone (squeezed between two buttons it showed one letter)
  const invite = el("div", second ? "row invite two" : "row invite", null, link, copyButton("Copy link", webLink, link), second);

  const seats = model.seats.map((s) => {
    const disc = el("span", "disc", s.seat + 1);
    disc.style.background = SeatFill[s.seat];
    disc.style.color = SeatOnFill[s.seat];
    const color = el("span", "color", SeatNames[s.seat]);
    color.style.color = SeatText[s.seat];
    let who;
    if (s.open) who = el("span", "who", null, el("span", "faint", "Open: a bot plays it"));
    else {
      const dot = el("span", "dot");
      dot.style.background = s.connected ? "rgb(80, 220, 120)" : "rgb(111, 128, 168)";
      dot.title = s.connected ? "Connected" : "Away";
      who = el("span", "who", null, dot, el("span", "name", s.name), s.you ? el("span", "tag", "you") : null,
        s.member === room.host ? el("span", "tag", "host") : null, s.discord ? el("span", "tag", "Discord") : null);
    }
    const actions = el("span", "row");
    if (s.canTake) actions.append(button(model.mySeat === null ? "Sit here" : "Move here", () => command("seat", { seat: s.seat }), "small"));
    if (s.you && model.canWatch) actions.append(button("Watch instead", () => command("watch"), "small"));
    if (s.canKick) actions.append(button("Remove", () => command("kick", { member: s.member }), "small danger"));
    return el("div", "seat", null, disc, color, who, actions);
  });

  const watchers = model.watchers.map((w) => {
    const dot = el("span", "dot");
    dot.style.background = w.connected ? "rgb(80, 220, 120)" : "rgb(111, 128, 168)";
    return el("div", "seat", null, el("span", "who", null, dot, el("span", "name", w.name), w.you ? el("span", "tag", "you") : null,
      w.member === room.host ? el("span", "tag", "host") : null, w.discord ? el("span", "tag", "Discord") : null),
      w.canKick ? button("Remove", () => command("kick", { member: w.member }), "small danger") : null);
  });

  // The host picks the bots and may lock the room, the others see the choice
  let controls;
  if (model.isHost) {
    const segments = el("span", "segments", null, ...room.botLevels.map((level) =>
      button(levelLabel(level), () => command("bots", { level }), level === room.bots ? "active" : "")));
    const lock = el("input");
    lock.type = "checkbox";
    lock.checked = room.locked;
    lock.addEventListener("change", () => command(lock.checked ? "lock" : "unlock"));
    const listed = el("input");
    listed.type = "checkbox";
    listed.checked = room.public === true;
    listed.addEventListener("change", () => command("public", { on: listed.checked }));
    const times = el("span", "segments", null, ...decisionLabels.map(([seconds, label]) =>
      button(label, () => command("time", { seconds }), seconds === (room.decisionTime ?? 0) ? "active" : "")));
    controls = el("div", "controls-stack", null,
      el("div", "controls", null, el("span", "row", null, el("span", "muted", "Bots"), segments),
        el("label", "toggle", null, lock, el("span", null, "Nobody new can join"))),
      // Its label over the choices, which keep one line then
      el("div", "control-column", null, el("span", "muted", "Decision time for players"), times),
      el("div", "controls", null, el("label", "toggle", null, listed, el("span", null, "Public: listed on the start page while a seat is free"))));
  } else {
    const time = decisionLabels.find(([seconds]) => seconds === (room.decisionTime ?? 0))?.[1] ?? "No limit";
    controls = el("div", "controls", null, el("span", "muted",
      `Bots: ${levelLabel(room.bots)}. Decision time for players: ${time}.${room.public ? " Public game." : ""}${room.locked ? " The room is locked." : ""}`));
  }

  // The room's map: the host changes it here, the others see it (the same element through the lobby's redraws)
  const sendMap = (map) => send(ctx, { type: "room", do: "map", seed: map.seed, centerDesert: map.centerDesert });
  if (room.map) {
    if (!ctx.lobbyMap) ctx.lobbyMap = createMapPicker(room.map, null, { small: true });
    ctx.lobbyMap.set(room.map, model.isHost, model.isHost ? sendMap : null);
  }
  const shell = lobbyShell(ctx);
  shell.top.replaceChildren(...[
    brand(ctx, "brand"),
    // The code hidden or shown with a click, as on the game's network chip (a public game's has nothing to hide)
    el("div", "title-row", null, el("h2", null, code.title), code.toggle ? button(code.toggle, () => toggleCode(ctx), "small") : null),
    el("p", "lead", model.status),
    staleBox(ctx),
    el("div", "section", "Invite"), invite,
    el("div", "section", "Seats"), ...seats,
    watchers.length ? el("div", "section", "Watching") : null, ...watchers,
    el("div", "section", "Game"), controls].filter(Boolean));
  if (ctx.lobbyMap && ctx.lobbyMap.element.parentNode !== shell.mapSlot) shell.mapSlot.append(ctx.lobbyMap.element);
  shell.mapTitle.hidden = shell.mapSlot.hidden = !ctx.lobbyMap;
  shell.start.replaceChildren(...(model.isHost ? [button("Start the game", () => command("start"), "primary wide", !model.canStart)] : []));
}

// The lobby's panel: its changing part drawn anew with every view of the room, the map and the chat kept in place, so a
// seed or a line being typed (and a phone's keyboard) stay through the redraws
function lobbyShell(ctx) {
  const shell = ctx.shell;
  if (shell && shell.code === ctx.room.code && ctx.root.firstChild === shell.panel && !ctx.root.hidden) return shell;
  const top = el("div"), mapTitle = el("div", "section", "Map"), mapSlot = el("div"), start = el("div"), chatSlot = el("div", "chat-slot");
  const panel = el("div", "panel", null, top, mapTitle, mapSlot, start, el("div", "section", "Chat"), chatSlot, legalLinks(ctx));
  ctx.root.hidden = false;
  ctx.root.replaceChildren(panel);
  ctx.shell = { code: ctx.room.code, panel, top, mapTitle, mapSlot, start };
  ctx.chat.dock(chatSlot);
  return ctx.shell;
}

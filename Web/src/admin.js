// The admins' page (/admin): every room on the server, polled every two seconds from /api/admin/rooms with an admin token,
// a button to close a room (and to start a lobby's game, with bots only if nobody sits), and the server's settings to spare
// the machine: the bot levels players may pick, a pause of new games, and closing all lobbies or all rooms. A new game
// with nobody in it opens from here too, public or not, waiting for players or started with bots only. Below them the games of the match log (/api/admin/matches), newest
// first, each with its save file to open in the C# client and its moves. The token stays in this tab's session storage
// only. Every name comes from a visitor, so all text is set as text, never as HTML.

import { duration, seatLabels, resultText, endLabel, saveFileName, logRows, serverText } from "./adminlogic.js";

const TokenKey = "lanzenbrecher.admin";
const SeatNames = ["Blue", "Red", "Green", "Orange"];
const status = document.getElementById("status");
const list = document.getElementById("rooms");
const login = document.getElementById("login");
const controls = document.getElementById("controls");
const levels = document.getElementById("levels");
const paused = document.getElementById("paused");
const machine = document.getElementById("machine");
const LevelLabels = { easy: "Easy", medium: "Medium", hard: "Hard" };
// The settings last shown, so the checkboxes are only rebuilt when they changed
let shownSettings = null;
let token = sessionStorage.getItem(TokenKey);
let timer = null;

// An element with its class and text, and children
function el(tag, className, text, ...children) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined && text !== null) node.textContent = String(text);
  for (const child of children) if (child) node.append(child);
  return node;
}

export function since(iso, now = Date.now()) {
  const minutes = Math.max(0, Math.floor((now - Date.parse(iso)) / 60000));
  if (minutes < 1) return "just now";
  if (minutes < 60) return `${minutes} min ago`;
  return `${Math.floor(minutes / 60)} h ${minutes % 60} min ago`;
}

function member(m) {
  const row = el("tr");
  const seat = m.seat === null ? el("td", "note", "watching") : el("td", `seat-${m.seat}`, SeatNames[m.seat]);
  const dot = el("span", "dot");
  dot.style.background = m.connected ? "var(--online)" : "var(--away)";
  const name = el("td", null, null, dot, el("span", null, m.name));
  row.append(seat, name, el("td", "note", m.discord ? "Discord" : "Browser"), el("td", "note", m.connected ? "connected" : "gone"));
  return row;
}

function room(r) {
  const card = el("section", "panel");
  const code = el("a", "code", r.code);
  code.href = `/${r.code}`;
  code.target = "_blank";
  code.rel = "noopener";
  const close = el("button", "danger", "Close");
  close.addEventListener("click", async () => {
    if (!confirm(`Close game ${r.code}? Everyone in it is sent away.`)) return;
    await call("POST", `/api/admin/rooms/${r.code}/close`);
    refresh();
    refreshGames();
  });
  // Ways in for the admin: join as anyone does (a free seat in the lobby), watch, or watch unseen (a ticket for once), and
  // the links to hand to others
  const open = (path) => window.open(path, "_blank", "noopener");
  // The clipboard needs a secure page (https or this computer); elsewhere the link to copy by hand
  const copy = (button, text) => {
    const shown = () => setTimeout(() => (button.textContent = button.dataset.label), 1500);
    if (!navigator.clipboard) {
      prompt("Copy the link:", text);
      return;
    }
    navigator.clipboard.writeText(text).then(() => {
      button.textContent = "Copied";
      shown();
    }, () => prompt("Copy the link:", text));
  };
  const action = (label, onClick) => {
    const b = el("button", "quiet", label);
    b.dataset.label = label;
    b.addEventListener("click", () => onClick(b));
    return b;
  };
  const unseen = action("Watch unseen", async () => {
    // The tab opens with the click (a browser may block one opened after waiting for the server), the link follows
    const tab = window.open("about:blank", "_blank");
    try {
      const { link } = await call("POST", `/api/admin/rooms/${r.code}/watch`);
      if (tab) tab.location.href = link;
      else open(link);
    } catch (error) {
      tab?.close();
      status.className = "sub error";
      status.textContent = error.message;
    }
  });
  // A lobby's game started by the admin: the seated players play, the room's bots take the other seats (all of them if
  // nobody sits)
  const startGame = r.phase === "lobby" ? action("Start the game", async () => {
    const seated = r.members.filter((m) => m.seat !== null).length;
    if (!confirm(seated === 0 ? `Start game ${r.code} with bots only?` : `Start game ${r.code} for the ${seated} seated, bots on the other seats?`)) return;
    try {
      await call("POST", `/api/admin/rooms/${r.code}/start`);
    } catch (error) {
      status.className = "sub error";
      status.textContent = error.message;
    }
    refresh();
  }) : null;
  const actions = el("div", "room-actions", null, action("Join", () => open(`/${r.code}`)), action("Watch", () => open(`/${r.code}?watch`)), unseen,
    action("Copy join link", (b) => copy(b, `${location.origin}/${r.code}`)), action("Copy watch link", (b) => copy(b, `${location.origin}/${r.code}?watch`)), startGame);
  const head = el("div", "room-head", null, code,
    el("span", "tag", r.phase === "lobby" ? "Lobby" : "Playing"),
    el("span", "tag", `Bots: ${r.bots}`),
    r.discord ? el("span", "tag", "Discord activity") : null,
    r.locked ? el("span", "tag", "Locked") : null,
    r.public ? el("span", "tag", "Public") : null,
    r.admin ? el("span", "tag", "Opened by an admin") : null,
    el("span", "note", `opened ${since(r.opened)}`),
    el("span", "grow"),
    close);
  const table = el("table", null, null, el("thead", null, null, el("tr", null, null, el("th", null, "Seat"), el("th", null, "Name"), el("th", null, "From"), el("th", null, "State"))));
  const body = el("tbody");
  for (const m of [...r.members].sort((a, b) => (a.seat ?? 9) - (b.seat ?? 9))) body.append(member(m));
  table.append(body);
  card.append(head, actions, table);
  if (r.game) {
    const points = r.game.points.map((p, seat) => `${SeatNames[seat]} ${p} (${r.game.seats[seat]})`).join(", ");
    card.append(el("div", "game", `Round ${r.game.round}${r.game.ended ? ", ended" : ""}. Points: ${points}`));
  }
  return card;
}

// The games of the match log: the newest page at first, older ones added below on request
const games = document.getElementById("games");
const gameRows = document.getElementById("game-rows");
const gamesNote = document.getElementById("games-note");
const gamesMore = document.getElementById("games-more");
let oldest = null;

function gameRow(g) {
  const row = el("tr");
  const started = el("td", null, new Date(g.started).toLocaleString());
  if (g.live) started.append(el("div", "live", "live now"));
  const seats = el("td", "seats");
  for (const s of seatLabels(g)) seats.append(el("span", `seat-${s.seat}`, `${s.color}: ${s.who}${s.discord ? " (Discord)" : ""}`));
  const save = el("button", "quiet", "Save file");
  save.title = "The last position with every move, to open in the C# client (Menu, Load game)";
  save.addEventListener("click", () => download(g.id, save));
  const moves = el("button", "quiet", "Moves");
  const detail = el("tr");
  detail.hidden = true;
  const box = el("div", "moves", "Loading the moves...");
  detail.append(Object.assign(el("td", null, null, box), { colSpan: 6 }));
  moves.addEventListener("click", () => {
    detail.hidden = !detail.hidden;
    if (!detail.hidden) showMoves(g.id, box);
  });
  const end = el("td", null, endLabel(g));
  if (g.room) end.append(el("div", "note", `room ${g.room}`));
  row.append(started, el("td", null, duration(g)), seats, el("td", null, resultText(g)), end, el("td", "actions", null, save, moves));
  return [row, detail];
}

async function showMoves(id, box) {
  try {
    const { lines } = await call("GET", `/api/admin/matches/${id}/log`);
    box.replaceChildren(...logRows(lines).map((r) => {
      const line = el("div", r.heading ? "heading" : null);
      for (const [text, color] of r.parts) {
        const part = el("span", null, text);
        part.style.color = color;
        line.append(part);
      }
      return line;
    }));
    if (lines.length === 0) box.textContent = "No moves yet.";
  } catch (error) {
    box.className = "moves error";
    box.textContent = error.message;
  }
}

// The save file through the token (a plain link can't send it), handed to the browser as a download
async function download(id, button) {
  button.disabled = true;
  try {
    const response = await fetch(`/api/admin/matches/${id}/save`, { headers: { Authorization: `Bearer ${token}` }, cache: "no-store" });
    if (!response.ok) throw new Error((await response.json().catch(() => ({}))).error ?? `The server answered ${response.status}.`);
    const url = URL.createObjectURL(await response.blob());
    const link = Object.assign(document.createElement("a"), { href: url, download: saveFileName(id) });
    document.body.append(link);
    link.click();
    link.remove();
    setTimeout(() => URL.revokeObjectURL(url), 10000);
  } catch (error) {
    status.className = "sub error";
    status.textContent = error.message;
  } finally {
    button.disabled = false;
  }
}

let loadingGames = false;
async function refreshGames(more = false) {
  // One list at a time: a second click while the first loads would add its rows twice
  if (loadingGames) return;
  loadingGames = true;
  gamesMore.disabled = true;
  try {
    const query = more && oldest ? `?before=${encodeURIComponent(oldest)}` : "";
    const list = await call("GET", `/api/admin/matches${query}`);
    games.hidden = false;
    if (!list.enabled) {
      gamesNote.textContent = "The match log is off on this server.";
      gameRows.replaceChildren();
      gamesMore.hidden = true;
      return;
    }
    gamesNote.className = "note";
    gamesNote.textContent = `Names are kept for ${list.playerDataDays} days after a game, then only the game itself. Open a save file in the C# client: Menu, Load game.`;
    const rows = list.matches.flatMap(gameRow);
    if (more) gameRows.append(...rows);
    else gameRows.replaceChildren(...rows);
    if (list.matches.length > 0) oldest = list.matches[list.matches.length - 1].id;
    if (!more && list.matches.length === 0) gameRows.replaceChildren(el("tr", null, null, Object.assign(el("td", "note", "No games yet."), { colSpan: 6 })));
    gamesMore.hidden = !list.more;
  } catch (error) {
    games.hidden = false;
    gamesNote.className = "note error";
    gamesNote.textContent = error.message;
  } finally {
    loadingGames = false;
    gamesMore.disabled = false;
  }
}

document.getElementById("games-refresh").addEventListener("click", () => refreshGames());
gamesMore.addEventListener("click", () => refreshGames(true));

async function call(method, path, body) {
  const headers = { Authorization: `Bearer ${token}` };
  if (body !== undefined) headers["Content-Type"] = "application/json";
  const response = await fetch(path, { method, headers, cache: "no-store", body: body === undefined ? undefined : JSON.stringify(body) });
  const data = await response.json().catch(() => ({}));
  if (!response.ok) throw Object.assign(new Error(data.error ?? `The server answered ${response.status}.`), { status: response.status });
  return data;
}

async function refresh() {
  try {
    const { rooms, settings, server } = await call("GET", "/api/admin/rooms");
    status.className = "sub";
    status.textContent = (rooms.length === 0 ? "No rooms are open." : `${rooms.length} room${rooms.length === 1 ? "" : "s"} open, updated ${new Date().toLocaleTimeString()}.`)
      + (settings.paused ? " Maintenance mode is on." : "");
    if (server) machine.textContent = serverText(server);
    showSettings(settings);
    list.replaceChildren(...rooms.map(room));
  } catch (error) {
    status.className = "sub error";
    status.textContent = error.message;
    // A token the server refuses is dropped, so the next one can be typed
    if (error.status === 401 || error.status === 403) signOut();
  }
}

// The settings: a checkbox per bot level (one always stays on, as the server insists), the pause
function showSettings(settings) {
  controls.hidden = false;
  const key = JSON.stringify(settings);
  if (key === shownSettings) return;
  shownSettings = key;
  paused.checked = settings.paused;
  levels.replaceChildren(...settings.allBotLevels.map((level) => {
    const box = el("input");
    box.type = "checkbox";
    box.checked = settings.botLevels.includes(level);
    box.addEventListener("change", () => {
      const on = [...levels.querySelectorAll("input")].filter((b) => b.checked).map((b) => b.dataset.level);
      change({ botLevels: on });
    });
    box.dataset.level = level;
    return el("label", null, null, box, el("span", null, LevelLabels[level] ?? level));
  }));
}

// A change of the settings, then the page as the server now has it (also after a refusal, which undoes the click)
async function change(settings) {
  try {
    await call("POST", "/api/admin/rooms/settings", settings);
  } catch (error) {
    status.className = "sub error";
    status.textContent = error.message;
  }
  shownSettings = null;
  refresh();
}

async function closeRooms(which, question) {
  if (!confirm(question)) return;
  try {
    const { closed } = await call("POST", "/api/admin/rooms/close", { which });
    status.className = "sub";
    status.textContent = `Closed ${closed} room${closed === 1 ? "" : "s"}.`;
  } catch (error) {
    status.className = "sub error";
    status.textContent = error.message;
  }
  refresh();
  refreshGames();
}

paused.addEventListener("change", () => change({ paused: paused.checked }));
// An announcement: the server's line in every room's chat, shown over the game for a while
document.getElementById("announce").addEventListener("submit", async (event) => {
  event.preventDefault();
  const field = document.getElementById("announce-text");
  const text = field.value.trim();
  if (!text) return;
  try {
    const { rooms } = await call("POST", "/api/admin/announce", { text });
    status.className = "sub";
    status.textContent = `Announced in ${rooms} room${rooms === 1 ? "" : "s"}.`;
    field.value = "";
  } catch (error) {
    status.className = "sub error";
    status.textContent = error.message;
  }
});
// A new game with nobody in it: its bots, listed or not, waiting for players or started with bots only
document.getElementById("create").addEventListener("submit", async (event) => {
  event.preventDefault();
  const body = { bots: document.getElementById("create-bots").value, public: document.getElementById("create-public").checked,
    start: document.getElementById("create-start").checked };
  try {
    const { code } = await call("POST", "/api/admin/rooms/create", body);
    status.className = "sub";
    status.textContent = `Opened game ${code}${body.start ? ", started with bots only" : ""}.`;
  } catch (error) {
    status.className = "sub error";
    status.textContent = error.message;
  }
  refresh();
});
document.getElementById("close-lobbies").addEventListener("click", () =>
  closeRooms("lobbies", "Close every room still in its lobby? Everyone in them is sent away. Running games go on."));
document.getElementById("close-all").addEventListener("click", () =>
  closeRooms("all", "Close every room, running games too? Everyone is sent away."));

function signOut() {
  token = null;
  sessionStorage.removeItem(TokenKey);
  clearInterval(timer);
  login.hidden = false;
  controls.hidden = true;
  games.hidden = true;
  shownSettings = null;
}

function start() {
  login.hidden = true;
  refresh();
  refreshGames();
  clearInterval(timer);
  timer = setInterval(refresh, 2000);
}

login.addEventListener("submit", (event) => {
  event.preventDefault();
  token = document.getElementById("token").value.trim();
  document.getElementById("token").value = "";
  if (!token) return;
  sessionStorage.setItem(TokenKey, token);
  start();
});

if (token) start();
else login.hidden = false;

// The admins' page (/admin): every room on the server, polled every two seconds from /api/admin/rooms with an admin token,
// a button to close a room, and the server's settings to spare the machine: the bot levels players may pick, a pause of
// new games, and closing all lobbies or all rooms. The token stays in this tab's session storage only. Every name comes
// from a visitor, so all text is set as text, never as HTML.

const TokenKey = "lanzenbrecher.admin";
const SeatNames = ["Blue", "Red", "Green", "Orange"];
const status = document.getElementById("status");
const list = document.getElementById("rooms");
const login = document.getElementById("login");
const controls = document.getElementById("controls");
const levels = document.getElementById("levels");
const paused = document.getElementById("paused");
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
  });
  const head = el("div", "room-head", null, code,
    el("span", "tag", r.phase === "lobby" ? "Lobby" : "Playing"),
    el("span", "tag", `Bots: ${r.bots}`),
    r.discord ? el("span", "tag", "Discord activity") : null,
    r.locked ? el("span", "tag", "Locked") : null,
    el("span", "note", `opened ${since(r.opened)}`),
    el("span", "grow"),
    close);
  const table = el("table", null, null, el("thead", null, null, el("tr", null, null, el("th", null, "Seat"), el("th", null, "Name"), el("th", null, "From"), el("th", null, "State"))));
  const body = el("tbody");
  for (const m of [...r.members].sort((a, b) => (a.seat ?? 9) - (b.seat ?? 9))) body.append(member(m));
  table.append(body);
  card.append(head, table);
  if (r.game) {
    const points = r.game.points.map((p, seat) => `${SeatNames[seat]} ${p} (${r.game.seats[seat]})`).join(", ");
    card.append(el("div", "game", `Round ${r.game.round}${r.game.ended ? ", ended" : ""}. Points: ${points}`));
  }
  return card;
}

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
    const { rooms, settings } = await call("GET", "/api/admin/rooms");
    status.className = "sub";
    status.textContent = (rooms.length === 0 ? "No rooms are open." : `${rooms.length} room${rooms.length === 1 ? "" : "s"} open, updated ${new Date().toLocaleTimeString()}.`)
      + (settings.paused ? " Maintenance mode is on." : "");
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
}

paused.addEventListener("change", () => change({ paused: paused.checked }));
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
  shownSettings = null;
}

function start() {
  login.hidden = true;
  refresh();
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

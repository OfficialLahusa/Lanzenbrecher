// The admins' page (/admin): every room on the server, polled every two seconds from /api/admin/rooms with an admin token,
// and a button to close a room. The token stays in this tab's session storage only. Every name comes from a visitor, so
// all text is set as text, never as HTML.

const TokenKey = "lanzenbrecher.admin";
const SeatNames = ["Blue", "Red", "Green", "Orange"];
const status = document.getElementById("status");
const list = document.getElementById("rooms");
const login = document.getElementById("login");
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

async function call(method, path) {
  const response = await fetch(path, { method, headers: { Authorization: `Bearer ${token}` }, cache: "no-store" });
  const data = await response.json().catch(() => ({}));
  if (!response.ok) throw Object.assign(new Error(data.error ?? `The server answered ${response.status}.`), { status: response.status });
  return data;
}

async function refresh() {
  try {
    const { rooms } = await call("GET", "/api/admin/rooms");
    status.className = "sub";
    status.textContent = rooms.length === 0 ? "No rooms are open." : `${rooms.length} room${rooms.length === 1 ? "" : "s"} open, updated ${new Date().toLocaleTimeString()}.`;
    list.replaceChildren(...rooms.map(room));
  } catch (error) {
    status.className = "sub error";
    status.textContent = error.message;
    // A token the server refuses is dropped, so the next one can be typed
    if (error.status === 401 || error.status === 403) signOut();
  }
}

function signOut() {
  token = null;
  sessionStorage.removeItem(TokenKey);
  clearInterval(timer);
  login.hidden = false;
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

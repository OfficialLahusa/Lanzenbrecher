// The room's chat on the page: the lines everyone in the room says, the server's announcements among them, and a field to
// say something. In the lobby it is a section of the lobby's panel; during the game the second tab of the log's window (the
// C# client's log panel, the phone's log sheet), laid over the body the HUD leaves it (UIState.chatRect). The tab not shown
// is marked for what came meanwhile (Tabs). Enter opens it, Enter sends, Escape leaves it. The lines live only in the page
// and in the server's memory of the room: nothing is stored. Every line comes from a visitor, so it is set as text, never
// as HTML.

export const MaxLines = 100;
const SeatText = ["rgb(111, 140, 255)", "rgb(255, 96, 96)", "rgb(62, 240, 62)", "rgb(254, 168, 1)"];
const Muted = "rgb(159, 176, 216)", Gold = "rgb(255, 226, 122)";

export function mergeLines(lines, incoming) {
  const merged = [...lines, ...incoming];
  return merged.length > MaxLines ? merged.slice(merged.length - MaxLines) : merged;
}

// A line as shown: the name in its seat's color (a watcher's muted), the server's announcement in gold
export function chatRow(line) {
  const announcement = line.kind === "announcement";
  const nameColor = announcement ? Gold : SeatText[line.seat] ?? Muted;
  return { name: line.name, nameColor, text: line.text, announcement };
}

// The chat's body in CSS pixels from the HUD's rect for it (HUD units drawn at a scale of device pixels per unit)
export function rectToCss(rect, dpr = 1) {
  const s = rect.scale / dpr;
  return { left: rect.x * s, top: rect.y * s, width: rect.w * s, height: rect.h * s, scale: s };
}

// The log's tabs: which shows, the chat lines that came while it wasn't in sight, and whether log lines came while the chat
// showed. Each change gives a new state
export const Tabs = {
  initial: () => ({ active: "log", chatUnread: 0, logUnread: false }),
  // Chat lines came: in sight when the chat tab shows and its body is on screen (the phone's sheet open)
  chatLines: (tabs, count, inSight) => (tabs.active === "chat" && inSight ? tabs : { ...tabs, chatUnread: tabs.chatUnread + count }),
  // The game's log grew: news for the log tab while the chat shows
  logLines: (tabs, count) => (tabs.active === "chat" && count > 0 ? { ...tabs, logUnread: true } : tabs),
  show: (tabs, which) => ({ ...tabs, active: which, chatUnread: which === "chat" ? 0 : tabs.chatUnread, logUnread: which === "log" ? false : tabs.logUnread }),
};

// Whether a key opens the chat: Enter, not held, when nothing else takes the keys (typing elsewhere, the menu, a dialog)
export function opensChat(event, state) {
  return event.key === "Enter" && !event.repeat && !state.typing && !state.menu && !state.dialog;
}

const Style = `
.chat { box-sizing: border-box; display: flex; flex-direction: column; font: 15px "OS Regular", system-ui, sans-serif; color: rgb(201, 214, 245); }
.chat[hidden], .chat-toast[hidden], .chat form[hidden], .chat .chat-note[hidden] { display: none; }
.chat .chat-lines { flex: 1; min-height: 0; overflow-y: auto; overflow-wrap: anywhere; line-height: 1.4; }
.chat .chat-line { margin: 2px 0; }
.chat .chat-name { font-family: "OS SemiBold", system-ui, sans-serif; }
.chat .chat-line.announcement { color: rgb(255, 226, 122); }
.chat .chat-empty { color: rgb(111, 128, 168); }
.chat form { display: flex; gap: 8px; margin: 8px 0 0; }
.chat input { flex: 1; min-width: 0; box-sizing: border-box; background: rgb(26, 44, 99); border: 1px solid rgb(68, 96, 159); border-radius: 10px;
  color: #fff; font: inherit; padding: 7px 10px; outline: none; }
.chat input:focus { border-color: rgb(127, 162, 255); }
.chat button { background: rgb(42, 91, 215); border: 2px solid rgb(127, 162, 255); border-radius: 10px; color: #fff;
  font: 14px "OS Bold", system-ui, sans-serif; padding: 5px 12px; cursor: pointer; }
.chat .chat-note { color: rgb(111, 128, 168); font-size: 13px; margin-top: 6px; }
/* In the lobby: a section of its panel */
.chat.docked .chat-lines { height: 140px; flex: none; background: rgb(11, 28, 79); border: 1px solid rgb(44, 69, 136); border-radius: 12px; padding: 8px 12px; }
/* During the game: over the log window's body, scaled with the HUD (--s CSS pixels per unit) */
.chat.floating { position: fixed; z-index: 5; font-size: calc(15px * var(--s)); }
.chat.floating input { border-radius: calc(10px * var(--s)); padding: calc(6px * var(--s)) calc(10px * var(--s)); }
.chat.floating button { font-size: calc(14px * var(--s)); border-radius: calc(10px * var(--s)); padding: calc(4px * var(--s)) calc(12px * var(--s)); }
.chat-toast { position: fixed; z-index: 20; left: 50%; transform: translateX(-50%); top: calc(76px + var(--discord-safe-area-inset-top, 0px));
  max-width: min(640px, 92vw); background: rgba(40, 34, 10, 0.97); border: 2px solid rgb(176, 150, 70); border-radius: 14px; padding: 10px 18px;
  font: 16px "OS SemiBold", system-ui, sans-serif; color: rgb(255, 226, 122); box-shadow: 0 6px 18px rgba(0, 0, 0, 0.45); }
`;

function el(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined && text !== null) node.textContent = String(text);
  return node;
}

// The chat of one page: send says a line through the room's connection
export function createChat(send) {
  const style = el("style");
  style.textContent = Style;
  document.head.append(style);
  let lines = [], mode = "hidden", readOnly = false, placed = null;
  const box = el("div", "chat");
  const list = el("div", "chat-lines");
  const form = el("form");
  const input = el("input");
  input.maxLength = 200;
  input.placeholder = "Say something (Enter)";
  input.setAttribute("aria-label", "Chat message");
  const sendButton = el("button", null, "Send");
  sendButton.type = "submit";
  form.append(input, sendButton);
  const note = el("div", "chat-note");
  box.append(list, form, note);
  box.hidden = true;
  const toast = el("div", "chat-toast");
  toast.hidden = true;
  document.body.append(box, toast);
  let toastTimer = null;

  const atBottom = () => list.scrollHeight - list.scrollTop - list.clientHeight < 24;
  const draw = () => {
    const follow = atBottom();
    list.replaceChildren(...(lines.length === 0 ? [el("div", "chat-empty", "No messages yet.")] : lines.map((line) => {
      const row = chatRow(line);
      const node = el("div", row.announcement ? "chat-line announcement" : "chat-line");
      const name = el("span", "chat-name", `${row.name}: `);
      name.style.color = row.nameColor;
      node.append(name, el("span", null, row.text));
      return node;
    })));
    if (follow) list.scrollTop = list.scrollHeight;
  };

  form.addEventListener("submit", (event) => {
    event.preventDefault();
    const text = input.value.trim();
    if (!text || readOnly) return;
    send(text);
    input.value = "";
  });
  input.addEventListener("keydown", (event) => {
    // The game's keys stay out of the field; Escape leaves it
    event.stopPropagation();
    if (event.key === "Escape") input.blur();
  });
  input.addEventListener("keyup", (event) => event.stopPropagation());

  return {
    element: box,
    // New lines (the server's message); an announcement that comes now also shows over the screen for a while
    add(messages, backlog = false) {
      lines = mergeLines(lines, messages);
      draw();
      const announcement = backlog ? null : [...messages].reverse().find((m) => m.kind === "announcement");
      if (announcement) {
        toast.textContent = `${announcement.name}: ${announcement.text}`;
        toast.hidden = false;
        clearTimeout(toastTimer);
        toastTimer = setTimeout(() => (toast.hidden = true), 15000);
      }
    },
    clear() {
      lines = [];
      draw();
    },
    // Readers only (an admin watching unseen): the lines without the field
    setReadOnly(on, why = "") {
      readOnly = on;
      form.hidden = on;
      note.hidden = !on;
      note.textContent = why;
    },
    // In the lobby's panel, under the given parent
    dock(parent) {
      mode = "docked";
      placed = null;
      box.classList.add("docked");
      box.classList.remove("floating");
      box.style.cssText = "";
      if (box.parentNode !== parent) parent.append(box);
      box.hidden = false;
      list.scrollTop = list.scrollHeight;
    },
    // Over the game: on the log window's chat body (CSS pixels), or out of sight while the log tab shows (null)
    place(rect) {
      if (mode !== "floating") {
        const focused = document.activeElement === input;
        mode = "floating";
        placed = null;
        box.classList.add("floating");
        box.classList.remove("docked");
        document.body.append(box);
        if (focused) input.focus();
      }
      const key = rect ? `${rect.left},${rect.top},${rect.width},${rect.height},${rect.scale}` : "none";
      if (key === placed) return;
      placed = key;
      const wasHidden = box.hidden;
      box.hidden = !rect;
      if (!rect) return;
      box.style.setProperty("--s", rect.scale);
      Object.assign(box.style, { left: `${rect.left}px`, top: `${rect.top}px`, width: `${rect.width}px`, height: `${rect.height}px` });
      // Shown again: the newest lines in sight (a hidden list doesn't scroll)
      if (wasHidden) list.scrollTop = list.scrollHeight;
    },
    hide() {
      mode = "hidden";
      placed = null;
      box.hidden = true;
    },
    // The field takes the keys, if the chat is on screen
    focus() {
      if (box.hidden || readOnly) return false;
      input.focus();
      return true;
    },
    // Whether its lines are on screen now (the lobby's section, or the game's chat tab)
    get inSight() {
      return !box.hidden;
    },
    get typing() {
      return document.activeElement === input;
    },
    get lines() {
      return lines;
    },
  };
}

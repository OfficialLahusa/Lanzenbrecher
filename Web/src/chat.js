// The room's chat on the page: the lines everyone in the room says, the server's announcements among them, and a field to
// say something. In the lobby it is a section of the lobby's panel; during the game a panel in the client's look in the left
// column between the seat panels and the hand (as the C# client draws it), or a button that opens it as a sheet where that
// column is too short and in a phone's layouts. Enter opens it, Enter sends, Escape leaves it. The lines live only in the
// page and on the server's memory of the room: nothing is stored. Every line comes from a visitor, so it is set as text,
// never as HTML.

import { layoutRows } from "./mobile.js";

export const MaxLines = 100;
const SeatText = ["rgb(111, 140, 255)", "rgb(255, 96, 96)", "rgb(62, 240, 62)", "rgb(254, 168, 1)"];
const Muted = "rgb(159, 176, 216)", Gold = "rgb(255, 226, 122)";
// The client's columns: the seat panels end at 92 + 4 * (112 + 12), the hand panel starts 20 + 194 above the bottom
const Margin = 20, ColumnWidth = 380, SeatsEnd = 588, HandHeight = 194, Gap = 12, MinPanel = 120;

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

// Where the chat goes during the game, in CSS pixels: the panel in the left column (the client's layout, where the column
// below the seats is tall enough), otherwise a button (at the column's top, on a phone over the board's lower left corner)
// that opens it as a sheet (on a phone where the log's sheet opens)
export function chatPlacement(view, dpr = 1) {
  const s = view.uiScale / dpr, units = { x: view.display[0] / view.uiScale, y: view.display[1] / view.uiScale };
  const px = (v) => Math.round(v * s);
  if (view.layout === "mobile" || view.layout === "wide") {
    const rows = layoutRows(view.layout, units, view.insets);
    const left = view.layout === "wide" ? rows.boardLeft : rows.colX;
    return { mode: "button", left: px(left), top: px(rows.boardBottom - 40), scale: s,
      sheet: { left: px(rows.sheet.x), top: px(rows.sheet.y), width: px(rows.sheet.w), height: px(rows.sheet.h) } };
  }
  const handTop = units.y - Margin - HandHeight, top = SeatsEnd + Gap, bottom = handTop - Gap;
  if (bottom - top >= MinPanel) return { mode: "panel", left: px(Margin), top: px(top), width: px(ColumnWidth), height: px(bottom - top), scale: s };
  const sheetHeight = Math.min(320, handTop - Gap - 92);
  return { mode: "button", left: px(Margin), top: px(Math.min(top, handTop - 44)), scale: s,
    sheet: { left: px(Margin), top: px(handTop - Gap - sheetHeight), width: px(ColumnWidth), height: px(sheetHeight) } };
}

// Whether a key opens the chat: Enter, not held, when nothing else takes the keys (typing elsewhere, the menu, a dialog)
export function opensChat(event, state) {
  return event.key === "Enter" && !event.repeat && !state.typing && !state.menu && !state.dialog;
}

const Style = `
.chat { box-sizing: border-box; display: flex; flex-direction: column; font: 15px "OS Regular", system-ui, sans-serif; color: rgb(201, 214, 245); }
.chat[hidden], .chat-button[hidden], .chat-toast[hidden], .chat form[hidden], .chat .chat-note[hidden] { display: none; }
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
/* During the game: the client's panel, scaled with the HUD (--s CSS pixels per unit) */
.chat.floating { position: fixed; z-index: 5; background: rgba(15, 33, 86, 0.98); border: calc(1px * var(--s)) solid rgb(44, 69, 136);
  border-radius: calc(14px * var(--s)); padding: calc(12px * var(--s)) calc(16px * var(--s)); font-size: calc(15px * var(--s)); }
.chat.floating .chat-head { display: flex; align-items: baseline; justify-content: space-between; font: calc(17px * var(--s)) "OS Bold", system-ui, sans-serif;
  color: #fff; padding: 0 calc(4px * var(--s)) calc(8px * var(--s)); border-bottom: 1px solid rgb(44, 69, 136); margin-bottom: calc(6px * var(--s)); }
.chat.floating .chat-head .chat-close { font-size: calc(13px * var(--s)); padding: calc(2px * var(--s)) calc(10px * var(--s)); background: rgb(26, 44, 99);
  border-color: rgb(68, 96, 159); }
.chat.floating input { border-radius: calc(10px * var(--s)); padding: calc(6px * var(--s)) calc(10px * var(--s)); }
.chat.floating button { font-size: calc(14px * var(--s)); border-radius: calc(10px * var(--s)); padding: calc(4px * var(--s)) calc(12px * var(--s)); }
.chat.docked .chat-head { display: none; }
.chat-button { position: fixed; z-index: 5; background: rgba(15, 33, 86, 0.96); border: 2px solid rgb(68, 96, 159); border-radius: 999px; color: #fff;
  font: 15px "OS Bold", system-ui, sans-serif; padding: 6px 14px; cursor: pointer; }
.chat-button .chat-unread { background: rgb(214, 74, 74); border-radius: 999px; padding: 0 7px; margin-left: 6px; font-size: 13px; }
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
  let lines = [], unread = 0, mode = "hidden", open = false, readOnly = false, placement = null, covered = false;
  const box = el("div", "chat");
  const head = el("div", "chat-head");
  const close = el("button", "chat-close", "Close");
  close.type = "button";
  head.append(el("span", null, "Chat"), close);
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
  box.append(head, list, form, note);
  box.hidden = true;
  const button = el("button", "chat-button");
  button.type = "button";
  button.hidden = true;
  const toast = el("div", "chat-toast");
  toast.hidden = true;
  document.body.append(box, button, toast);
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
  const drawButton = () => {
    button.replaceChildren(el("span", null, open ? "Close chat" : "Chat"));
    if (unread > 0 && !open) button.append(el("span", "chat-unread", unread));
  };
  // Shown as the mode and the placement say: docked in the lobby, the column's panel, or the button with its sheet
  const layout = () => {
    box.classList.toggle("docked", mode === "docked");
    box.classList.toggle("floating", mode === "floating");
    if (mode === "hidden") {
      box.hidden = button.hidden = true;
      return;
    }
    if (mode === "docked") {
      box.hidden = false;
      button.hidden = true;
      box.style.cssText = "";
      return;
    }
    if (!placement) return;
    box.style.setProperty("--s", placement.scale);
    const wasHidden = box.hidden;
    // On a phone a dialog or the end screen over the game takes the taps: the button and its sheet step aside
    const rect = placement.mode === "panel" ? placement : open && !covered ? placement.sheet : null;
    button.hidden = placement.mode === "panel" || covered;
    if (!button.hidden) {
      button.style.left = `${placement.left}px`;
      button.style.top = `${placement.top}px`;
      drawButton();
    }
    head.querySelector(".chat-close").hidden = placement.mode === "panel";
    box.hidden = !rect;
    if (rect) Object.assign(box.style, { left: `${rect.left}px`, top: `${rect.top}px`, width: `${rect.width}px`, height: `${rect.height}px` });
    if (!box.hidden && placement.mode === "panel") unread = 0;
    // Shown again: the newest lines in sight (a hidden list doesn't scroll)
    if (wasHidden && !box.hidden) list.scrollTop = list.scrollHeight;
  };

  form.addEventListener("submit", (event) => {
    event.preventDefault();
    const text = input.value.trim();
    if (!text || readOnly) return;
    send(text);
    input.value = "";
  });
  input.addEventListener("keydown", (event) => {
    // The game's keys stay out of the field; Escape leaves it (and closes the sheet)
    event.stopPropagation();
    if (event.key === "Escape") {
      input.blur();
      if (placement?.mode === "button" && mode === "floating") {
        open = false;
        layout();
      }
    }
  });
  input.addEventListener("keyup", (event) => event.stopPropagation());
  button.addEventListener("click", () => {
    open = !open;
    if (open) unread = 0;
    layout();
    if (open) input.focus();
  });
  close.addEventListener("click", () => {
    open = false;
    layout();
  });

  return {
    element: box,
    // New lines (the server's message); an announcement also shows over the screen for a while
    add(messages, backlog = false) {
      lines = mergeLines(lines, messages);
      // Lines not in sight count as unread: the compact chat's button shows how many
      if (mode === "floating" && box.hidden) unread += messages.length;
      draw();
      if (mode === "floating" && !button.hidden) drawButton();
      // Only an announcement that comes now over the screen, not one among the recent lines a page gets when it comes in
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
      unread = 0;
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
      placement = null;
      if (box.parentNode !== parent) parent.append(box);
      layout();
      list.scrollTop = list.scrollHeight;
    },
    // Over the game, where the frame's layout puts it
    // Over the game, where the frame's layout puts it; covered while a dialog or the end screen lies over the game
    float(view, dpr, isCovered = false) {
      let changed = isCovered !== covered;
      covered = isCovered;
      if (mode !== "floating") {
        const focused = document.activeElement === input;
        mode = "floating";
        document.body.append(box);
        if (focused) input.focus();
        changed = true;
      }
      const next = chatPlacement(view, dpr);
      if (JSON.stringify(next) !== JSON.stringify(placement)) {
        placement = next;
        changed = true;
      }
      if (changed) layout();
    },
    hide() {
      mode = "hidden";
      open = false;
      placement = null;
      layout();
    },
    // Enter: into the field (opening the sheet if the chat is a button)
    focus() {
      if (mode === "hidden" || readOnly || (mode === "floating" && covered)) return false;
      if (mode === "floating" && placement?.mode === "button" && !open) {
        open = true;
        unread = 0;
        layout();
      }
      input.focus();
      return true;
    },
    get typing() {
      return document.activeElement === input;
    },
    get lines() {
      return lines;
    },
  };
}

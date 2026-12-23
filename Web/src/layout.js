// Which layout a window gets, and at what scale: the client's (seat panels and the hand on the left, the log, bank and
// buttons on the right, the board between them) for every landscape window at least 500 CSS pixels high, and for a portrait
// one wherever its two columns, a board between them and its height fit at a readable size. A lower landscape window (a
// phone held sideways) takes the wide layout (the board on the left, the phone's panels in a column on the right), any
// other portrait window the phone's (a strip of seats, the board, the hand and the buttons below), each scaled so its rows
// and a board fit the window. Sizes in device pixels, scales in device pixels per HUD unit.

import { mobileRows, wideRows, MobileWidth, WideColumn, NoInsets } from "./mobile.js";

// The client's columns (Margin, ColumnWidth and a gap, both sides), the least board between them, and the height its seat
// panels and hand panel need, in HUD units
export const DesktopColumns = 2 * (20 + 380 + 8), MinBoardWidth = 300, DesktopMinHeight = 820;
// The least board the phone's layout keeps between its rows, in HUD units
export const MinBoardHeight = 260;
// The wide layout: below this height in CSS pixels a landscape window takes it, and the least it needs in HUD units (its
// column's rows from the banner to the end of the turn, and the column, the margins and the least board across)
export const WideMaxCssHeight = 500;
const wide = wideRows({ x: 0, y: 0 });
export const WideMinHeight = wide.seatsTop + wide.seatsHeight + 6 - wide.handTop, WideMinWidth = 8 + MinBoardWidth + 8 + WideColumn + 8;
// The frame around the phone's dialogs, menu and end screen is laid out 640 units wide, with room for the tallest dialog (a
// counteroffer with three answers, about 680 high). Each of them then takes a scale of its own (fittedDialogScale)
export const DialogWidth = 640, DialogMinHeight = 700;

const quarter = (x) => Math.floor(x * 4) / 4;

// The HUD is laid out for a window about 1100 pixels high and scaled to it in quarter steps (Window.cs)
export const uiScaleFor = (height) => Math.min(2, Math.max(0.75, Math.round((height / 1100) * 4) / 4));

// The layout for a window: "desktop" at the client's scale, smaller where the width or the height asks for it (never
// below the client's 0.75). A portrait window takes "mobile" instead where that would draw the HUD's text smaller than
// about 0.6 of a CSS pixel per unit (a half-wide window on a dense screen, a phone), as large as its rows and a board allow
// The phone's layouts leave room for a safe area's insets (device pixels, Discord's on a phone)
export function chooseLayout(width, height, dpr = 1, insets = NoInsets) {
  const fit = Math.min(uiScaleFor(height), quarter(width / (DesktopColumns + MinBoardWidth)), quarter(height / DesktopMinHeight));
  const innerWidth = width - insets.left - insets.right, innerHeight = height - insets.top - insets.bottom;
  if (width >= height && height / dpr < WideMaxCssHeight) return { layout: "wide", uiScale: Math.min(innerHeight / WideMinHeight, innerWidth / WideMinWidth) };
  if (width >= height) return { layout: "desktop", uiScale: Math.max(0.75, fit) };
  if (fit >= Math.max(0.75, 0.6 * dpr)) return { layout: "desktop", uiScale: fit };
  const rows = mobileRows({ x: 0, y: 0 });
  const minHeight = rows.boardTop - rows.boardBottom + MinBoardHeight;
  return { layout: "mobile", uiScale: Math.min(innerWidth / MobileWidth, innerHeight / minHeight) };
}

// The scale of that frame: 640 units across the window, less where the window is too short for the tallest dialog
export const dialogScaleFor = (width, height) => Math.min(width / DialogWidth, height / DialogMinHeight);

// Whether a layout is one of the phone's (drawn by mobile.js, its dialogs fitted one by one). A view without a layout (the
// C# client's export, which the comparison draws) is the client's
export const isPhoneLayout = (layout) => layout === "mobile" || layout === "wide";

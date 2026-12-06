// Which layout a window gets, and at what scale: the client's (seat panels and the hand on the left, the log, bank and
// buttons on the right, the board between them) wherever its two columns, a board between them and its height fit at a
// readable size, otherwise the phone's (a strip of seats, the board, the hand and the buttons below), scaled so its rows
// and a board fit the window's width and height. Sizes in device pixels, scales in device pixels per HUD unit.

import { mobileRows, MobileWidth } from "./mobile.js";

// The client's columns (Margin, ColumnWidth and a gap, both sides), the least board between them, and the height its seat
// panels and hand panel need, in HUD units
export const DesktopColumns = 2 * (20 + 380 + 8), MinBoardWidth = 300, DesktopMinHeight = 820;
// The least board the phone's layout keeps between its rows, in HUD units
export const MinBoardHeight = 260;

const quarter = (x) => Math.floor(x * 4) / 4;

// The HUD is laid out for a window about 1100 pixels high and scaled to it in quarter steps (Window.cs)
export const uiScaleFor = (height) => Math.min(2, Math.max(0.75, Math.round((height / 1100) * 4) / 4));

// The layout for a window: "desktop" at the client's scale, smaller where the width or the height asks for it, unless
// that would draw its text smaller than about 0.6 of a CSS pixel per unit (a half-wide window on a dense screen); then
// "mobile", as large as its rows and a board allow
export function chooseLayout(width, height, dpr = 1) {
  const desktop = Math.min(uiScaleFor(height), quarter(width / (DesktopColumns + MinBoardWidth)), quarter(height / DesktopMinHeight));
  if (desktop >= Math.max(0.75, 0.6 * dpr)) return { layout: "desktop", uiScale: desktop };
  const rows = mobileRows({ x: 0, y: 0 });
  const minHeight = rows.boardTop - rows.boardBottom + MinBoardHeight;
  return { layout: "mobile", uiScale: Math.min(width / MobileWidth, height / minHeight) };
}

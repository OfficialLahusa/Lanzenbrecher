// The menu, as the client draws its own (GameScreen.Menu.cs): the button at the top left or Escape opens it over the dimmed
// game, Escape goes back a page. Its pages here: the main page (continue, settings, the keys), the settings (sound effects,
// their volume, flying cards, kept in the browser by settings.js) and what the keys and the mouse do. The client's pages
// for local, hosted and joined games have no place in the browser, whose game comes from the room.

import { UIState, hitArea, block } from "./input.js";
import { drawButton } from "./hud.js";
import { Theme, Fonts, rgba, withAlpha, playerColor, drawPanel, glow, roundRectFilled, roundRect, circleFilled, drawText, textSize, textCentered } from "./theme.js";

export const MenuWidth = 520;
const MenuLabelX = 28, MenuFieldX = 230, MenuFieldWidth = 262, Margin = 20;
const v2 = (x, y) => ({ x, y });

// What the keys and the mouse do, for the keys' page
export const KeyRows = [
  ["Space", "Roll the dice, or end the turn"],
  ["1, 2, 3", "Build a road, a settlement, a city"],
  ["4", "Buy a development card"],
  ["T", "Trade with the bank or the players"],
  ["Esc", "Cancel, or open this menu"],
  ["W, A, S, D", "Move the board"],
  ["Home", "Center the board"],
  ["Mouse wheel", "Zoom the board, or scroll the log"],
  ["Right mouse button", "Drag the board"],
  ["On a phone", "One finger drags the board, two zoom it"],
  ["Double tap", "Center the board on a phone"],
];

// The emblem over the main page's title (as the client's menu and the start screen), and the room it takes
const EmblemSize = 72, EmblemSpace = 64;
let emblem = null;
export const MenuArt = { emblem: "/img/emblem.png" };

// The pages' heights (the client's: main 140 and 56 an item, settings 356 less the bots' pace this page has no use for), the
// keys' page down to its Back button
export const Heights = { main: 140 + EmblemSpace + 4 * 56, settings: 340, keys: 96 + KeyRows.length * 32 + 14 + 46 + 26 };

// Escape in the menu: the settings and the keys go back to the main page, which closes (MenuBack)
export function menuBack() {
  UIState.menu = UIState.menu === "main" ? null : "main";
}

// The sliders drawn last, which a press can grab and a drag moves (the volume)
const sliders = [];
let grabbed = null;
const sliderValue = (s, point) => Math.max(0, Math.min(1, (point.x / s.scale - s.min.x - 2) / Math.max(1, s.size.x - 4)));
export const Sliders = {
  press(point) {
    grabbed = sliders.findLast((s) => {
      const x = point.x / s.scale, y = point.y / s.scale;
      return x >= s.min.x && y >= s.min.y && x < s.min.x + s.size.x && y < s.min.y + s.size.y;
    }) ?? null;
    if (grabbed) grabbed.set(sliderValue(grabbed, point));
    return grabbed !== null;
  },
  move(point) {
    if (!grabbed) return false;
    grabbed.set(sliderValue(grabbed, point));
    return true;
  },
  release() {
    const had = grabbed !== null;
    grabbed = null;
    return had;
  },
};

// A switch with its label (GameScreen.DrawToggle): the track orange while on
function drawToggle(ctx, min, label, value, change) {
  const width = 54 + textSize(ctx, Fonts.Regular15, label).x;
  hitArea(min, v2(width, 32), () => change(!value), undefined, "view");
  roundRectFilled(ctx, min, v2(min.x + width, min.y + 32), Theme.Panel, 16);
  roundRect(ctx, min, v2(min.x + width, min.y + 32), Theme.Border, 16);
  const track = v2(min.x + 9, min.y + 8);
  roundRectFilled(ctx, track, v2(track.x + 30, track.y + 16), value ? rgba(138, 92, 0) : rgba(58, 74, 116), 8);
  circleFilled(ctx, track.x + (value ? 22 : 8), track.y + 8, 6, value ? playerColor(3) : Theme.TextMuted);
  drawText(ctx, Fonts.Regular15, min.x + 46, min.y + 6, value ? Theme.TextSoft : Theme.TextMuted, label);
}

// ImGui's slider in the client's style: a dark frame, the orange grab at the value, the value in the middle
function drawSlider(ctx, min, width, value, text, set, scale) {
  const size = v2(width, 31);
  sliders.push({ min, size, scale, set });
  const grabbedNow = grabbed && grabbed.min.x === min.x && grabbed.min.y === min.y;
  roundRectFilled(ctx, min, v2(min.x + size.x, min.y + size.y), rgba(11, 22, 64), 7);
  const grab = 10, x = min.x + 2 + value * (size.x - 4 - grab);
  roundRectFilled(ctx, v2(x, min.y + 2), v2(x + grab, min.y + size.y - 2), grabbedNow ? Theme.Highlight : playerColor(3), 7);
  textCentered(ctx, Fonts.Regular15, min.x + size.x / 2, min.y + size.y / 2, Theme.Text, text);
}

const header = (ctx, min, title, subtitle) => {
  drawText(ctx, Fonts.Bold22, min.x + MenuLabelX, min.y + 22, Theme.Text, title);
  drawText(ctx, Fonts.Regular15, min.x + MenuLabelX, min.y + 56, Theme.TextMuted, subtitle);
};
const label = (ctx, min, y, text) => drawText(ctx, Fonts.SemiBold15, min.x + MenuLabelX, min.y + y, Theme.TextSoft, text);
const back = (ctx, min, y) =>
  drawButton(ctx, v2(min.x + MenuLabelX, min.y + y), v2(140, 46), "Back", true, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold15, null, menuBack);

// The menu over everything, if open; settings are the page's (settings.js), change(settings) keeps and applies new ones
export function drawMenu(ctx, display, settings, change, scale, center = null) {
  sliders.length = 0;
  const page = UIState.menu;
  if (!page) return;
  // The whole window, so the game behind takes no clicks
  block(v2(-8, -8), v2(display.x + 16, display.y + 16));
  roundRectFilled(ctx, v2(-8, -8), v2(display.x + 8, display.y + 8), withAlpha(Theme.Background, 0.78), 0);
  const height = Heights[page] ?? Heights.main;
  const min = v2(Math.round((display.x - MenuWidth) / 2), Math.round(Math.max(Margin, (display.y - height) / 2 - 20)));
  const max = v2(min.x + MenuWidth, min.y + height);
  glow(ctx, min, max, Theme.BorderLight, 16, 0.8);
  drawPanel(ctx, min, max, Theme.BorderLight, 16, rgba(15, 33, 86, 250), 2);

  if (page === "settings") {
    header(ctx, min, "Settings", "Kept in this browser, in effect at once.");
    drawToggle(ctx, v2(min.x + MenuLabelX, min.y + 96), "Sound effects", settings.sounds, (on) => change({ ...settings, sounds: on }));
    label(ctx, min, 148, "Volume");
    drawSlider(ctx, v2(min.x + MenuFieldX, min.y + 144), MenuFieldWidth, settings.volume, `${Math.round(settings.volume * 100)}%`,
      (volume) => change({ ...settings, volume }), scale);
    drawToggle(ctx, v2(min.x + MenuLabelX, min.y + 188), "Flying cards", settings.flying, (on) => change({ ...settings, flying: on }));
    drawToggle(ctx, v2(min.x + MenuLabelX, min.y + 232), "Hide the game's code", settings.hideCode, (on) => change({ ...settings, hideCode: on }));
    back(ctx, min, 276);
    return;
  }
  if (page === "keys") {
    header(ctx, min, "Keys and mouse", "What they do in a game.");
    KeyRows.forEach(([keys, what], i) => {
      const y = min.y + 96 + i * 32;
      drawText(ctx, Fonts.SemiBold15, min.x + MenuLabelX, y, Theme.TextSoft, keys);
      drawText(ctx, Fonts.Regular15, min.x + MenuLabelX + 180, y, Theme.TextMuted, what);
    });
    back(ctx, min, 96 + KeyRows.length * 32 + 14);
    return;
  }
  // The emblem, once its image has come (the first frames of the menu may draw without it)
  if (!emblem && typeof Image !== "undefined") {
    emblem = new Image();
    emblem.src = MenuArt.emblem;
  }
  if (emblem?.complete && emblem.naturalWidth > 0) ctx.drawImage(emblem, min.x + (MenuWidth - EmblemSize) / 2, min.y + 22, EmblemSize, EmblemSize);
  textCentered(ctx, Fonts.ExtraBold36, min.x + MenuWidth / 2, min.y + 54 + EmblemSpace, Theme.Text, "Lanzenbrecher");
  textCentered(ctx, Fonts.Regular15, min.x + MenuWidth / 2, min.y + 94 + EmblemSpace, Theme.TextMuted, "Simulator and AI agent sandbox");
  let y = 126 + EmblemSpace;
  const item = (text, action, primary = false) => {
    drawButton(ctx, v2(min.x + (MenuWidth - 360) / 2, min.y + y), v2(360, 46), text, true, primary ? Theme.Accent : Theme.PanelRaised,
      primary ? Theme.AccentBorder : Theme.BorderLight, Fonts.Bold17, null, action);
    y += 56;
  };
  item("Continue", () => { UIState.menu = null; }, true);
  item("Settings", () => { UIState.menu = "settings"; });
  item("Keys and mouse", () => { UIState.menu = "keys"; });
  item("Center the board", () => {
    UIState.menu = null;
    center?.();
  });
}

// The web client's entry: loads the fonts and the atlas, then draws a view (the JSON the client writes with --export-view,
// later the server's) the way the client draws its frame: the board through the map view, the dice, then the HUD scaled by
// the UI scale. ?view=URL draws that view once (the comparison with the client's screenshots).

import { loadAtlas } from "./atlas.js";
import { loadFonts, UI, css } from "./theme.js";
import { drawBoard } from "./board.js";
import { drawHUD, drawDice } from "./hud.js";

const Background = { r: 8, g: 25, b: 75, a: 255 };

export function drawFrame(canvas, view) {
  const [width, height] = view.display;
  canvas.width = width;
  canvas.height = height;
  canvas.style.width = `${width}px`;
  canvas.style.height = `${height}px`;
  const ctx = canvas.getContext("2d");
  ctx.setTransform(1, 0, 0, 1, 0, 0);
  ctx.fillStyle = css(Background);
  ctx.fillRect(0, 0, width, height);

  drawBoard(ctx, view);
  drawDice(ctx, view);

  UI.scale = view.uiScale;
  ctx.setTransform(UI.scale, 0, 0, UI.scale, 0, 0);
  drawHUD(ctx, view, { x: width / UI.scale, y: height / UI.scale });
}

async function main() {
  const params = new URLSearchParams(location.search);
  const res = params.get("res") ?? "res";
  await Promise.all([loadFonts(res), loadAtlas(res)]);
  const viewUrl = params.get("view");
  if (!viewUrl) return;
  const view = await (await fetch(viewUrl)).json();
  drawFrame(document.getElementById("screen"), view);
  // For screenshots: the frame is complete
  document.body.dataset.drawn = "true";
}

main();

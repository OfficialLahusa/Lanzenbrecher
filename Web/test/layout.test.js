// Which layout a window gets (layout.js): the client's where it fits at a readable size, the phone's otherwise, which then
// keeps its rows and a board within the window's height too.
import { test } from "node:test";
import assert from "node:assert/strict";
import { chooseLayout, uiScaleFor, MinBoardHeight, DesktopMinHeight, dialogScaleFor, DialogMinHeight } from "../src/layout.js";
import { mobileRows } from "../src/mobile.js";

test("the client's sizes keep the client's layout and scale (the parity check's)", () => {
  assert.deepEqual(chooseLayout(1920, 1080), { layout: "desktop", uiScale: 1 });
  assert.deepEqual(chooseLayout(2560, 1369), { layout: "desktop", uiScale: 1.25 });
  assert.equal(uiScaleFor(1080), 1);
  // A laptop at 150 % and a small window keep it too, at the smallest scale where needed
  assert.deepEqual(chooseLayout(1920, 1080, 1.5), { layout: "desktop", uiScale: 1 });
  assert.deepEqual(chooseLayout(1366, 768), { layout: "desktop", uiScale: 0.75 });
});

test("a narrow window takes a smaller desktop scale before it takes the phone's layout", () => {
  // 1300 wide, tall: the height asks for 1.25, the columns and a board fit only at 1
  assert.deepEqual(chooseLayout(1300, 1400), { layout: "desktop", uiScale: 1 });
  // Wide but short: the client's smallest scale
  assert.deepEqual(chooseLayout(2560, 900), { layout: "desktop", uiScale: 0.75 });
});

test("a half-wide window on a dense screen and a phone get the phone's layout, its rows and board within the window", () => {
  for (const [w, h, dpr] of [[1272, 1303, 2], [1170, 2532, 3], [960, 1080, 2]]) {
    const { layout, uiScale } = chooseLayout(w, h, dpr);
    assert.equal(layout, "mobile", `${w}x${h}`);
    const rows = mobileRows({ x: w / uiScale, y: h / uiScale });
    assert.ok(rows.boardBottom - rows.boardTop >= MinBoardHeight - 1e-9, `${w}x${h}: board ${rows.boardBottom - rows.boardTop}`);
    assert.ok(w / uiScale >= 400 - 1e-9, `${w}x${h}: as wide as a phone at least`);
  }
  // A phone keeps the width's scale, as before
  assert.equal(chooseLayout(1170, 2532, 3).uiScale, 1170 / 400);
  // The half-wide window of the report: the height decides
  const half = chooseLayout(1272, 1303, 2);
  assert.ok(half.uiScale < 1272 / 400);
  assert.ok(DesktopMinHeight > 0);
});

test("a landscape window keeps the client's layout however short, and the phone's dialogs fit the window's height", () => {
  // A maximized browser on a laptop at 150 %, a short window, a phone turned sideways
  for (const [w, h, dpr] of [[1920, 880, 1.5], [900, 500, 1], [2532, 1020, 3]]) assert.equal(chooseLayout(w, h, dpr).layout, "desktop", `${w}x${h}`);
  assert.equal(chooseLayout(900, 500).uiScale, 0.75);
  // The tallest dialog fits: 640 units across a phone, fewer where the window is short
  assert.equal(dialogScaleFor(1170, 2532), 1170 / 640);
  const squat = dialogScaleFor(1272, 1303);
  assert.ok(1303 / squat >= DialogMinHeight - 1e-9 && 1272 / squat >= 640 - 1e-9);
});

test("positions round halves to the even neighbor as .NET does, everything else to the nearest", async () => {
  const { roundEven } = await import("../src/theme.js");
  assert.deepEqual([12.5, 13.5, 0.5, 1.5, -12.5, -13.5].map(roundEven), [12, 14, 0, 2, -12, -14]);
  assert.deepEqual([12.4, 12.6, -0.4, 3.75, 10 * 1.25].map(roundEven), [12, 13, -0, 4, 12]);
});

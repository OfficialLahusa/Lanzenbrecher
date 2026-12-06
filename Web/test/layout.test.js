// Which layout a window gets (layout.js): the client's where it fits at a readable size, the phone's otherwise, which then
// keeps its rows and a board within the window's height too.
import { test } from "node:test";
import assert from "node:assert/strict";
import { chooseLayout, uiScaleFor, MinBoardHeight, DesktopMinHeight } from "../src/layout.js";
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
  for (const [w, h, dpr] of [[1272, 1303, 2], [1170, 2532, 3], [900, 500, 1], [960, 1080, 2]]) {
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

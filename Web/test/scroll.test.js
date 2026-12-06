// The HUD's scrollable areas (scroll.js): the log with its scrollbar on the desktop and the log sheet on the phone, as the
// client's ImGui child window scrolls. Points are in device pixels, areas in HUD units at their UI scale. Run with: npm test
// (in Web/)

import { test } from "node:test";
import assert from "node:assert/strict";
import { createScrolls } from "../src/scroll.js";

const v2 = (x, y) => ({ x, y });
// A log 200 units high at scale 2 (device pixels are twice the HUD's units), 500 units of lines
const frame = (scrolls, { content = 500, lines = 25, scale = 2 } = {}) => {
  scrolls.beginFrame();
  return scrolls.area("log", v2(100, 100), v2(300, 200), content, lines, scale);
};
const at = (x, y, scale = 2) => ({ x: x * scale, y: y * scale });

test("an area starts at its end, and one whose lines fit doesn't move", () => {
  const scrolls = createScrolls();
  assert.equal(frame(scrolls), 300);
  const fits = createScrolls();
  assert.equal(frame(fits, { content: 150 }), 0);
  assert.equal(fits.wheel(at(150, 150), -75), true);
  assert.equal(frame(fits, { content: 150 }), 0);
});

test("the wheel scrolls the area under the mouse, within its ends, and leaves the rest of the page alone", () => {
  const scrolls = createScrolls();
  frame(scrolls);
  assert.equal(scrolls.wheel(at(150, 150), -75), true);
  assert.equal(frame(scrolls), 225);
  scrolls.wheel(at(150, 150), -1000);
  assert.equal(frame(scrolls), 0);
  assert.equal(scrolls.wheel(at(50, 150), 75), false);
  assert.equal(frame(scrolls), 0);
});

test("new lines bring the view to the end, even when it was scrolled up, and back at the end it stays there", () => {
  const scrolls = createScrolls();
  frame(scrolls);
  scrolls.wheel(at(150, 150), -150);
  assert.equal(frame(scrolls), 150);
  assert.equal(frame(scrolls, { content: 520, lines: 26 }), 320);
  // Scrolled down to the end by hand: the next lines keep it there
  scrolls.wheel(at(150, 150), -50);
  scrolls.wheel(at(150, 150), 500);
  assert.equal(frame(scrolls, { content: 540, lines: 27 }), 340);
});

test("the scrollbar's grab drags the view, and a press on its track jumps there first", () => {
  const scrolls = createScrolls();
  frame(scrolls);
  // A track of 194 units with a grab of 50: 144 units of travel for 300 of scrolling
  scrolls.bar("log", v2(386, 103), v2(8, 194), 50);
  // The grab sits at the bottom (the view is at the end): press it and drag up by 72 units, half the travel
  assert.equal(scrolls.press(at(390, 290)), true);
  assert.equal(scrolls.move(at(390, 218)), true);
  assert.equal(frame(scrolls), 150);
  scrolls.release();
  assert.equal(scrolls.move(at(390, 100)), false);
  // A press on the track's top puts the grab's middle there: as far up as it goes
  scrolls.bar("log", v2(386, 103), v2(8, 194), 50);
  scrolls.press(at(390, 104));
  assert.equal(frame(scrolls), 0);
  scrolls.release();
});

test("a finger drags the view the way it moves, and only a real drag swallows the tap", () => {
  const scrolls = createScrolls();
  frame(scrolls);
  scrolls.wheel(at(150, 150), -300);
  assert.equal(frame(scrolls), 0);
  assert.equal(scrolls.press(at(150, 250), true), true);
  // The finger moves up by 40 units: the lines follow it, the view goes 40 further down
  scrolls.move(at(150, 210));
  assert.equal(frame(scrolls), 40);
  assert.deepEqual(scrolls.release(), { moved: true });
  scrolls.press(at(150, 250), true);
  scrolls.move(at(150, 249));
  assert.deepEqual(scrolls.release(), { moved: false });
  // A finger outside every area scrolls nothing
  assert.equal(scrolls.press(at(10, 10), true), false);
});

test("of two areas over each other, the one drawn last scrolls", () => {
  const scrolls = createScrolls();
  scrolls.beginFrame();
  scrolls.area("log", v2(100, 100), v2(300, 200), 500, 25, 2);
  scrolls.area("sheet", v2(150, 150), v2(100, 100), 400, 20, 2);
  scrolls.wheel(at(160, 160), -100);
  scrolls.beginFrame();
  assert.equal(scrolls.area("log", v2(100, 100), v2(300, 200), 500, 25, 2), 300);
  assert.equal(scrolls.area("sheet", v2(150, 150), v2(100, 100), 400, 20, 2), 200);
});

test("a window that changes its size keeps a view at the end there, and a scrolled view within the new end", () => {
  const scrolls = createScrolls();
  const sized = (height) => {
    scrolls.beginFrame();
    return scrolls.area("log", v2(100, 100), v2(300, height), 500, 25, 2);
  };
  sized(200);
  // Scrolled to the end by hand, then the log gets shorter: the view follows the new end
  scrolls.wheel(at(150, 150), -50);
  scrolls.wheel(at(150, 150), 500);
  assert.equal(sized(100), 400);
  // Scrolled up to 350, then the log gets taller: the view can't start below the new end
  scrolls.wheel(at(150, 150), -50);
  assert.equal(sized(100), 350);
  assert.equal(sized(300), 200);
});

test("what is drawn over an area takes the wheel and the finger, and the tap's slop grows with the pixel ratio", () => {
  // The page's input: two items drawn after the area's mark, one of them (a dialog) over the area's middle
  let items = 3, over = null, ratio = 1;
  const scrolls = createScrolls({
    mark: () => items,
    covered: (mark, point) => mark < items && over != null && point.y >= over.top && point.y < over.bottom,
    slop: () => ratio,
  });
  const frame = () => {
    scrolls.beginFrame();
    return scrolls.area("log", { x: 0, y: 0 }, { x: 100, y: 100 }, 400, 20, 1);
  };
  frame();
  items = 5;
  over = { top: 40, bottom: 60 };
  assert.ok(!scrolls.wheel({ x: 50, y: 50 }, 30), "the dialog takes the wheel");
  assert.ok(!scrolls.press({ x: 50, y: 50 }, true), "and the finger");
  assert.ok(scrolls.wheel({ x: 50, y: 10 }, 30), "beside it the log scrolls");
  // A wobble of 6 device pixels at a ratio of 3 is still a tap
  ratio = 3;
  assert.ok(scrolls.press({ x: 50, y: 10 }, true));
  scrolls.move({ x: 50, y: 16 });
  assert.equal(scrolls.release().moved, false);
  assert.ok(scrolls.press({ x: 50, y: 10 }, true));
  scrolls.move({ x: 50, y: 30 });
  assert.equal(scrolls.release().moved, true);
});

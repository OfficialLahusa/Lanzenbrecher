// The HUD's scrollable areas: the log on the desktop (as the client's ImGui child window, with its scrollbar) and the log
// sheet on the phone. The HUD registers each area while it draws and gets back how far down its view starts. The mouse
// wheel, the scrollbar's grab and a finger move that view. New lines bring it to the end, as the client's log jumps to
// them, and an area scrolled back to its end stays there. Points are in device pixels, areas in HUD units at their UI
// scale. No DOM or canvas here, so node --test checks it.

// A finger that moves less than this (CSS pixels, times the device's pixel ratio) taps instead of dragging
const TapSlop = 6;

// The page's input tells what lies over an area: mark() numbers the input items drawn so far when an area registers,
// covered(mark, point) says whether an item drawn after that holds the point (a dialog or the menu over the log), which
// then takes the wheel and the press. slop() is the device's pixel ratio
export function createScrolls({ mark = () => 0, covered = () => false, slop = () => 1 } = {}) {
  // Per area: where its view starts (null: at the end) and how many lines it had
  const states = new Map();
  // The areas of the frame drawn last, in the order drawn (the last one lies on top)
  let areas = [];
  let drag = null;

  const clamp = (value, max) => Math.min(Math.max(value, 0), max);
  const holds = (area, rect, point) => {
    const x = point.x / area.scale, y = point.y / area.scale;
    return x >= rect.min.x && y >= rect.min.y && x < rect.min.x + rect.size.x && y < rect.min.y + rect.size.y;
  };
  // The area under a point, unless something drawn after it lies there
  const areaAt = (point) => {
    const area = areas.findLast((a) => holds(a, a, point)) ?? null;
    return area && !covered(area.mark, point) ? area : null;
  };
  // A view moved to an offset: at the end it sticks there
  const setOffset = (id, offset, max) => {
    states.get(id).offset = offset >= max ? null : offset;
  };

  return {
    beginFrame() {
      areas = [];
    },

    // An area drawn this frame: its rect (HUD units), the height of all its content, how many lines that is (a change
    // brings the view to the end) and its UI scale. Returns where its view starts, from 0 to the content's overhang
    area(id, min, size, content, lines, scale) {
      const state = states.get(id) ?? { offset: null, lines };
      states.set(id, state);
      if (lines !== state.lines) {
        state.lines = lines;
        state.offset = null;
      }
      const max = Math.max(0, content - size.y);
      const offset = state.offset === null ? max : clamp(state.offset, max);
      areas.push({ id, min, size, scale, max, offset, bar: null, mark: mark() });
      return offset;
    },

    // The area's scrollbar this frame: the track the grab travels in (HUD units) and the grab's length
    bar(id, min, size, grab) {
      const area = areas.findLast((a) => a.id === id);
      if (area) area.bar = { min, size, grab };
    },

    // The mouse wheel at a point, dy in HUD units (positive: further down). Whether an area took it (one whose lines
    // fit takes it too, so it never reaches what lies under it)
    wheel(point, dy) {
      const area = areaAt(point);
      if (!area) return false;
      setOffset(area.id, clamp(area.offset + dy, area.max), area.max);
      return true;
    },

    // A press: on a scrollbar it grabs the grab (on its track the grab jumps there first, centered), with a finger
    // anywhere in an area it starts a drag. Whether it was taken
    press(point, touch = false) {
      const withBar = areas.findLast((a) => a.bar && a.max > 0 && holds(a, a.bar, point) && !covered(a.mark, point));
      if (withBar && !touch) {
        const { bar } = withBar;
        const travel = bar.size.y - bar.grab;
        const y = point.y / withBar.scale;
        const grabTop = bar.min.y + travel * (withBar.offset / withBar.max);
        let start = withBar.offset;
        if (y < grabTop || y > grabTop + bar.grab) {
          start = clamp(((y - bar.min.y - bar.grab / 2) / travel) * withBar.max, withBar.max);
          setOffset(withBar.id, start, withBar.max);
        }
        drag = { id: withBar.id, y: point.y, start, max: withBar.max, scale: withBar.scale, perUnit: withBar.max / travel, moved: false };
        return true;
      }
      if (!touch) return false;
      const area = areaAt(point);
      if (!area) return false;
      // A finger moves the lines with it: up means further down
      drag = { id: area.id, y: point.y, start: area.offset, max: area.max, scale: area.scale, perUnit: -1, moved: false };
      return true;
    },

    // The pointer moved: whether a drag moved a view
    move(point) {
      if (!drag) return false;
      if (Math.abs(point.y - drag.y) >= TapSlop * slop()) drag.moved = true;
      const dy = (point.y - drag.y) / drag.scale;
      setOffset(drag.id, clamp(drag.start + dy * drag.perUnit, drag.max), drag.max);
      return true;
    },

    // The pointer let go. moved: whether it dragged (then the tap that follows does nothing else)
    release() {
      const moved = drag?.moved ?? false;
      drag = null;
      return { moved };
    },
  };
}

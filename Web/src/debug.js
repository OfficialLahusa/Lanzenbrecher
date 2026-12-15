// The page's switches for tests and comparisons: ?selftest (the page plays its seat itself, =touch with a finger), ?view=URL
// (an exported view drawn once, with &live played through the game's code), ?res=URL (fonts and atlas from elsewhere),
// ?ss=N (text supersampling), ?mobile=W,H and ?window=W,H[,DPR] (an exported view at that size), ?perf (the frames' counts
// and times in a corner). They work only where nobody else's link can bring them: on this computer's own server, or on a
// test server whose configuration turns them on (WebDebug, as "debug" in the page's config). Through a room's link on the
// public address they would let anyone play a friend's seat at random or draw a fake screen on the real address. A view
// and the resources come from the page's own origin only, the supersampling stays between 1 and 4.

// The names under which the page runs on this computer
const LocalHosts = ["localhost", "127.0.0.1", "[::1]"];

const None = { allowed: false, selftest: null, view: null, live: false, res: null, ss: null, mobile: null, window: null, perf: false };

// location: the page's (href, origin, hostname, search), config: the server's page config
export function debugSwitches(location, config) {
  const allowed = config?.debug === true || LocalHosts.includes(location.hostname);
  if (!allowed) return None;
  const params = new URLSearchParams(location.search);
  // A URL of the page's own origin, as an absolute one, or null
  const own = (value) => {
    if (value == null || value === "") return null;
    try {
      const url = new URL(value, location.href);
      return url.origin === location.origin ? url.href : null;
    } catch {
      return null;
    }
  };
  // Two numbers (or three with the window's device scale), each above 0
  const size = (value, most) => {
    if (value == null) return null;
    const parts = value.split(",").map(Number);
    return parts.length >= 2 && parts.length <= most && parts.every((n) => Number.isFinite(n) && n > 0) ? parts : null;
  };
  const ssText = params.get("ss");
  const ss = ssText == null || ssText.trim() === "" || !Number.isFinite(Number(ssText)) ? null : Math.min(4, Math.max(1, Number(ssText)));
  const view = own(params.get("view"));
  return {
    allowed,
    selftest: params.has("selftest") ? (params.get("selftest") === "touch" ? "touch" : "mouse") : null,
    view,
    live: view != null && params.has("live"),
    res: own(params.get("res")),
    ss,
    mobile: size(params.get("mobile"), 2),
    window: size(params.get("window"), 3),
    // The frames' counts and times over the game (frames.js), for measuring on a phone
    perf: params.has("perf"),
  };
}

// The address a joined room's page shows: its link with only its own flag (an admin's unseen watch, or a watch link), so
// nothing else a link brought stays for a reload
export function roomAddress(code, { ticket = null, watch = false } = {}) {
  return `/${code}${ticket ? "?unseen" : watch ? "?watch" : ""}`;
}

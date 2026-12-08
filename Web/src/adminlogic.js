// The admins' list of past games, without the page: a game's length, its seats with who played them (while the match log
// keeps the names), its result, how it ended, the save file's name, and the moves' lines (WebView.LogView's JSON) as rows
// of colored parts. admin.js draws them.

export const SeatColors = ["Blue", "Red", "Green", "Orange"];

const EndLabels = {
  running: "Running",
  finished: "Finished",
  abandoned: "Left before the end",
  admin: "Closed by an admin",
  stopped: "Server stopped",
  interrupted: "Server went down",
};

// A game's length: to its end, to now while it runs, or to its last save if it went down with the server
export function duration(game, now = Date.now()) {
  const end = game.ended ? Date.parse(game.ended) : game.end === "running" ? now : Date.parse(game.updated);
  const minutes = Math.floor((end - Date.parse(game.started)) / 60000);
  if (minutes < 1) return "under 1 min";
  if (minutes < 60) return `${minutes} min`;
  return `${Math.floor(minutes / 60)} h ${String(minutes % 60).padStart(2, "0")} min`;
}

// Each seat: its color, and who played it (the player's name while the log keeps it, "Player" after; a bot by its level)
export function seatLabels(game) {
  return game.seats.map((kind, seat) => {
    const player = game.players?.find((p) => p.seat === seat);
    const who = kind === "Human" ? player?.name ?? "Player" : kind;
    return { seat, color: SeatColors[seat], who, discord: Boolean(kind === "Human" && player?.discord) };
  });
}

export function resultText(game) {
  if (game.winner !== null && game.winner !== undefined) {
    const rounds = `${game.rounds} round${game.rounds === 1 ? "" : "s"}`;
    return `${SeatColors[game.winner]} won with ${game.points[game.winner]} in ${rounds}`;
  }
  return `Round ${game.rounds}, points ${game.points.join(", ")}`;
}

export function endLabel(game) {
  return EndLabels[game.end] ?? game.end;
}

export function saveFileName(id) {
  return `lanzenbrecher-${id}.yaml`;
}

// A color of the log's JSON ([r, g, b, a] with a out of 255) for CSS
export function cssColor(rgba) {
  if (!Array.isArray(rgba)) return "inherit";
  const [r, g, b, a = 255] = rgba;
  return `rgba(${r}, ${g}, ${b}, ${Math.round((a / 255) * 100) / 100})`;
}

// The log's lines as rows: a round's header as a heading, a sentence as its colored parts, a wrapped line as one part;
// the separators between rounds are left to the headings
export function logRows(lines) {
  const rows = [];
  for (const line of lines) {
    if (line.separator) continue;
    if (line.segments) rows.push({ heading: false, parts: line.segments.map(([text, color]) => [text, cssColor(color)]) });
    else if (line.wrapped !== undefined) rows.push({ heading: /^Round \d+$/.test(line.wrapped), parts: [[line.wrapped, cssColor(line.color)]] });
  }
  return rows;
}

// The server process in a line: its memory in use, the GC's heap and what it holds, how long it runs, and the .NET it runs
// on (a release carries its own, so this says when one with a newer patch is due)
export function serverText(server) {
  const size = (mb) => (mb >= 1024 ? `${(mb / 1024).toFixed(1)} GB` : `${Math.round(mb)} MB`);
  const minutes = Math.round(server.uptimeMinutes);
  const up = minutes < 60 ? `${minutes} min` : `${Math.floor(minutes / 60)} h ${String(minutes % 60).padStart(2, "0")} min`;
  const runtime = server.runtime ? `, .NET ${server.runtime}` : "";
  return `${size(server.memoryMB)} in use (GC heap ${size(server.gcHeapMB)}, ${size(server.gcCommittedMB)} committed), up ${up}${runtime}`;
}

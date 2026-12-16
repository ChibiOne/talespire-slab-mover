// Slab Mover panel: the controls for the Slab Mover plugin, which does the work inside TaleSpire.
// The plugin listens on 127.0.0.1 and writes its port and token into connection.js (window.SLAB_MOVER) at startup.

const link = window.SLAB_MOVER || null;
const base = link ? `http://127.0.0.1:${link.port}` : null;
const $ = (id) => document.getElementById(id);

let state = null;
let shown = "";          // the lists as last drawn, so typing in a rename box is not wiped by a redraw
let renaming = null;     // the ship being renamed, if any
let deleteArmedUntil = 0;

async function poll() {
  if (!base) {
    need("The Slab Mover plugin has not run yet. Start TaleSpire with r2modman's \"Start modded\", then reopen this panel.");
    return;
  }
  try {
    const r = await fetch(`${base}/state?token=${encodeURIComponent(link.token)}`, { cache: "no-store" });
    if (!r.ok) throw new Error(r.status === 403 ? "the panel's token is old: reopen this panel" : `answer ${r.status}`);
    state = await r.json();
    setStatus(`plugin ${state.version}`, "ok");
    render();
  } catch (e) {
    setStatus("no plugin", "bad");
    need(`Cannot reach the Slab Mover plugin (${e.message}). Is TaleSpire started with r2modman's "Start modded"?`);
  }
}

async function send(op, extra = {}) {
  if (!base) return;
  // show "working" at once; the poll after the answer puts the real state back
  if (state && ["move", "copy", "delete", "nudge", "undo", "place"].includes(op)) {
    state = { ...state, busy: true };
    render();
  }
  try {
    // text/plain keeps it a simple request (no preflight)
    const r = await fetch(`${base}/cmd`, {
      method: "POST",
      headers: { "content-type": "text/plain" },
      body: JSON.stringify({ token: link.token, op, ...extra }),
    });
    const answer = await r.json();
    if (answer.message) flash(answer.message);
  } catch (e) {
    flash(`The plugin did not answer (${e.message}).`);
  }
  poll();
}

function setStatus(text, kind) {
  const s = $("status");
  s.textContent = text;
  s.className = `status ${kind || ""}`;
}

function need(text) {
  $("main").hidden = true;
  $("needs").hidden = false;
  $("needs").textContent = text;
}

let flashTimer = 0;
function flash(text) {
  const m = $("message");
  m.textContent = text;
  m.hidden = !text;
  clearTimeout(flashTimer);
  flashTimer = setTimeout(() => { if (!state || !state.message) m.hidden = true; }, 10000);
}

function render() {
  if (!state.board) return need("Open a board to name and move its ships.");
  if (!state.gm) return need("Slab Mover is for the GM, in GM mode.");
  $("needs").hidden = true;
  $("main").hidden = false;
  if (state.message) flash(state.message);

  const lists = JSON.stringify([state.ships, state.library, state.selected, state.busy]);
  if (lists !== shown && !renaming) {
    shown = lists;
    drawShips();
    drawLibrary();
  }

  const sel = state.selected;
  $("selected").hidden = !sel;
  if (sel) {
    $("sel-name").textContent = sel;
    $("sel-count").textContent = `${state.lit} pieces lit` + (state.missing ? `, ${state.missing} not found` : "");
    $("nudge-hint").textContent = `Nudge: ${state.nudge} tile${state.nudge === 1 ? "" : "s"} sideways, ${state.rise} up/down. Hold to keep going.`;
    $("undo").disabled = !state.canUndo || state.busy;
    const turn = $("turn-text");
    turn.replaceChildren();
    const over = state.speed > 0 && state.moved > state.speed + 0.01;
    turn.parentElement.classList.toggle("over", over);
    if (state.moved === 0 && state.path === 0) turn.textContent = "Not moved this turn";
    else {
      turn.append("Moved ", Object.assign(document.createElement("b"), { textContent: `${state.moved} ${state.unit}` }));
      if (state.speed > 0) turn.append(` of ${state.speed}` + (over ? " (over!)" : ""));
      if (state.path > state.moved + 0.5) turn.append(` · path ${state.path}`);
    }
    $("unit").textContent = state.unit;
    if (document.activeElement !== $("speed")) $("speed").value = state.speed || "";
    const steer = $("steer");
    steer.classList.toggle("on", state.steering);
    steer.textContent = state.steering ? `Steering: WASD, PgUp/PgDn (click or ${state.steerKey} to stop)` : `Steer with WASD (${state.steerKey})`;
    for (const b of document.querySelectorAll("#selected [data-op=move], #selected [data-op=copy], #delete")) b.disabled = state.busy;
  }
  $("name-paste").textContent = state.indexNext ? `Waiting for a paste: ${state.indexNext} (click to cancel)` : "Name the next paste";
  $("from-box").disabled = !state.boxReady;
  $("from-box").title = state.boxReady ? "Make a ship of what the game's selection box holds" : "Draw a box round the ship with the game's selection tool first";
}

function drawShips() {
  const ul = $("ships");
  ul.replaceChildren();
  $("no-ships").hidden = state.ships.length > 0;
  for (const ship of state.ships) {
    const li = document.createElement("li");
    const pick = button(ship.name, ship.name === state.selected ? "deselect" : "select", { name: ship.name }, "name");
    pick.classList.toggle("on", ship.name === state.selected);
    pick.append(Object.assign(document.createElement("small"), { textContent: ship.pieces }));
    const rename = button("✎", null, null, "small");
    rename.title = "Rename";
    rename.onclick = () => startRename(li, ship.name);
    const forget = button("✕", "forget", { name: ship.name }, "small");
    forget.title = "Forget this ship here (its pieces stay on the board; the library copy stays)";
    li.append(pick, rename, forget);
    ul.append(li);
  }
}

function drawLibrary() {
  const ul = $("library");
  ul.replaceChildren();
  $("no-library").hidden = state.library.length > 0;
  for (const saved of state.library) {
    const li = document.createElement("li");
    const place = button(saved.name, "place", { name: saved.name }, "name");
    place.title = "Place it on this board (it arrives named and indexed)";
    place.disabled = state.busy;
    place.append(Object.assign(document.createElement("small"), { textContent: saved.pieces }));
    const remove = button("✕", null, null, "small");
    remove.title = "Take it out of the library (click twice)";
    remove.onclick = () => {
      if (remove.classList.contains("armed")) return send("unsave", { name: saved.name });
      remove.classList.add("armed", "danger");
      setTimeout(() => remove.classList.remove("armed", "danger"), 3000);
    };
    li.append(place, remove);
    ul.append(li);
  }
}

function startRename(li, name) {
  renaming = name;
  const input = Object.assign(document.createElement("input"), { type: "text", value: name, maxLength: 60 });
  let finished = false;
  const done = (commit) => {
    if (finished) return;
    finished = true;
    const to = input.value.trim();
    renaming = null;
    shown = "";
    if (commit && to && to !== name) send("rename", { name, newName: to });
    else poll();
  };
  input.onkeydown = (e) => {
    if (e.key === "Enter") done(true);
    if (e.key === "Escape") done(false);
  };
  input.onblur = () => done(true);
  li.replaceChildren(input);
  input.focus();
  input.select();
}

function button(text, op, extra, cls) {
  const b = document.createElement("button");
  b.textContent = text;
  if (cls) b.className = cls;
  if (op) b.onclick = () => send(op, extra || {});
  return b;
}

// fixed buttons
for (const b of document.querySelectorAll("[data-op]")) b.onclick = () => send(b.dataset.op);
$("from-box").onclick = () => send("fromBox", { name: $("new-name").value });
$("name-paste").onclick = () => send("namePaste", { name: $("new-name").value });
$("delete").onclick = () => {
  if (Date.now() < deleteArmedUntil) {
    deleteArmedUntil = 0;
    $("delete").classList.remove("armed");
    $("delete").textContent = "Delete";
    return send("delete");
  }
  deleteArmedUntil = Date.now() + 3000;
  $("delete").classList.add("armed");
  $("delete").textContent = "Sure? Click again";
  setTimeout(() => {
    $("delete").classList.remove("armed");
    $("delete").textContent = "Delete";
  }, 3000);
};

$("steer").onclick = () => send("steer");
$("speed").onchange = () => send("speed", { x: Number($("speed").value) || 0 });
$("speed").onkeydown = (e) => { if (e.key === "Enter") $("speed").blur(); };

// nudges: once on press, then again while held (only when the last one has landed, so the ship keeps pace)
for (const b of document.querySelectorAll("[data-nudge]")) {
  const [x, y, z] = b.dataset.nudge.split(",").map(Number);
  let timer = 0;
  const stop = () => clearInterval(timer);
  b.onpointerdown = () => {
    send("nudge", { x, y, z });
    stop();
    timer = setInterval(() => { if (state && !state.busy) send("nudge", { x, y, z }); }, 150);
  };
  b.onpointerup = stop;
  b.onpointerleave = stop;
}

poll();
setInterval(poll, 500);

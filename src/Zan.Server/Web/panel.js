"use strict";
// Names, notes and versions come from other people. Everything goes into the page as text, never as HTML.

const $ = id => document.getElementById(id);
const main = $("main");
let me = { signedIn: false };
let timer = 0, visit = 0, range = 7;

function h(tag, props, ...children) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(props || {})) {
    if (v === null || v === undefined || v === false) continue;
    if (k.startsWith("on")) el.addEventListener(k.slice(2), v);
    else if (k === "class") el.className = v;
    else if (k === "value") el.value = v;
    else el.setAttribute(k, v === true ? "" : v);
  }
  el.append(...children.flat(9).filter(c => c !== null && c !== undefined && c !== false));
  return el;
}
function s(tag, attrs, text) {
  const el = document.createElementNS("http://www.w3.org/2000/svg", tag);
  for (const [k, v] of Object.entries(attrs)) el.setAttribute(k, v);
  if (text !== undefined) el.textContent = text;
  return el;
}

// ---- Talking to the server ----

async function get(path) {
  const r = await fetch("/api/web/" + path);
  if (r.status === 401) { me = { signedIn: false }; show(); throw new Error("signed out"); }
  const answer = await r.json().catch(() => ({}));
  if (!r.ok) throw new Error(answer.error || "The server answered " + r.status + ".");
  return answer;
}
async function post(path, body, done) {
  try {
    const r = await fetch("/api/web/" + path, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) });
    if (r.status === 401) { me = { signedIn: false }; show(); return false; }
    const answer = await r.json().catch(() => ({}));
    if (!r.ok) { toast(answer.error || "The server answered " + r.status + ".", true); return false; }
    if (done) toast(done);
    return true;
  } catch { toast("The server can't be reached.", true); return false; }
}
/** Does something to a mod and shows the page again. */
async function act(admin, action, id, value, extra, done) {
  if (await post(admin ? "admin" : "mods", { action, id, value: value === undefined ? null : String(value), extra: extra === undefined ? null : String(extra) }, done || "Saved.")) { await refreshMe(); show(); }
}

let toastTimer = 0;
function toast(text, bad) {
  const t = $("toast");
  t.textContent = text; t.className = bad ? "bad" : ""; t.hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => t.hidden = true, bad ? 7000 : 3000);
}

/** Asks before something important. Gives null when cancelled, otherwise the text typed. */
function ask(title, text, button, { input, danger, value } = {}) {
  return new Promise(resolve => {
    const d = $("dialog"), field = input ? h("input", { value: value || "", maxlength: 500, "aria-label": input }) : null;
    let result = null;
    d.replaceChildren(h("form", { onsubmit: e => { e.preventDefault(); result = field ? field.value : ""; d.close(); } },
      h("h2", null, title), h("p", null, text), field && h("label", null, h("span", null, input), field),
      h("div", { class: "row" }, h("button", { type: "button", onclick: () => d.close() }, "Cancel"), h("button", { class: danger ? "danger" : "main" }, button))));
    d.onclose = () => resolve(result);
    d.showModal();
    if (field) field.focus();
  });
}

const picture = p => p.avatar ? h("img", { src: p.avatar, alt: "", width: 40, height: 40 }) : h("span", { class: "nopic" });
/**
 * Lets an admin pick someone: from the people we know, or by Steam ID, profile link or custom URL name.
 * The found account is always shown before anything happens. Gives null when cancelled, otherwise { person, text }.
 */
function pickPerson(title, consequence, button, { input, danger } = {}) {
  return new Promise(resolve => {
    const d = $("dialog");
    let result = null, people = [], open = true;
    const cancel = () => h("button", { type: "button", onclick: () => d.close() }, "Cancel");
    function search(typed) {
      const field = h("input", { value: typed || "", maxlength: 200, autocomplete: "off", spellcheck: "false" }), list = h("div", { class: "people" }), problem = h("p", { class: "problem", role: "alert", hidden: true });
      const find = h("button", { class: "main" }, "Find on Steam");
      const fill = () => {
        const text = field.value.trim().toLowerCase();
        const some = people.filter(p => [p.name || "", p.steamId, ...p.mods].some(x => x.toLowerCase().includes(text)));
        list.replaceChildren(...(some.length ? some.map(p => h("button", { type: "button", class: "person", onclick: () => confirm(p, field.value) }, picture(p),
          h("span", null, h("b", null, p.name || p.steamId), h("span", { class: "quiet small" }, p.mods.length ? p.mods.join(", ") : "Signed in here, no mods")))) : [h("p", { class: "quiet small" }, "Nobody here matches. Use Find on Steam.")]));
        find.disabled = !text; problem.hidden = true;
      };
      field.addEventListener("input", fill);
      d.replaceChildren(h("form", { onsubmit: async e => {
        e.preventDefault();
        const text = field.value.trim();
        find.disabled = true;
        try {
          const person = await get("admin/find?who=" + encodeURIComponent(text));
          if (open && field.isConnected && field.value.trim() === text) confirm(person, text);
        } catch (x) { problem.textContent = x.message; problem.hidden = false; }
        find.disabled = !field.value.trim();
      } }, h("h2", null, title), h("label", null, h("span", null, "Name, Steam ID, profile link or custom URL name"), field), problem, list, h("div", { class: "row" }, cancel(), find)));
      fill(); field.focus();
      return fill;
    }
    function confirm(person, typed) {
      const field = input && h("input", { maxlength: 200 }), yes = h("button", { class: danger ? "danger" : "main" }, button);
      d.replaceChildren(h("form", { onsubmit: e => { e.preventDefault(); result = { person, text: field ? field.value : "" }; d.close(); } },
        h("h2", null, title), h("div", { class: "person" }, picture(person), h("span", null, h("b", null, person.name || "Name unknown"), steam(person.steamId))),
        !person.name && h("p", { class: "problem" }, "Steam didn't give us a name. Check the profile before you go on."),
        h("p", null, consequence(person.name || person.steamId)), field && h("label", null, h("span", null, input), field),
        h("div", { class: "row" }, h("button", { type: "button", onclick: () => search(typed) }, "Back"), cancel(), yes)));
      (field || yes).focus();
    }
    d.onclose = () => { open = false; resolve(result); };
    const fill = search();
    d.showModal();
    d.querySelector("input").focus();
    get("admin/people").then(all => { people = all.sort((a, b) => (b.mods.length > 0) - (a.mods.length > 0) || (a.name || a.steamId).localeCompare(b.name || b.steamId)); if (open) fill(); }).catch(x => { if (open) toast(x.message, true); });
  });
}

// ---- Writing numbers and times ----

const whole = n => Math.round(n).toLocaleString("en-US");
function bytes(n) {
  for (const unit of ["B", "KB", "MB", "GB"]) { if (n < 1000) return (n < 10 && unit !== "B" ? n.toFixed(1) : Math.round(n)) + " " + unit; n /= 1000; }
  return n.toFixed(1) + " TB";
}
function bits(perSecond) {
  let n = perSecond * 8;
  for (const unit of ["bit/s", "kbit/s", "Mbit/s"]) { if (n < 1000) return (n < 10 && unit !== "bit/s" ? n.toFixed(1) : Math.round(n)) + " " + unit; n /= 1000; }
  return n.toFixed(1) + " Gbit/s";
}
const day = t => new Date(t).toLocaleDateString([], { day: "numeric", month: "short", year: "numeric" });
const moment = t => new Date(t).toLocaleString([], { day: "numeric", month: "short", hour: "2-digit", minute: "2-digit" });
const clock = t => new Date(t).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
function duration(sec) {
  if (sec < 90) return Math.round(sec) + " s";
  if (sec < 5400) return Math.round(sec / 60) + " min";
  if (sec < 172800) return Math.round(sec / 3600) + " h";
  return Math.round(sec / 86400) + " days";
}
const steam = (id, names) => h("a", { href: "https://steamcommunity.com/profiles/" + id, target: "_blank", rel: "noopener noreferrer", title: id }, names && names[id] || id);
/** Turns Steam IDs inside a sentence into links. */
const linked = text => text.split(/\b(7656\d{13})\b/).map((part, i) => i % 2 ? steam(part) : part);

function status(m) {
  if (m.disabled) return h("span", { class: "chip critical" }, "Disabled");
  if (m.approved) return h("span", { class: "chip good" }, "Approved");
  const expired = new Date(m.expires) < new Date();
  return [m.requested && h("span", { class: "chip warning" }, "Waiting for approval"),
    h("span", { class: "chip " + (expired ? "critical" : "") }, expired ? "Dev key expired" : "Dev key until " + day(m.expires))];
}

// ---- Charts ----

function niceTop(v, base) {
  if (v <= 0) return base === 1 ? 4 : 1000;
  const step = Math.pow(10, Math.floor(Math.log10(v / 4)));
  for (const f of [1, 2, 2.5, 5, 10]) if (f * step * 4 >= v && (base !== 1 || (f * step) % 1 === 0)) return f * step * 4;
  return Math.max(4, step * 40);
}
/** Lines over time with a crosshair, and the same numbers as a table. Series: { name, values }. */
function chart(title, times, series, write, { base = 1000, bucket = 0 } = {}) {
  const W = 540, H = 190, L = 62, R = 10, T = 10, B = 24, n = times.length;
  const top = niceTop(Math.max(0, ...series.flatMap(x => x.values)), base);
  const x = i => L + (n < 2 ? 0 : i / (n - 1) * (W - L - R)), y = v => T + (1 - v / top) * (H - T - B);
  const long = n > 1 && times[n - 1] - times[0] > 36 * 3600e3;
  const svg = s("svg", { viewBox: `0 0 ${W} ${H}`, role: "img", "aria-label": title, tabindex: 0 });
  for (let i = 0; i <= 4; i++) {
    const v = top * i / 4;
    svg.append(s("line", { x1: L, x2: W - R, y1: y(v), y2: y(v), stroke: i ? "var(--grid)" : "var(--axis)" }), s("text", { x: L - 8, y: y(v) + 4, "text-anchor": "end" }, write(v)));
  }
  if (n > 1) for (const f of [0, 1, 2, 3]) {
    const i = Math.round(f / 3 * (n - 1)), t = times[i];
    svg.append(s("text", { x: x(i), y: H - 6, "text-anchor": f === 0 ? "start" : f === 3 ? "end" : "middle" }, long ? new Date(t).toLocaleDateString([], { day: "numeric", month: "short" }) : clock(t)));
  }
  series.forEach((one, k) => {
    const color = `var(--s${k + 1})`, line = one.values.map((v, i) => (i ? "L" : "M") + x(i).toFixed(1) + " " + y(v).toFixed(1)).join("");
    if (series.length === 1 && n > 1) svg.append(s("path", { d: `${line}L${x(n - 1)} ${y(0)}L${x(0)} ${y(0)}Z`, fill: color, opacity: .1 }));
    svg.append(s("path", { d: line, fill: "none", stroke: color, "stroke-width": 2, "stroke-linejoin": "round", "stroke-linecap": "round" }));
  });
  const cross = s("line", { y1: T, y2: H - B, stroke: "var(--quiet)", visibility: "hidden" });
  const dots = series.map((_, k) => s("circle", { r: 4, fill: `var(--s${k + 1})`, stroke: "var(--surface)", "stroke-width": 2, visibility: "hidden" }));
  svg.append(cross, ...dots);
  const tip = h("div", { class: "tip", hidden: true });
  const when = t => bucket ? moment(t) + " – " + clock(t + bucket * 3600e3) : new Date(t).toLocaleTimeString();
  let at = n - 1;
  function point(i) {
    at = Math.max(0, Math.min(n - 1, i));
    cross.setAttribute("x1", x(at)); cross.setAttribute("x2", x(at)); cross.setAttribute("visibility", "visible");
    dots.forEach((d, k) => { d.setAttribute("cx", x(at)); d.setAttribute("cy", y(series[k].values[at])); d.setAttribute("visibility", "visible"); });
    tip.replaceChildren(h("div", { class: "quiet" }, when(times[at])), ...series.map((one, k) => h("div", null, h("i", { class: "key k" + (k + 1) }), h("b", null, write(one.values[at])), " ", h("span", { class: "quiet" }, one.name))));
    tip.hidden = false;
    const share = x(at) / W;
    tip.style.left = share < .5 ? `calc(${share * 100}% + 12px)` : ""; tip.style.right = share < .5 ? "" : `calc(${(1 - share) * 100}% + 12px)`;
  }
  function leave() { tip.hidden = true; for (const el of [cross, ...dots]) el.setAttribute("visibility", "hidden"); }
  if (n) {
    svg.addEventListener("pointermove", e => { const box = svg.getBoundingClientRect(); point(Math.round(((e.clientX - box.left) / box.width * W - L) / (W - L - R) * (n - 1))); });
    svg.addEventListener("pointerleave", leave);
    svg.addEventListener("focus", () => point(at)); svg.addEventListener("blur", leave);
    svg.addEventListener("keydown", e => { if (e.key === "ArrowLeft") point(at - 1); else if (e.key === "ArrowRight") point(at + 1); else return; e.preventDefault(); });
  }
  // Filled when it is opened, so hundreds of rows don't slow down every refresh.
  const table = h("details", { ontoggle: e => { if (e.target.open && !e.target.querySelector("table")) e.target.append(h("div", { class: "scroll" }, h("table", null,
    h("tr", null, h("th", null, "Time"), series.map(o => h("th", { class: "num" }, o.name))),
    times.map((t, i) => h("tr", null, h("td", null, bucket ? moment(t) : new Date(t).toLocaleTimeString()), series.map(o => h("td", { class: "num" }, write(o.values[i]))))).reverse()))); } }, h("summary", null, "Show as table"));
  return h("div", { class: "card" }, h("h2", null, title), series.length > 1 && h("div", { class: "legend" }, series.map((o, k) => h("span", null, h("i", { class: "key k" + (k + 1) }), o.name))),
    n ? h("div", { class: "chart" }, svg, tip) : h("p", { class: "quiet" }, "Nothing yet."), n > 0 && table);
}
function usageCharts(hours) {
  const t = hours.map(u => Date.parse(u.hour)), bucket = hours.length > 1 ? (t[1] - t[0]) / 3600e3 : 1, options = { bucket };
  return h("div", { class: "grid" },
    chart("Most players at once", t, [{ name: "players", values: hours.map(u => u.players) }], whole, { base: 1, bucket }),
    chart(bucket > 1 ? `Data per ${bucket} hours` : "Data per hour", t, [{ name: "sent to players", values: hours.map(u => u.out) }, { name: "received", values: hours.map(u => u.in) }], bytes, options));
}
function ranges(choices, now, pick) {
  return h("div", { class: "row", role: "group", "aria-label": "Time range" }, choices.map(([v, name]) => h("button", { "aria-pressed": String(v === now), onclick: () => pick(v) }, name)));
}
const DAYS = [[1, "24 hours"], [7, "7 days"], [30, "30 days"], [90, "90 days"]];

async function usageBlock(mod) {
  const box = h("div");
  let latest = 0;
  const load = async () => {
    const mine = ++latest, hours = await get(`usage?mod=${encodeURIComponent(mod)}&days=${range}`);
    if (mine !== latest) return; // another range was picked meanwhile
    const sum = k => hours.reduce((a, u) => a + u[k], 0);
    box.replaceChildren(h("div", { class: "head" }, h("h2", null, "Usage"), ranges(DAYS, range, v => { range = v; load().catch(fail); })),
      h("p", { class: "quiet" }, `${whole(sum("messages"))} messages, ${bytes(sum("out") + sum("in"))} in total` + (sum("dropped") ? `, ${whole(sum("dropped"))} dropped because of a limit` : "") + "."), usageCharts(hours));
  };
  await load();
  return box;
}

// ---- Pages for mod authors ----

function keyRow(m, key, admin) {
  const text = h("code", null, key.slice(0, 8) + "…" + key.slice(-4));
  return h("div", { class: "row" }, text,
    h("button", { onclick: e => { const open = text.textContent !== key; text.textContent = open ? key : key.slice(0, 8) + "…" + key.slice(-4); e.target.textContent = open ? "Hide" : "Show"; } }, "Show"),
    h("button", { onclick: () => navigator.clipboard.writeText(key).then(() => toast("Key copied."), () => toast("Copying isn't allowed here. Use Show instead.", true)) }, "Copy"),
    (m.keys.length > 1 || admin) && h("button", { onclick: async () => { if (await ask("Remove this key?", "Copies of your mod that still use it stop working online right away.", "Remove key", { danger: true }) !== null) act(admin, "removekey", m.id, key); } }, "Remove"));
}
const LIMITS = { roomPlayers: "Players in a room", totalPlayers: "Players with this mod at once", messagesPerSecond: "Messages per second and player", latestPerSecond: "Position updates per second and player",
  bytesPerSecond: "Data per second and player", messageBytes: "One message", stateBytes: "All state of a room", listingBytes: "One listing", listings: "Listings at once" };
const limit = (name, v) => name.toLowerCase().includes("bytes") ? (v >= 1024 ? v / 1024 + " KB" : v + " B") : whole(v);

function askApproval(m) {
  return ask("Ask for approval", "Your key stays the same, it gets much higher limits and no end date.", "Send request", { input: "What does your mod do? A link helps.", value: m.note }).then(note => { if (note !== null) act(false, "request", m.id, note, undefined, "Request sent."); });
}

async function pageMods() {
  const { mods } = await get("mods");
  return [h("div", { class: "head" }, h("h1", null, "My mods"), h("a", { class: "button main push", href: "#new" }, "Add a mod")),
    !mods.length && h("div", { class: "card" }, h("p", null, "You have no mods yet. Add one and you get a dev key right away."), h("p", { class: "quiet" }, "A dev key works for 30 days with low limits, enough to build and try your mod with friends. Once it is ready for players, ask for approval here.")),
    mods.map(m => h("div", { class: "card" },
      h("div", { class: "head" }, h("h2", null, m.name), h("code", { class: "quiet" }, m.id), status(m), h("a", { class: "button push", href: "#mod/" + encodeURIComponent(m.id) }, "Details")),
      m.declined && h("p", null, "Your request was declined: " + m.declined),
      h("p", { class: "quiet" }, `${m.live.players} players online, ${m.live.rooms} rooms`),
      m.keys.map(k => keyRow(m, k, false)),
      !m.approved && !m.requested && !m.disabled && h("p", null, h("br"), h("button", { class: "main", onclick: () => askApproval(m) }, "Ask for approval"))))];
}

function pageNew() {
  const id = h("input", { required: true, maxlength: 100, pattern: "[A-Za-z0-9._\\-]{3,100}", placeholder: "com.yourname.yourmod", autocomplete: "off", spellcheck: "false" }), name = h("input", { required: true, maxlength: 60 });
  const note = h("textarea", { rows: 3, maxlength: 500 }), now = h("input", { type: "checkbox" }), noteBox = h("label", { hidden: true }, h("span", null, "What does your mod do? A link helps."), note);
  now.addEventListener("change", () => noteBox.hidden = !now.checked);
  return [h("h1", null, "Add a mod"), h("div", { class: "card" }, h("form", { class: "narrow", onsubmit: async e => {
    e.preventDefault();
    if (await post("mods", { action: "add", id: id.value.trim(), name: name.value, value: note.value, ask: now.checked }, "Your key is ready.")) { await refreshMe(); location.hash = "#mod/" + encodeURIComponent(id.value.trim()); }
  } }, h("label", null, h("span", null, "Mod ID: exactly the GUID of your BepInEx plugin"), id), h("label", null, h("span", null, "Name"), name),
    h("label", { class: "check" }, now, "Ask for approval right away"), noteBox, h("button", { class: "main" }, "Get a key")))];
}

const example = m => `[BepInDependency("com.kilandor.zan")]
[BepInPlugin("${m.id}", ...)]
...
IZanMod zan = Zan.Register(this, "${m.keys[0] || "your key"}");`;

async function pageMod(id) {
  const m = (await get("mods")).mods.find(x => x.id.toLowerCase() === id.toLowerCase());
  if (!m) throw new Error("This mod doesn't exist.");
  return [h("div", { class: "head" }, h("h1", null, m.name), h("code", { class: "quiet" }, m.id), status(m)),
    m.declined && h("div", { class: "card" }, "Your request was declined: " + m.declined),
    h("div", { class: "card" }, h("h2", null, "Keys"), m.keys.map(k => keyRow(m, k, false)),
      !m.disabled && h("div", { class: "row" }, h("button", { onclick: () => act(false, "newkey", m.id, undefined, undefined, "New key added.") }, "Add a new key"), h("span", { class: "quiet small" }, "The old one keeps working until you remove it.")),
      h("h3", null, "Use it in your mod"), h("pre", null, example(m)),
      !m.disabled && h("div", { class: "row" },
        !m.approved && !m.requested && h("button", { class: "main", onclick: () => askApproval(m) }, "Ask for approval"),
        h("button", { onclick: async () => { const n = await ask("Rename", "Only the name shown here changes.", "Save", { input: "Name", value: m.name }); if (n) act(false, "rename", m.id, n); } }, "Rename"),
        !m.approved && h("button", { onclick: async () => { if (await ask("Remove this mod?", `${m.id} and its keys are gone for good, and it stops working online.`, "Remove mod", { danger: true }) !== null && await post("mods", { action: "remove", id: m.id }, "Mod removed.")) location.hash = "#"; } }, "Remove mod"))),
    h("div", { class: "card" }, h("h2", null, "Limits"), h("div", { class: "scroll" }, h("table", null, Object.entries(LIMITS).map(([k, text]) => h("tr", null, h("td", null, text), h("td", { class: "num" }, limit(k, m.limits[k]))))))),
    await usageBlock(m.id)];
}

// ---- Pages for admins ----

let overviewRange = 0;
async function pageOverview() {
  const o = await get("admin/overview"), last = o.live[o.live.length - 1] || { inPerSecond: 0, outPerSecond: 0 };
  const tile = (name, value, more) => h("div", { class: "tile" }, h("div", null, name), h("strong", null, value), h("div", null, more || "\u00a0"));
  let charts;
  if (overviewRange === 0) {
    const t = o.live.map(p => Date.parse(p.time));
    charts = h("div", { class: "grid" }, chart("Players online", t, [{ name: "players", values: o.live.map(p => p.players) }], whole, { base: 1 }),
      chart("Traffic", t, [{ name: "sent to players", values: o.live.map(p => p.outPerSecond) }, { name: "received", values: o.live.map(p => p.inPerSecond) }], bits, { base: 1000 }));
  } else charts = usageCharts(await get("usage?mod=*&days=" + overviewRange));
  return [h("h1", null, "Overview"), h("div", { class: "tiles" },
    tile("Players", whole(o.players), `${o.onUdp} UDP, ${o.onWebSocket} WebSocket`), tile("Lobbies", whole(o.lobbies), whole(o.rooms) + " rooms"),
    tile("Sending", bits(last.outPerSecond), "receiving " + bits(last.inPerSecond)), tile("Relay load", o.busyPercent + "%", "of one CPU core"),
    tile("Running for", duration(o.uptimeSeconds)), tile("Relay errors", whole(o.errors), o.errors ? "see the server log" : "all good")),
    h("p", null, ranges([[0, "Last hour"], ...DAYS], overviewRange, v => { overviewRange = v; show(); })), charts];
}

function requestCard(m, names) {
  return h("div", { class: "card" }, h("div", { class: "head" }, h("h2", null, m.name), h("code", { class: "quiet" }, m.id), h("span", { class: "quiet" }, "by ", m.owner ? steam(m.owner, names) : "?", ", asked " + moment(m.requested))),
    h("p", null, m.note || "No description."),
    h("div", { class: "row" }, h("button", { class: "main", onclick: () => act(true, "approve", m.id, undefined, undefined, "Approved.") }, "Approve"),
      h("button", { onclick: async () => { const why = await ask("Decline the request?", "The dev key keeps working until its end date. The author sees your reason.", "Decline", { input: "Reason" }); if (why !== null) act(true, "decline", m.id, why, undefined, "Declined."); } }, "Decline"),
      h("a", { class: "button", href: "#admin/mod/" + encodeURIComponent(m.id) }, "Details")));
}
async function pageAdminMods() {
  const data = await get("admin/mods"), waiting = data.mods.filter(m => m.requested);
  return [h("h1", null, "Mods"), waiting.map(m => requestCard(m, data.names)), h("div", { class: "card scroll" }, data.mods.length ? h("table", null,
    h("tr", null, h("th", null, "Mod"), h("th", null, "Author"), h("th", null, "Status"), h("th", { class: "num" }, "Players"), h("th", { class: "num" }, "Rooms"), h("th", null, "Versions online")),
    data.mods.sort((a, b) => b.live.players - a.live.players || a.name.localeCompare(b.name)).map(m => h("tr", null, h("td", null, h("a", { href: "#admin/mod/" + encodeURIComponent(m.id) }, m.name), h("br"), h("code", { class: "quiet" }, m.id)),
      h("td", null, m.owner ? steam(m.owner, data.names) : h("span", { class: "quiet" }, "none")), h("td", null, status(m)), h("td", { class: "num" }, m.live.players), h("td", { class: "num" }, m.live.rooms),
      h("td", { class: "quiet" }, Object.entries(m.live.versions).map(([v, n]) => `${v} (${n})`).join(", ") || "–")))) : h("p", { class: "quiet" }, "No mods yet."))];
}
async function pageAdminMod(id) {
  const data = await get("admin/mods"), m = data.mods.find(x => x.id.toLowerCase() === id.toLowerCase());
  if (!m) throw new Error("This mod doesn't exist.");
  const button = (name, action, value, done) => h("button", { onclick: () => act(true, action, m.id, value, undefined, done) }, name);
  const versions = [...new Set([...Object.keys(m.live.versions), ...m.blockedVersions])].sort();
  const limits = Object.entries(LIMITS).map(([k, text]) => {
    const name = k[0].toUpperCase() + k.slice(1), changed = m.limitChanges && m.limitChanges[name] !== undefined, field = h("input", { type: "number", min: 0, value: m.limits[k], "aria-label": text });
    return h("tr", null, h("td", null, text, changed && h("span", { class: "quiet" }, " (changed)")), h("td", { class: "act" }, field,
      h("button", { onclick: () => act(true, "limit", m.id, name, field.value) }, "Save"), h("button", { disabled: !changed, onclick: () => act(true, "limit", m.id, name, "default") }, "Default")));
  });
  return [h("div", { class: "head" }, h("h1", null, m.name), h("code", { class: "quiet" }, m.id), status(m)),
    m.requested ? requestCard(m, data.names) : null,
    h("div", { class: "card" }, h("p", null, "Author: ", m.owner ? steam(m.owner, data.names) : "none", h("span", { class: "quiet" }, ` · ${m.live.players} players, ${m.live.rooms} rooms, ${m.live.listings} listings`)),
      m.note && h("p", { class: "quiet" }, m.note),
      h("div", { class: "row" }, !m.approved && !m.requested && button("Approve", "approve", undefined, "Approved."), !m.approved && button("30 more days", "extend", 30),
        m.disabled ? button("Enable", "enable") : h("button", { onclick: async () => { if (await ask("Disable this mod?", "It stops working online right away, for everyone.", "Disable", { danger: true }) !== null) act(true, "disable", m.id); } }, "Disable"),
        h("button", { onclick: async () => { const v = await pickPerson("Change the author", name => `${name} will manage ${m.name} here and can see its keys.`, "Make author"); if (v) act(true, "owner", m.id, v.person.steamId, undefined, "Author changed."); } }, "Change author"),
        h("button", { onclick: async () => { const v = await ask("Rename", "Only the name shown here changes.", "Save", { input: "Name", value: m.name }); if (v) act(true, "rename", m.id, v); } }, "Rename"),
        h("button", { onclick: async () => { if (await ask("Remove this mod?", `${m.id} and its keys are gone for good, and it stops working online for everyone.`, "Remove mod", { danger: true }) !== null && await post("admin", { action: "remove", id: m.id }, "Mod removed.")) { await refreshMe(); location.hash = "#admin/mods"; } } }, "Remove")),
      h("h3", null, "Keys"), m.keys.length ? m.keys.map(k => keyRow(m, k, true)) : h("p", { class: "quiet" }, "No keys, so nobody can use this mod."), h("div", { class: "row" }, button("Add a new key", "newkey"))),
    h("div", { class: "card" }, h("h2", null, "Versions"), versions.length ? h("table", null, versions.map(v => { const blocked = m.blockedVersions.includes(v);
      return h("tr", null, h("td", null, v || "(empty)"), h("td", { class: "quiet" }, blocked ? "blocked" : `${m.live.versions[v]} players`), h("td", { class: "act" }, button(blocked ? "Unblock" : "Block", blocked ? "unblock" : "block", v))); })) : h("p", { class: "quiet" }, "Nobody is online with this mod."),
      h("div", { class: "row" }, h("button", { onclick: async () => { const v = await ask("Block a version", "Players with this version are asked to update the mod.", "Block", { input: "Version, such as 1.0.2" }); if (v) act(true, "block", m.id, v); } }, "Block another version"))),
    h("div", { class: "card limits" }, h("h2", null, "Limits"), h("p", { class: "quiet small" }, "Changes count right away. Sizes are in bytes."), h("table", null, limits)),
    await usageBlock(m.id)];
}

async function ban(id, names) {
  const why = await ask("Ban this player?", `${names && names[id] || id} is removed now and can't use any mod's networking until you lift the ban.`, "Ban", { danger: true, input: "Reason (the player sees it)" });
  if (why !== null) act(true, "ban", id, why, undefined, "Banned.");
}
async function pagePlayers() {
  const { players, names } = await get("admin/players");
  return [h("h1", null, `Players (${players.length})`), h("div", { class: "card scroll" }, players.length ? h("table", null, h("tr", null, h("th", null, "Player"), h("th", null, "Connection"), h("th", null, "Mods"), h("th", { class: "num" }, "Rooms"), h("th")),
    players.sort((a, b) => (names[a.steamId] || a.steamId).localeCompare(names[b.steamId] || b.steamId)).map(p => h("tr", null, h("td", null, steam(p.steamId, names)), h("td", null, p.transport || `lost ${duration(p.lostSeconds)} ago`), h("td", null, p.mods.join(", ") || "–"), h("td", { class: "num" }, p.rooms),
      h("td", { class: "act" }, h("button", { onclick: async () => { if (await ask("Kick this player?", `${names[p.steamId] || p.steamId} can come back by restarting the game.`, "Kick", { danger: true }) !== null) act(true, "kick", p.steamId, undefined, undefined, "Kicked."); } }, "Kick"), h("button", { onclick: () => ban(p.steamId, names) }, "Ban"))))) : h("p", { class: "quiet" }, "Nobody is online."))];
}
async function pageLobbies() {
  const { lobbies, names } = await get("admin/lobbies");
  return [h("h1", null, `Lobbies (${lobbies.length})`), !lobbies.length && h("div", { class: "card quiet" }, "No player with ZAN is in a lobby."),
    lobbies.sort((a, b) => b.players - a.players).map(l => h("div", { class: "card scroll" }, h("div", { class: "head" }, h("h2", null, l.host ? [steam(l.host, names), "'s lobby"] : "Lobby"), h("code", { class: "quiet" }, l.id), h("span", { class: "quiet" }, `${l.players} players with ZAN`)),
      l.rooms.length ? h("table", null, h("tr", null, h("th", null, "Mod"), h("th", null, "Players"), h("th", null, "State"), h("th", { class: "num" }, "Open for")), l.rooms.map(r => h("tr", null, h("td", null, r.mod, r.name && h("div", { class: "quiet" }, r.name)),
        h("td", null, r.players.map((p, i) => [i ? ", " : "", steam(p, names), p === r.host ? " (host)" : ""])), h("td", { class: "quiet" }, [r.paused ? "paused, " : "", r.listed ? "listed, " : "", bytes(r.stateBytes)]), h("td", { class: "num" }, duration(r.seconds))))) : h("p", { class: "quiet" }, "No mod has a room here."))) ];
}
async function pageWarnings() {
  const list = await get("admin/warnings"), open = list.filter(f => !f.seen);
  const newest = list.length ? list[0].last : null;
  const seen = async f => { if (await post("admin", { action: "seen", id: f ? f.subject : null, until: f ? f.last : newest })) { await refreshMe(); show(); } };
  return [h("div", { class: "head" }, h("h1", null, "Warnings"), open.length > 0 && h("button", { class: "push", onclick: () => seen(null) }, "Mark all as seen")),
    h("div", { class: "card scroll" }, list.length ? h("table", null, h("tr", null, h("th", null, "What"), h("th", { class: "num" }, "Times"), h("th", null, "First"), h("th", null, "Last"), h("th")),
      [...open, ...list.filter(f => f.seen)].map(f => h("tr", { class: f.seen ? "seen" : "" }, h("td", null, linked(f.text)), h("td", { class: "num" }, whole(f.count)), h("td", null, moment(f.first)), h("td", null, moment(f.last)),
        h("td", { class: "act" }, f.seen ? "seen" : h("button", { onclick: () => seen(f) }, "Seen"))))) : h("p", { class: "quiet" }, "No warnings."))];
}
async function pageBans() {
  const { bans, names } = await get("admin/bans");
  const add = async () => { const v = await pickPerson("Ban someone", name => `${name} is removed now and can't use any mod's networking until you lift the ban.`, "Ban", { danger: true, input: "Reason (the player sees it)" }); if (v) act(true, "ban", v.person.steamId, v.text, undefined, "Banned."); };
  return [h("div", { class: "head" }, h("h1", null, "Bans"), h("button", { class: "push", onclick: add }, "Ban someone")),
    h("div", { class: "card scroll" }, bans.length ? h("table", null, h("tr", null, h("th", null, "Player"), h("th", null, "Reason"), h("th")), bans.map(b => h("tr", null, h("td", null, steam(b.steamId, names), h("div", { class: "quiet small" }, b.steamId)), h("td", null, b.reason || "–"),
      h("td", { class: "act" }, h("button", { onclick: () => act(true, "unban", b.steamId, undefined, undefined, "Ban lifted.") }, "Lift ban"))))) : h("p", { class: "quiet" }, "Nobody is banned."))];
}

// ---- Putting it together ----

const ERRORS = { login: "Steam didn't confirm the sign-in. Please try again.", steam: "Steam can't be reached right now. Try again later.", busy: "Too many sign-ins. Wait a minute.", banned: "This Steam account is banned here." };
function pageWelcome(error) {
  return h("div", { class: "card hero" }, h("h1", null, "Networking for Zeepkist mods"), h("p", { class: "quiet" }, "Sign in to get a key for your mod and see how it is used."),
    error && h("p", null, ERRORS[error] || ERRORS.login), h("p", null, h("a", { class: "button main", href: "/api/web/login" }, "Sign in with Steam")),
    h("p", { class: "quiet small" }, "Steam only tells us your public Steam ID. One cookie keeps you signed in for 7 days."));
}
// The last value: seconds between refreshes, 0 for never.
const ADMIN = { overview: ["Overview", pageOverview, 10], mods: ["Mods", pageAdminMods, 0], players: ["Players", pagePlayers, 5], lobbies: ["Lobbies", pageLobbies, 5], warnings: ["Warnings", pageWarnings, 0], bans: ["Bans", pageBans, 0] };

function drawFrame(hash) {
  const nav = $("nav"), who = $("who");
  nav.hidden = !me.signedIn;
  who.replaceChildren(...(me.signedIn ? [h("span", null, me.name || me.steamId), h("button", { onclick: async () => { if (!await post("logout", {})) return; me = { signedIn: false }; location.hash = "#"; show(); } }, "Sign out")] : []));
  const item = (to, name, count, on) => h("a", { href: to, "aria-current": on ? "page" : null }, name, count > 0 && h("i", null, count));
  const counts = { mods: me.requests, warnings: me.warnings }, part = hash.split("/")[1];
  nav.replaceChildren(item("#", "My mods", 0, !hash.startsWith("admin")), ...(me.admin ? Object.entries(ADMIN).map(([k, [name]]) => item("#admin/" + k, name, counts[k], hash.startsWith("admin") && (part === k || (k === "mods" && part === "mod")))) : []));
}
function pick(hash) {
  const [a, b, c] = hash.split("/");
  if (!me.signedIn) return [() => pageWelcome(a.startsWith("error=") ? a.slice(6) : ""), 0];
  if (a === "new") return [pageNew, 0];
  if (a === "mod" && b) return [() => pageMod(decodeURIComponent(b)), 0];
  if (a === "admin" && me.admin) {
    if (b === "mod" && c) return [() => pageAdminMod(decodeURIComponent(c)), 0];
    const p = ADMIN[b] || ADMIN.overview;
    return [p[1], p[2]];
  }
  return [pageMods, 0];
}
const fail = e => { if (e.message !== "signed out") toast(e.message === "Failed to fetch" ? "The server can't be reached." : e.message, true); };

async function show(quiet) {
  clearTimeout(timer);
  const mine = ++visit, hash = location.hash.slice(1), [page, seconds] = pick(hash);
  drawFrame(hash);
  try {
    const content = await page();
    // Someone went on to another page meanwhile, or is reading a chart or a table right now.
    if (mine !== visit) return;
    if (!(quiet && (main.querySelector(".tip:not([hidden]), details[open]") || $("dialog").open || main.contains(document.activeElement)))) main.replaceChildren(...[content].flat(9).filter(x => x));
  } catch (e) {
    if (mine !== visit || e.message === "signed out") return;
    if (quiet) fail(e); else main.replaceChildren(h("div", { class: "card" }, h("p", null, e.message), h("button", { onclick: () => show() }, "Try again")));
  }
  if (seconds) timer = setTimeout(async () => { if (document.hidden) { timer = setTimeout(() => show(true), 1000); return; } await refreshMe(); if (mine === visit) show(true); }, seconds * 1000);
}
async function refreshMe() { try { const r = await fetch("/api/web/me"); if (r.ok) me = await r.json(); } catch { } }

addEventListener("hashchange", () => { scrollTo(0, 0); show(); });
refreshMe().then(() => show());

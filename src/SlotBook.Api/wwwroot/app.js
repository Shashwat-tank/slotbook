"use strict";
// SlotBook demo front end. Plain JS, no build step: talks to the same API the tests cover.

const $ = (sel, el = document) => el.querySelector(sel);
const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));

const state = {
  info: null,
  services: [],
  staff: [],
  user: JSON.parse(localStorage.getItem("sb_user") || "null"),
  token: localStorage.getItem("sb_token"),
  book: { serviceId: null, date: null, staffId: null },
  pending: null, // action to resume after signing in
};

// ---------- API ----------
async function api(path, { method = "GET", body } = {}) {
  const res = await fetch(path, {
    method,
    headers: { "Content-Type": "application/json", ...(state.token ? { Authorization: `Bearer ${state.token}` } : {}) },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (res.status === 401 && state.token) { signOut(); throw new Error("Your session expired. Please sign in again."); }
  if (res.status === 204) return null;
  const data = await res.json().catch(() => null);
  if (!res.ok) {
    const detail = data?.errors ? Object.values(data.errors).flat().join(" ") : data?.detail;
    throw new Error([data?.title, detail].filter(Boolean).join(" ") || `Request failed (${res.status})`);
  }
  return data;
}

function toast(msg, bad = false) {
  const t = $("#toast");
  t.textContent = msg;
  t.className = "show" + (bad ? " bad" : "");
  clearTimeout(toast.timer);
  toast.timer = setTimeout(() => (t.className = ""), 3800);
}

// ---------- Time, always shown in the business's time zone ----------
let zoneOverride = null;
const tz = () => zoneOverride || state.info?.timeZone || "UTC";
const zoneLabel = () => (state.info?.timeZone || "UTC").split("/").pop().replace("_", " ");
// If this browser's time zone data disagrees with the server about the business's current UTC
// offset (zones do change their rules), fall back to a fixed offset so times stay correct.
function checkZone() {
  const parts = new Intl.DateTimeFormat("en-US", { timeZone: state.info.timeZone, timeZoneName: "longOffset" }).formatToParts(new Date());
  const m = /GMT([+-])(\d{2}):(\d{2})/.exec(parts.find((p) => p.type === "timeZoneName")?.value || "");
  const browser = m ? (m[1] === "-" ? -1 : 1) * (Number(m[2]) * 60 + Number(m[3])) : 0;
  const server = state.info.utcOffsetMinutes;
  if (browser !== server && server % 60 === 0) zoneOverride = `Etc/GMT${server > 0 ? "-" : "+"}${Math.abs(server / 60)}`;
}
const fmt = (iso, opts) => new Intl.DateTimeFormat("en-CA", { timeZone: tz(), ...opts }).format(new Date(iso));
const time = (iso) => fmt(iso, { hour: "numeric", minute: "2-digit" });
const dayLabel = (iso) => fmt(iso, { weekday: "short", month: "short", day: "numeric" });
const money = (cents) => (cents === 0 ? "Free" : `$${(cents / 100).toFixed(0)}`);
function todayLocal() {
  const p = new Intl.DateTimeFormat("en-CA", { timeZone: tz(), year: "numeric", month: "2-digit", day: "2-digit" }).format(new Date());
  return p; // YYYY-MM-DD
}
function addDays(ymd, n) {
  const d = new Date(ymd + "T12:00:00Z");
  d.setUTCDate(d.getUTCDate() + n);
  return d.toISOString().slice(0, 10);
}
const ymdToNoon = (ymd) => ymd + "T12:00:00Z";

// ---------- Auth ----------
function setUser(auth) {
  state.token = auth.token;
  state.user = auth.user;
  localStorage.setItem("sb_token", auth.token);
  localStorage.setItem("sb_user", JSON.stringify(auth.user));
  renderChrome();
}
function signOut() {
  state.token = null; state.user = null;
  localStorage.removeItem("sb_token"); localStorage.removeItem("sb_user");
  renderChrome();
  location.hash = "#/book";
}

let registering = false;
function openLogin(reason) {
  registering = false;
  syncLoginForm();
  $("#loginTitle").textContent = reason || "Sign in";
  $("#loginError").textContent = "";
  $("#login").showModal();
}
function syncLoginForm() {
  $("#nameRow").hidden = !registering;
  $("#nameRow input").required = registering;
  $("#loginSubmit").textContent = registering ? "Create account" : "Sign in";
  $("#toggleRegister").textContent = registering ? "I have an account" : "Create an account";
}
$("#toggleRegister").onclick = () => { registering = !registering; syncLoginForm(); };
$("#loginClose").onclick = () => { state.pending = null; $("#login").close(); };
document.querySelectorAll("[data-demo]").forEach((b) => (b.onclick = () => {
  $("#loginForm").email.value = b.dataset.demo;
  $("#loginForm").password.value = "demo1234";
  registering = false; syncLoginForm();
}));
$("#loginForm").addEventListener("submit", async (e) => {
  e.preventDefault();
  const f = e.target;
  try {
    const auth = registering
      ? await api("/api/auth/register", { method: "POST", body: { email: f.email.value, password: f.password.value, name: f.name.value } })
      : await api("/api/auth/login", { method: "POST", body: { email: f.email.value, password: f.password.value } });
    setUser(auth);
    $("#login").close();
    f.reset();
    toast(`Signed in as ${auth.user.name}`);
    const next = state.pending; state.pending = null;
    if (next) await next();
    else if (auth.user.role === "Staff") location.hash = "#/staff";
    else if (auth.user.role === "Admin") location.hash = "#/admin";
    else route();
  } catch (err) {
    $("#loginError").textContent = err.message;
  }
});

function requireLogin(reason, then) {
  if (state.token) return then();
  state.pending = then;
  openLogin(reason);
}

// ---------- Chrome ----------
function renderChrome() {
  const role = state.user?.role;
  const links = [["#/book", "Book"]];
  if (state.user) links.push(["#/mine", "My bookings"]);
  if (role === "Staff" || role === "Admin") links.push(["#/staff", "Schedule"]);
  if (role === "Admin") links.push(["#/admin", "Dashboard"]);
  const here = location.hash || "#/book";
  $("#nav").innerHTML = links.map(([h, t]) => `<a href="${h}" class="${here.startsWith(h) ? "on" : ""}">${t}</a>`).join("");
  $("#who").innerHTML = state.user
    ? `<span>${esc(state.user.name)}</span><span class="badge">${esc(state.user.role)}</span><button class="btn sm" id="out">Sign out</button>`
    : `<button class="btn sm primary" id="in">Sign in</button>`;
  $("#out")?.addEventListener("click", signOut);
  $("#in")?.addEventListener("click", () => openLogin("Sign in"));
}

// ---------- Book ----------
async function viewBook() {
  const b = state.book;
  b.serviceId ??= state.services[0]?.id;
  b.date ??= todayLocal();
  const svc = state.services.find((s) => s.id === b.serviceId);

  $("#view").innerHTML = `
    <div class="hero">
      <div>
        <span class="pill">● Live availability</span>
        <h1>Book at ${esc(state.info.businessName)}</h1>
        <p class="muted">Pick a service and a time. Times are in ${esc(zoneLabel())} time.</p>
      </div>
    </div>
    <div class="step-h"><span class="num">1</span><h2>Choose a service</h2></div>
    <div class="grid services">
      ${state.services.map((s) => `
        <button class="card service ${s.id === b.serviceId ? "on" : ""}" data-svc="${s.id}">
          <h3>${esc(s.name)}</h3>
          <span class="muted small">${esc(s.description)}</span>
          <span class="meta"><span>${s.durationMinutes} min</span><span class="price">${money(s.priceCents)}</span></span>
        </button>`).join("")}
    </div>
    <div class="step">
      <div class="step-h"><span class="num">2</span><h2>Pick a day</h2></div>
      <div class="days" id="days"></div>
    </div>
    <div class="step">
      <div class="step-h"><span class="num">3</span><h2>Pick a time</h2></div>
      <div class="staffpick" id="staffpick"></div>
      <div id="slots"><div class="empty">Loading…</div></div>
    </div>`;

  document.querySelectorAll("[data-svc]").forEach((el) => (el.onclick = () => {
    b.serviceId = el.dataset.svc;
    if (b.staffId && !state.services.find((s) => s.id === b.serviceId).staffIds.includes(b.staffId)) b.staffId = null;
    viewBook();
  }));

  const workDays = new Set(state.staff.filter((st) => svc?.staffIds.includes(st.id)).flatMap((st) => st.hours.map((h) => h.day)));
  const dayNames = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];
  const today = todayLocal();
  $("#days").innerHTML = Array.from({ length: 21 }, (_, i) => addDays(today, i)).map((d) => {
    const noon = new Date(ymdToNoon(d));
    const open = workDays.has(dayNames[noon.getUTCDay()]) || workDays.has(noon.getUTCDay());
    return `<button class="day ${d === b.date ? "on" : ""} ${open ? "" : "closed"}" data-day="${d}">
      <span>${noon.toLocaleDateString("en-CA", { weekday: "short", timeZone: "UTC" })}</span>
      <b>${noon.getUTCDate()}</b>
      <span>${noon.toLocaleDateString("en-CA", { month: "short", timeZone: "UTC" })}</span></button>`;
  }).join("");
  document.querySelectorAll("[data-day]").forEach((el) => (el.onclick = () => { b.date = el.dataset.day; viewBook(); }));
  $(".day.on")?.scrollIntoView({ block: "nearest", inline: "center" });

  const offering = state.staff.filter((st) => svc?.staffIds.includes(st.id));
  $("#staffpick").innerHTML = [`<button class="chip ${!b.staffId ? "on" : ""}" data-staff="">Anyone</button>`]
    .concat(offering.map((st) => `<button class="chip ${b.staffId === st.id ? "on" : ""}" data-staff="${st.id}">${esc(st.name)} <span class="muted small">· ${esc(st.title)}</span></button>`))
    .join("");
  document.querySelectorAll("[data-staff]").forEach((el) => (el.onclick = () => { b.staffId = el.dataset.staff || null; viewBook(); }));

  try {
    const q = new URLSearchParams({ serviceId: b.serviceId, date: b.date, ...(b.staffId ? { staffId: b.staffId } : {}) });
    const av = await api(`/api/availability?${q}`);
    renderSlots(av, svc);
  } catch (err) {
    $("#slots").innerHTML = `<div class="empty">${esc(err.message)}</div>`;
  }
}

function renderSlots(av, svc) {
  const b = state.book;
  if (!av.slots.length) {
    $("#slots").innerHTML = `<div class="empty">
      <p><b>Nothing open on ${esc(dayLabel(ymdToNoon(b.date)))}.</b></p>
      <p class="small">Join the waitlist and we'll email you if a spot opens up. It's held for you for ${state.info.waitlistOfferMinutes} minutes.</p>
      <button class="btn primary" id="wait">Join the waitlist</button></div>`;
    $("#wait").onclick = () => requireLogin("Sign in to join the waitlist", async () => {
      try {
        await api("/api/waitlist", { method: "POST", body: { serviceId: b.serviceId, date: b.date, staffId: b.staffId } });
        toast("You're on the waitlist. We'll email you if a spot opens.");
        location.hash = "#/mine";
      } catch (err) { toast(err.message, true); }
    });
    return;
  }
  // When "Anyone" is picked, show each time once and let the server choose who is free.
  const seen = new Map();
  for (const s of av.slots) if (!seen.has(s.start)) seen.set(s.start, { ...s, count: 1 }); else seen.get(s.start).count++;
  const list = b.staffId ? av.slots : [...seen.values()];
  $("#slots").innerHTML = `<div class="slots">${list.map((s) => `
    <button class="slot" data-start="${s.start}" data-staff="${b.staffId ? s.staffId : ""}">
      <b>${time(s.start)}</b><span>${b.staffId ? esc(s.staffName) : s.count > 1 ? `${s.count} staff free` : esc(s.staffName)}</span>
    </button>`).join("")}</div>`;
  document.querySelectorAll(".slot").forEach((el) => (el.onclick = () =>
    requireLogin(`Sign in to book ${svc.name}`, () => confirmBooking(svc, el.dataset.start, el.dataset.staff || null))));
}

async function confirmBooking(svc, start, staffId) {
  if (!confirm(`Book ${svc.name} on ${dayLabel(start)} at ${time(start)}?`)) return;
  try {
    const booking = await api("/api/bookings", { method: "POST", body: { serviceId: svc.id, staffId, startsAt: start } });
    toast(`Booked with ${booking.staffName} on ${dayLabel(booking.startsAt)} at ${time(booking.startsAt)}. Confirmation email queued.`);
    location.hash = "#/mine";
  } catch (err) {
    toast(err.message, true);
    viewBook();
  }
}

// ---------- My bookings ----------
async function viewMine() {
  if (!state.token) return requireLogin("Sign in to see your bookings", viewMine);
  $("#view").innerHTML = `<div class="hero"><div><h1>My bookings</h1><p class="muted">Cancel or move up to ${state.info.cancellationCutoffHours} hours before.</p></div>
    <a class="btn primary" href="#/book">Book something</a></div>
    <div class="two"><div id="col1"></div><div id="col2"></div></div>`;
  const [bookings, waitlist, mail] = await Promise.all([
    api("/api/bookings/mine"), api("/api/waitlist/mine"), api("/api/me/notifications"),
  ]);
  const now = Date.now();
  const upcoming = bookings.filter((b) => new Date(b.endsAt) >= now && b.status === "Confirmed").reverse();
  const past = bookings.filter((b) => !(new Date(b.endsAt) >= now && b.status === "Confirmed")).slice(0, 8);
  const activeWait = waitlist.filter((w) => w.status === "Waiting" || w.status === "Offered");

  $("#col1").innerHTML = `
    ${activeWait.map((w) => `
      <div class="card item ${w.status === "Offered" ? "offer" : ""}" style="margin-bottom:.7rem">
        <div><span class="status ${w.status}">${w.status === "Offered" ? "Spot held for you" : "On waitlist"}</span>
          <h3 style="margin-top:.5rem">${esc(w.serviceName)}</h3>
          <div class="muted small">${w.status === "Offered"
            ? `${dayLabel(w.offeredStart)} at ${time(w.offeredStart)} · claim by ${time(w.offerExpiresAt)}`
            : `Waiting for ${dayLabel(ymdToNoon(w.date))}`}</div></div>
        <div class="row">${w.status === "Offered" ? `<button class="btn primary sm" data-accept="${w.id}">Claim it</button>` : ""}
          <button class="btn sm danger" data-leave="${w.id}">Leave</button></div>
      </div>`).join("")}
    <h2>Upcoming</h2>
    <div class="list">${upcoming.length ? upcoming.map((b) => bookingCard(b, true)).join("") : `<div class="empty">No upcoming bookings.</div>`}</div>
    <h2 style="margin-top:1.6rem">Past & cancelled</h2>
    <div class="list">${past.length ? past.map((b) => bookingCard(b, false)).join("") : `<div class="empty">Nothing yet.</div>`}</div>`;

  $("#col2").innerHTML = `<h2>Inbox</h2>
    <p class="muted small">Emails SlotBook sent you. In this demo they're kept here instead of going out.</p>
    <div class="list">${mail.length ? mail.map(mailCard).join("") : `<div class="empty">No emails yet.</div>`}</div>`;

  document.querySelectorAll("[data-cancel]").forEach((el) => (el.onclick = async () => {
    if (!confirm("Cancel this booking?")) return;
    try { await api(`/api/bookings/${el.dataset.cancel}/cancel`, { method: "POST", body: { reason: "Cancelled online" } }); toast("Cancelled. Anyone on the waitlist gets offered the time."); viewMine(); }
    catch (err) { toast(err.message, true); }
  }));
  document.querySelectorAll("[data-move]").forEach((el) => (el.onclick = () => reschedule(bookings.find((b) => b.id === el.dataset.move))));
  document.querySelectorAll("[data-accept]").forEach((el) => (el.onclick = async () => {
    try { const b = await api(`/api/waitlist/${el.dataset.accept}/accept`, { method: "POST" }); toast(`Booked ${dayLabel(b.startsAt)} at ${time(b.startsAt)}!`); viewMine(); }
    catch (err) { toast(err.message, true); viewMine(); }
  }));
  document.querySelectorAll("[data-leave]").forEach((el) => (el.onclick = async () => {
    try { await api(`/api/waitlist/${el.dataset.leave}`, { method: "DELETE" }); viewMine(); } catch (err) { toast(err.message, true); }
  }));
}

function bookingCard(b, actions) {
  return `<div class="card item">
    <div class="row" style="gap:1rem;flex-wrap:nowrap">
      <div class="when"><b>${time(b.startsAt)}</b><span>${dayLabel(b.startsAt)}</span></div>
      <div><h3 style="margin:0">${esc(b.serviceName)}</h3><div class="muted small">with ${esc(b.staffName)}${b.cancelReason ? ` · ${esc(b.cancelReason)}` : ""}</div></div>
    </div>
    <div class="row">${actions
      ? `<button class="btn sm" data-move="${b.id}">Move</button><button class="btn sm danger" data-cancel="${b.id}">Cancel</button>`
      : `<span class="status ${b.status}">${b.status === "NoShow" ? "No-show" : b.status}</span>`}</div>
  </div>`;
}

function mailCard(n) {
  return `<details class="card"><summary><span><b>${esc(n.subject)}</b><br><span class="muted small">${dayLabel(n.createdAt)} ${time(n.createdAt)}</span></span>
    <span class="status ${n.sentAt ? "" : "Offered"}">${n.failed ? "failed" : n.sentAt ? "sent" : "queued"}</span></summary>
    <p class="mail">${esc(n.body)}</p></details>`;
}

async function reschedule(b) {
  const date = prompt(`Move ${b.serviceName} to which day? (YYYY-MM-DD)`, fmt(b.startsAt, { year: "numeric", month: "2-digit", day: "2-digit" }));
  if (!date) return;
  try {
    const av = await api(`/api/availability?${new URLSearchParams({ serviceId: b.serviceId, date, staffId: b.staffId })}`);
    if (!av.slots.length) return toast(`${b.staffName} has nothing open that day.`, true);
    const options = av.slots.map((s, i) => `${i + 1}) ${time(s.start)}`).join("   ");
    const pick = Number(prompt(`Open times with ${b.staffName}:\n${options}\n\nType a number:`));
    const slot = av.slots[pick - 1];
    if (!slot) return;
    const moved = await api(`/api/bookings/${b.id}/reschedule`, { method: "POST", body: { startsAt: slot.start, staffId: b.staffId } });
    toast(`Moved to ${dayLabel(moved.startsAt)} at ${time(moved.startsAt)}.`);
    viewMine();
  } catch (err) { toast(err.message, true); }
}

// ---------- Staff schedule ----------
async function viewStaff() {
  if (!state.token) return requireLogin("Staff sign in", viewStaff);
  const isAdmin = state.user.role === "Admin";
  const from = new Date(); from.setHours(0, 0, 0, 0);
  const to = new Date(from); to.setDate(to.getDate() + 7);
  $("#view").innerHTML = `<div class="hero"><div><h1>${isAdmin ? "All bookings this week" : "My week"}</h1>
    <p class="muted">${isAdmin ? "Every staff member's confirmed and finished bookings." : "Mark visits done or no-show once they start."}</p></div></div>
    <div class="two"><div id="sched" class="list"><div class="empty">Loading…</div></div><div id="side"></div></div>`;

  const range = new URLSearchParams({ from: from.toISOString(), to: to.toISOString() });
  const items = isAdmin ? (await api(`/api/admin/bookings?${range}`)).filter((b) => b.status !== "Cancelled") : await api(`/api/staff/me/schedule?${range}`);
  const byDay = Map.groupBy ? Map.groupBy(items, (b) => dayLabel(b.startsAt)) : groupBy(items, (b) => dayLabel(b.startsAt));
  const now = Date.now();
  $("#sched").innerHTML = items.length ? [...byDay].map(([day, list]) => `
    <h3 style="margin-top:.6rem">${esc(day)} <span class="muted small">· ${list.length} booked</span></h3>
    ${list.map((b) => `<div class="card item">
      <div class="row" style="gap:1rem;flex-wrap:nowrap">
        <div class="when"><b>${time(b.startsAt)}</b><span>${time(b.endsAt)}</span></div>
        <div><h3 style="margin:0">${esc(b.clientName)}</h3><div class="muted small">${esc(b.serviceName)}${isAdmin ? ` · ${esc(b.staffName)}` : ""}</div></div>
      </div>
      <div class="row">${b.status === "Confirmed" && new Date(b.startsAt) <= now
        ? `<button class="btn sm" data-done="${b.id}">Done</button><button class="btn sm danger" data-noshow="${b.id}">No-show</button>`
        : b.status === "Confirmed" ? `<button class="btn sm danger" data-scancel="${b.id}">Cancel</button>` : `<span class="status ${b.status}">${b.status}</span>`}</div>
    </div>`).join("")}`).join("") : `<div class="empty">No bookings this week.</div>`;

  const act = (attr, path, msg) => document.querySelectorAll(`[${attr}]`).forEach((el) => (el.onclick = async () => {
    try { await api(`/api/bookings/${el.getAttribute(attr)}/${path}`, { method: "POST", body: path === "cancel" ? { reason: "Cancelled by the clinic" } : undefined }); toast(msg); viewStaff(); }
    catch (err) { toast(err.message, true); }
  }));
  act("data-done", "complete", "Marked as done.");
  act("data-noshow", "no-show", "Marked as a no-show.");
  act("data-scancel", "cancel", "Cancelled. The client was emailed and the waitlist notified.");

  if (isAdmin) { $("#side").innerHTML = `<div class="card"><h3>Tip</h3><p class="muted small">Sign in as maya@slotbook.dev to see a staff member's own view, with time off.</p></div>`; return; }
  const off = await api("/api/staff/me/time-off");
  $("#side").innerHTML = `<div class="card"><h2>Time off</h2>
    <form id="offForm" class="list">
      <label>From <input type="datetime-local" name="from" required></label>
      <label>To <input type="datetime-local" name="to" required></label>
      <label>Reason <input name="reason" placeholder="Optional"></label>
      <button class="btn primary">Block this time</button>
    </form>
    <div class="list" style="margin-top:1rem">${off.map((t) => `<div class="item"><span class="small">${dayLabel(t.startsAt)} ${time(t.startsAt)} → ${dayLabel(t.endsAt)} ${time(t.endsAt)}<br><span class="muted">${esc(t.reason)}</span></span>
      <button class="btn sm danger" data-off="${t.id}">Remove</button></div>`).join("") || `<p class="muted small">None booked.</p>`}</div></div>`;
  $("#offForm").onsubmit = async (e) => {
    e.preventDefault();
    const f = e.target;
    try {
      await api("/api/staff/me/time-off", { method: "POST", body: { startsAt: new Date(f.from.value).toISOString(), endsAt: new Date(f.to.value).toISOString(), reason: f.reason.value } });
      toast("Time off added."); viewStaff();
    } catch (err) { toast(err.message, true); }
  };
  document.querySelectorAll("[data-off]").forEach((el) => (el.onclick = async () => { await api(`/api/staff/me/time-off/${el.dataset.off}`, { method: "DELETE" }); viewStaff(); }));
}

function groupBy(items, key) {
  const m = new Map();
  for (const i of items) { const k = key(i); if (!m.has(k)) m.set(k, []); m.get(k).push(i); }
  return m;
}

// ---------- Admin dashboard ----------
async function viewAdmin() {
  if (!state.token) return requireLogin("Admin sign in", viewAdmin);
  const to = todayLocal(), from = addDays(to, -29);
  $("#view").innerHTML = `<div class="hero"><div><h1>Dashboard</h1><p class="muted">Last 30 days · ${esc(from)} to ${esc(to)}</p></div></div><div id="dash"><div class="empty">Loading…</div></div>`;
  const [stats, mail, waitlist] = await Promise.all([
    api(`/api/admin/stats?from=${from}&to=${to}`), api("/api/admin/notifications"), api("/api/admin/waitlist"),
  ]);
  const pct = (x) => `${Math.round(x * 100)}%`;
  const revenue = stats.services.reduce((a, s) => a + s.revenueCents, 0);
  $("#dash").innerHTML = `
    <div class="kpis">
      <div class="card kpi"><div class="v">${stats.totalBookings}</div><div class="l">bookings</div></div>
      <div class="card kpi"><div class="v">${pct(stats.utilization)}</div><div class="l">of staffed hours booked</div></div>
      <div class="card kpi"><div class="v">${pct(stats.noShowRate)}</div><div class="l">no-show rate</div></div>
      <div class="card kpi"><div class="v">${pct(stats.cancellationRate)}</div><div class="l">cancelled</div></div>
      <div class="card kpi"><div class="v">$${(revenue / 100).toLocaleString("en-CA", { maximumFractionDigits: 0 })}</div><div class="l">revenue (excl. no-shows)</div></div>
    </div>
    <div class="two">
      <div class="card"><div class="row" style="justify-content:space-between"><h2>Bookings per day</h2>
        <div class="legend"><span><i style="background:var(--accent-2)"></i>kept</span><span><i style="background:#d4cfc4"></i>cancelled</span></div></div>
        ${chart(stats.days)}</div>
      <div class="card"><h2>By service</h2><table><thead><tr><th>Service</th><th class="r">Bookings</th><th class="r">Revenue</th></tr></thead>
        <tbody>${stats.services.map((s) => `<tr><td>${esc(s.name)}</td><td class="r">${s.bookings}</td><td class="r">${money(s.revenueCents)}</td></tr>`).join("")}</tbody></table></div>
    </div>
    <div class="two" style="margin-top:1.2rem">
      <div class="card"><h2>Email outbox</h2><p class="muted small">Written in the same transaction as the booking change, then sent by a background worker with retries.</p>
        <table><thead><tr><th>To</th><th>Subject</th><th class="r">Status</th></tr></thead><tbody>
        ${mail.slice(0, 12).map((n) => `<tr><td class="small">${esc(n.toEmail)}</td><td class="small">${esc(n.subject)}</td><td class="r"><span class="status ${n.sentAt ? "" : "Offered"}">${n.failed ? "failed" : n.sentAt ? "sent" : `try ${n.attempts + 1}`}</span></td></tr>`).join("") || `<tr><td colspan="3" class="muted">Nothing sent yet.</td></tr>`}
        </tbody></table></div>
      <div class="card"><h2>Waitlist</h2>${waitlist.length ? `<div class="list">${waitlist.map((w) => `<div class="item small"><span>${esc(w.serviceName)} · ${dayLabel(ymdToNoon(w.date))}</span><span class="status ${w.status}">${w.status}</span></div>`).join("")}</div>` : `<p class="muted small">Nobody is waiting.</p>`}</div>
    </div>`;
}

function chart(days) {
  if (!days.length) return `<div class="empty">No data</div>`;
  const W = 640, H = 220, pad = 24, max = Math.max(...days.map((d) => d.booked + d.cancelled), 1);
  const bw = (W - pad * 2) / days.length;
  const y = (v) => (H - pad) - (v / max) * (H - pad * 2);
  return `<svg class="chart" viewBox="0 0 ${W} ${H}" role="img" aria-label="Bookings per day">
    ${days.map((d, i) => {
      const x = pad + i * bw + 2, w = Math.max(bw - 4, 2);
      const label = new Date(d.date + "T12:00:00Z");
      return `<rect class="bar" x="${x}" y="${y(d.booked)}" width="${w}" height="${(H - pad) - y(d.booked)}" rx="2"><title>${d.date}: ${d.booked} kept, ${d.cancelled} cancelled</title></rect>
        <rect class="bar cx" x="${x}" y="${y(d.booked + d.cancelled)}" width="${w}" height="${y(d.booked) - y(d.booked + d.cancelled)}" rx="2"/>
        ${i % 5 === 0 ? `<text x="${x}" y="${H - 6}">${label.toLocaleDateString("en-CA", { month: "short", day: "numeric", timeZone: "UTC" })}</text>` : ""}`;
    }).join("")}
    <text x="0" y="${y(max) + 4}">${max}</text>
  </svg>`;
}

// ---------- Router ----------
const routes = { "#/book": viewBook, "#/mine": viewMine, "#/staff": viewStaff, "#/admin": viewAdmin };
async function route() {
  renderChrome();
  const view = routes[location.hash] || viewBook;
  try { await view(); } catch (err) { $("#view").innerHTML = `<div class="empty">${esc(err.message)}</div>`; }
  window.scrollTo({ top: 0 });
}
window.addEventListener("hashchange", route);

(async function init() {
  try {
    [state.info, state.services, state.staff] = await Promise.all([api("/api/info"), api("/api/services"), api("/api/staff")]);
    checkZone();
    $("#biz").textContent = state.info.businessName;
    document.title = `${state.info.businessName} · SlotBook`;
  } catch {
    $("#view").innerHTML = `<div class="empty">The API is waking up (free hosting sleeps when idle). Refresh in a few seconds.</div>`;
    return;
  }
  route();
})();

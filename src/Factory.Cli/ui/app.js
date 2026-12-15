// factory ui (ADR-043). Everything the server sends is untrusted model or GitHub text: it goes into
// the page as text (textContent), never as HTML, and links are only ever https URLs the server built.
"use strict";

const token = document.querySelector('meta[name="factory-token"]').content;
const $ = (id) => document.getElementById(id);
let view = null;
let tab = "events";
let issueFilter = "";
const opened = new Set();   // the runs whose "what it did" is open, kept across the updates

function el(tag, attrs, ...children) {
  const node = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v === null || v === undefined || v === false) continue;
    if (k === "class") node.className = v;
    else if (k === "onclick") node.addEventListener("click", v);
    else node.setAttribute(k, v);
  }
  for (const c of children) {
    if (c === null || c === undefined || c === false) continue;
    node.append(c instanceof Node ? c : document.createTextNode(String(c)));
  }
  return node;
}

function link(url, text) {
  if (typeof url !== "string" || !url.startsWith("https://")) return null;
  return el("a", { href: url, target: "_blank", rel: "noopener noreferrer" }, text);
}

function ago(iso, now) {
  if (!iso) return "?";
  const s = Math.max(0, (new Date(now) - new Date(iso)) / 1000);
  if (s < 60) return `${Math.floor(s)}s`;
  if (s < 3600) return `${Math.floor(s / 60)}m`;
  if (s < 86400) return `${Math.floor(s / 3600)}h ${String(Math.floor((s % 3600) / 60)).padStart(2, "0")}m`;
  return `${Math.floor(s / 86400)}d ${String(Math.floor((s % 86400) / 3600)).padStart(2, "0")}h`;
}

function hhmm(iso) {
  if (!iso) return "?";
  const d = new Date(iso);
  const time = d.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", second: "2-digit" });
  return d.toDateString() === new Date().toDateString() ? time : `${d.toLocaleDateString([], { month: "short", day: "numeric" })} ${time}`;
}
const hhmm = (iso) => (iso ? new Date(iso).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", second: "2-digit" }) : "?");

async function act(path, question) {
  if (question && !confirm(question)) return;
  try {
    const res = await fetch(path, { method: "POST", headers: { "X-Factory-Token": token } });
    if (!res.ok) {
      const body = await res.json().catch(() => ({}));
      alert(`refused (${res.status}): ${body.error || "see the server's log"}`);
    }
  } catch (e) {
    alert(`not sent: ${e}`);
  }
}

function renderHeader(v) {
  $("repo").textContent = v.repo;
  const h = v.health;
  const chips = [
    el("span", { class: v.paused ? "chip bad" : v.tick_running ? "chip on" : "chip" },
      v.paused ? "paused" : v.tick_running ? `tick running · ${h.running}/${h.parallel}` : "tick idle"),
    el("span", { class: h.runs_per_day && h.runs_today >= h.runs_per_day ? "chip bad" : "chip" },
      `runs today ${h.runs_today}${h.runs_per_day ? "/" + h.runs_per_day : ""}`),
    el("span", { class: "chip" }, `last tick output ${ago(h.tick_log_written, v.now)} ago`),
  ];
  if (v.waits_for_you.length) chips.push(el("span", { class: "chip warn" }, `${v.waits_for_you.length} wait${v.waits_for_you.length === 1 ? "s" : ""} for you`));
  if (v.git_hub_error) chips.push(el("span", { class: "chip bad", title: v.git_hub_error }, "GitHub: last read failed"));
  $("chips").replaceChildren(...chips);
  const pause = $("pause");
  pause.hidden = false;
  pause.textContent = v.paused ? "▶ Resume" : "⏸ Pause";
  pause.className = v.paused ? "" : "danger";
  pause.onclick = () => v.paused
    ? act("/api/resume")
    : act("/api/pause", "Pause the factory? The tick starts nothing new; the stages that run now finish.");
}

function renderYou(v) {
  const cards = v.waits_for_you.map((w) =>
    el("div", { class: "card" },
      el("div", { class: "t" }, link(w.issue_url, `#${w.issue}`), " ", w.title),
      el("div", { class: "why" }, `${w.kind}: ${w.why}`),
      el("div", {}, "type on GitHub: ", el("code", {}, w.hint), " ", link(w.pr_url, w.pr ? `PR #${w.pr}` : ""))));
  $("you").replaceChildren(...(cards.length ? cards : [el("div", { class: "empty" }, "nothing waits for you")]));
}

function renderPipeline(v) {
  const rows = v.pipeline.map((r) =>
    el("tr", {},
      el("td", {}, link(r.issue_url, `#${r.issue}`)),
      el("td", {}, r.title),
      el("td", {}, r.status),
      el("td", { title: r.since || "no recorded move into it" }, r.since ? ago(r.since, v.now) : "–"),
      el("td", { class: `state ${r.state}` }, r.state === "you" ? "for you" : r.state),
      el("td", { class: "why" }, r.why),
      el("td", { class: "links" }, link(r.pr_url, `PR #${r.pr}`), link(r.langfuse_url, "trace")),
      el("td", { class: "num" }, usd(r.cost_usd)),
      el("td", {},
        r.can_stop ? el("button", { type: "button", class: "danger", onclick: () => act(`/api/issues/${r.issue}/stop`, `Stop the ${r.role} run on #${r.issue}? It then waits until you run it again.`) }, "■ Stop") : null,
        r.can_run ? el("button", { type: "button", title: "the tick runs it at its next round, past any pause or failed run", onclick: () => act(`/api/issues/${r.issue}/run`, `Run #${r.issue}'s stage at the tick's next round?`) }, "↻ Run now") : null)));
  $("pipeline").replaceChildren(...(rows.length ? rows : [el("tr", {}, el("td", { colspan: "9", class: "empty" }, "no open issue in the pipeline"))]));
}

function renderAgents(v) {
  const cards = v.agents.map((a) =>
    el("div", { class: a.running ? "agent live" : "agent" },
      el("div", { class: "head" },
        el("strong", {}, a.issue ? `#${a.issue} ${a.role}` : a.role),
        el("span", { class: "meta" }, `${a.model} · attempt ${a.attempt} · ${a.running ? "running" : a.ended ? "done" : "cut off"} · ${a.minutes} min`)),
      el("div", { class: "meta" }, `tokens ${a.tokens_in.toLocaleString()} in / ${a.tokens_out.toLocaleString()} out · ${usd(a.cost_usd)} · started ${hhmm(a.started)}`),
      el("div", {}, "last tool: ", el("code", {}, a.last_tool || "–")),
      a.running
        ? el("pre", {}, a.tail.join("\n"))
        : details(`${a.issue}|${a.role}|${a.started}`, a.tail)));
  $("agents").replaceChildren(...(cards.length ? cards : [el("div", { class: "empty" }, "no run yet")]));
}

function details(key, tail) {
  const box = el("details", { open: opened.has(key) }, el("summary", {}, "what it did"), el("pre", {}, tail.join("\n")));
  box.addEventListener("toggle", () => (box.open ? opened.add(key) : opened.delete(key)));
  return box;
}

function stat(k, v, cls, frac) {
  let bar = null;
  if (frac !== undefined) {
    const fill = el("i");
    fill.style.width = `${Math.min(100, Math.round(frac * 100))}%`;   // CSSOM, which the CSP allows; a style attribute it doesn't
    bar = el("div", { class: "bar" }, fill);
  }
  return el("div", { class: "stat" }, el("div", { class: "k" }, k), el("div", { class: `v ${cls || ""}` }, v), bar);
}

function renderHealth(v) {
  const h = v.health;
  $("health").replaceChildren(
    stat("stage runs today", `${h.runs_today}${h.runs_per_day ? " / " + h.runs_per_day : ""}`, h.runs_per_day && h.runs_today >= h.runs_per_day ? "bad" : "", h.runs_per_day ? h.runs_today / h.runs_per_day : undefined),
    stat("running now", `${h.running} / ${h.parallel}`),
    stat("last event", `${ago(h.last_event, v.now)} ago`),
    stat("crashes 24h", h.crashes24h, h.crashes24h ? "bad" : ""),
    stat("throttled 24h", h.throttled24h, h.throttled24h ? "warn" : ""),
    stat("failed runs 24h", h.failed24h, h.failed24h ? "warn" : ""),
    stat("spent today (est.)", usd(h.cost_today)),
    stat("spent this month (est.)", `${usd(h.cost_month)}${h.monthly_usd ? " / $" + h.monthly_usd : ""}`, h.monthly_usd && h.cost_month >= 0.8 * h.monthly_usd ? "warn" : "", h.monthly_usd ? h.cost_month / h.monthly_usd : undefined),
    stat("limit per ticket", h.per_ticket_usd ? `$${h.per_ticket_usd}` : "none"));
}

function renderFilter(v) {
  const select = $("issue-filter");
  const issues = [...new Set(v.pipeline.map((r) => r.issue).concat(v.events.map((e) => e.issue).filter((n) => n > 0)))].sort((a, b) => a - b);
  const have = [...select.options].slice(1).map((o) => Number(o.value));
  if (issues.join() !== have.join()) {
    select.replaceChildren(el("option", { value: "" }, "all"), ...issues.map((n) => el("option", { value: String(n) }, `#${n}`)));
    select.value = issueFilter;
  }
}

function renderLog(v) {
  const box = $("log");
  let rows;
  if (tab === "events") {
    rows = v.events
      .filter((e) => !issueFilter || String(e.issue) === issueFilter)
      .map((e) => el("div", { class: "row" },
        el("span", { class: "ts" }, `${hhmm(e.ts)}`),
        e.issue ? `#${e.issue} ` : "",
        el("strong", {}, e.stage), " ",
        el("span", { class: /crash|needs_human|fail|stopped/.test(e.outcome) ? "bad" : "" }, e.outcome),
        e.move ? ` ${e.move}` : "", e.actor !== e.stage ? ` (${e.actor})` : "",
        e.detail ? ` · ${e.detail}` : "", " ", link(e.langfuse_url, "trace")));
  } else {
    rows = v.tick_log
      .filter((l) => !issueFilter || l.startsWith(`#${issueFilter} `) || l.includes(`#${issueFilter}:`) || l.includes(`#${issueFilter} `))
      .map((l) => el("div", { class: /error|failed|crash/i.test(l) ? "row bad" : "row" }, l));
  }

  const top = box.scrollTop;
  box.replaceChildren(...(rows.length ? rows : [el("div", { class: "empty" }, "nothing")]));
  if ($("follow").checked) box.scrollTop = tab === "events" ? 0 : box.scrollHeight;
  else box.scrollTop = top;
}

function render(v) {
  view = v;
  renderHeader(v);
  renderYou(v);
  renderPipeline(v);
  renderAgents(v);
  renderHealth(v);
  renderFilter(v);
  renderLog(v);
}

for (const b of document.querySelectorAll(".tab")) {
  b.addEventListener("click", () => {
    tab = b.dataset.tab;
    document.querySelectorAll(".tab").forEach((t) => t.classList.toggle("active", t === b));
    if (view) renderLog(view);
  });
}
document.querySelector('.tab[data-tab="events"]').classList.add("active");
$("issue-filter").addEventListener("change", (e) => { issueFilter = e.target.value; if (view) renderLog(view); });

const stream = new EventSource("/api/stream");
stream.onmessage = (m) => {
  $("conn").textContent = `live · ${new Date().toLocaleTimeString()}`;
  $("conn").className = "conn";
  render(JSON.parse(m.data));
};
stream.onerror = () => {
  $("conn").textContent = "disconnected; retrying…";
  $("conn").className = "conn bad";
};

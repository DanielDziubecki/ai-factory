// factory ui (ADR-043). Everything the server sends is untrusted model or GitHub text: it goes into
// the page as text (textContent), never as HTML, and links are only ever https URLs the server built.
"use strict";

const token = document.querySelector('meta[name="factory-token"]').content;
const $ = (id) => document.getElementById(id);
let view = null;
let tab = "events";
let issueFilter = "";
const folds = new Map();   // key -> open, so a fold Daniel opened or closed stays so across the updates

function el(tag, attrs, ...children) {
  const node = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v === null || v === undefined || v === false) continue;
    if (k === "class") node.className = v;
    else if (k === "onclick") node.addEventListener("click", v);
    else node.setAttribute(k, v === true ? "" : v);
  }
  for (const c of children.flat()) {
    if (c === null || c === undefined || c === false || c === "") continue;
    node.append(c instanceof Node ? c : document.createTextNode(String(c)));
  }
  return node;
}

function link(url, text, cls) {
  if (typeof url !== "string" || !url.startsWith("https://")) return null;
  return el("a", { href: url, target: "_blank", rel: "noopener noreferrer", class: cls }, text);
}

/** A <details> whose open state is remembered under key; closed unless open is asked for. */
function fold(key, open, cls, summary, ...body) {
  const box = el("details", { class: cls, open: folds.has(key) ? folds.get(key) : open }, el("summary", {}, summary), ...body);
  box.addEventListener("toggle", () => folds.set(key, box.open));
  return box;
}

function span(seconds) {
  const s = Math.max(0, seconds);
  if (s < 60) return `${Math.floor(s)}s`;
  if (s < 3600) return `${Math.floor(s / 60)}m`;
  if (s < 86400) return `${Math.floor(s / 3600)}h ${String(Math.floor((s % 3600) / 60)).padStart(2, "0")}m`;
  return `${Math.floor(s / 86400)}d ${String(Math.floor((s % 86400) / 3600)).padStart(2, "0")}h`;
}

const ago = (iso, now) => (iso ? span((new Date(now) - new Date(iso)) / 1000) : "?");

function hhmm(iso) {
  if (!iso) return "?";
  const d = new Date(iso);
  const time = d.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
  return d.toDateString() === new Date().toDateString() ? time : `${d.toLocaleDateString([], { month: "short", day: "numeric" })} ${time}`;
}

const usd = (n) => (n > 0 ? `$${n.toFixed(n < 1 ? 3 : 2)}` : "–");
const plural = (n, word) => `${n} ${word}${n === 1 ? "" : "s"}`;
const shortModel = (m) => (m || "").split("/").pop();
const issueUrl = (v, n) => `https://github.com/${v.repo}/issues/${n}`;

function toast(text) {
  const t = el("div", { class: "toast", role: "status" }, text);
  document.body.append(t);
  setTimeout(() => t.remove(), 1800);
}

async function copy(text) {
  try {
    if (navigator.clipboard && window.isSecureContext) await navigator.clipboard.writeText(text);
    else {
      // http over a tunnel name isn't a secure context: the old way still works there
      const area = el("textarea", { readonly: true });
      area.value = text;
      document.body.append(area);
      area.select();
      document.execCommand("copy");
      area.remove();
    }
    toast(`copied: ${text.trim()}`);
  } catch {
    toast("could not copy; select it by hand");
  }
}

async function act(path, question) {
  if (question && !confirm(question)) return;
  try {
    const res = await fetch(path, { method: "POST", headers: { "X-Factory-Token": token } });
    if (!res.ok) {
      const body = await res.json().catch(() => ({}));
      alert(`refused (${res.status}): ${body.error || "see the server's log"}`);
    } else toast("sent; the tick picks it up");
  } catch (e) {
    alert(`not sent: ${e}`);
  }
}

// ---- top: is it running, paused or blocked, and why

function renderStatus(v) {
  const o = v.overall;
  const h = v.health;
  $("repo").textContent = v.repo.split("/").pop();
  $("repo").title = v.repo;
  $("pill").textContent = o.state;
  $("pill").className = `pill ${o.state}`;
  $("status").className = `status card ${o.state}`;
  $("headline").textContent = o.headline;
  $("holds").replaceChildren(...o.holds.map((t) => el("li", {}, t)));
  $("warnings").replaceChildren(...o.warnings.map((t) => el("li", {}, t)));
  const full = h.runs_per_day && h.runs_today >= h.runs_per_day;
  const near = h.runs_per_day && h.runs_today >= 0.8 * h.runs_per_day;
  $("stats").replaceChildren(
    el("span", {}, "runs today ", el("b", { class: full ? "bad" : near ? "warn" : "" }, `${h.runs_today}${h.runs_per_day ? "/" + h.runs_per_day : ""}`)),
    el("span", {}, "running ", el("b", {}, `${h.running}/${h.parallel}`)),
    el("span", {}, "spent today ", el("b", {}, usd(h.cost_today))),
    el("span", {}, "this month ", el("b", {}, `${usd(h.cost_month)}${h.monthly_usd ? " of $" + h.monthly_usd : ""}`)),
    el("span", {}, "tick ", el("b", {}, h.tick_log_written ? `${ago(h.tick_log_written, v.now)} ago` : "never")),
    el("span", {}, "GitHub read ", el("b", { class: v.git_hub_error ? "bad" : "" }, v.git_hub_read ? `${ago(v.git_hub_read, v.now)} ago` : "not yet")));

  const pause = $("pause");
  pause.hidden = false;
  pause.textContent = v.paused ? "▶ Resume" : "⏸ Pause";
  pause.className = v.paused ? "big primary" : "big danger";
  pause.onclick = () => v.paused
    ? act("/api/resume")
    : act("/api/pause", "Pause the factory? The tick starts nothing new; the stages that run now finish.");
}

// ---- what waits for Daniel: the link and the exact command

function commands(hint) {
  return hint.split(" · ").map((part) => {
    const text = part.trim();
    if (!text.startsWith("/")) return el("span", { class: "hint" }, text);
    const cut = text.indexOf(" <");
    const typed = cut < 0 ? text.split(" (")[0] : text.slice(0, cut) + " ";
    const note = cut < 0 ? text.slice(typed.length).trim() : text.slice(cut).trim();
    return el("span", { class: "cmd" }, typed.trim(), note ? el("span", { class: "hint" }, note) : null,
      el("button", { type: "button", title: `copy ${typed.trim()}`, onclick: () => copy(typed) }, "Copy"));
  });
}

function renderYou(v) {
  const items = v.waits_for_you;
  $("you-count").textContent = String(items.length);
  $("you-count").className = items.length ? "count hot" : "count";
  const cards = items.map((w) => {
    const typed = w.hint.includes("/");
    return el("div", { class: "card wait" },
      el("div", { class: "title" }, el("span", { class: "kind" }, w.kind), link(w.issue_url, `#${w.issue}`), " ", w.title),
      // the crux in two or three sentences, why it stopped and what you decide (ADR-052); text, never HTML
      w.summary ? el("p", { class: "brief" }, w.summary) : el("div", { class: "why" }, w.why),
      typed ? el("div", { class: "hint" }, "Comment on the issue with one of:") : null,
      el("div", { class: "do" }, commands(w.hint)),
      el("div", { class: "do" },
        talkButton(w.issue, w.title, "big"),
        link(w.issue_url, `Open issue #${w.issue} ↗`, "linkbtn"),
        w.pr ? link(w.pr_url, `Open PR #${w.pr} ↗`, "linkbtn") : null));
  });
  $("you").replaceChildren(...(cards.length ? cards : [el("div", { class: "empty" }, "Nothing waits for you.")]));
}

// ---- what each agent does now

/**
 * A run's lines, newest first. What the model said over several lines (an answer, a JSON object)
 * stays one block in its own order, with the "… N more line(s)" note that follows it: reversed
 * line by line it would read upside down.
 */
function stream(tail, key) {
  const blocks = [];
  for (const raw of tail) {
    const line = raw.trim();
    const last = blocks[blocks.length - 1];
    if (line.startsWith("“")) {
      const text = line.slice(1).replace(/^ /, "");
      if (last && last.cls === "said" && !last.closed) last.lines.push(text);
      else blocks.push({ cls: "said", lines: [text] });
    } else if (line.startsWith("…") && last && last.cls === "said" && !last.closed) {
      last.lines.push(line);
      last.closed = true;
    } else {
      const cls = line.startsWith("→") ? "call" : line.startsWith("■") ? "end" : "dim";
      blocks.push({ cls, lines: [line] });
    }
  }
  return el("div", { class: "stream", "data-scroll": key },
    blocks.reverse().map((b) => el("div", { class: b.cls }, b.lines.join("\n"))));
}

function agentCard(v, a, live) {
  const key = `${a.issue}|${a.role}|${a.started}`;
  return el("div", { class: live ? "card agent live" : "card agent" },
    el("div", { class: "head" },
      live ? el("span", { class: "dot", "aria-hidden": "true" }) : null,
      el("strong", {}, a.issue ? link(issueUrl(v, a.issue), `#${a.issue}`) : null, " ", a.role),
      el("span", { class: "meta" }, live ? `for ${a.minutes} min` : `${a.ended ? "done" : "cut off"} · ${a.minutes} min · ${hhmm(a.started)}`)),
    el("div", { class: "meta" }, `${shortModel(a.model)} · attempt ${a.attempt} · ${(a.tokens_in + a.tokens_out).toLocaleString()} tokens · ${usd(a.cost_usd)}`),
    a.last_tool ? el("div", { class: "tool" }, live ? "now: " : "last: ", a.last_tool) : null,
    fold(`run:${key}`, false, "sub", live ? "Live output, newest first" : "What it did, newest first", stream(a.tail, `run:${key}`)));
}

function renderAgents(v) {
  const live = v.agents.filter((a) => a.running);
  const done = v.agents.filter((a) => !a.running);
  $("agents-count").textContent = String(live.length);
  const due = v.pipeline.filter((r) => r.state === "due");
  const idle = [el("div", { class: "empty" }, "No agent is running.",
    due.length ? ` Next round: ${due.map((r) => `#${r.issue} ${r.why.split(" ")[0]}`).join(", ")}.` : "")];
  $("agents").replaceChildren(...(live.length ? live.map((a) => agentCard(v, a, true)) : idle));
  $("recent-sum").textContent = done.length ? `${done.length}, newest first` : "none yet";
  $("recent").replaceChildren(...(done.length ? done.map((a) => runRow(v, a)) : [el("div", { class: "empty" }, "No finished run yet.")]));
}

/** A finished run on one line; opening it shows its last tool call and what it did. */
function runRow(v, a) {
  const key = `${a.issue}|${a.role}|${a.started}`;
  return fold(`run:${key}`, false, "run",
    [el("span", { class: "ts" }, hhmm(a.started)),
      el("strong", {}, a.issue ? `#${a.issue} ` : "", a.role),
      el("span", { class: a.ended ? "meta" : "meta warn" }, `${a.ended ? "done" : "cut off"} · ${a.minutes} min · ${usd(a.cost_usd)}`)],
    el("div", { class: "meta" }, a.issue ? link(issueUrl(v, a.issue), `issue #${a.issue} ↗`) : null,
      ` · ${shortModel(a.model)} · attempt ${a.attempt} · ${(a.tokens_in + a.tokens_out).toLocaleString()} tokens`),
    a.last_tool ? el("div", { class: "tool" }, "last: ", a.last_tool) : null,
    stream(a.tail, `run:${key}`));
}

// ---- tickets grouped by stage, like the board

const wide = window.matchMedia("(min-width: 1100px)");   // columns side by side: each has room to stay open
const stateLabel = { running: "running", due: "next round", you: "waits for you", waiting: "waiting" };

function ticket(v, r) {
  return el("div", { class: `ticket ${r.state}` },
    el("div", { class: "title" }, el("span", { class: `badge ${r.state}` }, stateLabel[r.state] || r.state), " ",
      link(r.issue_url, `#${r.issue}`), " ", r.title),
    (r.since || r.last)
      ? el("div", { class: "line" }, el("span", { class: "k" }, "in status "), r.since ? ago(r.since, v.now) : "–",
        r.last ? [el("span", { class: "k" }, " · last: "), r.last, el("span", { class: "k" }, ` (${ago(r.last_at, v.now)} ago)`)] : null)
      : null,
    el("div", { class: "line k" }, r.why),
    (r.pr || r.langfuse_url || r.cost_usd > 0)
      ? el("div", { class: "links" }, r.pr ? link(r.pr_url, `PR #${r.pr} ↗`) : null, link(r.langfuse_url, "trace ↗"),
        r.cost_usd > 0 ? el("span", { class: "meta" }, `spent ${usd(r.cost_usd)}`) : null)
      : null,
    el("div", { class: "actions" },
      r.can_stop ? el("button", { type: "button", class: "danger", onclick: () => act(`/api/issues/${r.issue}/stop`, `Stop the ${r.role} run on #${r.issue}? It then waits until you run it again.`) }, "■ Stop") : null,
      r.can_run ? el("button", { type: "button", title: "the tick runs it at its next round, past any pause or failed run", onclick: () => act(`/api/issues/${r.issue}/run`, `Run #${r.issue}'s stage at the tick's next round?`) }, "↻ Run now") : null,
      talkButton(r.issue, r.title, "small")));
}

function renderBoard(v) {
  const cols = [];
  for (const r of v.pipeline) {
    const last = cols[cols.length - 1];
    if (last && last.status === r.status) last.rows.push(r);
    else cols.push({ status: r.status, rows: [r] });
  }
  $("tickets-count").textContent = String(v.pipeline.length);
  const nodes = cols.map((c) => {
    const busy = c.rows.some((r) => r.state !== "waiting");
    return fold(`col:${c.status}`, wide.matches || busy || c.rows.length <= 4, "col",
      [c.status, " ", el("span", { class: "count" }, String(c.rows.length))],
      el("div", { class: "col-body", "data-scroll": `col:${c.status}` }, c.rows.map((r) => ticket(v, r))));
  });
  $("board").replaceChildren(...(nodes.length ? nodes : [el("div", { class: "empty" }, "No open issue in the pipeline.")]));
}

// ---- logs, newest first, only while open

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
  if (!$("logs-box").open) return;
  renderFilter(v);
  let rows;
  if (tab === "events") {
    rows = v.events
      .filter((e) => !issueFilter || String(e.issue) === issueFilter)
      .map((e) => el("div", { class: "ev" },
        el("span", { class: "ts" }, hhmm(e.ts)),
        el("span", { class: /crash|needs_human|fail|stopped/.test(e.outcome) ? "what bad" : "what" }, e.issue ? `#${e.issue} ` : "", e.text || `${e.stage} ${e.outcome}`),
        (e.detail || e.langfuse_url) ? el("span", { class: "detail" }, e.detail || "", " ", link(e.langfuse_url, "trace ↗")) : null));
  } else {
    rows = [...v.tick_log].reverse()
      .filter((l) => !issueFilter || l.startsWith(`#${issueFilter} `) || l.includes(`#${issueFilter}:`) || l.includes(`#${issueFilter} `))
      .map((l) => el("div", { class: /error|failed|crash/i.test(l) ? "tl bad" : "tl" }, l));
  }
  $("log").replaceChildren(...(rows.length ? rows : [el("div", { class: "empty" }, "nothing")]));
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
  $("health-sum").textContent = `${plural(h.crashes24h, "crash")} · ${plural(h.failed24h, "failed run")} in 24h`;
  $("health").replaceChildren(
    stat("stage runs today", `${h.runs_today}${h.runs_per_day ? " / " + h.runs_per_day : ""}`, h.runs_per_day && h.runs_today >= h.runs_per_day ? "bad" : "", h.runs_per_day ? h.runs_today / h.runs_per_day : undefined),
    stat("running now", `${h.running} / ${h.parallel}`),
    stat("last event", `${ago(h.last_event, v.now)} ago`),
    stat("crashes 24h", h.crashes24h, h.crashes24h ? "bad" : ""),
    stat("throttled 24h", h.throttled24h, h.throttled24h ? "warn" : ""),
    stat("failed runs 24h", h.failed24h, h.failed24h ? "warn" : ""),
    stat("spent today (est.)", usd(h.cost_today)),
    stat("spent this month (est.)", `${usd(h.cost_month)}${h.monthly_usd ? " / $" + h.monthly_usd : ""}`, h.monthly_usd && h.cost_month >= 0.8 * h.monthly_usd ? "warn" : "", h.monthly_usd ? h.cost_month / h.monthly_usd : undefined),
    stat("limit per ticket", h.per_ticket_usd ? `$${h.per_ticket_usd}` : "none"),
    // ADR-062: the last deploy, its state and commit; a failed one says so in the warnings too
    stat("last deploy", v.deploy ? `${v.deploy.state} · ${v.deploy.sha}${v.deploy.at ? " · " + ago(v.deploy.at, v.now) + " ago" : ""}` : "none yet",
      !v.deploy ? "" : v.deploy.state === "rollback_failed" ? "bad" : v.deploy.state === "deployed" ? "" : "warn"));
}

let lastLogKey = "";

// ---- the factory's own friction (ADR-057): issues the judge filed and factory-ops' draft PRs, last 7 days

function renderFriction(v) {
  const rows = v.friction || [];
  const prs = rows.filter((r) => r.kind === "ops_pr").length;
  $("friction-sum").textContent = rows.length ? `${rows.length - prs} issue(s), ${prs} PR(s) to review` : "nothing found";
  $("friction").replaceChildren(...(rows.length
    ? rows.map((r) => el("div", { class: "run" },
      el("span", { class: "kind" }, r.kind === "ops_pr" ? "PR" : "friction"), " ",
      link(r.url, r.kind === "ops_pr" ? `PR #${r.pr}` : `#${r.issue}`), " ", r.what))
    : [el("div", { class: "empty" }, "The judge found nothing this week.")]));
}

function render(v) {
  view = v;
  // the page is rebuilt every two seconds: a box Daniel scrolled keeps its place
  const scrolled = new Map([...document.querySelectorAll("[data-scroll]")].map((n) => [n.dataset.scroll, n.scrollTop]));
  renderStatus(v);
  renderYou(v);
  renderAgents(v);
  renderBoard(v);
  // the log is most of the page: rebuild it only when its events or tick lines changed
  const logKey = JSON.stringify([v.events, v.tick_log]);
  if (logKey !== lastLogKey) { lastLogKey = logKey; renderLog(v); }
  renderFriction(v);
  renderHealth(v);
  if (chatIssue) {
    // a chat opened from the address (#chat-N) before the first update gets its title and link now
    if (!$("chat-name").textContent) $("chat-name").textContent = (v.pipeline.find((r) => r.issue === chatIssue) || {}).title || "";
    if (!$("chat-issue").querySelector("a")) $("chat-issue").replaceChildren(link(issueUrl(v, chatIssue), `#${chatIssue}`));
    const reads = $("chat-facts").textContent.split(" · the agent reads ")[1];
    $("chat-facts").textContent = chatFacts() + (reads ? ` · the agent reads ${reads}` : "");
  }
  document.querySelectorAll("[data-scroll]").forEach((n) => { const top = scrolled.get(n.dataset.scroll); if (top) n.scrollTop = top; });
}

for (const b of document.querySelectorAll(".tab")) {
  b.addEventListener("click", () => {
    tab = b.dataset.tab;
    document.querySelectorAll(".tab").forEach((t) => { t.classList.toggle("active", t === b); t.setAttribute("aria-selected", String(t === b)); });
    if (view) renderLog(view);
  });
}
document.querySelector('.tab[data-tab="events"]').classList.add("active");
$("issue-filter").addEventListener("change", (e) => { issueFilter = e.target.value; if (view) renderLog(view); });
$("logs-box").addEventListener("toggle", () => { if (view) renderLog(view); });

const stream_ = new EventSource("/api/stream");
stream_.onmessage = (m) => {
  $("conn").className = "conn";
  $("conn").replaceChildren("● ", el("span", { class: "conn-text" }, "live"));
  $("conn").title = `updated ${new Date().toLocaleTimeString()}`;
  render(JSON.parse(m.data));
};
stream_.onerror = () => {
  $("conn").className = "conn bad";
  $("conn").replaceChildren("● ", el("span", { class: "conn-text" }, "offline, retrying"));
  $("conn").title = "the page lost the server; it reconnects by itself";
};

// ---- the issue chat (ADR-054): talk an issue through with an agent, then apply the one command it proposes.
// Everything in it is model or GitHub text too: textContent only, never HTML.

let chatIssue = 0;
let chatFollow = null;   // the EventSource of a running turn

async function post(path, body) {
  const res = await fetch(path, {
    method: "POST",
    headers: { "X-Factory-Token": token, "Content-Type": "application/json" },
    body: JSON.stringify(body || {}),
  });
  const data = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(data.error || data.detail || `refused (${res.status})`);
  return data;
}

/**
 * The agent's Markdown, a little of it: **bold** and `code` become <strong> and <code> elements, the rest
 * stays text with its line breaks. Built from DOM nodes, never from HTML, so the text can't add markup.
 */
function rich(text) {
  return (text || "").split(/(\*\*[^*\n]+\*\*|`[^`\n]+`)/).filter((part) => part !== "").map((part) =>
    part.length > 4 && part.startsWith("**") && part.endsWith("**") ? el("strong", {}, part.slice(2, -2))
      : part.length > 2 && part.startsWith("`") && part.endsWith("`") ? el("code", {}, part.slice(1, -1))
        : document.createTextNode(part));
}

function talkButton(issue, title, cls) {
  return el("button", { type: "button", class: `talk ${cls || ""}`, title: "talk this issue through with an agent and decide together", onclick: () => openChat(issue, title) }, "💬 Talk it through");
}

function chatFacts() {
  const v = view;
  if (!v || !chatIssue) return "";
  const row = v.pipeline.find((r) => r.issue === chatIssue);
  const wait = v.waits_for_you.find((w) => w.issue === chatIssue);
  const parts = [];
  if (row) parts.push(`status:${row.status}`);
  if (wait && wait.hint.includes("/")) parts.push(`takes ${wait.hint.replace(/ \(.*?\)/g, "")}`);
  else parts.push("no command applies now: it isn't waiting for you");
  return parts.join(" · ");
}

function openChat(issue, title) {
  chatIssue = issue;
  $("chat-issue").replaceChildren(view ? link(issueUrl(view, issue), `#${issue}`) || `#${issue}` : `#${issue}`);
  $("chat-name").textContent = title || "";
  $("chat-facts").textContent = chatFacts();
  $("chat").hidden = false;
  if (location.hash !== `#chat-${issue}`) history.replaceState(null, "", `#chat-${issue}`);
  loadChat();
  setTimeout(() => $("chat-input").focus(), 50);
}

function closeChat() {
  chatIssue = 0;
  if (chatFollow) { chatFollow.close(); chatFollow = null; }
  $("chat").hidden = true;
  history.replaceState(null, "", location.pathname);
}

async function loadChat() {
  const issue = chatIssue;
  if (!issue) return;
  try {
    const res = await fetch(`/api/issues/${issue}/chat`);
    const chat = await res.json();
    if (issue !== chatIssue) return;
    renderChat(chat);
    if (chat.running) follow(issue);
  } catch (e) {
    $("chat-log").replaceChildren(el("div", { class: "empty" }, `could not load the chat: ${e}`));
  }
}

function proposalCard(issue, m, running) {
  const p = m.proposal;
  const applied = m.applied;
  return el("div", { class: applied ? "proposal done" : "proposal" },
    el("div", { class: "k" }, applied ? "Applied" : p.open ? "Proposed decision" : "Earlier proposal"),
    el("code", {}, p.command),
    el("div", { class: "why" }, p.reason),
    applied
      ? el("div", { class: "meta" }, `${applied.status}${applied.to ? ` · status:${applied.from} → status:${applied.to}` : ""} · ${hhmm(applied.ts)}`)
      : p.open
        ? el("div", { class: "actions" },
          el("button", { type: "button", class: "primary big", disabled: !!running, title: running ? "the agent is still answering: apply when it has" : "",
            onclick: (e) => applyProposal(issue, p, e.currentTarget) }, "✓ Apply"),
          el("button", { type: "button", onclick: () => { $("chat-input").value = "Not quite: "; $("chat-input").focus(); } }, "Change it"))
        : null);
}

function renderChat(chat) {
  const nodes = [];
  if (chat.worktree) $("chat-facts").textContent = `${chatFacts()} · the agent reads ${chat.worktree}`;
  if (!chat.messages.length) {
    nodes.push(el("div", { class: "empty" },
      "Ask what this issue needs from you, what the reviewer found, or what you would change. "
      + "The agent has read the issue, its comments, its PR and the factory's events, and reads the code read-only. "
      + "When you agree on a decision it proposes one command; nothing happens until you press Apply."));
  }
  for (const m of chat.messages) {
    if (m.from === "daniel") {
      nodes.push(el("div", { class: "msg daniel" }, m.text, el("span", { class: "meta" }, hhmm(m.ts))));
      continue;
    }
    nodes.push(el("div", { class: "msg agent" },
      m.text ? rich(m.text) : (m.error ? "" : "…"),
      m.error ? el("span", { class: "err" }, m.error) : null,
      el("span", { class: "meta" }, `${hhmm(m.ts)}${m.cost_usd ? " · " + usd(m.cost_usd) : ""}`)));
    if (m.proposal) nodes.push(proposalCard(chat.issue, m, chat.running));
  }
  if (chat.running) nodes.push(el("div", { id: "chat-live", class: "msg agent live" }, el("span", { class: "meta" }, "the agent is reading…")));
  $("chat-log").replaceChildren(...nodes);
  $("chat-log").scrollTop = $("chat-log").scrollHeight;
  $("chat-send").disabled = !!chat.running;
}

/** Follows a running turn: what the agent has said so far, and the file it reads now. */
function follow(issue) {
  if (chatFollow) chatFollow.close();
  $("chat-send").disabled = true;
  const source = new EventSource(`/api/issues/${issue}/chat/stream`);
  chatFollow = source;
  source.onmessage = (m) => {
    if (issue !== chatIssue) { source.close(); return; }
    const s = JSON.parse(m.data);
    let live = $("chat-live");
    if (!live) {
      live = el("div", { id: "chat-live", class: "msg agent live" });
      $("chat-log").append(live);
    }
    const near = $("chat-log").scrollHeight - $("chat-log").scrollTop - $("chat-log").clientHeight < 80;
    live.replaceChildren(...rich(s.text), el("span", { class: "meta" }, s.tool ? `${s.phase}: ${s.tool}` : `${s.phase}…`));
    if (near) $("chat-log").scrollTop = $("chat-log").scrollHeight;
    if (s.done) {
      source.close();
      chatFollow = null;
      loadChat();
    }
  };
  source.onerror = () => {
    source.close();
    chatFollow = null;
    setTimeout(loadChat, 2000);   // the turn goes on on the server; look again
  };
}

async function sendChat(e) {
  e.preventDefault();
  const issue = chatIssue;
  const text = $("chat-input").value.trim();
  if (!issue || !text) return;
  $("chat-send").disabled = true;
  try {
    await post(`/api/issues/${issue}/chat`, { message: text });
    $("chat-input").value = "";
    await loadChat();
    follow(issue);
  } catch (err) {
    alert(`not sent: ${err.message}`);
    $("chat-send").disabled = false;
  }
}

async function applyProposal(issue, p, button) {
  // the button is the decision: no dialog (the proposal and its command are on screen); one press only
  if (button) button.disabled = true;
  try {
    const r = await post(`/api/issues/${issue}/chat/apply`, { proposal: p.id });
    toast(r.to ? `applied: status:${r.from} → status:${r.to}` : `applied ${r.done}`);
  } catch (err) {
    alert(err.message);
  }
  loadChat();
}

$("chat-form").addEventListener("submit", sendChat);
$("chat-input").addEventListener("keydown", (e) => {
  // Enter sends, Shift+Enter adds a line; not while an IME is composing a word, and not on a touch
  // keyboard, which has no Shift+Enter: there the Send button sends
  if (e.key !== "Enter" || e.shiftKey || e.isComposing || matchMedia("(pointer: coarse)").matches) return;
  e.preventDefault();
  if (!$("chat-send").disabled) sendChat(e);
});
$("chat-close").addEventListener("click", closeChat);
$("chat-new").addEventListener("click", async () => {
  if (!chatIssue || !confirm(`Start #${chatIssue}'s chat over? The old one is kept on the server.`)) return;
  try { await post(`/api/issues/${chatIssue}/chat/new`); } catch (err) { alert(err.message); }
  loadChat();
});
document.addEventListener("keydown", (e) => { if (e.key === "Escape" && !$("chat").hidden) closeChat(); });
// a click outside the chat closes it, like Escape; the path is read at dispatch, so a click on a button the
// chat re-renders away still counts as inside, and the "Talk it through" buttons open it rather than close it
document.addEventListener("click", (e) => {
  if ($("chat").hidden) return;
  const path = e.composedPath();
  if (path.includes($("chat")) || path.some((n) => n.classList?.contains("talk"))) return;
  closeChat();
});
{
  const m = /^#chat-(\d+)$/.exec(location.hash);
  if (m) openChat(Number(m[1]), "");
}

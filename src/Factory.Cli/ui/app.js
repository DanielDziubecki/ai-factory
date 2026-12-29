// factory ui (ADR-043). Everything the server sends is untrusted model or GitHub text: it goes into
// the page as text (textContent), never as HTML, and links are only ever https URLs the server built.
"use strict";

const token = document.querySelector('meta[name="factory-token"]').content;
const $ = (id) => document.getElementById(id);
let view = null;
let tab = "events";
let issueFilter = "";   // "product#n", or "" for every issue
let productFilter = localStorage.getItem("factory-product") || "";   // "" shows every product (ADR-060)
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
// each product has its own repo (ADR-060): a link is built from the product the row names
const repoOf = (v, product) => ((v.products || []).find((p) => p.name === product) || {}).repo || v.repo;
const issueUrl = (v, product, n) => `https://github.com/${repoOf(v, product)}/issues/${n}`;
const pp = (product) => `/api/p/${encodeURIComponent(product)}`;
const many = (v) => (v.products || []).length > 1;
/** The product a row belongs to, as a small tag, when the page shows more than one. */
const tag = (v, product) => (many(v) && product ? el("span", { class: "prod" }, product) : null);


// a card rises in once, when it first shows up; the updates every two seconds rebuild it without moving it.
// Only the cards of the last complete update are kept, so a panel left open doesn't collect every card it ever showed.
let shownCards = new Set();
let nextCards = new Set();
function entering(key, cls) {
  nextCards.add(key);
  return shownCards.has(key) ? cls : `${cls} enter`;
}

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
  renderProducts(v);
  renderIdea(v);
  renderDraftEntry(v);
  const shown = (v.products || []).find((p) => p.name === productFilter);
  $("repo").textContent = shown ? shown.name : many(v) ? "" : (v.repo || "").split("/").pop();
  $("repo").title = shown ? shown.repo : v.repo || (v.products || []).map((p) => p.repo).join(", ");
  $("pill").textContent = o.state;
  $("pill").className = `pill ${o.state}`;
  $("status").className = `status ${o.state}`;
  $("headline").textContent = o.headline;
  $("holds").replaceChildren(...o.holds.map((t) => el("li", {}, t)));
  if (o.breaker_holds) {
    // ADR-082: the breaker counts runs from Daniel's reset; new failures trip it again
    $("holds").append(el("li", {}, el("button", { class: "big primary", onclick: () => act("/api/breaker-reset",
      "Reset the failure-rate breaker? It forgets the last hour's failures and counts runs from now; new failures trip it again.") }, "↻ Resume despite the breaker")));
  }
  // ADR-085: why the free slots stay free, the first line as its heading
  $("idle-why").replaceChildren(...(o.why || []).map((t, i) => el("li", { class: i === 0 ? "lead" : "" }, t)));
  $("warnings").replaceChildren(...o.warnings.map((t) => el("li", {}, t)));
  const full = h.runs_per_day && h.runs_today >= h.runs_per_day;
  const near = h.runs_per_day && h.runs_today >= 0.8 * h.runs_per_day;
  $("stats").replaceChildren(
    etaItem(shown ? shown.eta : v.eta),
    el("span", {}, "runs today ", el("b", { class: full ? "bad" : near ? "warn" : "" }, `${h.runs_today}${h.runs_per_day ? "/" + h.runs_per_day : ""}`)),
    el("span", {}, "running ", el("b", {}, `${h.running}/${h.parallel}`)),
    el("span", {}, "spent today ", el("b", {}, usd(h.cost_today))),
    el("span", {}, h.monthly_usd ? `this month of $${h.monthly_usd} ` : "this month ", el("b", {}, usd(h.cost_month))),   // the cap in the label: one line, like the other figures
    el("span", {}, "tick ", el("b", {}, h.tick_log_written ? `${ago(h.tick_log_written, v.now)} ago` : "never")),
    el("span", {}, "GitHub read ", el("b", { class: v.git_hub_error ? "bad" : "" }, v.git_hub_read ? `${ago(v.git_hub_read, v.now)} ago` : "not yet")));

  const pause = $("pause");
  pause.hidden = false;
  pause.textContent = v.paused ? "▶ Resume" : many(v) ? "⏸ Pause all" : "⏸ Pause";
  pause.className = v.paused ? "big primary" : "big danger";
  pause.onclick = () => v.paused
    ? act("/api/resume")
    : act("/api/pause", "Pause the factory? The tick starts nothing new on any product; the stages that run now finish.");

  // one product's own pause (ADR-060), when the page shows that product and there are several
  const one = $("pause-product");
  one.hidden = !shown || !many(v) || v.paused;
  if (shown) {
    one.textContent = shown.paused ? `▶ Resume ${shown.name}` : `⏸ Pause ${shown.name}`;
    one.className = shown.paused ? "big primary" : "big";
    one.onclick = () => shown.paused
      ? act(`${pp(shown.name)}/resume`)
      : act(`${pp(shown.name)}/pause`, `Pause ${shown.name}? The tick starts nothing new on it; the other products go on, and its running stages finish.`);
  }
}

// ---- the delivery ETA of the open tickets (ADR-159, ADR-180): p50 to p75, with what it can't count
const hours = (x) => (Math.round(x * 10) / 10).toFixed(1);

function etaItem(eta) {
  if (!eta) return null;
  const n = `n=${eta.sample_size}${eta.cross_product_fallback ? ", cross-product" : ""}`;
  const across = eta.cross_product_fallback ? "merged tickets across all products" : "merged tickets";
  const left = [
    eta.blocked ? `${eta.blocked} held by ${eta.blocked_by}` : "",
    eta.unclaimed ? `${eta.unclaimed} unclaimed` : "",
  ].filter(Boolean);
  const excludes = left.length ? `not counted: ${left.join(", ")}` : "";
  const yours = eta.waiting_for_you ? `${eta.waiting_for_you} waiting for you` : "";
  const note = eta.limit_reset_note;
  const label = el("span", { class: "label" }, "Time left, open tickets · likely–cautious");
  const why = (...parts) => el("span", { class: "why" }, ...parts.filter(Boolean).map((t, i) => el("span", { class: t === excludes || t === yours ? "you" : "" }, t)));
  const reset = note ? el("span", { class: "reset", role: "note" },
    svg("svg", { viewBox: "0 0 16 16", "aria-hidden": "true" }, svg("circle", { cx: 8, cy: 8, r: 6.2 }), svg("path", { d: "M8 4.5V8l2.4 1.6" })), note) : null;
  const cls = (extra) => ["eta", extra, note ? "warn" : ""].filter(Boolean).join(" ");
  if (!eta.sufficient) {
    return el("span", { class: cls("none"), tabindex: 0, title: `Too few merged tickets in the last 30 days to estimate: ${eta.sample_size} of 3.${note ? " " + note + "." : ""}` },
      label, el("b", { "aria-label": "No estimate: insufficient data" }, el("span", { class: "p50" }, "–")),
      why(`insufficient data (n=${eta.sample_size}/3)`), reset);
  }
  if (eta.tickets_counted === 0) {
    return el("span", { class: cls("none"), tabindex: 0, title: `No ticket can be counted${excludes ? `; ${excludes}` : ""}. ${n} ${across}, last 30 days.${note ? " " + note + "." : ""}` },
      label, el("b", { "aria-label": "No ticket to count" }, el("span", { class: "p50" }, "0"), el("span", { class: "unit" }, "h")),
      why("no ticket to count", excludes, yours), reset);
  }
  const p50 = eta.p50_hours, p75 = eta.p75_hours;
  const step = p75 > 0 ? Math.min(10, Math.max(1, Math.round((p50 / p75) * 10))) * 10 : 100;
  const tickets = `${eta.tickets_counted} ticket${eta.tickets_counted === 1 ? "" : "s"}`;
  return el("span", { class: cls(""), tabindex: 0,
    title: `${tickets} counted, your part included${excludes ? `; ${excludes}` : ""}; ${n} ${across}, last 30 days.${note ? " " + note + "." : ""}` },
    label,
    el("b", { "aria-label": `Estimated ${hours(p50)} to ${hours(p75)} hours${excludes ? `, ${excludes}` : ""}` }, el("span", { class: "p50" }, hours(p50)), el("span", { class: "p75" }, `–${hours(p75)}`), el("span", { class: "unit" }, excludes ? "h +" : "h")),
    el("span", { class: `strip w-${step}`, "aria-hidden": "true" }, el("i", { class: "to75" }), el("i", { class: "to50" })),
    why(tickets, excludes, yours, n), reset);
}

// ---- which product the page shows (ADR-060)

function renderProducts(v) {
  const products = v.products || [];
  const select = $("product-filter");
  select.hidden = products.length < 2;
  if (productFilter && !products.some((p) => p.name === productFilter)) productFilter = "";
  const label = (p) => `${p.name}${p.waits_for_you ? ` · ${p.waits_for_you} for you` : ""}${p.paused ? " · paused" : ""}${p.git_hub_error ? " · GitHub not read" : ""}`;
  const options = [el("option", { value: "" }, `all products (${products.length})`), ...products.map((p) => el("option", { value: p.name }, label(p)))];
  const key = options.map((o) => o.value + "=" + o.textContent).join("|");
  if (select.dataset.key !== key) {
    select.replaceChildren(...options);
    select.dataset.key = key;
  }
  select.value = productFilter;
}

/** The view with only the chosen product's waits, tickets, runs and events; the factory-wide ones stay. */
function narrowed(v) {
  if (!productFilter) return v;
  const mine = (x) => !x.product || x.product === productFilter;
  return { ...v, waits_for_you: v.waits_for_you.filter(mine), pipeline: v.pipeline.filter(mine), agents: v.agents.filter(mine), events: v.events.filter(mine) };
}

// ---- what waits for Daniel: the link and the exact command

function commands(hint) {
  return hint.split(" · ").map((part) => {
    const text = part.trim();
    if (!text.startsWith("/")) return el("span", { class: "hint" }, text);
    const cut = text.indexOf(" <");
    const typed = cut < 0 ? text.split(" (")[0] : text.slice(0, cut) + " ";
    const note = cut < 0 ? text.slice(typed.length).trim() : text.slice(cut).trim();
    return el("span", { class: "cmd" }, el("span", { class: "typed" }, typed.trim()), note ? el("span", { class: "hint" }, note) : null,
      el("button", { type: "button", title: `copy ${typed.trim()}`, onclick: () => copy(typed) }, "Copy"));
  });
}

/** What a PR changes, risks and still lacks, to decide its merge without the diff (ADR-141). Model text, only ever as text. */
function decision(card, key) {
  const r = card.review;
  const row = (label, body, cls) => {
    const items = (Array.isArray(body) ? body : [body]).filter(Boolean);
    return items.length ? [el("dt", { class: cls }, label), ...items.map((x) => el("dd", { class: cls }, x))] : [];
  };
  const size = card.size;
  const lines = size ? ["code", "tests", "docs", "design", "generated"].filter((k) => size[k]).map((k) => `${size[k].toLocaleString()} ${k}`).join(", ") : "";
  return el("div", { class: "decision" },
    el("p", { class: "brief" }, el("strong", {}, r.recommendation === "merge" ? "Merge. " : "Wait. "), r.why),
    el("dl", {},
      row("What changes", r.change),
      row("Why it waits for you", card.held),
      row("Not in the spec", r.departures, "warn"),
      row("Watch out", r.dangers, "warn"),
      row("Doesn't work yet", r.not_working_yet, "warn"),
      card.full ? null : row("Checked", card.proof)),
    card.full ? fold(key, false, "sub", "Before, after, undo and proof", el("dl", {},
      row("Before", r.before), row("After", r.after), row("Undo", r.undo), row("Checked", card.proof), row("Changed lines", lines))) : null);
}

const deciding = new Set();   // waits whose button was pressed: they stay disabled across the updates until the wait goes

/** The buttons that decide a wait here (ADR-174). Labels are model text or the factory's, only ever as text. */
function decideButtons(w) {
  const d = w.decision;
  if (!d) return null;
  const busy = deciding.has(d.wait);
  return el("div", { class: "decide" },
    d.question ? el("p", { class: "question" }, d.question) : null,
    d.choices.map((c) => el("button", { type: "button", class: c.recommended ? "primary big" : "big", disabled: busy, onclick: () => decide(w, c) },
      c.label, c.recommended && d.question ? el("span", { class: "rec" }, "recommended") : null)));
}

async function decide(w, choice) {
  const wait = w.decision.wait;
  // a tap on a phone is easy to make by accident, and a plan's tickets or a started stage are not undone by one
  if (deciding.has(wait) || !confirm(`${w.product} #${w.issue}: ${w.title}\n\n${choice.label}?`)) return;
  deciding.add(wait);
  renderYou(view);
  try {
    const r = await post(`${pp(w.product)}/issues/${w.issue}/decide`, { wait, command: choice.command });
    toast(r.to ? `applied: status:${r.from} → status:${r.to}` : `applied ${r.done}`);
  } catch (err) {
    deciding.delete(wait);
    renderYou(view);
    alert(err.message);
  }
}

function renderYou(v) {
  const items = v.waits_for_you;
  $("you-count").textContent = String(items.length);
  $("you-count").className = items.length ? "count hot" : "count";
  $("you").closest(".you-tray").classList.toggle("quiet", !items.length);   // amber only while something waits
  const cards = items.map((w) => {
    const typed = w.hint.includes("/");
    return el("div", { class: entering(`wait:${w.product}#${w.issue}:${w.kind}`, "card wait") },
      el("div", { class: "title" }, el("span", { class: "kind" }, w.kind), tag(v, w.product), link(w.issue_url, `#${w.issue}`), " ", w.title),
      // the crux in two or three sentences, why it stopped and what you decide (ADR-052); text, never HTML
      w.card ? decision(w.card, `card:${w.product}#${w.issue}`) : w.summary ? el("p", { class: "brief" }, w.summary) : el("div", { class: "why" }, w.why),
      decideButtons(w),
      w.decision
        ? fold(`commands:${w.product}#${w.issue}`, false, "sub", "Or comment on the issue", el("div", { class: "do" }, commands(w.hint)))
        : [typed ? el("div", { class: "hint" }, "Comment on the issue with one of:") : null, el("div", { class: "do" }, commands(w.hint))],
      el("div", { class: "do" },
        talkButton(w.product, w.issue, w.title, "big"),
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
  const key = `${a.product}|${a.issue}|${a.role}|${a.started}`;
  return el("div", { class: live ? entering(`agent:${key}`, "card agent live") : "card agent" },
    el("div", { class: "head" },
      live ? el("span", { class: "dot", "aria-hidden": "true" }) : null,
      el("strong", {}, tag(v, a.product), a.issue ? link(issueUrl(v, a.product, a.issue), `#${a.issue}`) : null, " ", a.role),
      el("span", { class: "meta" }, live ? `for ${a.minutes} min` : `${a.ended ? "done" : "cut off"} · ${a.minutes} min · ${hhmm(a.started)}`)),
    el("div", { class: "meta" }, `${shortModel(a.model)} · attempt ${a.attempt} · ${usd(a.cost_usd)}`),
    a.last_tool ? el("div", { class: "tool" }, live ? "now: " : "last: ", a.last_tool) : null,
    fold(`run:${key}`, false, "sub", live ? "Live output, newest first" : "What it did, newest first", stream(a.tail, `run:${key}`)));
}

function renderAgents(v) {
  const live = v.agents.filter((a) => a.running);
  const done = v.agents.filter((a) => !a.running);
  $("agents-count").textContent = String(live.length);
  const due = v.pipeline.filter((r) => r.state === "due");
  const idle = [el("div", { class: "empty" }, "No agent is running.",
    due.length ? ` Next round: ${due.map((r) => `${many(v) ? r.product : ""}#${r.issue} ${r.why.split(" ")[0]}`).join(", ")}.` : "")];
  $("agents").replaceChildren(...(live.length ? live.map((a) => agentCard(v, a, true)) : idle));
  $("recent-sum").textContent = done.length ? `${done.length}, newest first` : "none yet";
  $("recent").replaceChildren(...(done.length ? done.map((a) => runRow(v, a)) : [el("div", { class: "empty" }, "No finished run yet.")]));
}

/** A finished run on one line; opening it shows its last tool call and what it did. */
function runRow(v, a) {
  const key = `${a.product}|${a.issue}|${a.role}|${a.started}`;
  return fold(`run:${key}`, false, "run",
    [el("span", { class: "ts" }, hhmm(a.started)),
      el("strong", {}, tag(v, a.product), a.issue ? `#${a.issue} ` : "", a.role),
      el("span", { class: a.ended ? "meta" : "meta warn" }, `${a.ended ? "done" : "cut off"} · ${a.minutes} min · ${usd(a.cost_usd)}`)],
    el("div", { class: "meta" }, a.issue ? link(issueUrl(v, a.product, a.issue), `issue #${a.issue} ↗`) : null,
      ` · ${shortModel(a.model)} · attempt ${a.attempt}`),
    a.last_tool ? el("div", { class: "tool" }, "last: ", a.last_tool) : null,
    stream(a.tail, `run:${key}`));
}

// ---- tickets grouped by stage, like the board

const wide = window.matchMedia("(min-width: 1100px)");   // columns side by side: each has room to stay open
const stateLabel = { running: "running", due: "next round", you: "waits for you", waiting: "waiting" };

function ticket(v, r) {
  return el("div", { class: `ticket ${r.state}` },
    el("div", { class: "title" }, el("span", { class: `badge ${r.state}` }, stateLabel[r.state] || r.state), " ", tag(v, r.product),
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
      r.can_stop ? el("button", { type: "button", class: "danger", onclick: () => act(`${pp(r.product)}/issues/${r.issue}/stop`, `Stop the ${r.role} run on ${r.product}#${r.issue}? It then waits until you run it again.`) }, "■ Stop") : null,
      r.can_run ? el("button", { type: "button", title: "the tick runs it at its next round, past any pause or failed run", onclick: () => act(`${pp(r.product)}/issues/${r.issue}/run`, `Run ${r.product}#${r.issue}'s stage at the tick's next round?`) }, "↻ Run now") : null,
      talkButton(r.product, r.issue, r.title, "small")));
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

/** An issue's key in the log filter: "product#n", so the same number in two products stays apart (ADR-060). */
const issueKey = (product, n) => `${product || ""}#${n}`;

function renderFilter(v) {
  const select = $("issue-filter");
  const keys = [...new Map(v.pipeline.map((r) => [issueKey(r.product, r.issue), r])
    .concat(v.events.filter((e) => e.issue > 0).map((e) => [issueKey(e.product, e.issue), e])))]
    .map(([k, x]) => ({ k, product: x.product || "", issue: x.issue }))
    .sort((a, b) => a.product.localeCompare(b.product) || a.issue - b.issue);
  const have = [...select.options].slice(1).map((o) => o.value);
  if (keys.map((x) => x.k).join() !== have.join()) {
    select.replaceChildren(el("option", { value: "" }, "all"), ...keys.map((x) => el("option", { value: x.k }, many(v) ? x.k : `#${x.issue}`)));
    if (!keys.some((x) => x.k === issueFilter)) issueFilter = "";
    select.value = issueFilter;
  }
}

/** Whether a tick.log line is about the chosen product and issue: "P#N …" and "P: #N:" from a tick over every product, "#N …" from one product's tick. */
function tickLineMatches(l) {
  if (!issueFilter && !productFilter) return true;
  const [product, n] = issueFilter ? issueFilter.split("#") : [productFilter, ""];
  // a line no product marks is about the whole tick (or from a one-product tick): every product shows it
  if (!n) return l.startsWith(`${product}#`) || l.startsWith(`${product}: `) || !(view.products || []).some((p) => l.startsWith(`${p.name}#`) || l.startsWith(`${p.name}: `));
  return l.startsWith(`${product}#${n} `) || l.startsWith(`${product}: #${n}:`) || l.startsWith(`${product}: #${n} `)
    || (!many(view) && (l.startsWith(`#${n} `) || l.includes(`#${n}:`)));
}

function renderLog(v) {
  if (!$("logs-box").open) return;
  renderFilter(v);
  let rows;
  if (tab === "events") {
    rows = v.events
      .filter((e) => !issueFilter || issueKey(e.product, e.issue) === issueFilter)
      .map((e) => el("div", { class: "ev" },
        el("span", { class: "ts" }, hhmm(e.ts)),
        el("span", { class: /crash|needs_human|fail|stopped/.test(e.outcome) ? "what bad" : "what" }, tag(v, e.product), e.issue ? `#${e.issue} ` : "", e.text || `${e.stage} ${e.outcome}`),
        (e.detail || e.langfuse_url) ? el("span", { class: "detail" }, e.detail || "", " ", link(e.langfuse_url, "trace ↗")) : null));
  } else {
    rows = [...v.tick_log].reverse()
      .filter(tickLineMatches)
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
  const n = narrowed(v);   // the chosen product only, or all of them (ADR-060)
  renderYou(n);
  renderBrief(v);   // the whole factory's waits: never narrowed (ADR-080)
  if (inboxOpen && !$("inbox-facts").textContent) $("inbox-facts").textContent = inboxFacts();
  renderAgents(n);
  shownCards = nextCards;
  nextCards = new Set();
  renderBoard(n);
  // the log is most of the page: rebuild it only when its events or tick lines, or the products shown, changed
  const logKey = JSON.stringify([n.events, v.tick_log, productFilter]);
  if (logKey !== lastLogKey) { lastLogKey = logKey; renderLog(n); }
  renderFriction(v);   // the factory's own, not a product's: never narrowed (ADR-057)
  renderHealth(v);
  if (chatIssue) {
    // a chat opened from the address (#chat-N) before the first update gets its title and link now
    if (!$("chat-name").textContent) $("chat-name").textContent = (v.pipeline.find((r) => r.product === chatProduct && r.issue === chatIssue) || {}).title || "";
    if (!$("chat-issue").querySelector("a")) $("chat-issue").replaceChildren(link(issueUrl(v, chatProduct, chatIssue), `${many(v) ? chatProduct : ""}#${chatIssue}`));
    const reads = $("chat-facts").textContent.split(" · the agent reads ")[1];
    $("chat-facts").textContent = chatFacts() + (reads ? ` · the agent reads ${reads}` : "");
  }
  document.querySelectorAll("[data-scroll]").forEach((n) => { const top = scrolled.get(n.dataset.scroll); if (top) n.scrollTop = top; });
}

for (const b of document.querySelectorAll(".tab")) {
  b.addEventListener("click", () => {
    tab = b.dataset.tab;
    document.querySelectorAll(".tab").forEach((t) => { t.classList.toggle("active", t === b); t.setAttribute("aria-selected", String(t === b)); });
    if (view) renderLog(narrowed(view));
  });
}
document.querySelector('.tab[data-tab="events"]').classList.add("active");
$("issue-filter").addEventListener("change", (e) => { issueFilter = e.target.value; if (view) renderLog(narrowed(view)); });
$("product-filter").addEventListener("change", (e) => {
  productFilter = e.target.value;
  issueFilter = "";
  localStorage.setItem("factory-product", productFilter);
  if (view) render(view);
  if (metrics) renderMetrics();
});
$("logs-box").addEventListener("toggle", () => { if (view) renderLog(narrowed(view)); });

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
let chatProduct = "";   // the chat is one product's issue (ADR-060)
const chatPath = (product, issue) => `${pp(product)}/issues/${issue}/chat`;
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

function talkButton(product, issue, title, cls) {
  return el("button", { type: "button", class: `talk ${cls || ""}`, title: "talk this issue through with an agent and decide together", onclick: () => openChat(product, issue, title) }, "💬 Talk it through");
}

function chatFacts() {
  const v = view;
  if (!v || !chatIssue) return "";
  const row = v.pipeline.find((r) => r.product === chatProduct && r.issue === chatIssue);
  const wait = v.waits_for_you.find((w) => w.product === chatProduct && w.issue === chatIssue);
  const parts = [];
  if (row) parts.push(`status:${row.status}`);
  if (wait && wait.hint.includes("/")) parts.push(`takes ${wait.hint.replace(/ \(.*?\)/g, "")}`);
  else parts.push("no command applies now: it isn't waiting for you");
  return parts.join(" · ");
}

function openChat(product, issue, title) {
  chatIssue = issue;
  chatProduct = product;
  const name = `${view && many(view) ? product : ""}#${issue}`;
  $("chat-issue").replaceChildren(view ? link(issueUrl(view, product, issue), name) || name : name);
  $("chat-name").textContent = title || "";
  $("chat-facts").textContent = chatFacts();
  $("chat").hidden = false;
  if (location.hash !== `#chat-${product}-${issue}`) history.replaceState(null, "", `#chat-${product}-${issue}`);
  loadChat();
  setTimeout(() => $("chat-input").focus(), 50);
}

function closeChat() {
  stopDictation();
  chatIssue = 0;
  chatProduct = "";
  if (chatFollow) { chatFollow.close(); chatFollow = null; }
  $("chat").hidden = true;
  history.replaceState(null, "", location.pathname);
}

async function loadChat() {
  const issue = chatIssue;
  const product = chatProduct;
  if (!issue) return;
  try {
    const res = await fetch(chatPath(product, issue));
    const chat = await res.json();
    if (issue !== chatIssue || product !== chatProduct) return;
    renderChat(chat);
    if (chat.running) follow(product, issue);
  } catch (e) {
    $("chat-log").replaceChildren(el("div", { class: "empty" }, `could not load the chat: ${e}`));
  }
}

function proposalCard(product, issue, m, running) {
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
            onclick: (e) => applyProposal(product, issue, p, e.currentTarget) }, "✓ Apply"),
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
    if (m.proposal) nodes.push(proposalCard(chatProduct, chat.issue, m, chat.running));
  }
  if (chat.running) nodes.push(el("div", { id: "chat-live", class: "msg agent live" }, el("span", { class: "meta" }, "the agent is reading…")));
  $("chat-log").replaceChildren(...nodes);
  $("chat-log").scrollTop = $("chat-log").scrollHeight;
  $("chat-send").disabled = !!chat.running;
}

/** Follows a running turn: what the agent has said so far, and the file it reads now. */
function follow(product, issue) {
  if (chatFollow) chatFollow.close();
  $("chat-send").disabled = true;
  const source = new EventSource(`${chatPath(product, issue)}/stream`);
  chatFollow = source;
  source.onmessage = (m) => {
    if (issue !== chatIssue || product !== chatProduct) { source.close(); return; }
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
  stopDictation();
  const issue = chatIssue;
  const product = chatProduct;
  const text = $("chat-input").value.trim();
  if (!issue || !text) return;
  $("chat-send").disabled = true;
  try {
    await post(chatPath(product, issue), { message: text });
    $("chat-input").value = "";
    await loadChat();
    follow(product, issue);
  } catch (err) {
    alert(`not sent: ${err.message}`);
    $("chat-send").disabled = false;
  }
}

async function applyProposal(product, issue, p, button) {
  // the button is the decision: no dialog (the proposal and its command are on screen); one press only
  if (button) button.disabled = true;
  try {
    const r = await post(`${chatPath(product, issue)}/apply`, { proposal: p.id });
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
  try { await post(`${chatPath(chatProduct, chatIssue)}/new`); } catch (err) { alert(err.message); }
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
  const m = /^#chat-([a-z][a-z0-9-]{1,30})-(\d+)$/.exec(location.hash);
  if (m) openChat(m[1], Number(m[2]), "");
}

// ---- the inbox (ADR-080): the brief on what needs you across the products, and one chat about every wait
// that can propose several decisions, each applied on its own or all at once, through the issue chat's Apply.
// Model text too: textContent only, never HTML.

function renderBrief(v) {
  const b = v.brief;
  const waits = v.waits_for_you.length;
  $("inbox-open").hidden = waits === 0;
  $("inbox-open").textContent = waits > 1 ? `📥 Inbox: decide ${waits} together` : "📥 Inbox";
  if (!b) { $("inbox-brief").hidden = true; return; }
  const meta = [];
  if (b.at) meta.push(`brief of ${hhmm(b.at)}`);
  if (b.at && !b.current) meta.push("written for earlier waits");
  if (b.writing) meta.push("writing a new one…");
  const nodes = [el("div", { class: "k" }, "What needs you")];
  if (b.sentences.length) nodes.push(el("ol", {}, ...b.sentences.map((s) => el("li", {}, s.text))));
  else if (b.error) nodes.push(el("div", { class: "why" }, `No brief: ${b.error}`));
  else nodes.push(el("div", { class: "why" }, b.writing ? "Writing the brief…" : "No brief yet."));
  if (meta.length) nodes.push(el("div", { class: "meta" }, meta.join(" · ")));
  $("inbox-brief").replaceChildren(...nodes);
  $("inbox-brief").hidden = false;
}

let inboxOpen = false;
let inboxFollow = null;   // the EventSource of a running turn

function inboxFacts() {
  const v = view;
  if (!v) return "";
  const waits = v.waits_for_you;
  if (!waits.length) return "nothing waits for you";
  return `${plural(waits.length, "wait")}: ` + waits.map((w) => `${many(v) ? w.product + " " : ""}#${w.issue} (${w.kind})`).join(", ");
}

function openInbox() {
  inboxOpen = true;
  $("inbox-facts").textContent = inboxFacts();
  $("inbox").hidden = false;
  if (location.hash !== "#inbox") history.replaceState(null, "", "#inbox");
  loadInbox();
  setTimeout(() => $("inbox-input").focus(), 50);
}

function closeInbox() {
  stopDictation();
  inboxOpen = false;
  if (inboxFollow) { inboxFollow.close(); inboxFollow = null; }
  $("inbox").hidden = true;
  history.replaceState(null, "", location.pathname);
}

async function loadInbox() {
  if (!inboxOpen) return;
  try {
    const res = await fetch("/api/inbox");
    const chat = await res.json();
    if (!inboxOpen) return;
    renderInbox(chat);
    if (chat.running) followInbox();
  } catch (e) {
    $("inbox-log").replaceChildren(el("div", { class: "empty" }, `could not load the inbox: ${e}`));
  }
}

function decisionCard(d, running) {
  const applied = d.applied;
  const name = `${d.product} #${d.issue}`;
  const url = view ? issueUrl(view, d.product, d.issue) : null;
  return el("div", { class: applied ? "proposal done" : "proposal" },
    el("div", { class: "k" }, applied ? "Applied" : d.open ? "Proposed decision" : "Earlier proposal", " · ", url ? link(url, name) : name),
    el("code", {}, d.command),
    el("div", { class: "why" }, d.reason),
    applied
      ? el("div", { class: "meta" }, `${applied.status}${applied.to ? ` · status:${applied.from} → status:${applied.to}` : ""} · ${hhmm(applied.ts)}`)
      : d.open
        ? el("div", { class: "actions" },
          el("button", { type: "button", class: "primary big", disabled: !!running, title: running ? "the agent is still answering: apply when it has" : "",
            onclick: (e) => applyDecision(d, e.currentTarget) }, "✓ Apply"))
        : null);
}

function renderInbox(chat) {
  const nodes = [];
  $("inbox-facts").textContent = inboxFacts();
  if (!chat.messages.length) {
    nodes.push(el("div", { class: "empty" },
      "Talk every wait through at once: ask what needs you, or say what you decide about several issues. "
      + "The agent has read each waiting issue's title, why it waits and its newest comments. "
      + "It proposes one decision per issue; each has its own Apply, and Apply all applies them in order. Nothing happens until you press."));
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
    for (const d of m.decisions || []) nodes.push(decisionCard(d, chat.running));
  }
  if (chat.open > 1) {
    nodes.push(el("div", { class: "actions apply-all" },
      el("button", { type: "button", class: "primary big", disabled: !!chat.running, onclick: (e) => applyAll(chat.open, e.currentTarget) }, `✓ Apply all ${chat.open}`)));
  }
  if (chat.running) nodes.push(el("div", { id: "inbox-live", class: "msg agent live" }, el("span", { class: "meta" }, "the agent is reading…")));
  $("inbox-log").replaceChildren(...nodes);
  $("inbox-log").scrollTop = $("inbox-log").scrollHeight;
  $("inbox-send").disabled = !!chat.running;
}

/** Follows a running turn: what the agent has said so far. */
function followInbox() {
  if (inboxFollow) inboxFollow.close();
  $("inbox-send").disabled = true;
  const source = new EventSource("/api/inbox/stream");
  inboxFollow = source;
  source.onmessage = (m) => {
    if (!inboxOpen) { source.close(); return; }
    const s = JSON.parse(m.data);
    let live = $("inbox-live");
    if (!live) {
      live = el("div", { id: "inbox-live", class: "msg agent live" });
      $("inbox-log").append(live);
    }
    const near = $("inbox-log").scrollHeight - $("inbox-log").scrollTop - $("inbox-log").clientHeight < 80;
    live.replaceChildren(...rich(s.text), el("span", { class: "meta" }, `${s.phase}…`));
    if (near) $("inbox-log").scrollTop = $("inbox-log").scrollHeight;
    if (s.done) {
      source.close();
      inboxFollow = null;
      loadInbox();
    }
  };
  source.onerror = () => {
    source.close();
    inboxFollow = null;
    setTimeout(loadInbox, 2000);   // the turn goes on on the server; look again
  };
}

async function sendInbox(e) {
  e.preventDefault();
  stopDictation();
  const text = $("inbox-input").value.trim();
  if (!inboxOpen || !text) return;
  $("inbox-send").disabled = true;
  try {
    await post("/api/inbox", { message: text });
    $("inbox-input").value = "";
    await loadInbox();
    followInbox();
  } catch (err) {
    alert(`not sent: ${err.message}`);
    $("inbox-send").disabled = false;
  }
}

async function applyDecision(d, button) {
  // the button is the decision: no dialog (the issue, the command and the reason are on screen); one press only
  if (button) button.disabled = true;
  try {
    const r = await post("/api/inbox/apply", { decision: d.id });
    toast(r.to ? `${r.issue}: status:${r.from} → status:${r.to}` : `${r.issue}: applied ${r.done}`);
  } catch (err) {
    alert(err.message);
  }
  loadInbox();
}

async function applyAll(count, button) {
  if (!confirm(`Apply all ${count} decisions? Each goes to its issue as if you applied it there.`)) return;
  if (button) button.disabled = true;
  try {
    const r = await post("/api/inbox/apply-all");
    const refused = r.results.filter((x) => x.status !== "applied");
    toast(`applied ${r.results.length - refused.length} of ${r.results.length}`);
    if (refused.length) alert(refused.map((x) => `${x.issue}: ${x.reason}`).join("\n"));
  } catch (err) {
    alert(err.message);
  }
  loadInbox();
}

$("inbox-open").addEventListener("click", openInbox);
$("inbox-form").addEventListener("submit", sendInbox);
$("inbox-input").addEventListener("keydown", (e) => {
  // as in the issue chat: Enter sends, Shift+Enter adds a line; a touch keyboard sends with the button
  if (e.key !== "Enter" || e.shiftKey || e.isComposing || matchMedia("(pointer: coarse)").matches) return;
  e.preventDefault();
  if (!$("inbox-send").disabled) sendInbox(e);
});
$("inbox-close").addEventListener("click", closeInbox);
$("inbox-new").addEventListener("click", async () => {
  if (!confirm("Start the inbox chat over? The old one is kept on the server.")) return;
  try { await post("/api/inbox/new"); } catch (err) { alert(err.message); }
  loadInbox();
});
document.addEventListener("keydown", (e) => { if (e.key === "Escape" && !$("inbox").hidden) closeInbox(); });
document.addEventListener("click", (e) => {
  if ($("inbox").hidden) return;
  const path = e.composedPath();
  if (path.includes($("inbox")) || path.includes($("inbox-open"))) return;
  closeInbox();
});
if (location.hash === "#inbox") openInbox();

// ---- a new idea (ADR-061): Daniel's title and description become an issue in status:idea

function renderIdea(v) {
  const products = v.products || [];
  $("idea-open").hidden = products.length === 0 || !$("idea").hidden;
  const select = $("idea-product");
  const key = products.map((p) => p.name + "=" + p.repo).join("|");
  if (select.dataset.key !== key) {
    const was = select.value;
    select.replaceChildren(...products.map((p) => el("option", { value: p.name }, `${p.name} (${p.repo})`)));
    select.dataset.key = key;
    if (products.some((p) => p.name === was)) select.value = was;
  }
  $("idea-product-row").hidden = products.length < 2;
  ideaNote(v);
}

function ideaNote(v) {
  const p = (v.products || []).find((x) => x.name === $("idea-product").value);
  $("idea-note").textContent = p
    ? `Opens an issue in ${p.repo} through the factory's account, in status:idea. The planner plans it, the plan critic reviews the plan, then it waits for your /approve.`
    : "";
}

function openIdea(product) {
  const products = (view && view.products) || [];
  const chosen = product || productFilter;
  if (products.some((p) => p.name === chosen)) $("idea-product").value = chosen;
  $("idea").hidden = false;
  $("idea-open").hidden = true;
  if (view) ideaNote(view);
  $("idea-title").focus();
}

function closeIdea() {
  $("idea").hidden = true;
  $("idea-open").hidden = !view || !(view.products || []).length;
}

async function sendIdea(e) {
  e.preventDefault();
  const product = $("idea-product").value;
  const title = $("idea-title").value.trim();
  if (!product || !title) return;
  $("idea-send").disabled = true;
  try {
    const r = await post(`${pp(product)}/ideas`, { title, description: $("idea-description").value });
    $("idea-title").value = "";
    $("idea-description").value = "";
    closeIdea();
    toast(`opened ${r.url}: the planner takes it from here`);
  } catch (err) {
    alert(`not opened: ${err.message}`);
  } finally {
    $("idea-send").disabled = false;
  }
}

// one button for a new idea (ADR-064): the agent first; "Write it yourself" in the draft opens the plain form
$("idea-open").addEventListener("click", () => openDraft(""));
$("idea-cancel").addEventListener("click", closeIdea);
$("idea-form").addEventListener("submit", sendIdea);
$("idea-product").addEventListener("change", () => view && ideaNote(view));

// ---- Draft with AI (ADR-064): shape a new idea with an agent that knows the product, then open the agreed
// draft for the refiner (Accept), for the planner (Plan it), or nothing (Discard). One conversation per
// product, kept on the server. Everything in it is model or GitHub text: textContent only, never HTML.

let draftProduct = "";
let draftFollow = null;   // the EventSource of a running turn
let draftOpened = null;   // what the last Accept or Plan it opened, shown until the pane closes
let draftPending = "";   // the message just sent, shown until the server's file has it (the turn saves it as it starts)
const draftPath = (product) => `${pp(product)}/draft`;

function renderDraftEntry(v) {
  const products = v.products || [];
  const select = $("draft-product");
  const key = products.map((p) => p.name).join("|");
  if (select.dataset.key !== key) {
    select.replaceChildren(...products.map((p) => el("option", { value: p.name }, p.name)));
    select.dataset.key = key;
    if (draftProduct) select.value = draftProduct;
  }
  $("draft-product-row").hidden = products.length < 2;
}

function openDraft(product) {
  const products = (view && view.products) || [];
  const chosen = product || (products.some((p) => p.name === productFilter) ? productFilter : products.length ? products[0].name : "");
  if (!chosen) return;
  if (!$("chat").hidden) closeChat();
  if (!$("idea").hidden) closeIdea();
  draftProduct = chosen;
  draftOpened = null;
  $("draft-product").value = chosen;
  $("draft-repo").textContent = view ? repoOf(view, chosen) : chosen;
  $("draft-facts").textContent = "";
  $("draft").hidden = false;
  if (location.hash !== `#draft-${chosen}`) history.replaceState(null, "", `#draft-${chosen}`);
  loadDraft();
  setTimeout(() => $("draft-input").focus(), 50);
}

function closeDraft() {
  stopDictation();
  draftProduct = "";
  draftOpened = null;
  if (draftFollow) { draftFollow.close(); draftFollow = null; }
  $("draft").hidden = true;
  history.replaceState(null, "", location.pathname);
}

async function loadDraft() {
  const product = draftProduct;
  if (!product) return;
  try {
    const res = await fetch(draftPath(product));
    const d = await res.json();
    if (product !== draftProduct) return;
    renderDraft(d);
    if (d.running) followDraft(product);
  } catch (e) {
    $("draft-log").replaceChildren(el("div", { class: "empty" }, `could not load the draft: ${e}`));
  }
}

function draftCard(d, running) {
  const x = d.draft;
  const wait = running ? "the agent is still answering: decide when it has" : "";
  const change = el("button", { type: "button", onclick: () => { $("draft-input").value = "Change the draft: "; $("draft-input").focus(); } }, "Change it");
  return el("div", { class: "proposal draft-card" },
    el("div", { class: "k" }, `Current draft · ${x.one_ticket ? "one ticket" : "several tickets"} · ${x.type}`),
    el("strong", { class: "draft-title" }, x.title),
    el("div", { class: "why" }, x.size_reason),
    x.open_questions ? el("div", { class: "meta" }, `${plural(x.open_questions, "open question")} left for the refiner`) : null,
    fold(`draft-body-${x.id}`, true, "draft-body", "The issue's text", el("pre", {}, x.body)),
    el("div", { class: "actions" },
      x.one_ticket
        ? el("button", { type: "button", class: "primary big", disabled: !!running, title: wait || `opens it in ${d.repo} with status:planned: the refiner takes it next`,
          onclick: (e) => decideDraft("accept", x, e.currentTarget) }, "✓ Accept → refinement")
        : el("button", { type: "button", class: "primary big", disabled: !!running, title: wait || `opens it in ${d.repo} with status:idea: the planner splits it into tickets`,
          onclick: (e) => decideDraft("plan", x, e.currentTarget) }, "Too big → plan it"),
      change));
}

// " #123" from a GitHub issue address, so the link after Accept or Plan it is short; "" when it has none
function issueNumber(url) {
  const m = /\/issues\/(\d+)/.exec(url || "");
  return m ? ` #${m[1]}` : "";
}

function renderDraft(d) {
  const nodes = [];
  $("draft-repo").textContent = d.repo;
  $("draft-facts").textContent = `Opens in ${d.repo} through the factory's account`
    + (d.worktree ? ` · the agent reads ${d.worktree} and the product's issues` : " · the agent reads the product's code, docs and issues");
  if (draftOpened) {
    nodes.push(el("div", { class: "proposal done" },
      el("div", { class: "k" }, draftOpened.done === "accepted" ? "Accepted: it goes to refinement" : "Opened as an idea: the planner takes it"),
      el("div", { class: "actions" }, link(draftOpened.url, `Open issue${issueNumber(draftOpened.url)} ↗`, "linkbtn") || draftOpened.url),
      el("div", { class: "meta" }, `status:${draftOpened.to}`)));
  }
  if (!d.messages.length && !draftOpened && !draftPending) {
    nodes.push(el("div", { class: "empty" },
      "Describe the idea: who it is for and what should change. The agent knows the product's code, plan and issues; "
      + "it asks what the refiner would need and keeps a draft below. Accept opens it as a ticket that goes straight to refinement; "
      + "nothing is opened until you press it."));
  }
  for (const m of d.messages) {
    if (m.from === "daniel") {
      nodes.push(el("div", { class: "msg daniel" }, m.text, el("span", { class: "meta" }, hhmm(m.ts))));
      continue;
    }
    nodes.push(el("div", { class: "msg agent" },
      m.text ? rich(m.text) : (m.error ? "" : "…"),
      m.error ? el("span", { class: "err" }, m.error) : null,
      el("span", { class: "meta" }, `${hhmm(m.ts)}${m.drafted ? " · draft updated" : ""}${m.cost_usd ? " · " + usd(m.cost_usd) : ""}`)));
  }
  const last = d.messages.filter((m) => m.from === "daniel").pop();
  if (!d.running) draftPending = "";
  else if (draftPending && (!last || last.text !== draftPending)) nodes.push(el("div", { class: "msg daniel" }, draftPending, el("span", { class: "meta" }, "sent")));
  if (d.draft) nodes.push(draftCard(d, d.running));
  if (d.running) nodes.push(el("div", { id: "draft-live", class: "msg agent live" }, el("span", { class: "meta" }, "the agent is reading…")));
  $("draft-log").replaceChildren(...nodes);
  $("draft-log").scrollTop = $("draft-log").scrollHeight;
  $("draft-send").disabled = !!d.running;
  $("draft-discard").disabled = !d.messages.length || !!d.running;
}

/** Follows a running turn: what the agent has said so far, and the file it reads now. */
function followDraft(product) {
  if (draftFollow) draftFollow.close();
  $("draft-send").disabled = true;
  const source = new EventSource(`${draftPath(product)}/stream`);
  draftFollow = source;
  source.onmessage = (m) => {
    if (product !== draftProduct) { source.close(); return; }
    const s = JSON.parse(m.data);
    let live = $("draft-live");
    if (!live) {
      live = el("div", { id: "draft-live", class: "msg agent live" });
      $("draft-log").append(live);
    }
    const near = $("draft-log").scrollHeight - $("draft-log").scrollTop - $("draft-log").clientHeight < 80;
    live.replaceChildren(...rich(s.text), el("span", { class: "meta" }, s.tool ? `${s.phase}: ${s.tool}` : `${s.phase}…`));
    if (near) $("draft-log").scrollTop = $("draft-log").scrollHeight;
    if (s.done) {
      source.close();
      draftFollow = null;
      loadDraft();
    }
  };
  source.onerror = () => {
    source.close();
    draftFollow = null;
    setTimeout(loadDraft, 2000);   // the turn goes on on the server; look again
  };
}

async function sendDraft(e) {
  e.preventDefault();
  stopDictation();
  const product = draftProduct;
  const text = $("draft-input").value.trim();
  if (!product || !text) return;
  $("draft-send").disabled = true;
  draftOpened = null;
  try {
    draftPending = text;
    await post(draftPath(product), { message: text });
    $("draft-input").value = "";
    await loadDraft();
    followDraft(product);
  } catch (err) {
    draftPending = "";
    alert(`not sent: ${err.message}`);
    $("draft-send").disabled = false;
  }
}

async function decideDraft(kind, x, button) {
  // the button is the decision: the draft's text is on screen; one press only
  if (button) button.disabled = true;
  const product = draftProduct;
  try {
    draftOpened = await post(`${draftPath(product)}/${kind}`, { draft: x.id });
    toast(`opened ${draftOpened.url}`);
  } catch (err) {
    alert(err.message);
  }
  loadDraft();
}

$("draft-manual").addEventListener("click", () => { const product = draftProduct; closeDraft(); openIdea(product); });
$("idea-draft").addEventListener("click", () => openDraft($("idea-product").value));
$("draft-form").addEventListener("submit", sendDraft);
$("draft-input").addEventListener("keydown", (e) => {
  // Enter sends, Shift+Enter adds a line; not while an IME composes, and not on a touch keyboard
  if (e.key !== "Enter" || e.shiftKey || e.isComposing || matchMedia("(pointer: coarse)").matches) return;
  e.preventDefault();
  if (!$("draft-send").disabled) sendDraft(e);
});
$("draft-product").addEventListener("change", () => openDraft($("draft-product").value));
$("draft-close").addEventListener("click", closeDraft);
$("draft-discard").addEventListener("click", async () => {
  if (!draftProduct || !confirm("Discard this draft? Nothing is opened; the conversation is kept on the server.")) return;
  try { await post(`${draftPath(draftProduct)}/discard`); } catch (err) { alert(err.message); }
  draftOpened = null;
  loadDraft();
});
document.addEventListener("keydown", (e) => { if (e.key === "Escape" && !$("draft").hidden) closeDraft(); });
// a click outside the pane closes it, like the issue chat's; the buttons that open it don't
document.addEventListener("click", (e) => {
  if ($("draft").hidden) return;
  const path = e.composedPath();
  if (path.includes($("draft")) || path.some((n) => n.classList?.contains("draft-open"))) return;
  closeDraft();
});
{
  const m = /^#draft-([a-z][a-z0-9-]{1,30})$/.exec(location.hash);
  if (m) openDraft(m[1]);
}

// ---- how well it works (ADR-083): fetched when the box is open, at most once a minute
let metrics = null;
let metricsAt = 0;

async function loadMetrics() {
  if (!$("metrics-box").open || Date.now() - metricsAt < 60_000) return;
  metricsAt = Date.now();
  try {
    const res = await fetch("/api/metrics");
    if (res.ok) metrics = await res.json();
  } catch { /* the box keeps the last numbers */ }
  renderMetrics();
}

// higher is better for these; for the other shares, lower is better
const METRIC_UP = new Set(["spec_critic_first_pass", "reviewer_first_pass"]);
const SVG = "http://www.w3.org/2000/svg";

function svg(tag, attrs, ...children) {
  const node = document.createElementNS(SVG, tag);
  for (const [k, v] of Object.entries(attrs || {})) if (v !== null && v !== undefined) node.setAttribute(k, v);
  for (const c of children.flat()) if (c) node.append(c instanceof Node ? c : document.createTextNode(String(c)));
  return node;
}

const pct = (x) => `${Math.round(x * 100)}%`;

// one share as a dumbbell: the week before (hollow) to this week (filled), on a 0-100% track
function shareRow(m, b) {
  const W = 220, H = 22, pad = 6, x = (s) => pad + s * (W - 2 * pad);
  const now = m.share, was = b && b.share !== null && b.share !== undefined ? b.share : null;
  const marks = [svg("line", { class: "m-track", x1: pad, x2: W - pad, y1: H / 2, y2: H / 2 })];
  if (was !== null) {
    marks.push(svg("line", { class: "m-link", x1: x(was), x2: x(now), y1: H / 2, y2: H / 2 }));
    marks.push(svg("circle", { class: "m-was", cx: x(was), cy: H / 2, r: 5 }, svg("title", {}, `week before: ${pct(was)} (n=${b.sample})`)));
  }
  marks.push(svg("circle", { class: "m-now", cx: x(now), cy: H / 2, r: 6 }, svg("title", {}, `this week: ${pct(now)} (n=${m.sample})`)));
  let trend = null;
  if (was !== null && Math.abs(now - was) >= 0.02) {
    const better = (now > was) === METRIC_UP.has(m.key);
    trend = el("span", { class: better ? "m-better" : "m-worse" }, `${now > was ? "▲" : "▼"} ${Math.round(Math.abs(now - was) * 100)} pts ${better ? "better" : "worse"}`);
  }
  return el("div", { class: "m-row", title: m.definition },
    el("span", { class: "m-name" }, m.key === "reruns" ? "Cost spent redoing runs" : m.label),
    svg("svg", { class: "m-chart", viewBox: `0 0 ${W} ${H}`, role: "img", "aria-label": `${m.label}: ${pct(now)}${was !== null ? `, week before ${pct(was)}` : ""}` }, marks),
    el("span", { class: "m-figure" }, el("b", {}, pct(now)), ` n=${m.sample} `, trend));
}

const fmtHours = (h) => (h < 1 ? `${Math.round(h * 60)} min` : h < 48 ? `${h.toFixed(1)} h` : `${(h / 24).toFixed(1)} d`);

// why stages ran again: one bar per cause by cost, the costliest first
function rerunBars(reruns) {
  if (!reruns.length) return el("div", { class: "empty" }, "Nothing was redone this week.");
  const max = Math.max(...reruns.map((r) => r.cost_usd), 0.0001);
  return el("div", { class: "m-bars" }, ...reruns.map((r) => el("div", { class: "m-bar-row", title: `${r.runs} runs, ${usd(r.cost_usd)}, ${r.hours.toFixed(1)} h` },
    el("span", { class: "m-name" }, r.cause),
    svg("svg", { class: "m-chart", viewBox: "0 0 220 14", role: "img", "aria-label": `${r.cause}: ${usd(r.cost_usd)}` },
      svg("rect", { class: "m-bar", x: 0, y: 2, rx: 2, height: 10, width: Math.max(2, (r.cost_usd / max) * 220) })),
    el("span", { class: "m-figure" }, el("b", {}, usd(r.cost_usd)), ` ${r.runs} runs · ${r.hours.toFixed(1)} h`))));
}

// a headline number (ADR-095): this week, its p90 and sample, and which way it moved since the week before
function kpiTile(label, m, b, fmt, value, previous, upIsBetter) {
  const now = value(m), was = b ? value(b) : null;
  let trend = el("span", { class: "muted" }, "no week before");
  if (now !== null && now !== undefined && was !== null && was !== undefined) {
    const moved = Math.abs(now - was) > Math.max(Math.abs(was) * 0.05, 1e-9);
    const better = (now > was) === upIsBetter;
    trend = moved
      ? el("span", { class: better ? "m-better" : "m-worse" }, `${now > was ? "▲" : "▼"} from ${previous(b)}`)
      : el("span", { class: "muted" }, `≈ week before (${previous(b)})`);
  }
  return el("div", { class: "m-kpi", title: m.definition },
    el("div", { class: "m-kpi-label" }, label),
    el("div", { class: "m-big" }, now === null || now === undefined ? "–" : fmt(now)),
    el("div", { class: "m-kpi-foot" }, trend),
    el("div", { class: "m-kpi-foot muted" }, m.p90 !== null && m.p90 !== undefined ? `p90 ${fmt(m.p90)} · n=${m.sample}` : `n=${m.sample}`));
}

// the average closed ticket's time (ADR-114), the median beside the mean; no token numbers in the panel (ADR-150)
function closedTiles(c, b) {
  const tile = (label, big, foot, title) => el("div", { class: "m-kpi", title },
    el("div", { class: "m-kpi-label" }, label),
    el("div", { class: "m-big" }, big),
    ...foot.map((f) => el("div", { class: "m-kpi-foot muted" }, f)));
  const none = (x) => !x || !x.tickets;
  const was = none(b) ? "week before: none closed" : `week before: ${fmtHours(b.mean_hours)} (n=${b.tickets})`;
  const def = "Issues merged this week: the time from the issue's first event to its merge, and the part of it agents spent running.";
  if (none(c)) return [tile("Per closed ticket", "–", ["n=0", was], def)];
  return [
    tile("Time per closed ticket", fmtHours(c.mean_hours), [`avg · median ${fmtHours(c.median_hours)} · n=${c.tickets}`,
      `agents busy avg ${fmtHours(c.mean_busy_hours)} (median ${fmtHours(c.median_busy_hours)})`, was], def),
  ];
}

// where the time went (ADR-095): one thin bar per role on one scale
function roleBars(roles) {
  if (!roles.length) return el("div", { class: "empty" }, "No agent ran this week.");
  const max = Math.max(...roles.map((r) => r.time_share), 0.01);
  const W = 240, bar = (cls, share, y) => svg("rect", { class: cls, x: 0, y, rx: 2, height: 6, width: Math.max(share > 0 ? 3 : 0, (share / max) * W) });
  return el("div", { class: "m-bars" }, ...roles.map((r) => el("div", { class: "m-bar-row", title: `${r.runs} runs · ${usd(r.cost_usd)}` },
    el("span", { class: "m-name" }, r.role, el("span", { class: "muted small" }, ` ${r.runs} runs`)),
    svg("svg", { class: "m-chart", viewBox: `0 0 ${W} 6`, role: "img", "aria-label": `${r.role}: ${pct(r.time_share)} of time` },
      bar("m-time", r.time_share, 0)),
    el("span", { class: "m-figure" }, el("b", {}, fmtHours(r.hours)), ` ${pct(r.time_share)}`))));
}

// each author–critic loop (ADR-095): median rounds as the headline; three rounds or more is marked
function loopCards(loops) {
  if (!loops.length) return el("div", { class: "empty" }, "No critic gave a verdict this week.");
  const meter = (label, share, cls) => el("div", { class: "m-meter-row" },
    el("span", { class: "muted small" }, label),
    svg("svg", { class: "m-meter", viewBox: "0 0 100 6", role: "img", "aria-label": `${label}: ${share === null ? "–" : pct(share)}` },
      svg("rect", { class: "m-meter-track", x: 0, y: 0, width: 100, height: 6, rx: 3 }),
      share ? svg("rect", { class: cls, x: 0, y: 0, width: Math.max(3, share * 100), height: 6, rx: 3 }) : null),
    el("b", { class: "small" }, share === null ? "–" : pct(share)));
  return el("div", { class: "m-loops" }, ...loops.map((l) => el("div", { class: `m-loop${l.median_rounds >= 3 ? " m-hot" : ""}`,
    title: "Rounds: the critic's verdicts on one issue. First time: its first verdict approved. Ended with you: it escalated or ran out of rounds." },
    el("div", { class: "m-kpi-label" }, `${l.author} ⇄ ${l.critic}`),
    el("div", { class: "m-big" }, l.median_rounds === null ? "–" : `${l.median_rounds}`, el("span", { class: "m-unit" }, " rounds")),
    el("div", { class: "m-kpi-foot muted" }, `median · p90 ${l.p90_rounds ?? "–"} · ${l.issues} issues`),
    meter("approved first time", l.first_pass, "m-meter-ok"),
    meter("ended with you", l.ended_with_you, "m-meter-bad"))));
}

// how far the backlog is (ADR-111): one bar per product, done against waiting, and each milestone under it
function backlogBar(name, part, sub) {
  const W = 240, done = part.total ? (part.done / part.total) * W : 0;
  return el("div", { class: `m-bar-row${sub ? " m-sub" : ""}`, title: "Done: merged, deployed or closed. Waiting: every other ticket. Ideas, plans and rejected issues are left out." },
    el("span", { class: "m-name" }, name),
    svg("svg", { class: "m-chart", viewBox: `0 0 ${W} 12`, role: "img", "aria-label": `${name}: ${part.done_percent}% done, ${part.waiting_percent}% waiting` },
      svg("rect", { class: "m-wait", x: 0, y: 1, rx: 2, height: 10, width: W }),
      done > 0 ? svg("rect", { class: "m-done", x: 0, y: 1, rx: 2, height: 10, width: Math.max(3, done) }) : null),
    el("span", { class: "m-figure" }, el("b", {}, `${part.done_percent}%`), ` done ${part.done}/${part.total} · `,
      el("b", {}, `${part.waiting_percent}%`), ` waiting ${part.waiting}`));
}

function backlogBars(scope) {
  // the whole factory: one bar per product; a product: its bar and its milestones'
  const scopes = scope.product ? [scope] : metrics.filter((s) => s.product && s.backlog);
  if (!scopes.length || !scopes.every((s) => s.backlog)) return el("div", { class: "empty" }, "The backlog isn't read yet.");
  return el("div", { class: "m-bars" }, ...scopes.flatMap((s) => [
    backlogBar(s.product, s.backlog.all, false),
    ...(scope.product ? s.backlog.milestones.map((m) => backlogBar(m.name, m, true)) : []),
  ]));
}

function section(title, hint, ...body) {
  return el("section", { class: "m-section" }, el("h3", { class: "m-h" }, title, hint ? el("span", { class: "muted small" }, ` ${hint}`) : null), ...body);
}

function renderMetrics() {
  if (!metrics) { $("metrics").replaceChildren(el("div", { class: "empty" }, "Loading…")); return; }
  // the chosen product's numbers, else the whole factory's (or the only product's)
  const scope = metrics.find((s) => s.product === productFilter) || metrics[0];
  $("metrics-sum").textContent = `${scope.product || "whole factory"}: this week against the week before`;
  const now = Object.fromEntries(scope.now.numbers.map((m) => [m.key, m]));
  const was = Object.fromEntries(scope.before.numbers.map((m) => [m.key, m]));
  // needs_you has its tile; required approvals (ADR-128) are routine, so neither charted nor called better or worse
  const unCharted = new Set(["needs_you", "required_approvals"]);
  const shares = scope.now.numbers.filter((m) => m.share !== null && m.share !== undefined && !unCharted.has(m.key));
  const roles = scope.now.roles || [], loops = scope.now.loops || [];
  const p50 = (m) => m.p50, share = (m) => m.share;
  const table = el("details", { class: "m-table" }, el("summary", {}, "As a table, with definitions"),
    ...scope.now.numbers.map((m) => el("div", { class: m.key === "required_approvals" ? "run signoff" : m.key === "needs_you" ? "run pair-top" : "run" },
      el("strong", {}, m.label), " ", m.key === "required_approvals" ? el("span", { class: "tag" }, "routine") : null, m.key === "required_approvals" ? " " : "", m.value, " ",
      el("span", { class: "muted" }, `(n=${m.sample}; week before: ${was[m.key].value}, n=${was[m.key].sample})`),
      el("div", { class: "muted small" }, m.definition))),
    ...roles.map((r) => el("div", { class: "run" }, el("strong", {}, r.role), ` ${r.runs} runs, ${fmtHours(r.hours)} (${pct(r.time_share)} of time), ${usd(r.cost_usd)}`)),
    ...loops.map((l) => el("div", { class: "run" }, el("strong", {}, `${l.author} ⇄ ${l.critic}`),
      ` ${l.issues} issues, median ${l.median_rounds} rounds (p90 ${l.p90_rounds}), approved first time ${l.first_pass === null ? "–" : pct(l.first_pass)}, ended with you ${l.ended_with_you === null ? "–" : pct(l.ended_with_you)}`)));
  $("metrics").replaceChildren(
    el("div", { class: "m-kpis" },
      kpiTile("Time to merge", now.ticket_time, was.ticket_time, fmtHours, p50, (b) => (b.p50 === null ? "–" : fmtHours(b.p50)), false),
      kpiTile("Cost per ticket", now.ticket_cost, was.ticket_cost, (x) => usd(x), p50, (b) => (b.p50 === null ? "–" : usd(b.p50)), false),
      ...closedTiles(scope.now.closed, scope.before.closed),
      kpiTile("Tickets that needed you", now.needs_you, was.needs_you, pct, share, (b) => (b.share === null ? "–" : pct(b.share)), false),
      kpiTile("Waiting for you", now.waited_for_you, was.waited_for_you, fmtHours, p50, (b) => (b.p50 === null ? "–" : fmtHours(b.p50)), false)),
    section("How far the backlog is", "· done against waiting", backlogBars(scope)),
    section("Where the time goes", "",
      roleBars(roles)),
    section("How the agents agree", "· each critic's verdicts per issue", loopCards(loops)),
    section("This week against the week before", "",
      el("div", { class: "m-legend muted small" }, svg("svg", { viewBox: "0 0 14 14", class: "m-key" }, svg("circle", { class: "m-was", cx: 7, cy: 7, r: 5 })), " week before  ",
        svg("svg", { viewBox: "0 0 14 14", class: "m-key" }, svg("circle", { class: "m-now", cx: 7, cy: 7, r: 6 })), " this week"),
      el("div", { class: "m-rows" }, ...shares.map((m) => shareRow(m, was[m.key]))),
      el("p", { class: "muted small" }, "Required approvals are a routine step, not friction: they stay out of these charts and appear only in the table below.")),
    section("Why stages ran again", "· by cost", rerunBars(scope.now.reruns)),
    table);
}

$("metrics-box").addEventListener("toggle", () => { metricsAt = 0; loadMetrics(); });
setInterval(loadMetrics, 15_000);

// ---- models and limits (ADR-115): fetched when the box is open, at most once a minute
let modelsView = null;
let modelsAt = 0;

async function loadModels() {
  if (!$("models-box").open || Date.now() - modelsAt < 60_000) return;
  modelsAt = Date.now();
  try {
    const res = await fetch("/api/models");
    if (res.ok) modelsView = await res.json();
  } catch { /* the box keeps the last numbers */ }
  renderModels();
}

// a bar of a share: its width set through the CSSOM, which the CSP allows (a style attribute it doesn't)
function shareBar(frac, title) {
  const fill = el("i", { class: frac >= 1 ? "full" : null });
  fill.style.width = `${Math.max(0, Math.min(100, Math.round(frac * 100)))}%`;
  return el("div", { class: "bar", title: title || null }, fill);
}

const fmtNum = (x) => (Number.isInteger(x) ? x.toLocaleString("en") : x.toLocaleString("en", { maximumFractionDigits: 2 }));

function renderModels() {
  if (!modelsView) { $("models").replaceChildren(el("div", { class: "empty" }, "Loading…")); return; }
  const v = modelsView;
  // ADR-152: a provider that said when its limit resets; the date in the reader's own time zone
  const until = (p) => new Date(p.limit_resets_at).toLocaleString("en-GB", { day: "numeric", month: "short", hour: "2-digit", minute: "2-digit" });
  // the card has room for the day, or for the time when it is within a day
  const untilShort = (p) => new Date(p.limit_resets_at).toLocaleString("en-GB", new Date(p.limit_resets_at) - new Date(v.now) < 864e5
    ? { hour: "2-digit", minute: "2-digit" } : { day: "numeric", month: "short" });
  const out = (p) => p.limit_hit_recently || p.limit_resets_at;
  const hit = v.providers.filter(out).map((p) => p.limit_resets_at ? `${p.name} until ${until(p)}` : p.name);
  $("models-sum").textContent = hit.length ? `at the limit: ${hit.join(", ")}` : `${v.providers.length} providers · no limit hit in the last 5 hours`;

  // one card per provider (ADR-122): its runs, its limit state, how its code fared in review, the roles it may run
  const pct = (x) => `${fmtNum(x)}%`;
  const q = (label, big, foot, title) => el("div", { class: "ml-q", title },
    el("div", { class: "m-kpi-label" }, label), el("div", { class: "ml-q-v" }, big), el("div", { class: "m-kpi-foot muted" }, foot));
  const cards = v.providers.map((p) => {
    const d = p.developer;
    const quality = d
      ? el("div", { class: "ml-qs" },
        q("results", pct(d.result_pct), `${d.results} of ${d.runs} runs`,
          "Developer runs of the last 7 days that ended with a result, not an escalation, a timeout or no output."),
        q("sent back", d.reviews ? pct(d.sent_back_pct) : "–", d.reviews ? `${d.sent_back} of ${d.reviews} reviews` : "no review yet",
          "Reviews that followed one of its results and moved the issue back to in-dev: the reviewer asked for changes."),
        q("per run", `${fmtNum(d.mean_minutes)} min`, "mean", "Mean time of its developer runs in the last 7 days."))
      : el("div", { class: "muted small" }, "wrote no code in the last 7 days");
    const chips = p.roles.length
      ? p.roles.map((r) => {
        const m = /^(.*) \((.*)\)$/.exec(r);
        return el("span", { class: "chip", title: m ? `${m[1]} runs ${m[2]} here` : null }, m ? m[1] : r, m ? el("span", { class: "chip-sub" }, m[2].replace(/^claude-/, "")) : null);
      })
      : [el("span", { class: "muted small" }, "no roles")];
    return el("article", { class: `ml-card${out(p) ? " ml-hot" : ""}` },
      el("div", { class: "ml-head" },
        el("div", {}, el("strong", { class: "ml-name" }, p.name), el("div", { class: "muted small" }, `${p.model || "its default"} · share ${fmtNum(p.share)}`)),
        p.limit_resets_at
          ? el("span", { class: "pill blocked", title: "The provider said when its limit resets. Until then the factory asks every other provider first, and this one once a day." }, `limit until ${untilShort(p)}`)
          : p.limit_hit_recently
          ? el("span", { class: "pill blocked", title: "The provider answered with its usage or rate limit; the factory pauses it and uses a fallback." }, `limit · ${ago(p.last_limit_hit, v.now)} ago`)
          : el("span", { class: "pill idle" }, "ok")),
      el("div", { class: "ml-load" },
        el("div", { class: "ml-load-top" }, el("span", { class: "m-big" }, fmtNum(p.runs_today)), el("span", { class: "muted small" }, "runs today")),
        el("div", { class: "muted small" }, `last limit: ${p.last_limit_hit ? ago(p.last_limit_hit, v.now) + " ago" : "none seen"}`),
        // ADR-129: how long the factory waited on this provider's limit, from a hit to its next answer
        el("div", { class: `ml-wait${p.wait_hours_day > 0 ? " hot" : ""}`, title: "Time this provider was at its usage or rate limit: from a limit hit to its next run that answered, or to now." },
          el("span", { class: "m-kpi-label" }, "at its limit"),
          el("strong", {}, `${fmtNum(p.wait_hours_day)} h`), el("span", { class: "muted small" }, "last 24 h ·"),
          el("strong", {}, `${fmtNum(p.wait_hours_week)} h`), el("span", { class: "muted small" }, "last 7 days"))),
      el("div", { class: "m-kpi-label ml-sub" }, "as developer · 7 days"),
      quality,
      el("div", { class: "m-kpi-label ml-sub" }, "roles"),
      el("div", { class: "ml-chips" }, ...chips),
      p.fallback.length ? el("div", { class: "muted small" }, `on its limit → ${p.fallback.join(", ")}`) : null);
  });

  // limits with a meter as tiles; the fixed settings as a compact grid, their budgets.yml key on hover
  const used = v.limits.filter((l) => l.used !== null && l.used !== undefined && l.limit > 0);
  const fixed = v.limits.filter((l) => !used.includes(l));
  const tiles = used.map((l) => {
    const frac = l.used / l.limit;
    return el("div", { class: "m-kpi ml-tile", title: `budgets.yml ${l.key}` },
      el("div", { class: "m-kpi-label" }, l.name),
      el("div", { class: "m-big" }, fmtNum(l.used), el("span", { class: "m-unit" }, ` / ${fmtNum(l.limit)} ${l.unit}`)),
      shareBar(frac),
      el("div", { class: "m-kpi-foot muted" }, `${Math.round(frac * 100)}% used`));
  });
  const settings = fixed.map((l) => el("div", { class: "ml-set", title: `budgets.yml ${l.key}` },
    el("span", { class: "muted small" }, l.name), el("strong", {}, `${fmtNum(l.limit)} ${l.unit}`)));

  $("models").replaceChildren(
    section("Providers", "· how much of a subscription is left isn't known here, only when it said it was at its limit", el("div", { class: "ml-grid" }, ...cards)),
    section("Used today", "· against budgets.yml", el("div", { class: "m-kpis" }, ...tiles)),
    section("Settings", "· budgets.yml; hover for the key", el("div", { class: "ml-sets" }, ...settings)));
}

$("models-box").addEventListener("toggle", () => { modelsAt = 0; loadModels(); });
setInterval(loadModels, 15_000);


// ---- dictation (ADR-065): a 🎤 button beside each chat's box. The browser's own speech recognition turns
// Daniel's voice into text in the box, where he reads and edits it before he sends; the server only ever
// gets the text, by the same path as typed text. No recognition in this browser: no button.
const SpeechRecognitionApi = window.SpeechRecognition || window.webkitSpeechRecognition;
var dictation = null;   // { rec, button }: one at a time (var: closeChat may run before this line)

function stopDictation() {
  if (!dictation) return;
  const { rec, button } = dictation;
  dictation = null;
  rec.onresult = null;   // a late result must not refill a box that was just sent and cleared
  rec.abort();
  button.classList.remove("on");
  button.setAttribute("aria-pressed", "false");
}

function startDictation(input, button) {
  stopDictation();
  const rec = new SpeechRecognitionApi();
  rec.lang = navigator.language || "pl-PL";
  rec.interimResults = true;
  rec.continuous = true;
  const base = input.value && !/\s$/.test(input.value) ? input.value + " " : input.value;
  rec.onresult = (e) => {
    let text = "";
    for (const r of e.results) text += r[0].transcript;
    input.value = (base + text).slice(0, input.maxLength > 0 ? input.maxLength : undefined);
  };
  rec.onerror = (e) => {
    if (e.error === "not-allowed" || e.error === "service-not-allowed") toast("dictation: the browser has no microphone permission for this page");
    else if (e.error !== "aborted" && e.error !== "no-speech") toast(`dictation stopped: ${e.error}`);
  };
  rec.onend = () => { if (dictation && dictation.rec === rec) stopDictation(); };
  dictation = { rec, button };
  button.classList.add("on");
  button.setAttribute("aria-pressed", "true");
  try { rec.start(); } catch (err) { stopDictation(); toast(`dictation: ${err.message}`); }
  input.focus();
}

function addDictation(inputId) {
  if (!SpeechRecognitionApi) return;
  const input = $(inputId);
  const icon = svg("svg", { viewBox: "0 0 24 24", "aria-hidden": "true" },
    svg("rect", { x: 9, y: 3, width: 6, height: 11, rx: 3 }), svg("path", { d: "M5 11a7 7 0 0 0 14 0M12 18v3" }));
  const button = el("button", { type: "button", class: "mic", title: "dictate: speak, then read and send", "aria-label": "Dictate", "aria-pressed": "false" }, icon);
  button.addEventListener("click", () => {
    if (dictation && dictation.button === button) stopDictation();
    else startDictation(input, button);
  });
  input.before(button);   // the approved composer: mic, box, Send
}

addDictation("chat-input");
addDictation("draft-input");
addDictation("inbox-input");

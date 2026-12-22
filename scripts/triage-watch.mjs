#!/usr/bin/env node
// Watches the factory for whoever triages it, and prints a line only when something new needs a look:
// a wait for Daniel, a PR of a product that sits open with green checks, a brake, a failed deploy, a factory
// that sits idle with work due, or the watch itself failing. Silence means nothing changed. It reads
// only: the panel's /api/state over ssh, and `gh pr list`. In Claude Code, run it as a background command
// that appends to a log, and a second one that ends on the log's first new line: that wakes the model, which then
// starts the second one again. The watcher itself keeps running, so it remembers what it already said. (Monitor
// can end on a time limit, and each end wakes the model for nothing.)
//
//   node scripts/triage-watch.mjs --host ai-factory-dev --repo owner/product [--repo …] [--every 300] [--once]
//
// The lines hold links and the factory's own words, never an issue's or a PR's text: that is untrusted input.
import { execFile } from "node:child_process";
import { pathToFileURL } from "node:url";
import { promisify } from "node:util";

const run = promisify(execFile);
const MINUTE = 60_000;
const BRIEF = new Set(["idle", "tick"]); // facts that are normal for a moment

/** What needs a look now, as key → line. A key stays the same while the same thing stands. */
export function facts(state, prs, now) {
  const found = new Map();
  for (const w of state.waits_for_you) {
    found.set(`wait ${w.issue_url} ${w.kind} ${w.pr_url ?? ""}`, `waits for Daniel (${w.kind}): ${w.issue_url}${w.pr_url ? ` ${w.pr_url}` : ""}`);
  }
  // digits change from round to round ("3 of 5 runs failed"), the hold doesn't
  for (const hold of state.overall.holds) found.set(`hold ${hold.replace(/\d+/g, "N")}`, `the factory holds: ${hold}`);
  if (state.paused) found.set("paused", "the factory is paused");
  // with every slot taken by an older tick's stages, each new tick ends in seconds: only a factory where nothing runs has stopped
  if (!state.tick_running && !state.health.running) found.set("tick", "the tick doesn't run");
  if (state.git_hub_error) found.set("github", "the panel can't read GitHub");
  if (state.deploy?.state?.endsWith("failed")) found.set(`deploy ${state.deploy.sha}`, `deploy of ${state.deploy.sha}: ${state.deploy.state}`);
  if (state.overall.state === "idle" && state.pipeline.some(r => r.state === "due")) found.set("idle", "idle with work due");
  for (const pr of prs) {
    if (!pr.isDraft && pr.mergeStateStatus === "CLEAN" && now - Date.parse(pr.updatedAt) > 60 * MINUTE) {
      found.set(`pr ${pr.url} ${pr.headRefOid}`, `green and unmerged for over an hour: ${pr.url}`);
    }
  }
  return found;
}

/**
 * The lines to print for this round, and what to remember. New facts print at once, except `idle` and `tick`, which
 * must stand for two rounds: the factory is briefly idle before every round, and for up to two minutes after a pull no
 * tick runs (the old one lets go, cron starts the next). One that still stands prints again after a day. The watch's own failures print on the second in a row, so one dropped connection wakes nobody.
 */
export function step(memory, result, now) {
  if (result.error) {
    const failures = memory.failures + 1;
    return { memory: { ...memory, failures }, lines: failures === 2 ? [`the watch can't read the factory: ${result.error}`] : [] };
  }

  const lines = memory.failures >= 2 ? ["the watch reads the factory again"] : [];
  const seen = new Map();
  for (const [key, line] of result.facts) {
    const before = memory.seen.get(key) ?? { rounds: 0, printed: null };
    const entry = { rounds: before.rounds + 1, printed: before.printed };
    if ((entry.printed === null && (!BRIEF.has(key) || entry.rounds >= 2)) || (entry.printed !== null && now - entry.printed >= 24 * 60 * MINUTE)) {
      lines.push(entry.printed === null ? line : `still: ${line}`);
      entry.printed = now;
    }
    seen.set(key, entry);
  }
  return { memory: { seen, failures: 0 }, lines };
}

export const start = () => ({ seen: new Map(), failures: 0 });

function options(args) {
  const o = { host: null, repos: [], every: 300, once: false };
  for (let i = 0; i < args.length; i++) {
    if (args[i] === "--once") o.once = true;
    else if (args[i] === "--host") o.host = args[++i];
    else if (args[i] === "--repo") o.repos.push(args[++i]);
    else if (args[i] === "--every") o.every = Number(args[++i]);
    else throw new Error(`unknown option ${args[i]}`);
  }
  if (!/^[A-Za-z0-9][\w.-]*$/.test(o.host ?? "")) throw new Error("give --host, an ssh name");
  if (o.repos.some(r => !/^[\w.-]+\/[\w.-]+$/.test(r ?? ""))) throw new Error("--repo takes owner/name");
  if (!(o.every >= 60)) throw new Error("--every takes at least 60 seconds");
  return o;
}

async function read(o) {
  const limits = { timeout: MINUTE, maxBuffer: 64 * 1024 * 1024 };
  const panel = run("ssh", ["-o", "BatchMode=yes", "-o", "ConnectTimeout=20", o.host, "curl -sf -m 30 -H 'Host: localhost:7700' http://127.0.0.1:7700/api/state"], limits);
  const lists = o.repos.map(r => run("gh", ["pr", "list", "-R", r, "--state", "open", "--limit", "100", "--json", "url,headRefOid,isDraft,mergeStateStatus,updatedAt"], limits));
  const [state, ...prs] = await Promise.all([panel, ...lists]);
  return facts(JSON.parse(state.stdout), prs.flatMap(p => JSON.parse(p.stdout)), Date.now());
}

async function main() {
  const o = options(process.argv.slice(2));
  let memory = start();
  for (;;) {
    let result;
    try {
      result = { facts: await read(o) };
    } catch (e) {
      result = { error: String(e.stderr || e.message).trim().split("\n")[0].slice(0, 200) };
    }
    const next = step(memory, result, Date.now());
    memory = next.memory;
    for (const line of next.lines) console.log(line);
    if (o.once) {
      if (result.error) console.error(result.error);
      process.exitCode = result.error ? 1 : 0;
      return;
    }
    await new Promise(r => setTimeout(r, o.every * 1000));
  }
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? "").href) await main();

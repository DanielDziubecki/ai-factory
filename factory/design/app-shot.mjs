// Screenshots of the running app for a PR (ADR-173): one page, full page, at desktop and mobile size. The developer runs it
// through app-shot.sh, in the pinned Playwright image inside the product's sandbox.
//
//   node app-shot.mjs <url on localhost> <name> <out dir>
//
// Exit 0 with one line per screenshot written; 2 for a wrong argument; 1 when the page doesn't answer with success.
import { mkdirSync } from "node:fs";
import { join } from "node:path";
import { chromium } from "playwright-core";

const SIZES = [
  { name: "desktop", width: 1440, height: 900, mobile: false },
  { name: "mobile", width: 390, height: 844, mobile: true },
];
const MAX_HEIGHT = 4000;

const [urlArg, name, out] = process.argv.slice(2);
const url = URL.canParse(urlArg ?? "") ? new URL(urlArg) : null;
if (!url || !/^https?:$/.test(url.protocol) || !["localhost", "127.0.0.1"].includes(url.hostname)
  || !/^[a-z0-9][a-z0-9-]{0,39}$/.test(name ?? "") || !out) {
  console.error("usage: app-shot.mjs <http://localhost:PORT/path> <screen-name> <out dir>");
  process.exit(2);
}

mkdirSync(out, { recursive: true });
const browser = await chromium.launch();
try {
  for (const size of SIZES) {
    const context = await browser.newContext({
      viewport: { width: size.width, height: size.height },
      isMobile: size.mobile,
      hasTouch: size.mobile,
      ignoreHTTPSErrors: true,
      serviceWorkers: "block",
    });
    const page = await context.newPage();
    const answer = await page.goto(url.href, { waitUntil: "load", timeout: 30_000 });
    if (!answer?.ok()) {
      throw new Error(`${url.href} answered ${answer?.status() ?? "nothing"}`);
    }

    // a page that keeps a connection open never goes quiet: a short wait is enough for the rest
    await page.waitForLoadState("networkidle", { timeout: 3_000 }).catch(() => {});
    const height = Math.min(MAX_HEIGHT, await page.evaluate(() => document.documentElement.scrollHeight));
    const target = join(out, `${name}-${size.name}.png`);
    await page.screenshot({ path: target, fullPage: true, clip: { x: 0, y: 0, width: size.width, height: Math.max(height, size.height) }, animations: "disabled" });
    await context.close();
    console.log(target);
  }
} catch (error) {
  console.error(String(error?.message ?? error));
  process.exitCode = 1;
} finally {
  await browser.close();
}

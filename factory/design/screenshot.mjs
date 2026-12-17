// The UX designer's screenshots (ADR-057): each page of a design's mockup, full page, at desktop
// and mobile size. The executor runs it in the pinned Playwright image inside the product's sandbox,
// with `--network none` and the design folder mounted read-only, so a page reaches nothing; requests
// for anything outside the design folder (its mockup/ and the tokens.css next to it) are aborted
// too, and JavaScript is off: a mockup is HTML and CSS.
//
//   node screenshot.mjs <design dir> <out dir>      (the pages are <design dir>/mockup/*.html)
//
// Exit 0 with one line per screenshot written; 2 when the mockup has no page or too many.
import { readdirSync, mkdirSync } from "node:fs";
import { join, resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { chromium } from "playwright-core";

const MAX_PAGES = 6;
const SIZES = [
  { name: "desktop", width: 1440, height: 900, scale: 1, mobile: false },
  { name: "mobile", width: 390, height: 844, scale: 2, mobile: true },
];

const [designArg, outArg] = process.argv.slice(2);
if (!designArg || !outArg) {
  console.error("usage: node screenshot.mjs <design dir> <out dir>");
  process.exit(2);
}

const design = resolve(designArg);
const mockup = join(design, "mockup");
const out = resolve(outArg);
const pages = readdirSync(mockup).filter((f) => /^[a-z0-9][a-z0-9-]{0,39}\.html$/.test(f)).sort();
if (pages.length === 0 || pages.length > MAX_PAGES) {
  console.error(`the mockup needs 1 to ${MAX_PAGES} pages named like screen-name.html; it has ${pages.length}`);
  process.exit(2);
}

mkdirSync(out, { recursive: true });
const root = pathToFileURL(design + "/").href;
const pagesUrl = pathToFileURL(mockup + "/").href;
const browser = await chromium.launch();
try {
  for (const size of SIZES) {
    const context = await browser.newContext({
      viewport: { width: size.width, height: size.height },
      deviceScaleFactor: size.scale,
      isMobile: size.mobile,
      hasTouch: size.mobile,
      javaScriptEnabled: false,
      serviceWorkers: "block",
    });
    await context.route("**/*", (route) =>
      route.request().url().startsWith(root) ? route.continue() : route.abort());
    for (const file of pages) {
      const page = await context.newPage();
      await page.goto(new URL(file, pagesUrl).href, { waitUntil: "load", timeout: 30_000 });
      const target = join(out, `${file.slice(0, -".html".length)}-${size.name}.png`);
      await page.screenshot({ path: target, fullPage: true, animations: "disabled" });
      await page.close();
      console.log(target);
    }

    await context.close();
  }
} finally {
  await browser.close();
}

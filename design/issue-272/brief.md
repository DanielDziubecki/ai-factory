# Design brief for #272

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction: one more figure in the masthead, read as a range

This design keeps the approved look of #168/#221: violet night on a dotted ground, with one amber signal. The tokens are copied unchanged, so it brings no new style. The ETA becomes the **first item of the existing `#stats` line**. On desktop it is wider than the other figures and set off by a dashed hairline on its right. On a phone it spans both columns, with a dashed hairline under it. It answers the first question Daniel has, so it comes before runs, spend and tick.

## How the item reads
- **Value:** `2.5–4.0 h`. The p50 is in `ink` and the `–p75` part is in `muted`, so the likely number reads first and the cautious one as its tail. The `h` unit is smaller and muted. Size, weight and tabular numbers are the same as the other stats.
- **Range strip:** a 4px hairline track. Solid `run` violet fills up to the p50 and an outlined `run-bg` runs on to the p75 (the fill is p50/p75, 62% in the mockup). It is decorative and `aria-hidden`.
- **Why line** (mono, micro): `6 tickets · excludes 2 waiting for you · 1 blocked on you · 1 unclaimed · n=14`. The waiting-for-you part is in `ink`, the rest in `muted`. Zero counts are left out. When the data is cross-product, it reads `n=9, cross-product`.
- **Label:** `ETA OPEN TICKETS · LIKELY–CAUTIOUS`, in the existing uppercase mono label style.
- The full sentence stays in the `title` tooltip, as the spec asks. The item gets `tabindex=0` and `aria-label` `Estimated 2.5 to 4.0 hours`.

## States
- **panel.html:** the normal state for one product.
- **panel-reset.html:** all products with a `limit_reset_note`. The p50 gets the existing `.stats b.warn` wavy `edge` underline, and the note appears below as a `notes.warn`-style chip with a clock icon in inline SVG. It is neutral, not red and not amber, because nothing is broken and nothing waits for Daniel.
- **panel-insufficient-light.html:** shows `–` in muted with `insufficient data (n=1/3)`. There is no strip and no number. Light theme.
- **panel-empty.html:** shows `0 h` in muted with `no ticket in the automated queue` and the wait count. No strip.

## What the developer must keep exactly
- Add no tokens to `app.css :root`. Amber stays reserved for Waits for you, so the ETA never uses it. Violet appears only in the strip.
- The ETA is the first child of `#stats`. Other figures keep their markup (`span` with `b`). The mockup uses a `dl` only for semantics, so mirror the classes: `.eta`, `.p50`, `.p75`, `.unit`, `.strip`, `.why`, `.you`, `.reset`, and the modifiers `.warn` and `.none`.
- Set the strip width inline from p50/p75, or with a stepped class (CSP allows no inline style, so prefer about 10 classes `w-10`…`w-100`).
- Rounding is 0.1 h, as in the spec.

### Screens

**Status with ETA, one product (dark)**: Normal state: ETA 2.5–4.0 h as the first #stats item, with a range strip and a why line (6 tickets, 2 waiting for you, 1 blocked on you, 1 unclaimed, n=14). The other stats and the board come below.

`mockup/panel.html`; screenshots `screens/panel-desktop.png`, `screens/panel-mobile.png`

**Status with ETA and limit-reset note, all products**: Whole-factory ETA 11.5–18.0 h from cross-product samples, marked as a warning with a wavy underline. A neutral note chip says the anthropic limit resets in 2h 40m.

`mockup/panel-reset.html`; screenshots `screens/panel-reset-desktop.png`, `screens/panel-reset-mobile.png`

**ETA with insufficient data (light)**: New product with too little history: ETA shows '–' and 'insufficient data (n=1/3)', with no strip and no made-up number. Light theme.

`mockup/panel-insufficient-light.html`; screenshots `screens/panel-insufficient-light-desktop.png`, `screens/panel-insufficient-light-mobile.png`

**ETA with no ticket in the automated queue**: Idle product: ETA shows '0 h' in muted, 'no ticket in the automated queue', and 1 still waiting for you.

`mockup/panel-empty.html`; screenshots `screens/panel-empty-desktop.png`, `screens/panel-empty-mobile.png`

### References (inspiration only, from Awwwards)

- [Viture Dashboard](https://www.awwwards.com/sites/viture-dashboard): Secondary figures stay neutral on a calm tinted dark ground. Here the p75 tail and the exclusion counts are muted, so only the likely value stands out.
- [Setform Surf Forecasts](https://www.awwwards.com/sites/setform-surf-forecasts): A forecast shown as a band with a likely value rather than a single point. That became the thin range strip, solid to p50 and outlined to p75.


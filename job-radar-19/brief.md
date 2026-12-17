# Design brief for #19

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction: a quiet morning paper with one orange accent

The digest is an e-mail Daniel reads in under five minutes. It should look like a short, well-set newspaper column: warm off-white paper, one white sheet up to 640 px wide, serif headlines over a plain system sans body, and one confident accent (burnt orange `accent`) used only where the eye should land.

**Hierarchy, per offer:** a large orange serif number (01–10, the position) in its own column. Next to it, the reading order is: serif bold **title** (allowed to wrap, see offer 02), **company** in bold sans, **salary** in muted sans, the **URL** in small mono, then the **reason** at full body size (the most important text after the title), then a **gaps** callout with an orange left rule on a pale orange wash. When the text is `Missing: nothing` it switches to green (`good`/`good-wash`). Below that come two pill links: 👍 (filled ink) and 👎 (outlined). Offers are separated by hairlines (`line`).

**States shown:**
- `digest.html`: five offers covering every formatting rule. Two salary ranges are joined with `; `. Other offers show `200+` with no max, a fractional `28500.5`, `Salary not given` (muted italic) and `Company not given` (muted italic). It also has a long wrapping title and company, a URL with `&` (encoded), and a non-http URL shown as plain text with no anchor (AC9). Feedback links use `token=demo-…` placeholders.
- `digest-empty.html`: the same masthead and an inline-SVG radar with a centred serif line, exactly `No new offers match your profile today.`, with no feedback links (AC7).

**Email-safe build:** nested `role=presentation` tables, one column, no JS and no web fonts. The offer list stays a semantic `<ol>`. Every value comes from tokens; the developer inlines `digest.css`. The mobile pass (≤480 px) shrinks the display size, the numeral column and the padding.

**The developer must keep exactly:** all text strings and formats from the spec, HTML-encoding of every dynamic value, URLs as links only for absolute http(s), 👍 before 👎, the position number, and the token values, colours and type scale. The line `N new offers, best fit first`, the footer line and the pill labels `Good fit` / `Not for me` are static copy beside the required emoji. Drop them if you want strict parity with the plain-text body.

**References:** Kopetzki gave the restraint: an almost monochrome page where typography alone carries the hierarchy. The Bon Collectif gave the publisher-style serif headline over plain sans text. Neither layout is copied.

### Screens

**Digest with offers**: Five ranked offers covering every format: multiple and open-ended salaries, missing salary and company, a long wrapping title, a URL with &, a non-http URL as text, Missing: nothing, and 👍/👎 links.

`mockup/digest.html`; screenshots `screens/digest-desktop.png`, `screens/digest-mobile.png`

**Digest with no qualifying offers**: The empty state: masthead plus 'No new offers match your profile today.' with a small radar icon and no feedback links.

`mockup/digest-empty.html`; screenshots `screens/digest-empty-desktop.png`, `screens/digest-empty-mobile.png`

### References (inspiration only, from Awwwards)

- [Kopetzki](https://www.awwwards.com/sites/kopetzki): Near-monochrome restraint where type size and weight alone build the hierarchy; I add only one warm accent.
- [The Bon Collectif](https://www.awwwards.com/sites/the-bon-collectif): Publisher-like pairing of a serif headline with a plain sans body, turned here into a morning-paper e-mail column.


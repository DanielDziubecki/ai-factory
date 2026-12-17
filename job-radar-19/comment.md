## Design for review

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

<img alt="digest at desktop size" src="https://raw.githubusercontent.com/DanielDziubecki/job-radar/9922eb9a79dbe2823adf732141b961512e4ddb3f/design/issue-19/screens/digest-desktop.png" width="560"> <img alt="digest at mobile size" src="https://raw.githubusercontent.com/DanielDziubecki/job-radar/9922eb9a79dbe2823adf732141b961512e4ddb3f/design/issue-19/screens/digest-mobile.png" width="200">

Mockup: [`mockup/digest.html`](https://github.com/DanielDziubecki/job-radar/blob/9922eb9a79dbe2823adf732141b961512e4ddb3f/design/issue-19/mockup/digest.html)

**Digest with no qualifying offers**: The empty state: masthead plus 'No new offers match your profile today.' with a small radar icon and no feedback links.

<img alt="digest-empty at desktop size" src="https://raw.githubusercontent.com/DanielDziubecki/job-radar/9922eb9a79dbe2823adf732141b961512e4ddb3f/design/issue-19/screens/digest-empty-desktop.png" width="560"> <img alt="digest-empty at mobile size" src="https://raw.githubusercontent.com/DanielDziubecki/job-radar/9922eb9a79dbe2823adf732141b961512e4ddb3f/design/issue-19/screens/digest-empty-mobile.png" width="200">

Mockup: [`mockup/digest-empty.html`](https://github.com/DanielDziubecki/job-radar/blob/9922eb9a79dbe2823adf732141b961512e4ddb3f/design/issue-19/mockup/digest-empty.html)

### Design tokens

The developer must use these, from [`design/issue-19/tokens.css`](https://github.com/DanielDziubecki/job-radar/blob/9922eb9a79dbe2823adf732141b961512e4ddb3f/design/issue-19/tokens.css).

| Token | Value |
| --- | --- |
| `--color-paper` | `#F4F1EA` ■ |
| `--color-sheet` | `#FFFFFF` ■ |
| `--color-ink` | `#1F1B16` ■ |
| `--color-muted` | `#5B5F66` ■ |
| `--color-line` | `#E7E2D8` ■ |
| `--color-line-strong` | `#B9B2A6` ■ |
| `--color-accent` | `#C2410C` ■ |
| `--color-accent-ink` | `#9A3412` ■ |
| `--color-accent-wash` | `#FDF1EA` ■ |
| `--color-link` | `#1E40AF` ■ |
| `--color-good` | `#15803D` ■ |
| `--color-good-wash` | `#ECF7EF` ■ |
| `--font-serif` | `Georgia, "Times New Roman", serif` |
| `--font-sans` | `system-ui, -apple-system, "Segoe UI", Roboto, Arial, sans-serif` |
| `--font-mono` | `ui-monospace, Menlo, Consolas, monospace` |
| `--font-size-display` | `40px` |
| `--font-size-display-sm` | `30px` |
| `--font-size-numeral` | `32px` |
| `--font-size-title` | `22px` |
| `--font-size-title-sm` | `19px` |
| `--font-size-body` | `16px` |
| `--font-size-meta` | `14px` |
| `--font-size-small` | `12px` |
| `--font-weight-regular` | `400` |
| `--font-weight-bold` | `700` |
| `--line-height-tight` | `1.2` |
| `--line-height-body` | `1.55` |
| `--space-xxs` | `4px` |
| `--space-xs` | `8px` |
| `--space-sm` | `12px` |
| `--space-md` | `16px` |
| `--space-lg` | `28px` |
| `--space-xl` | `40px` |
| `--space-xxl` | `56px` |
| `--radius-sm` | `6px` |
| `--radius-pill` | `999px` |
| `--shadow-sheet` | `0 1px 2px rgba(31,27,22,0.06), 0 8px 24px rgba(31,27,22,0.06)` |

### References (inspiration only, from Awwwards)

- [Kopetzki](https://www.awwwards.com/sites/kopetzki): Near-monochrome restraint where type size and weight alone build the hierarchy; I add only one warm accent.
- [The Bon Collectif](https://www.awwwards.com/sites/the-bon-collectif): Publisher-like pairing of a serif headline with a plain sans body, turned here into a morning-paper e-mail column.

Branch `factory/19-design` at `9922eb9a79db`. 
Approve the design with `/approve`, or ask for changes with `/answer <what to change>`; `/reject <reason>` ends the ticket. After the approval the developer builds the screens with these tokens, on top of this commit.

<sub>Written by the factory's `ux_designer` stage, trace `6c1d07ad61345c78b0e3aa508322766c`.</sub>


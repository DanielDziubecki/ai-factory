# Design brief for #168

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction: violet night on a dotted ground, one amber signal

This takes Railway's mood without copying its layout. The ground is a violet-tinted near-black (`bg` #0d0b14) under a faint dot grid. A dot sits every 24px (`space-xl`), drawn with a CSS `radial-gradient`, so there is no url() and no image. Panels are lifted (`panel` #16131f) and have thin 1px `line` borders, larger corners (`radius-md` 12px, `radius-lg` 18px, `radius-xl` 24px) and a soft two-layer `shadow-card`. One violet, `run` (#a78bfa in dark, #6d28d9 in light), replaces all of #125's blue. It is used on primary buttons, links and link chips, focus rings, the selected log tab, live agents, the working pill, the live reply, stream calls, metric links and the health bar. Amber still means one thing: this waits for you. Type is an Inter-first system stack, used only if Inter is installed locally. It is quieter than #125: semibold headings, tighter letter-spacing (-.03em on the headline and big numbers), and a new `medium` 500 weight for controls and chips.

## Screens
- **panel.html** (dark, working): the masthead sits flat on the dots. The amber tray holds a neutral inbox brief and two wait cards. Live agents have violet pulsing dots. Running tickets have violet dot-badges. The waiting ticket has an amber badge, border and Talk button, and every other Talk button is neutral. Recent runs show a green dot for done and a red dot for cut off. The selected Events tab is violet.
- **panel-light-quiet.html** (light, paused): the paused pill has a muted dot. The quiet tray, its count and the empty states are neutral. The New idea form shows its placeholders in `muted` at opacity 1.
- **chat.html**: the Earlier proposal is neutral, the Applied one green, and the open one amber with a glow. The live reply has a dashed violet border. From 900px the pane has 24px rounded left corners; on a phone it stays full screen with square corners.
- **inbox.html** (blocked): the stale brief ('written for earlier waits') stays neutral. There are two open amber proposals plus Apply all, and one applied proposal in green.
- **draft-light.html**: the draft card is an open proposal, so it is amber.

## Status dots
Each dot is an 8px `::before` with `radius-pill`, placed before the unchanged label. Violet: `.badge.running`, `.pill.working`, `.dot` and the live meta. Green: the run row's `.meta` (done) and `.pill.idle`. Red: `.meta.warn` and `.pill.blocked`. Muted: `.badge.due`, `.badge.waiting` and `.pill.paused`. The bare `.pill` gets no dot. Only the live dots pulse, as today, and reduced motion stops them.

## Amber (keep exactly)
Amber is used on the tray and its h2, `.wait`, `.kind`, `.count.hot`, `.inbox-open`, `.badge.you`, `.ticket.you` with its `.talk`, `.wait .talk`, and `.proposal:not(.done):has(> .actions)` with its `.k`. It is no longer on the brand mark (its dot is now violet), bare `.talk`, bare `.proposal`, or `.inbox-brief` and its `.k`. The last change answers the spec critic's stale-brief finding.

## Tokens
The token file allows at most 24 colours, so there is no separate grid colour token. The developer adds `--color-grid` = #2a2538 and `--color-light-grid` = #dcd8ea (the same values as `line`) and maps `--grid` in both alias blocks. In light, amber darkens to #8f3f00, green to #166534 and red to #a3211b, so their text reaches 4.5:1 over the dots too. `shadow-card` is shared by both themes because the token file holds only four shadows. Keep every id, the section order, the 44px tap targets and the reduced-motion list.

### Screens

**Panel, dark, two waits, working**: Dark theme on the dot grid: amber tray with a neutral brief and two waits, live agents, board with status dots, neutral and amber Talk buttons, runs with done and cut-off dots, violet selected tab.

`mockup/panel.html`; screenshots `screens/panel-desktop.png`, `screens/panel-mobile.png`

**Panel, light, paused, nothing waits**: Light theme: paused pill with a muted dot, quiet neutral tray and empty states, New idea form with tested placeholders, tick.log tab selected.

`mockup/panel-light-quiet.html`; screenshots `screens/panel-light-quiet-desktop.png`, `screens/panel-light-quiet-mobile.png`

**Issue chat pane**: Earlier (neutral), applied (green) and open (amber) proposals, a streaming live reply, rounded desktop pane corners and a full-screen phone pane.

`mockup/chat.html`; screenshots `screens/chat-desktop.png`, `screens/chat-mobile.png`

**Inbox pane, blocked**: A neutral stale brief written for earlier waits, two open amber proposals with Apply all, and one applied proposal.

`mockup/inbox.html`; screenshots `screens/inbox-desktop.png`, `screens/inbox-mobile.png`

**Draft with AI, light**: Light theme Draft with AI pane with a one-ticket draft card in amber as an open proposal, plus its placeholder and product select.

`mockup/draft-light.html`; screenshots `screens/draft-light-desktop.png`, `screens/draft-light-mobile.png`

### References (inspiration only, from Awwwards)

- [Viture Dashboard (Honorable Mention)](https://www.awwwards.com/sites/viture-dashboard): A dark product dashboard that stays calm: tinted dark neutrals with one accent hue. I made the tint violet throughout and gave violet the job of anything live or actionable.
- [Dark Burn (Honorable Mention)](https://www.awwwards.com/sites/dark-burn): A near-black ground where a single hot colour carries all the urgency. I kept amber as that colour, on waits only, set against the cool violet.


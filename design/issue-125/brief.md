# Design brief for #125

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction: night console, one amber signal

Daniel asked for a dark palette with colour instead of paper and ink. He wants a contrasting accent only on what waits for him, and polished motion. The panel is now a dark console: a near-black ground, slightly lifted panels and cool grey text. **Amber (`accent`) has one meaning: this waits for you.** It appears on the Waits tray, the wait cards, the kind tag, the hot count, Talk it through, open proposals and the draft card. Blue (`run`) is for links, live runs and primary buttons. Green and red show states only. Text uses the system sans with a heavy, tight headline. Labels, counts and logs use the system mono. The light theme keeps the same layout with the `light-*` colours.

## Order (Daniel's /pick 2)
- **Phone:** header (two rows), status, Waits for you, Agents now, Tickets by stage, Recent runs, Logs, Friction, Health.
- **From 1100px:** status across the page. Then a 3:2 `.duo`: the Waits tray, the wider side, next to Agents now. Then the board as side-scrolling columns, Recent runs, Logs, and Friction and Health side by side in `.pair`. From 760px the header is one sticky row.
- **Status is a masthead:** a mono kicker, a 28px headline (40px wide), notes with a left rule, and big numbers over small mono labels. A 2px top rule shows the state, and a blue light sweeps along it while the factory works.
- **Waits tray:** an amber band on a phone, a framed tray on wide screens. Cards have an amber border and glow. Each `/command` sits in its own row with a 44px Copy button and wraps. With zero waits the tray turns neutral, shows the empty text and the count is not hot.
- Everything informational is flat and neutral.

## Chat and Draft with AI
- **Phone:** each pane is full screen at `100dvh`. Its header and form are padded with `env(safe-area-inset-*)`, and the log scrolls on its own.
- **Bubbles:** Daniel's are ink-filled on the right. The agent's are panels on the left.
- **Live reply (#128):** `#chat-live` and `#draft-live` have a dashed blue border, fill with the streamed text and show a pulsing dot before the phase line. Send stays disabled until `done:true`, so the stream can be seen before the reload.
- **From 900px:** each pane is a right-hand column, `min(560px, 46vw)`.

## Motion (all off under reduced motion)
- New cards rise 12px and fade in over 0.42s, staggered by 60ms. They get `.enter` only when they are new.
- The pill and the status rule cross-fade their colour, and the working sweep loops.
- The newest bubble rises in, and the live dot pulses.
- Buttons press to 0.97, and the chevron rotates.

## Tokens
`panel.css` maps the tokens to aliases (`--bg`, `--ink`, `--accent`, `--on-fill`, `--well`, `--glow`). Dark is the default in `:root`. The light values belong under `@media (prefers-color-scheme: light)`. The mockup uses `body.theme-light` only so the light theme can be screenshotted. `space-tap` (44px) is the minimum height of every phone control and heading or action link. Those links become blue chips. `space-control` (36px) applies only from 760px. The contrast pairs were checked by hand: text at least 4.5:1 and `edge` at least 3:1, in both themes.

## Keep exactly
The token values and amber's single meaning; the order and grouping; the masthead, the tray and its empty state; the command rows; the 44px targets; the bubbles; the live-reply state; the motion list and its complete reduced-motion block. New markup: `.top-id`, `.top-do`, `.mark`, `.kicker`, `.you-tray`, `.agents-col`, `.sec-head`, `.box`, `.pair`, `.typed`, `.enter`. Every id stays.

Daniel's three verification additions from #128 belong in the test plan. The live-reply state above is the screen those checks use.

### Screens

**Panel, dark, two waits, working**: The full dark panel while working. It shows the masthead with the sweep, the amber Waits tray with an escalation (long title, three command rows) and a merge, two live agents, the board, recent runs, logs on Events, and friction and health paired.

`mockup/panel.html`; screenshots `screens/panel-desktop.png`, `screens/panel-mobile.png`

**Panel, light theme, paused, nothing waits**: The light theme in the quiet states: the paused pill, a hold note, an offline connection, the tray's neutral empty state with a non-hot count, no agents, an empty board and the details sections closed.

`mockup/panel-empty.html`; screenshots `screens/panel-empty-desktop.png`, `screens/panel-empty-mobile.png`

**Panel, dark, blocked**: The blocked status with an over-budget stat, a plan wait card, the board columns, logs on the tick.log tab with a long unbroken line that wraps, and friction and health open.

`mockup/panel-blocked.html`; screenshots `screens/panel-blocked-desktop.png`, `screens/panel-blocked-mobile.png`

**Issue chat, reply streaming**: The issue chat pane, full screen on a phone and a right-hand column on wide screens. It shows bubbles from Daniel and the agent, long unbroken text, an open proposal, the live streaming reply with a dashed blue border, and the mic, input and Send form.

`mockup/chat.html`; screenshots `screens/chat-desktop.png`, `screens/chat-mobile.png`

**Draft with AI, one-ticket draft, dictating**: The Draft with AI pane: the product select, Write it yourself, Discard and Close, the conversation, a one-ticket draft card with folded text and Accept, and dictation on.

`mockup/draft.html`; screenshots `screens/draft-desktop.png`, `screens/draft-mobile.png`

### References (inspiration only, from Awwwards)

- [Viture Dashboard (Honorable Mention)](https://www.awwwards.com/sites/viture-dashboard): A dark product dashboard with one warm accent over neutral greys. I took the restraint: amber is the only warm colour and is kept for what waits for Daniel.
- [Dark Burn (Honorable Mention)](https://www.awwwards.com/sites/dark-burn): A near-black ground where one hot colour carries all the urgency. That idea became the waits tray and the hot count on the dark console.


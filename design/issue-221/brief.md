# Design brief for #221

Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.

## Direction: same panel, one honest split

This ticket keeps the approved look of #168 (violet night on a dotted ground, one amber signal). Its tokens are copied unchanged, so this design needs no new style approval. The only visual change is in the **How well it works** box: the routine sign-offs are taken out of the friction number and shown next to it, so Daniel can see both at a glance.

## metrics.html (dark, job-radar, a busy week)
- **KPI tiles stay the same.** The *Tickets that needed you* tile keeps its label, big number and better/worse trend, but its value is now the revised share (36% in the mockup). Its tooltip and definition say that required sign-offs are excluded.
- **No new tile and no new chart row.** *Required approvals* is a routine step, so it never gets a ▲/▼ badge, a dumbbell chart or any red or green. One muted line under the charts says why it is missing there.
- **Definitions table:** *Required approvals* sits directly under *Tickets that needed you*. It is indented, with a 2px `edge` left rule and a dashed top line, so the two read as one split of the same moves. A small neutral mono `routine` pill (with an `edge` dot) marks it as uncharted. The row shows the share, the request count, the sample n and the week before's values in the same shape as the other rows. Its definition names both sign-offs: the plan critic approving a plan and the UX designer finishing a design. *Waiting for you* notes that sign-off waits still count.

## metrics-empty-light.html (light, whole factory, no active tickets)
- Both shares show `–` with `0 questions` / `0 requests` and `n=0`, never `0%` (AC4). The charts section shows a plain empty line instead.

## Tokens and what to keep exactly
- The tokens are the same as design/issue-168 and the same as the `:root` block in `src/Factory.Cli/ui/app.css`. Nothing new is added to that block.
- In `app.js` renderMetrics:
  - Leave `required_approvals` out of `shares`, the same way `needs_you` is left out today (or add it to that skip set).
  - Give it no kpiTile.
  - In the table, render it right after `needs_you` with the `signoff` treatment: `border-left: 2px solid var(--edge)`, `padding-left: var(--space-md)`, a dashed top border and the `routine` tag.
- Amber is not used on this metric: amber means only "this waits for you now", and the metric only reports history. Violet is not used either: the metric isn't live or actionable.
- Its value string follows the existing pattern `NN% (N requests)`, and `–` when the sample is empty.

## References
- I took two ideas from analytics dashboards: a calm, tinted dark ground, and secondary measures kept neutral so that colour only ever means good or bad.

### Screens

**How well it works, job-radar, dark**: Busy week. The Tickets that needed you tile shows the revised share. Required approvals appears only in the definitions table, as a neutral 'routine' sub-row under needs_you, with share, request count, n and the week before, and no chart or badge.

`mockup/metrics.html`; screenshots `screens/metrics-desktop.png`, `screens/metrics-mobile.png`

**How well it works, whole factory, empty week, light**: Window with no active tickets. Both needs_you and required_approvals show '–' with 0 questions or requests and n=0, never 0%. The charts section is empty, in the light theme.

`mockup/metrics-empty-light.html`; screenshots `screens/metrics-empty-light-desktop.png`, `screens/metrics-empty-light-mobile.png`

### References (inspiration only, from Awwwards)

- [Viture Dashboard](https://www.awwwards.com/sites/viture-dashboard): Calm tinted-dark dashboard where secondary figures stay neutral. I used it as the reason to give the approvals metric no colour and no trend.
- [aqryl | Trading Analytics](https://www.awwwards.com/sites/aqryl-trading-analytics): Paired figures shown as one family. I used that idea to group the split of needs-human moves with an indented, ruled sub-row.


# Post-mortem: Job Radar

Job Radar ([repository](https://github.com/DanielDziubecki/job-radar)) is a product built
by this factory. Work ran from 2026-12-03 to 2026-12-24.

Numbers were read from GitHub, git and staging logs on 2026-12-27. Anything marked **estimate**
or **session record** could not be fully verified; see [Sources and limits](#8-sources-and-limits).
Dates are UTC.

## 1. Summary

The goal was a personal agent that reads new IT job offers every day and shows the 3–10 best ones
each morning, with reasons. In three weeks the factory merged 218 pull requests: ingestion,
extraction, ranking, a digest, market questions, an application helper and a Polish interface.
We found no record of a real offer ever being scored for the owner, which was the point of the
product. The owner stopped the project on 2026-12-24 and replaced it with one scheduled prompt that
looks for offers and prepares CVs.

## 2. Timeline

| Date | Event |
| --- | --- |
| 12-03 | Repository created, with a product plan of milestones M0 to M4. M0 is a one-week check of access to real job boards. |
| 12-07 | [M1 is planned](https://github.com/DanielDziubecki/job-radar/issues/6) on synthetic offers. M0 is left to "a separate session". |
| 12-17 | Ranking ([#40](https://github.com/DanielDziubecki/job-radar/pull/40)), digest ([#41](https://github.com/DanielDziubecki/job-radar/pull/41)) and daily pipeline ([#44](https://github.com/DanielDziubecki/job-radar/pull/44)) merged. First Railway deployment. |
| 12-19 | Last production deployment. |
| 12-20 | The M1 staging checklist is merged ([#148](https://github.com/DanielDziubecki/job-radar/pull/148)). It uses synthetic offers and a fictional CV. |
| 12-21 | First adapters for real job boards: No Fluff Jobs ([#199](https://github.com/DanielDziubecki/job-radar/pull/199)) and justjoin.it ([#198](https://github.com/DanielDziubecki/job-radar/pull/198)). |
| 12-22 | Market questions ([#206](https://github.com/DanielDziubecki/job-radar/pull/206)), application helper page ([#251](https://github.com/DanielDziubecki/job-radar/pull/251)) and language switch ([#252](https://github.com/DanielDziubecki/job-radar/pull/252)) merged. A generic board reader follows the same evening ([#282](https://github.com/DanielDziubecki/job-radar/pull/282)). |
| 12-23 | The two board-specific adapters are retired, two days after they were merged ([#377](https://github.com/DanielDziubecki/job-radar/pull/377)). |
| 12-24, 10:24 | Staging extracts nothing from real offers: every finished model answer is empty ([#418](https://github.com/DanielDziubecki/job-radar/issues/418)). |
| 12-24, 20:39 | The owner's first board run after setup reads 50 offers from justjoin.it and scores none. |
| 12-24, evening | The owner stops the project. |

### What was built, by milestone

| Milestone | State at the end |
| --- | --- |
| M0: access to real boards | Not done as planned. `docs/DATA_SOURCES.md`, its only output, was never committed. |
| M1: daily digest | Code merged. Not shown to work on real offers. |
| M2: better ranking, feedback, evals | Partly merged, including a two-model ranking cascade ([#144](https://github.com/DanielDziubecki/job-radar/pull/144)). |
| M3: market questions | Code merged. |
| M4: application helper | Code merged. |

### What ran in production

The API and the worker were deployed to production, last on 2026-12-19. Later merges went to staging
only. Production was closed to private data by design, so it could not hold the owner's profile or
CV. All use by the owner described here was on staging.

## 3. What went wrong, by impact

### 3.1 We started from the wrong end

The product plan had the right order: check the real boards first. The M1 plan then moved that check
outside the factory, partly because agents could not reach job boards from their sandbox, and went
on with made-up offers.

- [The M1 plan](https://github.com/DanielDziubecki/job-radar/issues/6) lists real adapters as
  blocked on M0 and says the milestone can be built "end to end without resolving M0".
- 81 pull requests were merged before the first adapter for a real board.
- On 12-22 the plan was edited to say that M0 no longer gates the choice of sources.

The biggest unknown was therefore tested last.

### 3.2 "Done" meant "tests pass", not "I used the result"

- The M1 acceptance check, [#72](https://github.com/DanielDziubecki/job-radar/issues/72), is
  detailed and strict, but asks for a fictional CV and a synthetic batch of offers.
- No milestone required the owner to open a digest of real offers and find it useful.
- On the final `main`, `tests/` has about 87,000 lines and `src/` about 81,000, including about
  27,000 lines of database migrations. That volume did not reveal that the product gave no result.

### 3.3 Extras came before the core worked

31 of the 218 merged pull requests (14%), with about 48,600 added lines, went to three extras:

| Extra | Pull requests |
| --- | --- |
| Polish version and language support | 13 |
| Market questions | 11 |
| Application helper | 11 |

Four pull requests count in two rows. The grouping is by title, so treat it as an **estimate**.

The main part of all three was on `main` by 12-22. Two days later, extraction of real offers on staging was
still returning nothing.

### 3.4 Failures were silent

The run on justjoin.it on 12-24 finished without an error. Its log says:

| Step | Result |
| --- | --- |
| Offers saved | 50 |
| Checked by the owner's filter | 10, all rejected |
| Skipped by the filter as `input_too_large` | 40 |
| Extracted | 39 of those 40 |
| Ranking, digest and delivery | skipped: `no profile` |
| Time and cost | 5 min 20 s, 0.05 USD |

The filter let unchecked offers through, and scoring never ran. The app did not tell the owner
either thing; both were found by reading logs. They were filed as
[#488](https://github.com/DanielDziubecki/job-radar/issues/488) and
[#485](https://github.com/DanielDziubecki/job-radar/issues/485), and were still open at the end.

### 3.5 Some job boards refuse bots

In a staging trial of the owner's boards on 12-24, three refused the server with HTTP 403:
theprotocol.it, remoterocketship.com and remoto.fyi. The product plan ruled out getting around bot
protection, so no code could fix this. One request per board on the first day would have shown most
of it, although a site can answer a home computer and a cloud server differently.

### 3.6 The orchestrator guarded merges instead of walking the path

In the last days a Claude session ran the project for the owner. It read diffs, checked CI and merged
pull requests: 133 of the 218 were merged from 12-22 to 12-24. It did not start by doing what the
owner would do: add a board, upload a CV, run it and look for scored offers. It also reported boards
as working after checking only that they could be added (**session record**).

The factory's reviewer had the same blind spot. It compared each change with its ticket, and no
ticket asked whether the whole product worked.

### 3.7 The missing profile was known and not treated as a failure

- [#66](https://github.com/DanielDziubecki/job-radar/issues/66), filed on 12-19, defines a run
  without a profile as one that "succeeds" and skips ranking.
- The orchestrator knew on the morning of 12-24 that nothing would be scored until the owner filled
  in a text field, and handled it as a task for the owner (**session record**).
- By the evening the owner had a CV and a filter in the app and reasonably expected scores.

A run that cannot give the user any result is a failed run, whatever its exit status.

## 4. The numbers

| Measure | Value |
| --- | --- |
| Duration | 21 days, 12-03 to 12-24 |
| Pull requests | 222 opened, 218 merged, 3 open, 1 closed unmerged |
| Merged pull requests written by the factory's account | 196 of 218 |
| Merged from 12-22 to 12-24 | 133 |
| Issues | 267, of which 9 open |
| Lines added / deleted in merged pull requests | 251,630 / 20,002 |
| Lines on the final `main` | about 232,000: tests 87,000, source 81,000, design mockups 57,000, the rest docs, scripts and configuration |
| Agent runs | about 1,950, about 220 hours of agent time (**estimate**) |
| Real offers shown to be scored for the owner | 0 found |

Total model and hosting cost was not measured.

## 5. What worked

- The factory turned clear tickets into tested code quickly.
- The generic board reader worked without code for each site. In the trials it produced working plans
  for boards that offer a feed, a JSON API or plain HTML, usually for less than 0.01 USD each.
- Extraction worked on 39 of 40 offers after the model and settings were fixed on 12-24.
- Cost limits held. The full run on 50 offers cost about 0.05 USD.

The factory did what it was asked. It was asked for the wrong things, in the wrong order.

## 6. What we would do differently

1. **Try it without an app first.** Use a prompt or do it by hand for a week. Build only what that
   cannot do.
2. **Test the risk that can kill the project on day one.** Here that was a request to each real board.
3. **Make the first slice narrow and real:** one board, one CV, ten scored offers on a screen.
4. **Let the user close a milestone** by using the result on real data. Passing tests are necessary,
   not sufficient.
5. **Plan the next milestone only after the previous one is used.** Extras wait on a "not yet" list.
6. **Treat "no result" as a failure** and say why on the screen, not only in a log.
7. **Walk the whole path before merging more.** Whoever runs the project starts there.

These are lessons, not factory rules yet. Changing how the factory plans or closes milestones needs
its own decision record.

## 7. Status

New work and the staging schedule were paused on 12-24 (**session record**). Code and data were
kept. Three pull requests and nine issues were left open.

## 8. Sources and limits

- **Pull requests, issues, dates and line counts:** `gh pr list`, `gh issue list` and `git` on
  `job-radar` at `44dd4ab`. Line counts include generated and design files.
- **Production:** GitHub deployment records and Railway's deployment list. Production logs were not
  available, so what its scheduled runs did is not verified.
- **Staging runs:** worker logs saved on 12-24. Earlier logs were not kept, so "no real offer was
  scored" means that no evidence of it was found, not that every run was checked.
- **Agent runs:** the factory's event log, counting events that mention the product.
- **Session record:** the orchestrator's own conversation. It is not public and not independently
  verified.
- **The replacement:** the owner reports that the scheduled prompt is running. Its results have not
  been measured, so this document does not claim that it works better.

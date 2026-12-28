# ADR-171 Parallel tickets stay off the same line of a doc — amends ADR-145

Status: accepted (2026-12-28)

Context: a PR that conflicts with `main` costs a developer run, CI and a review. All 93 `conflicts_with_main` events in the
event log (job-radar 87, household 6) were merged again with git, each PR's head against `main` at that moment:
- 77 had a conflict in a doc, and 54 had one only in docs, 51 of those in one feature map.
- Merging those 54 again without the map's header (its lists of tickets, tests and files, and a date) clears 26. With each
  sentence on its own line as well, 42 clear. Only splitting the sentences clears 7.
- The six household events all had code conflicts too. But of four pairs of its PRs (33 with 38, 33 with 39, 38 with 39, 38 with
  43) that clashed only in docs, 38 with 39 clears with a sentence per line. In the other three, some of the clashing
  edits only added to a line that was still true: a test's name, or a new part of a page.

Today's template has no such header, but its map asks for "the tests that prove a change", which became one line that every
ticket extends. The spec critic also asked for such additions, as an affected area the spec missed.

Decision:
- `_common.md`: a ticket changes a doc where the change makes a line false, where someone who runs or uses the product
  would miss something, by the knowledge base's rules, or when the doc is the ticket's subject. A true line that doesn't
  mention the new work is not a gap, for any stage. The spec critic's check of affected areas says the same.
- The developer leaves true lines alone, extends no list that every ticket would extend, puts each sentence it writes or
  changes on its own line, and doesn't rewrap the others.
- The template's index gives the same rules, and asks for where the tests are instead of their names. A map may have 80 lines
  instead of 45, because the same text takes more lines with one sentence on each.

Rejected:
- `merge=union` for docs: it keeps both versions of a changed line without a word, and GitHub doesn't use it for a PR.
- Sequencing tickets that share a doc, as ADR-157 does for a schema: nearly every ticket of an area would wait.
- One doc fragment per ticket, joined later: a second place to read, a job to join them, and the history ADR-145 keeps out.
- No doc edits in a ticket, and a later run that writes them: rejected in ADR-145, and the docs would be false until then.
- Letting the factory resolve doc conflicts, or a lighter review after one: that weakens a brake.

Consequences:
- Two tickets that make the same sentence false still conflict (household's "there is no undo", PRs 38 and 43), and so do
  conflicts in code. Git also reports a conflict for changes on neighbouring lines.
- 42 of 54 is an upper bound from a replay: it assumes docs already split into sentences. A product's existing long lines
  split only as tickets change them, or in one docs PR while no other PR is open.
- A map names fewer files and tests. A stage finds them with `grep`; the judge watches whether that costs more (ADR-146).
- Rebuilds, CI, review and their limits don't change. Compare the share of docs-only conflicts after a product's next 20
  conflicts; if it isn't well below 54 of 93, revert this.

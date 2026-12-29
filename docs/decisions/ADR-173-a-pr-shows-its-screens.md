# ADR-173 A PR that changes a screen shows it, before and after — extends ADR-172, ADR-063

Status: accepted (2026-12-28)

Context: a PR that changes a screen holds only text.
The issue has pictures of the approved mockup, but nobody sees the built app without starting it.
In household PR 31 the developer took pictures of the app to check its own work, and they were lost with the run.

Decision:
- A ticket with an approved design changes a screen, so its developer gets a camera: a script and the pinned Playwright image of ADR-063, in `~/app-shots`.
- The developer takes `before` ahead of its first code change, when the worktree is still `main`, and `after` from what it commits. Each screen is taken at desktop and mobile size.
- After a conflict or unfinished work the worktree already holds the change, so the earlier `before` pictures stay.
- The pictures lie beside the worktree and are never part of the product's commits.
- The executor takes them out as files: at most 6 screens, names of one pattern, plain files, PNG, at most 2 MB each. It commits them itself, outside the sandbox, to `factory/<N>.screens`, a branch without a parent or any other file.
- The block at the top of the PR (ADR-172) shows them side by side by commit. A screen whose picture didn't change is left out.
- Nothing about pictures stops a PR. A ticket with a design and no usable picture says so in the block.

Rejected:
- Pictures in the PR's own branch: they would be merged into the product and grow it with every ticket.
- The executor starting the app itself: it would need every product's start command and test data. The developer knows both.
- Building `main` a second time for `before`: it costs a build and a database, and the worktree is `main` when the run starts.
- Deciding anything from a picture.

Consequences:
- A developer run on a screen takes a few minutes longer. Compare the time of the next ten such runs, and drop `before` if it isn't worth it.
- The pictures are as public as the repository, so the prompt asks for made-up data only. The sandbox holds no real data.
- A page behind a sign-in needs a test account or a way around it. The camera only opens an address.
- `factory/<N>.screens` branches stay after the merge, or the pictures in old PRs would break. In a private repository GitHub doesn't show them, as with the designs.

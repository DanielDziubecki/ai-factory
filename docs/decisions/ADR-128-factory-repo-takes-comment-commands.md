# ADR-128 The factory repo takes commands from comments — amends ADR-066

Status: accepted

## Context

ADR-066 made the factory's own repo the product `factory-self` and left out the
`factory-commands` workflow: "adding the workflow is its own decision". Since then `/approve`,
`/answer`, `/pick` and `/reject` on an ai-factory issue do nothing until someone runs
`factory command` by hand on the VPS. On 2026-12-21 Daniel's `/approve` on #221 waited 40 minutes
that way, and the panel kept showing the issue as his.

## Decision

- `.github/workflows/factory-commands.yml` in this repo is the product template's file, byte for
  byte; a script test checks that they stay equal.
- It runs on a runner registered on this repo for `factory-self`
  (`bash scripts/setup-runner.sh factory-self`), on the VPS as `dev`, like job-radar's.
- The repo variables are `FACTORY_HUMANS` and `FACTORY_PRODUCT=factory-self` (the repo's name,
  `ai-factory`, isn't the product's).
- ADR-014 holds unchanged: the job runs only on `issue_comment` from `FACTORY_HUMANS`, checks
  nothing out, and passes the comment through env and stdin. The repo already requires approval
  for all external contributors, limits interactions to collaborators, and runs CI on
  GitHub-hosted runners only.

## Consequences

A command on a factory issue moves its label within a minute and wakes the tick, as in job-radar.
A second runner on the VPS takes a little memory while idle. A change to the template's file must
also change this copy, or the test fails.

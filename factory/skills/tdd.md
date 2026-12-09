---
skill: tdd
source: https://github.com/mattpocock/skills/blob/1fffdf0c54d934d4cde43044cdf7477ec5284dfd/skills/engineering/tdd/SKILL.md
commit: 1fffdf0c54d934d4cde43044cdf7477ec5284dfd
license: MIT, Copyright (c) 2026 Matt Pocock (https://github.com/mattpocock/skills/blob/1fffdf0c54d934d4cde43044cdf7477ec5284dfd/LICENSE)
adapted: 2026-12-09 for the developer (ADR-028), with tdd/mocking.md. Seams come from the spec, not from a conversation; no other skill is called.
---
Test-driven development is the red → green loop. This is what makes the loop produce tests worth
keeping: what a good test is, where tests go, the anti-patterns and the rules of the loop. Apply
it on every cycle, not after the work is done.

#### What a good test is
A test checks behavior through a public interface, never implementation details. The code behind
it can change completely; the test shouldn't. A good test reads like a line of the spec ("a
listing with a past deadline is shown as expired") and survives a refactor because it doesn't
care about internal structure.

#### Seams: where tests go
A seam is the public boundary you test at: the interface where behavior can be observed without
reaching inside. Tests live at seams, never against internals. The approved spec's `test_plan`
names the seams and which acceptance criterion each one covers: those are the agreed seams. Don't
add tests at seams the spec doesn't name. When a criterion can't be observed at any seam the
spec names, or the named seam doesn't exist and can't be made without a design decision the spec
doesn't take, escalate with that finding instead of inventing a seam.

#### Anti-patterns
- **Implementation-coupled:** the test mocks internal collaborators, calls private methods, or
  checks through a side channel (querying the database instead of using the interface). The tell:
  it breaks on a refactor that changed no behavior.
- **Tautological:** the expected value is computed the way the code computes it (a sum of the
  inputs compared with the function that sums them), so the test passes by construction. Expected
  values come from an independent source: a known literal, a worked example, the spec.
- **Horizontal slicing:** all tests first, then all the code. Bulk tests check imagined behavior
  and the shape of things, and lock in a test structure before you understand the code. Work in
  vertical slices: one criterion's test, watch it fail, the smallest code that passes it, then the
  next criterion. Each test is a tracer bullet that uses what the last cycle taught you.

#### When to mock
Mock only at system boundaries: external APIs, time and randomness, sometimes the file system or
the database (prefer a real test database where the repository already has one). Never mock your
own modules, internal collaborators or anything else the repository controls. At a boundary,
make the dependency easy to replace: pass it in rather than constructing it inside, and prefer one
specific function per external operation over one generic fetcher whose mock needs conditional
logic.

#### Rules of the loop
- **Red before green.** Write the failing test first, see it fail for the right reason, then
  write only enough code to pass it. Don't anticipate later tests or add speculative features.
- **One slice at a time.** One seam, one test, one minimal implementation per cycle.
- **No refactoring inside the loop.** Clean-up beyond what a slice needs belongs to review: note
  it in `proposals` instead.

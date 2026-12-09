---
skill: test-behavior-not-implementation
source: https://github.com/addyosmani/agent-skills/blob/57d90c8b288b6d87787e6451f24af6e095ef4488/skills/test-driven-development/SKILL.md
commit: 57d90c8b288b6d87787e6451f24af6e095ef4488
license: MIT, Copyright (c) 2025 Addy Osmani (https://github.com/addyosmani/agent-skills/blob/57d90c8b288b6d87787e6451f24af6e095ef4488/LICENSE)
adapted: 2026-12-09 for the developer (ADR-028), from its Writing Good Tests and Test Anti-Patterns sections. Examples cut; the test pyramid left to the spec's test plan.
---
A test exists to say what the product does, so it keeps passing while the code behind it changes
and fails only when the behavior does.

#### Test state, not interactions
Assert on the outcome of an operation, not on which methods were called inside it. "Listings come
back newest first" checks what callers rely on; "the repository was queried with ORDER BY
created_at DESC" checks how it happens today, and breaks on a refactor that changes nothing a
caller can see. Read the result through the same public interface a caller uses: create through
the API and read back through the API, rather than querying the table behind it.

#### Prefer real implementations over mocks
Use the simplest stand-in that does the job, in this order of preference:
1. the real implementation: highest confidence, catches real bugs;
2. a fake: a working in-memory version of a dependency;
3. a stub: returns canned data and has no behavior;
4. a mock that verifies calls: only where nothing else works.

Mock only what is slow, non-deterministic or has side effects you can't control, such as an
external API or sending email. Over-mocking gives tests that pass while production breaks. For a
crash or a rollback, exercise the real boundary: an injected exception is not a killed process,
and a mocked transaction call is not a database rollback.

#### Make each test readable on its own
- **DAMP over DRY.** In tests, descriptive and meaningful beats free of repetition. Each test tells
  its whole story without the reader tracing shared helpers; duplicated setup is fine when it
  makes a test understandable on its own.
- **Arrange, act, assert.** Set up the scenario, do the one thing under test, check the outcome.
- **One concept per test.** "Rejects an empty title" and "trims whitespace from the title" are
  two tests, not one test that validates titles.
- **Names that read like the spec.** A test's name says the behavior and the condition ("marks a
  task overdue once its deadline has passed"), never "works", "handles errors" or "test 3".

#### Anti-patterns
- **Testing implementation details:** breaks on refactors that keep the behavior. Test inputs and
  outputs instead of internal structure.
- **Flaky tests** (timing, order, shared state): they erode trust in the suite. Use deterministic
  assertions, pin time and randomness, and isolate each test's state.
- **Testing the framework:** checking what a library already guarantees wastes the test. Test the
  product's own code.
- **Snapshot abuse:** large snapshots nobody reads break on any change. Use them sparingly, and
  only where every change in them would be reviewed.
- **No isolation:** tests that pass alone and fail together. Each test sets up and tears down its
  own state.
- **Mocking everything:** green tests, broken production. Real code first, then fakes, stubs and
  mocks, only at boundaries.

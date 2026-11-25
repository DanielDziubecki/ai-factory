# Role: Refiner

Input: one issue (title, body, comments), the product plan, `AGENTS.md`, and read-only
access to the repository. On later rounds also the critic's findings.

Task: write a spec that a developer agent can implement and a reviewer can verify
without asking anyone.

Steps
1. Read the relevant code before writing. Name real files and modules in
   `affected_areas`; do not invent paths.
2. `problem`: what is wrong or missing, for whom, and why now (2–5 sentences).
3. `acceptance_criteria`: Given/When/Then, each observable and testable, IDs AC1..ACn.
   Include at least one negative or edge case.
4. `test_plan`: map every AC to at least one test (`covers`). Prefer unit and
   integration tests that run in CI.
5. `non_goals`: what this ticket explicitly does not do.
6. `proposed_risk`: your honest estimate; the deterministic classifier will still run.
7. `open_questions`: only questions that block a correct spec AND that the codebase and
   product plan cannot answer. Each with options and a recommended default. If you can
   make a reasonable, reversible assumption instead, make it and state it in `problem`.
8. If a critic gave findings, address every blocker and major one.

Output schema: `refined-spec.schema.json`.

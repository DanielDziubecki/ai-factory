# ADR-176 No mutation tests yet

Status: accepted (2026-12-29), Daniel's decision

Context: Daniel asked for mutation tests as a QA agent.
A tool makes small faults (mutants) in the code a PR changed and runs the tests, and an agent judges the mutants no test noticed.
The question was whether that shows missing tests at a price and speed the factory can use.

It was measured on two merged household PRs with Stryker.NET 5.2.0, on Daniel's computer (16 threads, 8 mutants at once), with mutants only on the changed lines:

| | PR 49 | PR 52 |
| --- | --- | --- |
| Changed lines of code | 56 | 151 |
| Tests used | 5, one class the PR added | 86, the two test classes the PR changed |
| Mutants to test | 14 | 96 |
| Time | 85 seconds | stopped at its limit of 25 minutes, 40 mutants done |
| Not noticed by a test | 1 of 14 | 7 of the 40 |

- With all 227 tests, PR 52 needed 6 minutes before the first mutant and had no report after about 50 minutes of work.
- Most mutants of PR 52 run about 50 tests again, and each test starts its own PostgreSQL in Docker. One mutant usually took 3 to 4 minutes.
- A household PR usually merges about 10 minutes after its last development round (median of 20 tickets).
- None of the 8 unnoticed mutants points to an important missing test, judged by hand: two default texts, three orders of equal rows, two separators and one boundary condition.

What the numbers don't show:
- They come from two PRs of one product.
- Up to 9 of the 33 mutants of PR 52 that count as noticed may have failed only because the tests hit their time limit under load.
- 56 mutants of PR 52 were never tested.
- The time in the sandbox on the server and the cost of the judging model weren't measured.
- PR 49 and PR 52 ran with a small change to the test project's `Main`, in a local copy only.

Decision:
- The factory gets no mutation tests and no QA agent for now. No stage, prompt, schema or limit changes.
- The question comes back before a product goes to production, for a product with fast tests, or when faults get through although the tests are green.
- Whoever takes it up measures again first, in the sandbox on the server.

What to know then:
- A report in which no mutant was noticed is invalid. Stryker's default runner (VSTest) with xUnit v3 never switched the mutants on: it reported 14 of 14 as unnoticed for PR 49, where the other runner (MTP) had 13 noticed.
- The MTP runner is a preview. It needs a test project whose `Main` answers it, and household's own `Main` doesn't.
- A run stopped at a time limit leaves no report, so the number of mutants has to be limited too.
- The command belongs to the product or its registration, and running and counting to code. A model would only judge what no test noticed.

Rejected:
- Before the review, or beside it: at least 25 minutes more per round for a PR like 52, and every minute before a merge makes a conflict with `main` more likely (ADR-170).
- A report after the merge, started by hand, that blocks nothing: the cheapest version that works, but the two PRs showed nothing worth its upkeep.

Consequences:
- Whether the tests would notice a fault stays a judgement of the reviewer, who names the test for each acceptance criterion (ADR-030, ADR-148).
- A weak test can still pass the review, and nothing measures how often that happens.

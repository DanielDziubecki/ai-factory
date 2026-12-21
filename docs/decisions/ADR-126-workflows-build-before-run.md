# ADR-126 The product workflows build with retries, then run without building

Status: accepted (2026-12-20)

Context: on 2026-12-20 at 22:22 a `/approve` posted on job-radar #58 was lost. `factory-commands` ran
`dotnet run`, which builds `~/src/ai-factory` before it runs. The tick was building the same tree at
that moment, and the build failed with `IOException: The process cannot access the file
.../refint/Factory.Core.dll`. The run failed, the issue stayed in `needs-human`, and nothing said so on
the issue. A comment Daniel posts is lost the same way. `factory-tick` has the same race.

Decision: `factory-commands.yml` and `factory-tick.yml` in `templates/product-repo` run
`dotnet build src/Factory.Cli -v q` up to three times, 15 seconds apart, and then
`dotnet run --no-build`. A build that fails three times fails the run as before.
`tests/scripts/test_workflows.sh` checks both files.

Consequences: a build race costs a retry, not a lost command. A product repo picks this up when its
copy of the workflows is updated from the template; job-radar gets that in its own PR.

# ADR-172 A PR starts with what changed: facts from code and two diagrams — extends ADR-026, ADR-141

Status: accepted (2026-12-28)

Context: a product PR's description opens with the developer's technical summary.
What it does to the database or the dependencies is somewhere in that text, or only in the diff, and nothing shows how the parts work together.
The decision card (ADR-141) says what the reviewer noticed, further down in a comment.
After a second round the description still showed the first one: the factory never wrote it again.

Decision:
- The description of a developer's PR starts with a block between two markers, above everything else, also above "Closes #N".
- It opens with 2-3 sentences on what the change is and what it is for (`about`), then a list of every behavior of the app that is new, changed or removed (`behavior`). The developer writes both, for someone who doesn't read the code, and the schema requires them.
- The rest of the block is "Under the hood":
- Read by code from the commits the executor checked: the database (tables and columns new, changed or removed), new packages, and the changed lines by kind.
- The database part reads new migration files in SQL and Entity Framework Core. A step or a file it can't read is counted and named as not read, never left out silently.
- A diagram of the touched tables, drawn from the same facts.
- A diagram of how it works now, with new, changed and removed steps marked. The developer gives it as data (`diagram` in `development.schema.json`), and only when the change adds, moves or removes a step. Code draws it.
- Text from a model or a file never reaches GitHub as Mermaid or Markdown: labels are escaped and ids are the factory's own.
- A later round replaces only the block, because a human may have edited the rest.
- The block decides nothing. If the facts can't be read the PR opens anyway and says so.
- The merge gate leaves the block out of what it sends to Jev, so its answers and thresholds mean what they meant before. The reviewer sees the block.

Rejected:
- Mermaid written by the model: one wrong character shows an error instead of a diagram, and it can carry links.
- A page of HTML per PR (ADR-141).
- A diagram of files or classes: it repeats the diff, and it is large where a picture would help most.
- Failing a run over a bad diagram: a missing picture is not worth a round.

Consequences:
- A developer run writes a few hundred more tokens. The effect of the prompt change isn't measured: there is no answer key for the developer.
- The diagram of how it works can be wrong, like the summary, and says that the developer drew it.
- Another migration tool or package manager needs its own reader. Until then its files are named, not explained.

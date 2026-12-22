# ADR-142 A role may set its thinking level, once its answer key passes on it

Status: accepted (2026-12-22)

Context: `models.yml` picks a role's provider and model, but not how much the model thinks. Every role runs on Pi's
default (`medium` in the Claude runs checked from 15 to 22 December). Thinking is output, the dearest token. A lower
level for a light role would save a little (an estimated 2% on the refiner), and a higher one might help a judge, but
nobody could try either without changing the whole factory.

Decision:
- A role in `models.yml` may have `thinking:` with one of Pi's levels, passed as `--thinking`. It stays with the role on
  a fallback too. An unknown level stops the config from loading.
- `factory stage-eval --thinking LEVEL` runs a role's answer key on a level without touching `models.yml`.
- No role gets a level now. A PR that sets one shows the role's key passing on it. A role without a key gets one first.

Consequences:
- Nothing changes in any run until a role has `thinking:`.
- The levels are Pi's names (1.10.0); a provider maps them to its own.

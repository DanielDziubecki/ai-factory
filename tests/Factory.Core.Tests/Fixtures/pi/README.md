# Pi JSON samples

Real output of `pi -p --mode json --no-tools --model <model> "Reply with OK"` from the Pi trial
on the VPS (Pi 1.6.0), with session, message, request and response ids replaced by placeholders
of the same form and, in `claude.jsonl`, the account's rate-limit state removed. Used by the
stage executor's tests that read Pi's event stream.

| File | Provider and model |
|---|---|
| `claude.jsonl` | `claude-code/claude-haiku-5-5`, through `pi-claude-code` |
| `openai.jsonl` | `openai-codex/gpt-6.2-sol`, ChatGPT subscription |

`claude-error.jsonl` is constructed, not recorded: a failed `claude-code` answer in the shape
Pi 1.8.0 and `pi-claude-code` (`mapStopReason` in `src/stream.ts`) write it, with
`stopReason: "error"`, an `errorMessage`, no content and zero usage, and Pi still exiting 0. Its
error message carries a fake bearer token to check that the executor masks it.

# Pi JSON samples

Real output of `pi -p --mode json --no-tools --model <model> "Reply with OK"` from the Pi trial
on the VPS (Pi 1.6.0), with session, message, request and response ids replaced by placeholders
of the same form and, in `claude.jsonl`, the account's rate-limit state removed. Used by the
stage executor's tests that read Pi's event stream.

| File | Provider and model |
|---|---|
| `claude.jsonl` | `claude-code/claude-haiku-5-5`, through `pi-claude-code` |
| `openai.jsonl` | `openai-codex/gpt-6.2-sol`, ChatGPT subscription |

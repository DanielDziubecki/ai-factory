# Start tutaj

Pakiet startowy fabryki oprogramowania. Dokumentacja i prompty są po angielsku, bo
czytają je też agenci (i to repozytorium może być częścią portfolio).

## Co już jest gotowe

- Architektura, plan budowy w 6 fazach, decyzje (ADR), model zagrożeń, obserwowalność (`docs/`).
- Konfiguracja: etykiety, dozwolone przejścia stanów, reguły ryzyka, budżety, role modeli (`factory/config/`).
- Prompty dla wszystkich ról i schematy JSON ich odpowiedzi (`factory/prompts/`, `factory/schemas/`).
- **Działający kod .NET 10:** deterministyczny klasyfikator ryzyka i wykrywanie nowych paczek
  NuGet, z CLI `factory risk` i 47 testami (`src/`, `tests/`).
- Szablon repozytorium produktu .NET z bramkami: warnings as errors, analizatory, format,
  zablokowane wersje paczek, audyt podatności, gitleaks, klasyfikacja ryzyka PR-ów
  (`templates/product-repo/`). Sprawdzony na przykładowej aplikacji: `make check` przechodzi,
  a ostrzeżenie o nullu blokuje build.
- Skrypty: `scripts/check-vps.sh` (tylko sprawdza VPS, niczego nie zmienia),
  `scripts/create-labels.sh` (tworzy etykiety w repo).
- Infrastruktura (ADR-009–011, instrukcja w `docs/SETUP.md`): `scripts/vps-setup.sh`
  (zabezpieczony VPS, SSH tylko przez Tailscale), `scripts/sandbox.sh` (sandbox Incus na każdy
  produkt z listą dozwolonych hostów), `scripts/logins.sh` i `scripts/pi-setup.sh` (logowania
  i Pi na subskrypcjach). Ustawienia produktów: `products/`.

Szkielet do dokończenia w fazie 2: `factory-stage.yml` (woła `factory stage` w starym kształcie).
`factory-commands.yml` jest gotowy i woła `factory command`.

## Krok po kroku

1. **Rozpakuj i załóż prywatne repo**
   ```bash
   unzip software-factory.zip && cd software-factory
   git init && git add . && git commit -m "Software factory: design and risk classifier"
   gh repo create software-factory --private --source . --push
   ```
2. **Sprawdź lokalnie**: `dotnet test` (wymaga .NET 10 SDK).
3. **Sprawdź VPS**:
   ```bash
   scp scripts/check-vps.sh ai-factory-dev:~ && ssh ai-factory-dev 'bash ~/check-vps.sh'
   ```
4. **Uruchom Claude Code w folderze repo** i wklej prompt poniżej. Sesja zacznie od fazy 0
   i 1, zada Ci kilka pytań z gotowymi odpowiedziami domyślnymi i będzie prosić o zgodę
   przed każdą zmianą na VPS czy na GitHubie.

## Rzeczy, które zrobisz sam (agent tylko przygotuje)

- Logowania subskrypcji w sandboksie (Claude Code, ChatGPT w Pi, GitHub): etapy działają
  przez Pi na subskrypcjach, bez kluczy API (ADR-010).
- Rejestracja self-hosted runnera (token z ustawień repo na GitHubie).
- Utworzenie GitHub App dla fabryki (faza 2).
- Upublicznienie repo i ruleset na `main` z wymaganymi checkami (ADR-014; na darmowym GitHubie
  prywatne repo nie mają ochrony gałęzi).

---

## Prompt na start nowej sesji

```
You are helping me build a software factory: an automated pipeline where AI coding agents
plan, refine, critique, implement, review, deploy and observe software, and I make only the
critical decisions. This repository is the factory. Everything I've designed so far is in it.

## Read first, in this order
1. README.md
2. docs/ARCHITECTURE.md
3. docs/DECISIONS.md (accepted ADRs are binding; open decisions O-1..O-10 need answers)
4. docs/BUILD_PLAN.md (phases with acceptance criteria)
5. docs/SECURITY.md
6. AGENTS.md
Then skim factory/config/, factory/prompts/, factory/schemas/, src/, templates/product-repo/.

## About me
- Senior .NET developer (11+ years): distributed systems, RabbitMQ, OpenTelemetry, AWS,
  Docker/Kubernetes, OAuth 2.1/OIDC, testing. Factory and products are C#/.NET 10 (ADR-008).
- I work 6–8 h/week on this. Prefer small steps that end with something running.

## Environment
- My VPS is reachable from this machine with `ssh ai-factory-dev`. It already has herdr,
  Pi, Locus, Tailscale, Codex and Claude Code installed.
- The factory runs on the VPS through a self-hosted GitHub Actions runner (ADR-002).

## Goal of this session
Complete Phase 0 and start Phase 1 of docs/BUILD_PLAN.md.

## How to work
1. Before doing anything, ask me your clarifying questions in ONE batch: max 5, numbered,
   each with a recommended default so I can answer "ok". Cover at least the Phase 0 open
   decisions (O-1 auth/billing, O-3 Docker mode, O-4 monthly budget).
2. Then run scripts/check-vps.sh on the VPS (copy it with scp) and report the result as a
   short table: what passes, what to fix, and your proposed fix for each.
3. Ask before every action with side effects outside this repository: installing or
   configuring anything on the VPS, creating users, creating or changing GitHub repos,
   labels, runners, secrets or branch protection. Say what, where, and how to undo it.
   Read-only commands on the VPS (checks, --version, --help) don't need approval.
4. Never print, log or commit secrets. Never ask me to paste a secret into the chat;
   tell me where to put it (e.g. an env file readable only by the factory user).
5. Verify agent CLI flags against the installed versions (`claude --help`,
   `codex exec --help`) before relying on them, and record the exact flags in
   docs/DECISIONS.md (O-2). Do not trust flags from memory or from my docs blindly.
6. Every code change: tests first, `dotnet build -warnaserror`, `dotnet test`,
   `dotnet format --verify-no-changes`. Never weaken a brake (see AGENTS.md).
7. When a decision deviates from an accepted ADR, propose a new ADR instead of silently
   changing course. Record answers to open decisions in docs/DECISIONS.md.
8. Be honest: if something in my design is wrong or too big for my time budget, say so
   and propose what to cut.
9. At the end of the session, update the checkboxes in docs/BUILD_PLAN.md and write a
   short "Next session" note at the top of it.

Start by reading the files and asking your questions.
```

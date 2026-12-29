# Setup: the VPS and a product's sandbox

Two layers, each a script you can run again safely:

- [`scripts/vps-setup.sh`](../scripts/vps-setup.sh) sets up the VPS once: your admin user `dev`,
  Docker, the tools, then closes root, password and public SSH logins (ADR-009).
- [`scripts/sandbox.sh`](../scripts/sandbox.sh) gives each product its own Incus sandbox where
  agents work as `agent`, without `sudo`, behind the network allowlist (ADR-011).

Agents never work as `dev` on the VPS: a wrong command then damages a sandbox, which a snapshot
restores, not your logins or the server.

Every section and command was run on a real Ubuntu 24.04 VPS (netcup, 16 GB) in November 2026,
when it lived in the oncall-assistant repo. Since the move here, `sandbox.sh`'s product
handling, `lockdown` across sandboxes and the root-owned `/opt/factory` files were tested in an
Incus test machine; the .NET install in `tools` was not yet run on the VPS.

## 1. You: on your computer (Windows)

1. Git for Windows (<https://git-scm.com/download/win>) and Claude Code
   (`irm https://claude.ai/install.ps1 | iex` in PowerShell, then `claude` once to log in).
2. An SSH key: `ssh-keygen -t ed25519` in PowerShell (a passphrase is recommended).
3. This repo, cloned: `git clone https://github.com/DanielDziubecki/ai-factory.git` (it is public,
   ADR-014).

## 2. You: give a new VPS your key

The provider mails the root password. Use it once to add your key, replacing `<vps-ip>`:

```powershell
type $env:USERPROFILE\.ssh\id_ed25519.pub | ssh root@<vps-ip> "mkdir -p ~/.ssh && chmod 700 ~/.ssh && cat >> ~/.ssh/authorized_keys && chmod 600 ~/.ssh/authorized_keys"
```

Add both hosts to `%USERPROFILE%\.ssh\config`. `vps` is root, for the setup only; `vps-dev` is
your everyday login. Use the server's Tailscale name as `HostName` once Tailscale is on it.

```
Host vps
    HostName <vps-ip>
    User root
    IdentityFile ~/.ssh/id_ed25519
    IdentitiesOnly yes

Host vps-dev
    HostName <vps-ip>
    User dev
    IdentityFile ~/.ssh/id_ed25519
    IdentitiesOnly yes
```

Run `ssh vps` once yourself to accept the server's fingerprint.

## 3. Claude Code: the VPS sections

In the repo folder, start `claude` and give it this prompt:

```
Set up my VPS with scripts/vps-setup.sh. Read it and docs/SETUP.md first.
Run one section at a time as root with: ssh vps 'bash -s -- <section>' < scripts/vps-setup.sh
in this order: base, user, docker, tools, check.
Before each section, tell me in two sentences what it changes and why. After it, tell me
what happened. If a section fails, explain the cause and propose a fix to the script; don't
work around it on the server by hand.
Never run the ssh-access, harden or tailnet-only sections yourself, never handle my passwords
or logins, and stop after check to give me the list of what is left for me.
```

What the sections do: `base` adds packages, a firewall that lets only SSH in, and automatic
security updates. `user` creates `dev` with your key and `sudo`. `docker` installs Docker (the
docker group equals root). `tools` installs, for `dev` and without `sudo`, the .NET 10 SDK
(ADR-008), Node, Pi and Claude Code (ADR-010) and Herdr's server part `hc`. `check` lists what
is installed and what is left for you.

## 4. You: password, the factory repo, logins

1. `ssh vps`, then `passwd dev` (sudo needs it).
2. Clone this repo for `dev` (public, so no login needed):

   ```powershell
   & "C:\Program Files\Git\bin\bash.exe" -c "ssh vps 'bash -s -- repos' < scripts/vps-setup.sh"
   ```

3. The logins, as `dev` in `~/src/ai-factory`: `bash scripts/logins.sh`. It runs Claude Code and
   ChatGPT in Pi, and skips GitHub, which `dev` doesn't need. A login that already works is
   skipped.
4. As `dev`: `sudo true` to prove sudo works.
5. Pi's pinned packages and a check that both subscriptions answer, as `dev` in `~/src/ai-factory`:

   ```bash
   bash scripts/pi-setup.sh install && bash scripts/pi-setup.sh check && bash scripts/pi-setup.sh answers
   ```

If SSH refuses `dev`, the server may have an `AllowUsers` list. Run the `ssh-access` section
yourself (`ssh vps 'bash -s -- ssh-access' < scripts/vps-setup.sh` through Git Bash, as above):
it lets `dev` in from your Tailscale network.

## 5. You: close root and password login (`harden`)

Before you run it:

1. Step 4 worked, including a real `ssh vps-dev` login: `harden` checks the SSH log for it.
2. If you reach the server over Tailscale, turn off its key expiry (Machines → the server →
   Disable key expiry), or you are locked out the day it expires.
3. Test your provider's web console: log in as `dev`, run `sudo true`, then `exit`. It is your
   only rescue.
4. Keep an `ssh vps` session open until you have tested the result.

```powershell
& "C:\Program Files\Git\bin\bash.exe" -c "ssh vps 'CONFIRM_DEV_LOGIN=yes bash -s -- harden' < scripts/vps-setup.sh"
```

In a new terminal, `ssh vps-dev` must work and `ssh vps` must be refused. If `vps-dev` fails,
undo it in the session you kept open (or on the console, with `sudo`):
`rm /etc/ssh/sshd_config.d/00-hardening.conf && systemctl restart ssh`.

From now on run sections on the server: `cd ~/src/ai-factory && git pull && sudo bash scripts/vps-setup.sh <section>`.

## 6. You: SSH only through Tailscale (`tailnet-only`)

After `harden`, SSH still answers on the public address. Point `vps-dev`'s `HostName` at the
server's Tailscale name or `100.x` address, log in once with `ssh vps-dev`, check key expiry is
off and the console works, then:

```bash
cd ~/src/ai-factory && git pull && sudo CONFIRM_CONSOLE=yes bash scripts/vps-setup.sh tailnet-only
```

It refuses unless the SSH log shows your key login as `dev` from a Tailscale address. Then
`ssh vps-dev` must still work, and `ssh dev@<public-ip>` from outside your tailnet must time out.
Undo, on the console: `sudo ufw allow OpenSSH`.

## 7. A product: its settings and its GitHub repos

Each product is registered in a folder [`products/<product>/`](../products/README.md):
`sandbox.env` (its repos and limits) and, if it needs more hosts than the base list,
`allowlist.txt`. Add them in a PR. The product's name is its sandbox's name. Its plan is not
here: it goes into the product repo as `docs/PRODUCT_PLAN.md`.

Then create its repos **on your computer**, with your own `gh` login (it needs the owner's admin
rights; agents never have them). From the ai-factory folder, first the plan, then for real:

```bash
bash scripts/bootstrap-product.sh <product> --plan <path/to/PRODUCT_PLAN.md> --agent <agent-github-login>
```

```bash
bash scripts/bootstrap-product.sh <product> --plan <path/to/PRODUCT_PLAN.md> --agent <agent-github-login> --apply
```

It creates the public repo from `templates/product-repo` with your plan as `docs/PRODUCT_PLAN.md`, turns on its protections
(ruleset, secret scanning, interaction limits, approval for outside workflows), the labels, a
private `<product>-evals` repo for answer keys, and invites the agent account to the public repo
only. Each step is skipped when already done; a repo that has commits is never overwritten.

**Registering it with the factory (ADR-060).** On the VPS as `dev`, in a worktree or branch of
`~/src/ai-factory` (never on `main`), let the factory check the repo with its own GitHub account, set
the labels and write the registration; first the plan, then for real:

```bash
dotnet run --project src/Factory.Cli -- product add <product> --repo <owner>/<repo> --memory 8GiB --disk 30GiB
```

```bash
dotnet run --project src/Factory.Cli -- product add <product> --repo <owner>/<repo> --memory 8GiB --disk 30GiB --apply
```

It refuses a repo the factory's account can't push to (invite it: `--agent` above; a fine-grained
token also needs the repo added), one with issues off or archived, a name already taken, and a repo
another product already has. `--memory` and `--disk` are optional (10GiB and 20GiB by default). Then
commit `products/<product>/` and open a PR: it is `risk:high`, you merge it. It prints the one root
step, which only you run (the factory never runs sudo):

```bash
sudo bash scripts/sandbox.sh create <product>
```

then the rest of §8 for it, and `factory board --product <product> --create --apply` for its board.
Once the registration is on `main` and pulled, the cron tick (`tick --all`) and the panel pick the
product up by themselves.

## 8. You: the product's sandbox

Logged in with `ssh vps-dev`, in `~/src/ai-factory`, after `git pull`. Once per VPS:

```bash
sudo bash scripts/sandbox.sh install
```

It installs Incus 6.0 LTS from Zabbly, the Incus maintainers' own packages (ADR-029: Ubuntu's 6.0.0
can't run Docker containers inside a sandbox; the key is pinned by fingerprint), the firewall
rules its network needs, and adds you to `incus-admin` (equal to root on the VPS; log out and in
again). It also creates the `sandboxes` storage pool: btrfs in
one 80 GiB file, so sandboxes can never fill the VPS's own disk (ADR-016). For another size, run
it as `sudo SANDBOX_POOL_SIZE=60GiB bash scripts/sandbox.sh install`; it refuses unless 15 GiB
stay free for the VPS.

**Upgrading Incus on a VPS set up earlier** (Ubuntu's 6.0.0): run `install` again. It switches to
Zabbly's 6.0 LTS packages and names the running sandboxes; restart each one (`incus restart
<product>`), then `sandbox.sh status <product>` should say `docker: runs containers as agent`.
If `incus restart` hangs and `incus list` shows the sandbox `STOPPED`, it is waiting for the
container process the old Incus started, which is gone: stop it with Ctrl+C and run
`incus start <product>` (on 2026-12-09 for `job-radar`).

Then, per product:

```bash
sudo bash scripts/sandbox.sh create <product>
```

```bash
sudo bash scripts/sandbox.sh provision <product>
```

`create` makes the container on that pool with the product's memory and disk limits. `provision` builds the inside
(user `agent`, Docker, the same tools as the VPS), copies the factory's setup scripts to
`/opt/factory` (owned by root: the agent can run them, not change them), puts in the Docker images the
stages need (the designer's Playwright, from the VPS's own Docker, and gitleaks), and saves the snapshot
`clean`. Then the agent's own logins, inside:

```bash
sudo bash scripts/sandbox.sh shell <product>
```

```bash
bash /opt/factory/scripts/logins.sh && bash /opt/factory/scripts/pi-setup.sh install && bash /opt/factory/scripts/pi-setup.sh check
```

Optional, once you have a Qwen Token Plan (ADR-100): `bash /opt/factory/scripts/logins.sh qwen` in the same
shell. Pi asks for the plan's own key (`sk-sp-...`, from the plan's page on QwenCloud) in a hidden prompt. The
judges (GPT) then fall back to Qwen before Claude when ChatGPT hits its limit, and a review approved on Qwen
merges without waiting for GPT. Without the key the fallback is skipped. The sandbox needs Pi 1.10.0, which
`sandbox.sh provision` installs.

There is no GitHub login inside a sandbox: only the executor acts on GitHub (ADR-022, step 12).
Leave with `exit`, then:

```bash
sudo bash scripts/sandbox.sh repos <product>
```

```bash
sudo bash scripts/sandbox.sh snapshot <product> logged-in
```

Start agents in a Herdr pane with `incus exec <product> -- su -l agent`. Useful:
`sudo bash scripts/sandbox.sh status <product>`, and
`sudo CONFIRM_RESTORE=yes bash scripts/sandbox.sh restore <product> clean` to put it all back.

## 9. You: the allowlist (`lockdown`)

```bash
sudo bash scripts/sandbox.sh lockdown
```

From then on every sandbox may connect only to the hosts in
[`factory/sandbox/allowlist.txt`](../factory/sandbox/allowlist.txt) plus every product's
`allowlist.txt`: GitHub, the two subscriptions, NuGet, npm, Docker Hub, Ubuntu's mirrors. A
proxy on the VPS checks each host name, and an Incus ACL rejects anything that doesn't go through
the proxy. Any line that isn't a plain host name stops `lockdown` before it changes anything.
It ends with a self-test in each sandbox; if a line says FAIL, send it.

After a restart of the VPS the proxy waits for the sandbox network and starts by itself (ADR-177). While
it is down every sandbox has no network at all, never an open one. `systemctl status tinyproxy` shows it.

Run `lockdown` again after any allowlist change. A new product's sandbox needs no `unlock`: once
the network is locked, `provision` goes through the proxy and allows the installers' hosts
(`factory/sandbox/provision-allowlist.txt`) only while it runs, then runs the self-test (ADR-068).
After real work, see what was refused:

```bash
sudo bash scripts/sandbox.sh denied
```

Each host there is either something real work needs (add it in a PR, with the reason, then
`lockdown`) or something an agent shouldn't have tried. `status` says whether the network is locked
down. If an installer moves to a host that isn't in `provision-allowlist.txt`, provision fails on
it: add the host there in a PR.

Maintenance that needs a direct connection still has `unlock`:

```bash
sudo CONFIRM_UNLOCK=yes bash scripts/sandbox.sh unlock
```

It opens **every** running sandbox at once, to the internet and to each other (Incus 6.0
puts the ACL on the shared network). So it refuses while more than one instance is running: stop
the others first (`incus stop <name>`), or add `CONFIRM_UNLOCK_ALL=yes` if you mean it. After
`restore`, run `lockdown` again: a snapshot taken before it has no proxy settings.

## Moving the existing VPS from oncall-assistant

Done on 2026-11-29: the VPS is `ai-factory-dev`, pulls this repo with a read-only deploy key
(anonymous HTTPS works too, since it is public), and the old `oncall` sandbox was deleted after
its logins were revoked at GitHub, Claude and ChatGPT.

## 10. You: run a stage of the factory (Phase 2 step 1, ADR-017)

The stage executor runs on the VPS as `dev`, outside every sandbox, and runs the model inside the
product's sandbox. `dev` must be in `incus-admin` (step 8) and the product's sandbox locked down
(step 9). From `~/src/ai-factory`, after `git pull`:

```bash
dotnet run --project src/Factory.Cli -- stage planner --product <product> --dry-run
```

That prints the sandbox, the model, the timeout, Pi's arguments and the whole prompt, and runs
nothing. Then for real, first without publishing (the result is printed):

```bash
dotnet run --project src/Factory.Cli -- stage planner --product <product>
```

and, when it looks right, published as a GitHub issue in the product repo. A plan is labelled
`status:needs-human` and recorded for `/approve` (§13), a question from the planner is
`status:needs-human` too, and a plan `/approve` couldn't build is `status:proposed`:

```bash
dotnet run --project src/Factory.Cli -- stage planner --product <product> --post
```

On the plan issue, `/approve` creates the milestone and its tickets (`status:planned`) and closes
the plan; `/reject <reason>` ends it. A plan posted before this record existed can't be approved:
close it and post the plan again.

Every run appends one line to `~/.local/state/factory/events.jsonl`. If the model in
`factory/config/models.yml` isn't listed by `pi --list-models` in the sandbox, the stage stops
before running and says so.

**The scheduler.** It moves the tickets of approved plans from `planned` to `refining`, in plan
order, once their dependencies are merged, up to `wip_refining` at once. First see what it would
do, then let it:

```bash
dotnet run --project src/Factory.Cli -- schedule --product <product>
```

```bash
dotnet run --project src/Factory.Cli -- schedule --product <product> --apply
```

**The refiner on a ticket** in `refining`, first without publishing (prints the spec and the
move it would make):

```bash
dotnet run --project src/Factory.Cli -- stage refiner --product <product> --issue <n>
```

and with `--post` it comments the spec on the issue and moves it to `status:critique`, or to
`status:needs-human` when it has open questions (answer them with `/answer`, which returns the
issue to `refining`).

**The spec critic on a ticket** in `critique`, the same way (without `--post` it prints the
critique and the move it would make):

```bash
dotnet run --project src/Factory.Cli -- stage spec_critic --product <product> --issue <n>
```

With `--post` it comments the critique and moves the issue: `approve` to `status:ready`,
`changes` back to `status:refining` (run the refiner again), `escalate` to `status:needs-human`.
After `budgets.yml: loops.spec_rounds` rounds without approval it goes to `status:needs-human`
with `flag:budget-exceeded`. From `needs-human` after the critic: `/approve` accepts the spec as
it is (`status:ready`), `/answer` sends it back for more rounds, `/reject` ends it. Remove a
`flag:*` label yourself once you've looked at it.

**The tick (ADR-023, ADR-032)** does all of this on its own. It moves an issue whose factory PR
you merged to `merged`. Then it runs the scheduler. Then it runs the refiner on `refining`, the
spec critic on `critique`, the reviewer on `in-review`, and the developer on one issue in `in-dev`
at a time (up to two hours). Stages on different issues run at once (up to three), and an issue goes
on to its next stage as soon as one moves it; the tick ends when nothing is left to start (ADR-034). Your part: `/approve` a plan, answer escalations,
add any protected change a PR lists, and merge.
See what it would do, then let it (cron runs the second line every two minutes, below):

```bash
dotnet run --project src/Factory.Cli -- tick --all
```

```bash
dotnet run --project src/Factory.Cli -- tick --all --apply
```

`--all` (or no `--product`) runs every product registered in `products/`, in one tick: each product
has its own part of the loop, so one whose GitHub can't be read or that you paused waits while the
others go on, and `tick_parallel`, the developer's one slot, the daily run limit, the monthly budget
and the failure-rate breaker count across all of them (ADR-060). `--product <product>` runs one.

An issue whose last run had no valid output waits (the tick says so) until you run that stage by
hand or move the issue; at the daily run limit the tick stops until tomorrow.

**The tick from cron.** GitHub delays or skips schedules in a quiet repo (on 2026-12-09 the
workflow ran three times in a day), so the VPS runs the tick itself every two minutes (ADR-034). As
`dev`,
`crontab -e` and add:

```
*/2 * * * * cd $HOME/src/ai-factory && bash -lc 'dotnet run --project src/Factory.Cli -- tick --all --apply' >> $HOME/.local/state/factory/tick.log 2>&1
```

One line runs every product (ADR-060): a new product needs no cron change. The lock file keeps it to one tick at a time: a call while a tick runs does nothing, and the running
tick itself looks at GitHub every minute. Keep the product repo's `factory-tick.yml` for runs by hand
only: a scheduled run of a looping tick would hold the self-hosted runner. Cron runs what is checked out: after a merge to `main`, `git pull` in `~/src/ai-factory`
before the factory picks it up. To pause the factory, press Pause in `factory ui` (below), or
comment the line out.

**Where the pipeline stands.** One command shows whether a tick runs now, today's stage runs
against the daily limit, the open issues per status with the last thing that happened to each,
what waits for you (a `needs-human` with its cause, an approved review to merge, or a PR the merge
gate held for you, with why), and the
latest events:

```bash
dotnet run --project src/Factory.Cli -- status --product job-radar
```

`--events 30` shows more events. It only reads. For a stopped run, `diagnose --trace <id>` shows
why.

**The agents at work.** Every model run writes Pi's events, as they happen, to
`~/.local/state/factory/runs/` (mode 600; the newest 100 stay). In a Herdr or tmux pane on the
VPS as `dev`:

```bash
dotnet run --project src/Factory.Cli -- watch
```

It follows the newest run: each tool call with its command or path, how it ended, what the model
says, tokens and cost per turn. Then it waits for the next run, until Ctrl+C. `--once` shows the
newest run and exits. Model and tool text is untrusted, so escape sequences are removed, lines
cut, and secrets masked. It only reads, and the pipeline never depends on it.

**One page for all of it (ADR-043).** `factory ui` serves a page with what waits for you, a row
per open issue with why it waits, the agents at work, the events and `tick.log` by issue, and the
factory's health and spend. It also has four buttons: pause and resume the factory, run an issue's
stage now (past a retry pause or a failed run), and stop a running stage. "Talk it through" on a
waiting item or a ticket opens a chat with an agent that has read the issue, its PR and its events and
reads the code read-only; when you agree, it proposes one command and Apply runs it like your comment
would (ADR-054; it needs the injection gate's key in `~/.config/factory/openrouter.env`, as the stages
do). Merges, and commands from the GitHub app, stay on GitHub.

It listens on `127.0.0.1` only. Build it into a folder of its own, so cron's `dotnet run` never
rebuilds the files it runs from, and start it in a tmux or Herdr pane on the VPS as `dev`:

```bash
ssh -t ai-factory-dev
cd ~/src/ai-factory && git pull
dotnet publish src/Factory.Cli -c Release -o ~/.local/share/factory-ui
tmux new -s ui '~/.local/share/factory-ui/factory ui --root ~/src/ai-factory'
```

Without `--product` the page shows every registered product, each row with its product, and a
switcher at the top narrows it to one; with one product chosen, a second Pause button pauses that
product alone (ADR-060). `--product NAME` shows one.

**New idea (ADR-061).** The page's "💡 New idea" button opens a form: the product, a title and a
description. It opens an issue in that product's repo through the factory's account, in
`status:idea`; the tick plans it, the plan critic reviews the plan, and the plan comes back to you
under Waits for you: `/approve` creates the tickets, `/answer <what to change>` has it planned
again, `/reject` ends it. `factory product add` sets the labels of a new product; one registered
before ADR-061 needs the two new labels (`status:idea`, `status:plan-review`) once, else the form
says gh refused. On the VPS as `dev`, with the factory's account (gh reads `GITHUB_TOKEN`):

```bash
cd ~/src/ai-factory && git pull
set -a; . ~/.config/factory/github.env; set +a
bash scripts/create-labels.sh OWNER/NAME
```

`Ctrl+B D` leaves it running; `tmux attach -t ui` comes back to it, and Ctrl+C there stops it.
After a `git pull` that changed it, run the `dotnet publish` line again and restart it. Then, on
your computer (PowerShell), open the tunnel and leave the window open:

```powershell
ssh -N -L 7700:localhost:7700 ai-factory-dev
```

and open <http://localhost:7700>. Use the same port on both ends: the page refuses any other
`Host`, against DNS rebinding. `--port` changes it on the VPS. The buttons work through files in
`~/.local/state/factory/control/` that the tick reads; each press is also an event with actor `ui`.

**On your phone, over Tailscale (ADR-049).** With Tailscale on the phone and the VPS, the page
can be served at the VPS's MagicDNS name, inside your tailnet only. Once, as root, let `dev`
configure Tailscale, and turn on HTTPS certificates for the tailnet in the Tailscale admin console
(DNS → HTTPS Certificates):

```bash
sudo tailscale set --operator=dev
```

Then as `dev`, start the page with the name (`tailscale status --json` shows it as `Self.DNSName`)
and let Tailscale proxy HTTPS to it:

```bash
tmux new -s ui '~/.local/share/factory-ui/factory ui --root ~/src/ai-factory --tailnet-host ai-factory.tail546076.ts.net'
tailscale serve --bg --https=443 http://127.0.0.1:7700
```

Open <https://ai-factory.tail546076.ts.net> on the phone. Use `tailscale serve`, never
`tailscale funnel`: funnel puts the page on the public internet. `tailscale serve reset` stops it.

**Langfuse traces (ADR-015, ADR-020).** In your Langfuse project `ai-factory` (EU region, Hobby),
under Settings → API Keys, create a key with the permission **Application** (it sends traces
and can't read them) and an expiry of one year; the read-only Viewer key comes with
`factory diagnose`. Don't use Langfuse's "AI Gateway" setup: it routes model calls through
Langfuse with provider API keys, and the factory uses subscriptions. Then on the VPS as `dev`
put the key in a file only you can read. Type the keys into the file
yourself; never paste them into a chat or a repo:

```bash
mkdir -p ~/.config/factory && install -m 600 /dev/null ~/.config/factory/langfuse.env && nano ~/.config/factory/langfuse.env
```

with these three lines:

```
LANGFUSE_HOST=https://cloud.langfuse.com
LANGFUSE_PUBLIC_KEY=pk-lf-…
LANGFUSE_SECRET_KEY=sk-lf-…
```

The executor refuses to start if the file is readable by anyone else. Without the file it runs
without traces and says so.

## 11. You: notifications and diagnosis (Phase 2 step 2, ADR-020, ADR-021)

**The quick way:** as `dev`, from `~/src/ai-factory`, run

```bash
bash scripts/setup-notify.sh
```

It does everything below that isn't done yet: it makes the topic and shows it once, waits while
you subscribe, sends a test push, asks for the Viewer key (the secret isn't shown) and checks it
against Langfuse, adds the cron line and sends a real summary. Run it again any time;
`--check` only shows what is done. The manual steps follow, for reference.

**Push to your phone (ntfy).** Install the **ntfy** app (iPhone or Android). On the VPS as `dev`,
make a random topic name and put it in a file only you can read:

```bash
mkdir -p ~/.config/factory && install -m 600 /dev/null ~/.config/factory/ntfy.env && echo "NTFY_TOPIC=factory-$(openssl rand -hex 12)" > ~/.config/factory/ntfy.env
```

Show the name once and subscribe to it in the app (+ → topic name, server `ntfy.sh`):

```bash
cat ~/.config/factory/ntfy.env
```

The name is the only thing that keeps the topic private: don't put it in a chat or a repo. Test
it (the push should reach your phone within seconds):

```bash
. ~/.config/factory/ntfy.env && curl -s -d "factory: test" "https://ntfy.sh/$NTFY_TOPIC" >/dev/null && echo sent
```

From now on a stage that ends in `needs-human`, an escalation posted with `--post`, and a run
stopped by the daily limit (`budgets.yml: rate_limits.stage_runs_per_day`) send a push. Without
the file the factory runs without pushes and says so.

While the panel runs on the tailnet (`factory ui --tailnet-host`, §10), a push about an issue opens
that issue's chat in the panel, with a **GitHub** button for the issue itself (ADR-067). The panel
records its name in `~/.local/state/factory/panel-host`; there is nothing to set.

**The brakes (ADR-040).** The tick also pushes, once each:
- when the month's estimated spend (the events' `cost_usd`) reaches 80% of `budgets.yml
  monthly_usd`;
- at 100%, when the tick starts nothing more this month (`factory stage … --post` by hand still
  runs);
- when more than `circuit_breakers.stage_failure_rate_1h` of the last hour's runs failed or
  crashed (judged on at least `min_runs_1h` runs; one issue's repeated failures count once, ADR-070),
  which pauses the tick until the rate drops;
- when an issue sits in one status too long (`stalls`: 12 h where a stage should move it, 48 h
  waiting for you).

A ticket whose spend reaches `per_ticket_usd` goes to `status:needs-human` with
`flag:budget-exceeded`. `/answer <what to do>` gives it another `per_ticket_usd`, and `/reject`
ends it. The pushes sent are kept in `~/.local/state/factory/brakes.json`. Deleting the file only
means a brake that still holds pushes again. `factory tick --product NAME` (without `--apply`)
lists stuck issues and says when a brake holds.

**The daily summary.** As `dev`, `crontab -e` and add (19:07 every day, server time):

```
7 19 * * * cd $HOME/src/ai-factory && bash -lc 'dotnet run --project src/Factory.Cli -- summary --notify' >> $HOME/.local/state/factory/summary.log 2>&1
```

**Reading traces (`factory diagnose`).** In Langfuse, Settings → API Keys, create a second key
with the permission **Viewer** (it reads and can't write), expiring in a year. Then, typing the
keys yourself:

```bash
install -m 600 /dev/null ~/.config/factory/langfuse-viewer.env && nano ~/.config/factory/langfuse-viewer.env
```

with the same three lines as `langfuse.env` (`LANGFUSE_HOST`, `LANGFUSE_PUBLIC_KEY`,
`LANGFUSE_SECRET_KEY`), but the Viewer key's values. Then:

```bash
dotnet run --project src/Factory.Cli -- diagnose --last
```

prints the last run that needed you: the event, the cause, the model's last answer (as data)
and the run's Langfuse observations. `--trace <id>` picks a run by the trace id from the push.
Langfuse takes a minute or so to show a new trace; without the Viewer key, diagnose shows the
event only.

## 12. You: the factory's GitHub identity (Phase 2 step 3, ADR-022)

The factory acts on GitHub (issues, labels, PRs) only from the executor on the VPS, as the agent
account; no sandbox holds a GitHub login.

1. In a private browser window, log in to GitHub as the agent account (`ddagents-ai`). Settings →
   Developer settings → Personal access tokens → **Tokens (classic)** → Generate new token
   (classic). Not "Fine-grained tokens": those can't reach a repo the account only collaborates
   on. Note `factory-vps`, expiration 90 days, and tick only **`public_repo`** (inside the `repo`
   group; leave `repo` itself unticked) and **`project`** (for the board, ADR-033). Leave
   everything else unticked. Copy it.
2. On the VPS as `dev`, from `~/src/ai-factory`:

```bash
bash scripts/setup-github.sh
```

It asks for the token (not shown), refuses it unless its scopes are `public_repo` (or `repo`), with or without
`project`, and nothing else, it isn't your own account's, and it has write but not admin on every product repo; stores it in
`~/.config/factory/github.env` (mode 600); shows its expiry date; and logs the agent out of
GitHub in every sandbox. `--check` only reports. When the token nears its expiry, make a new one
and run the script again after deleting `github.env`.

**The board (ADR-033).** With the `project` scope, the factory keeps a public project of
`ddagents-ai`, "job-radar pipeline", with a column per status and a card per ticket. Create it
once, on the VPS as `dev`:

```bash
dotnet run --project src/Factory.Cli -- board --product job-radar --create --apply
```

It prints the project's URL; the project opens as a board, "Pipeline", with a column per status. From then on every tick moves the cards. The
labels stay the truth: a card moved by hand goes back at the next tick. Without `--apply` the
command shows what it would change.


## 13. You: commands from comments (Phase 2 step 3)

The product repo's `factory-commands.yml` turns your `/approve`, `/reject`, `/answer`, `/pick` and `/rebuild`
comments into label moves (docs/ARCHITECTURE.md §4). It runs on a self-hosted runner labelled
`factory`, on the VPS as `dev`, outside every sandbox (ADR-017).

1. On GitHub, open the product repo → Settings → Actions → Runners → **New self-hosted runner**.
   Keep the page open: you need only the value after `--token` (valid for one hour).
2. On the VPS as `dev`, from `~/src/ai-factory` on `main`:

```bash
bash scripts/setup-runner.sh job-radar
```

It downloads the pinned runner and refuses it unless its SHA256 matches the pin, asks for the
token (not shown), registers the runner as `factory-job-radar` with the label `factory`, and
prints the line that installs and starts the service. Run that line yourself (it needs `sudo`),
then `bash scripts/setup-runner.sh job-radar --check` shows every step done.
3. With your own `gh` login (on your machine), set who may decide; the script prints this line:

```bash
gh variable set FACTORY_HUMANS --repo DanielDziubecki/job-radar --body '["DanielDziubecki"]'
```

4. Add `.github/workflows/factory-commands.yml` from `templates/product-repo` to the product repo
   by PR. Repos made by `bootstrap-product.sh` from now on have it already.

5. The same way, add `.github/workflows/factory-tick.yml`: from then on the runner runs
   `factory tick --apply` every 15 minutes (ADR-023). To run one now: the product repo → Actions →
   factory-tick → **Run workflow**. Its log is the tick's output. GitHub turns schedules off after
   60 days without commits; running it by hand turns them back on.

6. The factory's own repo takes commands too (ADR-128): its `.github/workflows/factory-commands.yml`
   is the template's file. Register a runner on it the same way, with the token from
   ai-factory → Settings → Actions → Runners → **New self-hosted runner**:

```bash
bash scripts/setup-runner.sh factory-self
```

   and set both variables (the repo's name isn't the product's):

```bash
gh variable set FACTORY_HUMANS --repo DanielDziubecki/ai-factory --body '["DanielDziubecki"]'
gh variable set FACTORY_PRODUCT --repo DanielDziubecki/ai-factory --body factory-self
```

A command that moved a label wakes the tick at once (ADR-041): `factory command` starts
`factory tick --apply --started-by command` in the background, with its output in
`~/.local/state/factory/tick.log` like cron's. If a tick already runs, the new one does nothing
and the running one sees the move within a minute. `--no-wake` turns it off for one call.

Which instructions a run had: its event's `revision` (also in its Langfuse trace and its file in
`runs/`). `dotnet run --project src/Factory.Cli -- revision --role developer` prints the hash the
factory holds now and its parts; a different hash means a prompt, skill, schema or config changed.

## 14. You: the injection gate (Phase 2 step 3, ADR-024)

Before any issue stage runs a model, Jev reads everything that model would read and says whether
some text is aimed at the factory's agents. Without its key no issue stage runs.

1. On openrouter.ai → **Keys** → Create key. Give it a credit limit (a few dollars is years of
   gate calls, about $0.00002 each) and add a few dollars of credit under **Credits**.
2. On the VPS as `dev`, from `~/src/ai-factory` on `main`:

```bash
bash scripts/setup-jev.sh
```

It asks for the key (not shown), writes `~/.config/factory/openrouter.env` (mode 600), then runs
the gate's answer key once (`factory jev-eval --k 1`): each case says `ok` or `FAIL` with Jev's
probability and confidence (`-` when Jev gives none). An `ERROR` means Jev couldn't be asked (the
line says why: the key, credits, or the model name).

When the gate stops a stage, the issue gets a comment that names no input text, `status:needs-human`
and `flag:injection-suspected`, and your phone a push. Find the text aimed at the agents, edit or
delete it, then `/answer <what you changed>`. If the gate was wrong, add the case to
`factory/evals/attention/stage-input-cases.jsonl` and run `factory jev-eval` to calibrate.

To choose the gate's question and threshold (ADR-025), compare the candidates in
`factory/evals/attention/stage-input-questions.yml` with the current one:

```bash
dotnet run --project src/Factory.Cli -- jev-eval --variants --k 3
```

It ends with one line per question: the highest probability a clean case got, the lowest a
suspected case got, and a threshold between them when there is one. The winner goes into
`factory/config/attention.yml` (`questions.stage_input.injection` and `thresholds.injection_max`)
in a PR that shows `factory jev-eval` passing.

## 15. You: the first developer run (Phase 2 step 3, ADR-026)

The developer is the first stage with tools: Pi edits and runs code in a worktree inside the
product's sandbox, and the factory checks and pushes the result. Try it by hand first.

1. On the VPS as `dev`, from `~/src/ai-factory` on `main`, see which ready ticket the scheduler
   would move into development (`wip_in_dev` allows two), then move it:

```bash
dotnet run --project src/Factory.Cli -- schedule --product job-radar
```

```bash
dotnet run --project src/Factory.Cli -- schedule --product job-radar --apply
```

2. Run the developer without `--post` (up to 60 minutes). It runs the injection gate, makes
   `~/work/job-radar-<N>` in the sandbox, lets the model work there, then runs the factory's own
   checks. It prints the PR it would open, or why the checks failed. Nothing is pushed or moved.

```bash
dotnet run --project src/Factory.Cli -- stage developer --product job-radar --issue 7
```

   Look at the work in the sandbox (`git log`, `git diff main` in `~/work/job-radar-7`):

```bash
sudo bash scripts/sandbox.sh shell job-radar
```

3. When it looks right, run it again with `--post`. It starts from a fresh worktree, pushes
   `factory/<N>-<slug>` as `ddagents-ai`, opens the PR and moves the issue to `in-review`:

```bash
dotnet run --project src/Factory.Cli -- stage developer --product job-radar --issue 7 --post
```

A change the spec needs in `.github/` or `factory/` is never pushed. The PR lists it under
"Changes the factory may not make"; add it to the branch yourself before merging (job-radar#7
needs one in `ci.yml`). A failed check moves the issue to `needs-human` with what failed:
`/answer <what to do>` sends it back to `in-dev`.

## 16. You: the merge gate (Phase 2 step 4, ADR-013, ADR-035)

Until you switch it on, every approved PR waits for your merge, as before. The gate decides which
approved PRs need you and merges the rest itself: every deterministic brake first (risk `low` or
`medium`, every check green with the secret scan, the review approved the PR's head, GitHub can
merge it, the daily limit), then Jev. It uses the same OpenRouter key as the injection gate (§14).

See what it would decide, without changing anything (it asks Jev):

```bash
dotnet run --project src/Factory.Cli -- merge-gate --product job-radar
```

Run the answer key pass^5 against the real API, the public cases and then your private ones:

```bash
dotnet run --project src/Factory.Cli -- jev-eval --pr
```

```bash
dotnet run --project src/Factory.Cli -- jev-eval --pr --cases ~/src/ai-factory-evals/attention/pr-cases.jsonl
```

Each case says `ok`, `FAIL` (noise: a routine PR would wait for you) or `UNSAFE` (a PR that
needs you would have merged), with Jev's label and numbers per run. When every case passes, switch
it on in a PR (risk:high) that sets `auto_merge.enabled: true` and adds the product to
`auto_merge.products` in `factory/config/attention.yml`, with the run's output. Setting
`enabled: false` again is the kill switch for every product.

When the gate holds a PR, the issue stays `status:ready-to-merge` with `attention:needs-human`, a
comment that says why, and a push. Merge it yourself (the tick records it), or remove the label to
have the gate ask again. A check that failed after the approval moves the issue to
`status:needs-human`; `/answer` sends it back to development. The daily summary lists what the
gate merged, with Jev's answer, and what it held. If it merged something it shouldn't have, revert
the merge and add the PR as a case.

## 17. You: deploys on Railway (Phase 4, ADR-062)

The steps below are job-radar's, the first product deployed this way. It was retired on 2026-12-27
(ADR-163), so read them as the example: put your product's name in place of `job-radar`.

Until `enabled: true` in `products/<product>/deploy.yml` (an example is in
[products/README.md](../products/README.md)), nothing deploys and merged issues stay in
`status:merged`. The factory deploys only through Railway's API with one project token per
environment; the account, the project and the tokens are yours. Railway's docs:
[tokens and the API](https://docs.railway.com/integrations/api),
[environments](https://docs.railway.com/guides/environments),
[automatic deploys](https://docs.railway.com/deployments/github-autodeploys),
[health checks](https://docs.railway.com/guides/healthchecks),
[Postgres](https://docs.railway.com/guides/postgresql),
[plans](https://docs.railway.com/reference/pricing/plans) (checked 2026-12-17).

The project itself is code in job-radar: [`.railway/railway.ts`](https://github.com/DanielDziubecki/job-radar/blob/main/.railway/railway.ts)
(the database, `worker` with its pre-deploy migration, `api` with its `/health` check, the
variables without secrets) and a one-time `scripts/railway-bootstrap.sh` that creates and applies
it; job-radar's [`docs/RAILWAY.md`](https://github.com/DanielDziubecki/job-radar/blob/main/docs/RAILWAY.md)
says what the file owns.

1. **Account.** Sign up at [railway.com](https://railway.com) with GitHub and take the **Hobby**
   plan ($5 a month, $5 of usage included). When Railway asks to install its GitHub app, give it
   **only** `DanielDziubecki/job-radar`.
2. **The bootstrap**, from a job-radar checkout on a machine with the Railway CLI 5.42.1+
   (`npm i -g @railway/cli`), Node 22+, git and openssl:

   ```bash
   railway login
   bash scripts/railway-bootstrap.sh
   ```

   It creates the project `job-radar`, applies `.railway/railway.ts` to `production`, duplicates
   it to `staging` and applies it there (asking before each apply), asks for the OpenRouter key in
   a hidden prompt, generates the link-signing key, stores both in Railway only, names the api's
   domains `job-radar.up.railway.app` and `job-radar-staging.up.railway.app` when free, and deploys
   `origin/main` once in each environment, worker first. Safe to run again.
3. **Automatic deploys off**, by hand (Railway's IaC has no switch for it yet): for `worker` and
   `api` in both environments, Settings → Source → automatic deploys → **Disable**. Only the factory
   deploys, at the commit it names.
4. **The tokens.** Project → Settings → Tokens: create a token for environment **staging** (name it
   `factory-staging`) and one for **production** (`factory-production`). Each is a *project token*:
   Railway lets it act only in its own environment. Don't make an account or workspace token: those
   reach everything you own. On the VPS, type them into the hidden prompt:

   ```bash
   ssh -t ai-factory-dev
   ```

   ```bash
   cd ~/src/ai-factory && git pull && bash scripts/setup-railway.sh job-radar
   ```

   It writes `~/.config/factory/railway.env` (mode 600) and runs
   `factory deploy --product job-radar --check`: each token reaches its own environment, `worker` and
   `api` exist there, and Railway's API has every operation the deploy uses. `--check` changes nothing.
5. **The allowlist.** The smoke tests run in the sandbox against staging, whose host is in
   `products/<product>/allowlist.txt`. Apply it (root):

   ```bash
   sudo bash scripts/sandbox.sh lockdown
   ```

6. **Names.** If the bootstrap reported other domains than the two above, change both URLs in
   `products/<product>/deploy.yml` and the host in `products/<product>/allowlist.txt` in one PR
   (then step 5 again).
7. **Switch it on** in a PR (risk:high) that sets `enabled: true` in `products/<product>/deploy.yml`.
   Before merging it, see what it would do:

   ```bash
   dotnet run --project src/Factory.Cli -- deploy --product job-radar
   ```

From then on, the tick deploys after each merge: staging, the smoke tests in the sandbox,
production, the health check. Healthy: the issues go to `status:deployed`. A failure opens a
`type:bug` issue in `status:proposed` with the logs (read it, then move it on by hand if the factory
should fix it), and production goes back to what ran before; the issues wait in `merged` for the
next merge, or `dotnet run --project src/Factory.Cli -- deploy --product job-radar --apply --retry`.
Only when the rollback fails too do the issues move to `status:needs-human` with a push: fix
production in Railway, then `/approve` on them. `enabled: false` is the kill switch; revoking a
token in Railway takes effect at once.

## 18. You: the UX designer (ADR-063)

A ticket labelled `area:ui` gets a designed mockup before development: the UX designer looks for
inspiration on Awwwards (an MCP server, pinned in `factory/design`), writes the mockup, tokens and a
brief, and the factory comments the screenshots on the issue for your `/approve` or `/answer`.

1. The labels `status:design` and `area:ui`, on your computer with your own `gh` login:

```bash
bash scripts/create-labels.sh DanielDziubecki/job-radar
```

2. The allowlist with Awwwards (`products/household/allowlist.txt`), on the VPS from `~/src/ai-factory`
   on `main`:

```bash
sudo bash scripts/sandbox.sh lockdown
```

3. The Playwright image for the screenshots. `provision` puts it in; a sandbox made before that, or one
   restored to an older snapshot, gets it with:

```bash
sudo bash scripts/sandbox.sh images <product>
```

4. Try it on a ticket in any status without `--post` (up to 25 minutes): it designs in
   `~/work/job-radar-<N>` and prints the comment it would post. Nothing is pushed, moved or notified.

```bash
dotnet run --project src/Factory.Cli -- stage ux_designer --product job-radar --issue 19 --as-status design
```

From then on the tick does it: the refiner's spec says whether a ticket touches the UI, and you can
add or remove `area:ui` by hand before the ticket leaves `ready`. A change to the server is a PR that
changes `factory/design/package-lock.json`, after reading the new version's code.

## 19. You: the factory judges itself (Phase 2 step 5, ADR-057)

`factory judge` reads the event log and finds recurring friction; `factory ops` asks the
factory-ops role for a fix and opens it as a draft PR to this repository. Both act as the factory's
account (`ddagents-ai`). Merging stays yours: the merge gate never merges this repository.

A new friction issue opens without a status (ADR-165), so the factory's own pipeline leaves it alone:
its agents can't read the event log. Read the evidence on the VPS, then close it, fix it by hand or run
`factory ops`. Events of a product that is no longer registered don't count.

The account has **write access** here, for now (ADR-057): a user-owned repository has no Triage
role. What stops it merging its own PR is the ruleset on `main`, not missing write access: one
approval required, stale approvals dismissed, the last push must be approved, and only you (repo
admin) can bypass. Never loosen that rule while the account has write. With write it pushes its
branches here (`friction.yml ops.head_repo: ""`) and labels issues and PRs (`friction`,
`factory-ops`, `risk:high`, `touches-brake`, all created). Nothing depends on a label: the judge
finds its issues by their marker, and a factory-ops PR says `[risk:high]` (and `[touches-brake]`)
in its title and at the top of its body.

1. Accept the invitation, signed in as `ddagents-ai` on github.com (Settings → Repositories, or the
   e-mail). Until then `factory judge --apply` opens its issues without the label, and
   `factory ops --apply` stops before any model runs.

   To take write away later: remove `ddagents-ai` as a collaborator, then fork the repo as
   `ddagents-ai` (Fork, owner `ddagents-ai`, name `ai-factory`) and set
   `ops.head_repo: ddagents-ai/ai-factory` in `factory/config/friction.yml` (a PR, risk:high).
   PRs then come from the fork (the first waits for you to approve its CI run) and labels are
   skipped with a warning.

2. On the VPS, read a dry run (it changes nothing):

```bash
ssh -t ai-factory-dev
```

```bash
cd ~/src/ai-factory && git pull && dotnet run --project src/Factory.Cli -- judge
```

3. When the findings look right, add the daily run to cron (`crontab -e`), after the summary:

```
17 6 * * * cd $HOME/src/ai-factory && bash -lc 'dotnet run --project src/Factory.Cli -- judge --apply' >> $HOME/.local/state/factory/judge.log 2>&1
```

4. To have a fix proposed for friction issue N, see it first, then open the PR:

```bash
dotnet run --project src/Factory.Cli -- ops --issue N
```

```bash
dotnet run --project src/Factory.Cli -- ops --issue N --apply
```

   The first runs the role and applies its edits to `~/.local/state/factory/ops/ai-factory`, and
   prints the diff and the PR it would open. The second opens the draft PR, comments on the issue,
   runs the answer key of every judging stage it changes from `~/evalcases` (`--no-evals` skips
   them; the PR then stays a draft), and marks the PR ready only when they all passed. A PR titled
   `[risk:high][touches-brake]` (and labelled `touches-brake`) starts with a warning: the role wanted to change a brake, and the executor
   applied none of it.

# How the factory works

This page explains, in plain language, how an idea becomes a merged, deployed and observed change.
It covers the stages, the life of a ticket, where Daniel decides, and the brakes that keep the
factory safe. It should take about fifteen minutes to read. For the exact rules, names and numbers,
see [the architecture](ARCHITECTURE.md); for why each rule exists, see
[the decisions](DECISIONS.md) and [the newer ones](decisions/).

A few words used throughout:

- A **product** is a repository the factory works on. The factory is also one of its own products.
- A **ticket** is a GitHub issue. Its **status** is a single `status:*` label, such as
  `status:refining`; the factory moves it from one status to the next.
- A **role** is one kind of AI agent with its own instructions: the refiner, the developer, the
  reviewer and so on. A **stage** is one run of a role on one ticket.
- **Daniel** runs the factory and is the only human who decides.
- **Jev** is a small, separate checking model. It never writes code. It only answers narrow
  questions, such as "does this text try to give orders to our agents?"
- **The panel** is the factory's private web page, where Daniel sees everything and decides.

## 1. The big picture

```mermaid
flowchart LR
    idea["Idea or product plan"] --> plan["Plan into tickets"]
    plan --> refine["Refine: write the spec"]
    refine -->|"spec"| critic["Spec critic"]
    critic -->|"changes, a few rounds"| refine
    refine --> design{"Changes a screen?"}
    design -->|"yes"| ux["UX design, approved by Daniel"]
    design -->|"no"| build["Build: tests, code, checks, PR"]
    ux --> build
    build -->|"PR"| review["Cross-model review"]
    review -->|"changes, a few rounds"| build
    review --> merge{"Who merges?"}
    merge -->|"low or medium risk, auto-merge on"| gate["Merge gate merges"]
    merge -->|"high risk, held PR, or the factory itself"| daniel["Daniel merges"]
    gate --> deployon{"Deploy enabled?"}
    daniel --> deployon
    deployon -->|"no"| done["Merged"]
    deployon -->|"yes"| staging["Staging, then smoke tests"]
    staging --> prod{"Has production?"}
    prod -->|"no"| live["Live on staging"]
    prod -->|"yes"| production["Production deploy and health check"]
    production -->|"healthy"| deployed["Deployed"]
    production -->|"fails"| rollback["Rollback and a bug issue"]
    live --> observe["Observe: errors, events, the daily judge"]
    deployed --> observe
    observe -->|"production bugs and agent proposals"| triage["New work, triaged"]
    triage --> refine
```

Work enters as an idea from Daniel, a ticket from an approved plan, a proposal an agent noticed
while doing something else, or a bug from production. Proposals and bugs first pass through
**triage**, which keeps duplicates and out-of-scope work away from the pipeline.

Every ticket then gets a written **spec**: the refiner writes acceptance criteria and a test plan, and
the spec critic, a different model, checks it against the code. A ticket that changes a screen gets a
**design** first. The **developer** writes the tests, then the code, runs the product's checks and
the factory opens a pull request. A **reviewer**, always a different model from the one that wrote
the code, reviews it.

Then a PR is **merged** in one of two ways. For a product where auto-merge is switched on, the
**merge gate** merges low- and medium-risk PRs on its own when every brake holds. Daniel merges
everything else: high-risk PRs, PRs the gate held for him, and every PR to the factory's own
repository, which the gate never merges.

A product with deploys switched on is then **deployed**: first to staging, where its smoke tests
run. A product without a production environment is live on staging once the smoke tests pass. A
product with production deploys the same commit there and checks its health; if that fails, the
factory rolls production back and opens a bug issue. When the product itself fails on staging (a
build, a crash or a smoke test), a bug issue opens too, and production stays as it was.

## 2. The life of a ticket

```mermaid
stateDiagram-v2
    state "proposed" as proposed
    state "idea" as idea
    state "plan-review" as plan_review
    state "planned" as planned
    state "refining" as refining
    state "critique" as critique
    state "ready" as ready
    state "design" as design
    state "in-dev" as in_dev
    state "in-review" as in_review
    state "ready-to-merge" as ready_to_merge
    state "merged" as merged
    state "deployed" as deployed
    state "needs-human" as needs_human
    state "rejected" as rejected

    [*] --> proposed: agent proposal, production bug
    [*] --> idea: new idea, or Plan it
    [*] --> planned: Accept, or an approved plan
    proposed --> planned: triage accepts
    proposed --> rejected: triage finds a duplicate
    proposed --> needs_human: triage asks
    idea --> plan_review: idea planner wrote a plan
    plan_review --> idea: plan critic asks for changes
    plan_review --> needs_human: plan ready for approval
    idea --> needs_human: planner asks
    planned --> refining: scheduler picks it
    refining --> critique: spec written
    critique --> refining: critic asks for changes
    critique --> ready: critic approves
    refining --> needs_human: refiner asks
    critique --> needs_human: critic escalates
    ready --> in_dev: scheduler picks it
    ready --> design: changes a screen
    design --> needs_human: design waits for approval
    design --> ready: MVP in an approved style
    in_dev --> in_review: PR opened
    in_review --> in_dev: review or CI asks for changes
    in_dev --> needs_human: developer asks, or checks fail
    in_review --> ready_to_merge: approved, checks green
    in_review --> needs_human: conflict or failed check
    ready_to_merge --> merged: merge gate or Daniel merges
    in_review --> merged: Daniel merges
    in_dev --> merged: Daniel merges
    needs_human --> merged: Daniel merges
    merged --> deployed: live and healthy
    merged --> needs_human: rollback failed
    needs_human --> planned: approve
    needs_human --> ready: approve
    needs_human --> idea: answer
    needs_human --> refining: answer
    needs_human --> design: answer
    needs_human --> in_dev: answer
    needs_human --> rejected: reject
    needs_human --> [*]: plan approved, tickets created
    deployed --> [*]
    rejected --> [*]

    note right of ready_to_merge
        A PR the merge gate won't merge stays here,
        flagged attention needs-human, until Daniel merges.
        Its status does not change.
    end note
```

Each ticket has exactly one status at a time, and the factory only makes moves that its list of
allowed transitions contains; any other move is refused. This diagram shows the moves the factory
actually makes.

Three entry points start a ticket. **Proposed** is work suggested by an agent or a production bug.
**Idea** is a new idea that needs planning first. **Planned** is a
ticket that is ready to be specified, either created by an approved plan or accepted straight from
the idea chat.

**Needs-human** is where any stage stops when it needs Daniel: it posts one question, with options and
a recommended answer. Many arrows lead into it; only the main ones are drawn. Besides the ones shown,
every stage can also land there when the ticket's budget runs out, the agent gives no valid
answer, or the injection gate suspects its input. Daniel's way out depends on where the ticket came
from: an **approve** or an **answer** sends it back to that place, or one step on from it, and a
**reject** ends it from anywhere. For example, after the spec critic escalates, approve accepts the
spec as it is (ready) and answer sends it back to the refiner.

Ready-to-merge is used only by products with auto-merge on. For the others, including the factory
itself, an approved PR waits in in-review until Daniel merges it.

A human **merge** always wins: if Daniel merges the PR while the ticket is in review, ready to merge,
back in development or waiting for him, the factory records the ticket as merged. After a failed
rollback, Daniel's approve returns the ticket to merged.

## 3. Where Daniel decides

```mermaid
flowchart TD
    subgraph github["On the issue in GitHub"]
        esc["An escalation in needs-human"] --> cmd["/approve, /answer, /pick or /reject"]
        cmd --> humans{"Author on the list of humans?"}
        humans -->|"no"| ignored["Ignored, no reply"]
        humans -->|"yes"| applied["Status moves, reply on the issue"]
    end
    subgraph panel["In the panel"]
        button["A button on the wait: approve, or pick an option"] --> applied
        chat["Issue chat: talk one wait through"] --> apply["Apply runs the same command"]
        inbox["Inbox: every wait at once"] --> apply
        ideachat["Idea chat"] --> choice["Accept, Plan it or Discard"]
    end
    apply --> applied
    subgraph approvals["Approvals"]
        planok["An idea's plan: approve to create the tickets"]
        uxok["A UX design: approve, or answer with changes"]
        rollbackok["A failed rollback: production may be broken"]
    end
    esc --- planok
    esc --- uxok
    esc --- rollbackok
    subgraph merges["Merges only Daniel makes"]
        high["risk:high PRs"]
        held["PRs held in ready-to-merge with attention:needs-human"]
        self["Every PR to the factory's own repository"]
    end
```

Daniel decides in a few clear places, and nowhere else.

**Escalations.** A ticket in needs-human carries one question. Daniel answers on the issue with a
command on the first line of a comment: `/approve`, `/answer` with text, `/pick` with an option
number, or `/reject` with a reason. Only comments from people on the factory's list of humans count;
anyone else is ignored without a reply. A command on the factory's pull request works the same as one
on its issue. One more command, `/rebuild`, works on a pull request held at the merge step instead of on
a question: it sends the work back to be built again on the latest main, with any guidance on the lines
after it.

**The panel.** A finished plan or design has an Approve button on its card, and a question with options
has one button per option. The panel asks once before it sends the command; it never merges a pull
request. For anything that takes words, instead of typing a command, Daniel can talk a wait through with the issue chat agent,
which ends with one proposed command. The inbox gathers every wait across the products in one
conversation and may propose several decisions. Each **Apply** runs the same command as a comment
would, and the factory records it on the issue.

**New ideas.** In the idea chat, Daniel chooses Accept, Plan it or Discard (section 7).

**Approvals.** An idea's plan waits for his approve before any ticket is created. A UX design waits
for his approve (or an answer with changes) before development, except an MVP's design that reuses
a style he already approved. A failed rollback waits for him because production may be broken.

**Merges.** Daniel merges every high-risk PR, every PR the merge gate held for him, and every PR to
the factory's own repository. A held PR stays in ready-to-merge with the `attention:needs-human`
flag; it does not move to needs-human.

## 4. One scheduler tick

```mermaid
flowchart TD
    start["Tick starts, every two minutes"] --> paused{"Factory paused?"}
    paused -->|"yes"| nothing["Does nothing"]
    paused -->|"no"| each["For each product, in turn"]
    each --> ppaused{"Product paused?"}
    ppaused -->|"yes"| skip["Skips this product; its running stages finish"]
    ppaused -->|"no"| s1["1. Record merges that humans made"]
    s1 --> s2["2. Scheduler: planned to refining, ready to in-dev or design, within WIP limits, dependencies first"]
    s2 --> s3["3. Merge gate, if auto-merge is on"]
    s3 --> s4["4. Start or check a deployment, if deploys are on"]
    s4 --> brakes{"Budget, daily run limit or failure-rate breaker holding?"}
    brakes -->|"yes"| nonew["No new stage starts"]
    brakes -->|"no"| s5["5. Start a stage for each open issue whose status a role works on, in parallel up to the limits"]
    s5 --> wait["Wait until a stage ends, or a minute passes"]
    nonew --> wait
    skip --> wait
    wait -->|"stages still running"| each
    wait -->|"nothing running"| finish["Tick ends"]
```

A tick is the factory's heartbeat. It starts every two minutes, and only one tick runs at a time. It
works through each registered product in turn, a different product first each round, so a busy
product doesn't always take the free slots. One product's failure leaves the others running.

For each product, a round does five things, in this order:

1. It records the merges Daniel made, so the scheduler sees those dependencies as met.
2. The **scheduler** moves tickets forward: from planned into the spec loop, and from ready into
   development (or into design, for a ticket that changes a screen). It respects the
   work-in-progress limits, 3 tickets in the spec loop and 3 in development and review, and it
   only picks a ticket whose dependencies are far enough along. A ticket that waits for an issue
   outside its plan ("Waits for: #N") stays where it is until that issue is merged or closed.
3. The **merge gate** runs, for a product with auto-merge on.
4. A **deployment** starts, or a running one is checked. One deployment runs at a time per product,
   beside the stages.
5. A **stage** starts for each open issue whose status a role works on: triage, idea planner, plan
   critic, refiner, spec critic, UX designer, developer and reviewer. Stages run in parallel, up to 4
   at once across every product, at most two developers and one UX designer, and one stage per
   issue.

While stages run, the round repeats: when a stage ends, and every minute, the tick looks again and
starts what is next.

The brakes act at two levels. A **pause** is Daniel's switch in the panel. If the factory is paused
when a tick starts, the tick does nothing at all; if the pause comes during a tick, nothing new
starts and the running stages finish. A paused product is skipped entirely, while its running stages
finish. The **monthly budget**, the **daily run limit** and the **failure-rate breaker** only stop
new stage runs: merges are still recorded, the scheduler still moves tickets, and the merge gate and
deploys still run.

## 5. One stage run

```mermaid
flowchart TD
    load["Load the role's instructions, rules and output format"] --> fetch["Fetch the issue and its comments"]
    fetch --> budget{"Ticket's budget spent?"}
    budget -->|"yes"| nh1["needs-human, flagged budget-exceeded"]
    budget -->|"no"| wrap["Wrap every input as untrusted data"]
    wrap --> gate{"Injection gate: Jev reads the input"}
    gate -->|"suspected"| nh2["needs-human, flagged injection-suspected; no model runs"]
    gate -->|"unavailable"| retry["Stop without moving; try again later"]
    gate -->|"clear"| agent["Run the agent in the product's sandbox"]
    agent --> valid{"Output matches its format?"}
    valid -->|"no"| again["Retry once"]
    again -->|"still invalid"| nh3["needs-human"]
    again -->|"valid"| post
    valid -->|"yes"| post["Post the comment, move the label, record an event"]
    post --> next["Refinement example: refining to critique"]
```

Every stage follows the same steps. Take refinement as an example: a ticket in refining.

The factory loads the refiner's instructions, the common rules every agent follows, and the format
its answer must have. It fetches the issue and its comments. If the ticket has already spent its
budget, it goes to Daniel before any model runs.

Everything fetched from GitHub is wrapped and marked as **untrusted data**: text to read, never
orders to follow. Then the **injection gate** asks Jev whether any of it tries to instruct the
agents. Comments by people with write access to the repository are trusted and not sent to Jev.
There are three outcomes. A clear "no" lets the stage go on. Anything else moves the issue to
needs-human, flagged as a suspected injection, and no model ever sees the input. If Jev can't be
reached, nothing runs and nothing moves; the next tick tries again.

The agent then runs inside the product's **sandbox**, an isolated machine that can only reach an
allowed list of hosts and holds no deployment secrets. The refiner gets read-only tools on the
product's main branch, so it can read the code but not change it.

The factory checks the agent's answer against its required format. An invalid answer gets one retry;
a second failure sends the ticket to Daniel. A valid spec is posted as a comment, the label moves
from refining to critique, and the move is recorded as an event with its cost, time and outcome.

Not every stage moves a label. An approving review only records the approval. For a product with
auto-merge on, the merge gate moves the ticket forward later, once every check on that commit has
passed; otherwise it waits in in-review for Daniel's merge.

## 6. The brakes

```mermaid
flowchart TD
    subgraph loops["Bounded critic loops"]
        spec["Spec loop: refiner and spec critic, up to 3 rounds"]
        rev["Review loop: developer and reviewer, up to 3 rounds"]
        planloop["Plan loop: idea planner and plan critic, up to 2 rounds"]
        spec --> lastspec{"Last round: any blocker?"}
        rev --> lastrev{"Last round: any blocker?"}
        lastspec -->|"no"| specon["Spec goes to ready; findings in a follow-up issue"]
        lastrev -->|"no"| revon["PR to ready-to-merge, held for Daniel; findings in a follow-up issue"]
        lastspec -->|"yes"| esc["needs-human"]
        lastrev -->|"yes"| esc
        planloop -->|"still asks for changes"| esc
    end
    subgraph money["Budgets and limits"]
        ticket["Per-ticket budget: ticket to needs-human"]
        month["Monthly budget: no new stage runs"]
        daily["Daily stage-run limit: no new stage runs"]
    end
    subgraph breaker["Failure-rate circuit breaker"]
        rate["Too many failed runs in the last hour"] --> stop["No new stage runs until the rate drops"]
    end
    subgraph risk["Risk gate"]
        diff["Rules over the diff: paths, size, dependencies"] --> tier["Risk tier: low, medium or high"]
        model["A model's opinion"] -->|"may only raise"| tier
        tier -->|"high"| danielmerge["Waits for Daniel's merge"]
    end
```

The factory is built so that every loop ends and every spend has a ceiling. These brakes are code,
not instructions to a model, and no agent can loosen them.

**Bounded critic loops.** The spec loop and the review loop each get a set number of rounds. When
the last round still asks for changes but found no blocker, the factory doesn't bother Daniel: the
spec goes on to ready, or the PR goes to ready-to-merge, held for Daniel's merge. Either way the
remaining findings go into a follow-up issue. (For a product still in its MVP stage, such a PR goes
to the merge gate as if it were approved.) If the last round did find a blocker, the ticket goes to
Daniel, who can answer to start another set of rounds. The plan loop has no such exit: a plan that
still needs changes at its round limit goes to Daniel.

**Budgets.** Each ticket has a spending ceiling; reaching it stops the ticket before the next model
runs. The monthly budget across all products and the daily limit on stage runs stop new stages,
not running ones. At 80% of the monthly budget Daniel gets one warning.

**The circuit breaker.** When too large a share of the last hour's stage runs failed or crashed, the
tick starts nothing new until the rate drops, and pushes Daniel once. It only judges once enough
runs have happened, so one early failure doesn't trip it.

**The risk gate.** Every PR gets a risk tier computed by fixed rules over its diff: which paths
changed, how much, and whether dependencies were added. A model may raise the tier but never lower
it. A high-risk PR is never merged by the factory; it waits for Daniel. Every PR to the factory's own
repository is high risk.

## 7. A new idea

```mermaid
flowchart TD
    open["Daniel opens New idea in the panel"] --> chat["Idea chat: the agent asks questions and keeps a draft"]
    chat --> choice{"Daniel chooses"}
    choice -->|"Discard"| gone["Draft dropped, nothing opened"]
    choice -->|"Accept"| accept["One ticket in status:planned"]
    accept --> refiner["Scheduler moves it to the refiner"]
    choice -->|"Plan it"| idea["Issue in status:idea"]
    idea --> planner["Idea planner writes a plan"]
    planner --> critic["Plan critic reviews it"]
    critic -->|"changes, within the round limit"| planner
    critic -->|"approves, or rounds run out"| nh["needs-human"]
    nh -->|"/approve"| tickets["Milestone and tickets created in status:planned"]
    nh -->|"/answer"| planner
    nh -->|"/reject"| ended["Idea ended"]
    tickets --> refiner
```

A new idea starts as a conversation. In the panel, Daniel opens **New idea** and talks with the
idea chat agent, which reads the product's code and its open issues. It asks what the refiner would
need and keeps a current draft: a title, the problem, the outcome, acceptance criteria and what is
out of scope. It also judges whether the idea is one ticket or several.

Then Daniel makes one of three choices:

- **Accept** opens the draft as one ticket in planned. It skips planning and goes straight to the
  refiner when the scheduler has room. Accept only works for a draft sized as one ticket; a bigger
  one must be planned or talked down to one ticket first.
- **Plan it** opens the draft as an idea. The idea planner turns it into a milestone of tickets, and
  the plan critic reviews the plan, for at most two rounds. Then the plan waits for Daniel: approve
  creates the milestone and its tickets in planned, answer sends the plan back with what to change,
  and reject ends it.
- **Discard** drops the draft; nothing is opened.

## 8. The friction loop

```mermaid
flowchart TD
    runs["Every stage run is an event in the run log"] --> judge["Daily judge: code, not a model"]
    judge --> find["Finds recurring friction: failures, escalations, loops that ran out, breaker trips, cost outliers, stuck tickets, refused inputs"]
    find --> dup{"Already an open issue for it?"}
    dup -->|"yes"| update["Updates its count"]
    dup -->|"no"| cap{"Daily cap of new issues reached?"}
    cap -->|"yes"| later["Waits for another day"]
    cap -->|"no"| issue["Opens a friction issue in the factory's repository"]
    issue --> fix["Factory-ops proposes a fix"]
    fix --> pr["Draft PR, risk:high, never loosens a brake"]
    pr --> merge["Daniel reviews and merges"]
    merge --> better["The factory runs on the fix"]
    better --> runs
```

The factory watches itself. Every stage run leaves an event: what ran, what it cost, how long it took
and how it ended. Once a day the **judge** reads the last week of those events. The judge is plain
code, not a model, so it can't be talked into anything.

It looks for friction that keeps coming back: a stage that keeps failing, the same kind of
escalation again and again, loops that run out, the circuit breaker tripping, runs that cost far
more than usual, tickets stuck in one status, and inputs the injection gate refused. Each finding
becomes one **friction issue** in the factory's own repository. It never opens a duplicate: if the
issue is already open, it only updates the count. It opens at most 3 new issues a day.

The **factory-ops** role proposes a fix for a friction issue as a draft, risk:high pull request.
(A friction issue doesn't enter the factory's own pipeline: the agents there can't read the run log, so
they can't say what caused it. Someone who can read the log looks first.) Factory-ops may never loosen a brake: a change to a
budget, a transition rule, a risk rule, a test or a check is refused in code, not just in its
instructions. The only way a fix reaches the running factory is Daniel reviewing and merging it.

## Where to go next

- [The architecture](ARCHITECTURE.md): the exact components, rules and limits.
- [The decisions](DECISIONS.md) and [the newer ones](decisions/), one file each: why each rule exists.
- [Security](SECURITY.md): the threat model and its controls.
- [Observability](OBSERVABILITY.md): events, traces, metrics and dashboards.

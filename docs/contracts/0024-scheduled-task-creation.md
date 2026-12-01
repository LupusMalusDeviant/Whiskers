# Contract 0024 — Creating scheduled tasks that the guardrails can run

Status: **Draft — 1 December 2026, waiting for the maintainer's acceptance.** Nothing in it is built yet.

Scope:
- **Protected areas:** none touched. The auth middleware, the OAuth whitelist, the mTLS/WireGuard layer and the
  docker-socket-proxy verb whitelist stay as they are.
- **Invariants touched:** INV-24 (unanalysable free text) and INV-59 (control plane), only for the arguments of
  `scheduler.create`. No rule gets weaker for any call that changes a host.

## Purpose

The user reported on 1 December 2026 that automations such as backups "are not saved". Two causes were verified in
the code. A third is known from reading the code only:

1. **A task that calls a trusted script cannot be created** (verified with a test through the real gateway).
   `scheduler.create` carries the task's `command`. `ProtectedResourceRule` analyses it as free text. A script called
   by its path is unanalysable, so the create is refused for everyone while anything is protected, and the safe
   default always protects `whiskers*`. Contract 0022 lets a listed script pass, but only where the resolver verified
   it: `MutationTargetResolver.HostAsync` → `TrustedScriptAsync` runs for `host.exec` alone
   (`Services/Mutations/MutationTargets.cs:319-320`). `scheduler.create` never gets `TrustedScript` set, so even a
   listed script is refused at create. Contract 0022 tested the *run* of such a task, never its creation.
2. **The runs of the four live tasks are all refused** (verified in the live alerts on 1 December 2026). Three call a
   script and one builds a value at run time (`$(…)`). Contract 0022 makes the three script tasks runnable once
   their scripts are listed. Listing them needs a second Admin while `RequireSecondApprover` is on (0022 D-1).
3. **A task's name is matched against the policy's patterns** (verified: `ScheduledTasksCreateDialogTests`, a Cleanup
   task named "Whiskers cleanup" is refused as a protected resource). The policy
   patterns apply to every argument (`BuiltInGuardrailRules.cs:191-208`). A task named "Whiskers Backup" therefore
   hits `whiskers*` and is refused for everyone, an Admin included. The control plane's own names already skip the
   task's name (`ControlPlaneResources.NamesApplyTo`); the policy's patterns do not.

## Decisions

### D1 — A trusted call at create (recommended: A)

- **A (recommended).** For `scheduler.create` with a `command`, the target resolver does what it does for `host.exec`:
  if the command is a trusted call for the task's server, it reads the script's hash on that server and pins it
  (contract 0022, point 4). The rules then see the call as analysable, exactly as for a run. A different or
  unreadable hash refuses the create with 0022's message. Every run is still decided and pinned again on its own.
- **B.** `scheduler.create` does not analyse the command for protected resources at all, because every run is
  decided again. It is simpler, but a task that can never run could then be saved, and the guardrail would hear
  about it only at night.

### D2 — The task's name is a label (recommended: A)

- **A (recommended).** For `scheduler.create` and `scheduler.update`, the policy's patterns do not apply to `name`.
  The name is a label shown on the page; it acts on nothing. `targetId`, `command` and every other argument stay
  matched as today.
- **B.** Leave it. A name that hits a pattern is refused, and the dialog says why (this is already the case since
  `fix/scheduler-refusals`).

### D3 — The scheduler.update path (recommended: same as D1)

If a later version adds editing a task's command, `scheduler.update` resolves a trusted call the same way as D1.
There is no edit today; the page can only create, switch on or off, take over and delete.

## Not changed

- What a trusted call is, the hash pinning at run, the second approver for additions (0022 D-1).
- Commands that build their value at run time (`$(date +%F)`) stay unanalysable. The GitLab backup task must move
  into a script, and that script into the trusted list.
- Who may create which task type (`SchedulerRequirementResolver.LevelFor`).

## Tests

- An Admin creates a `CustomCommand` task whose command is a trusted call with the right hash → saved.
- The same with a different hash, an unreadable hash, or the script listed for another server → refused with 0022's
  message, nothing saved.
- A trusted call plus `$(…)`, `; other`, or `> file` → refused at create.
- D2 A: a task named "Whiskers Backup" (Cleanup, ContainerRestart on `web`) is saved; a `targetId` of `whiskers-db`
  is still refused.
- An MCP key's `create_scheduled_task` follows the same rules as the page.

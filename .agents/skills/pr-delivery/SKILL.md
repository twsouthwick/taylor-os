---
name: pr-delivery
description: Take one piece of tracked work from branch to merged PR in this repo. Use in a delivery child session, or whenever you build, review-fix, or merge a PR here. Covers the one-round Copilot review, CI triage, syncing with main and the pinned squash merge.
---

# PR delivery

Each child session owns one PR for one tracking issue. Report to the orchestrator (the session that created you) only at milestones (PR opened, review addressed, merged) and when blocked.

## Build

1. Confirm the tracking issue number. If you don't have one, ask the orchestrator; don't start untracked work.
2. Implement the change in your worktree branch. Follow `.github/copilot-instructions.md`, including the build and test commands and the isolated test database for schema changes.
3. Validate with the smallest relevant commands, such as `dotnet build <project> --nologo`, targeted `dotnet test` filters, or `node --test <file>` and `npm run typecheck` for extensions.
4. Commit with the repository's Co-authored-by trailer and push.

## Open the PR

- Use `create_pull_request`. The body explains what changed and why, and references the issue: `Closes #N`, or `Part of #N` for partial work.
- Request **one** Copilot review: `gh pr edit <n> --add-reviewer @copilot`.

## One review round

- Wait for the Copilot review. If it errors with no content, re-request it **once**. If it errors again, report to the orchestrator instead of merging.
- Fix **all** valid findings in one commit. Reply to every thread saying what changed, or why a finding was declined, and resolve it with `reply_and_resolve_review_thread`.
- Don't request a second review. A fix that needs significant new design goes back to the orchestrator.

## CI

- Read failing logs with `gh run view <id> --log-failed`.
- Rerun transient failures once with `gh run rerun <id> --failed`. Examples: github.com connection refused during checkout, package or tarball download failures.
- Fix real failures. A flaky test you touched gets a deterministic fix, not a retry loop.

## Sync with main

- Use a normal merge of `origin/main` into the branch. Never rebase a pushed branch or force-push.
- When two PRs both add EF migrations, the one that merges second regenerates its migration so it sorts last.

## Merge

Merge when **all** of these hold:

- The single review round is addressed and every thread is resolved.
- All checks on the current head are green.
- The PR is mergeable.

Squash-merge pinned to the head you verified: `gh pr merge <n> --squash --match-head-commit <sha>`. GitHub auto-deletes the branch. If you delete one manually, check first that the remote head still equals the merged SHA.

Then check the tracking issue. If the PR said `Closes #N`, confirm it closed. If it said `Part of #N`, leave the issue open and comment with what merged and what remains; close it only when its full scope is done. Report the merge commit to the orchestrator.

## Tips

- On Windows PowerShell, wrap `gh` calls that can hang in `Start-Job` with `Wait-Job -Timeout`, and quote `--json` field lists.
- No deployments, no real-mailbox writes, and no PR assessment blocks unless the user asks.

# Claude Code Bootstrap

Before doing any work in this repository:

1. Read the root `AGENTS.md` in full and treat it as the project-wide operating contract.
2. Read the active `.agents/work-items/<work-item-id>/state.yaml` file in full.
3. Read `.agents/roles/<current_role>.md`, where `<current_role>` is taken from the active work item.
4. Read every file listed in the work item's `profiles` field, in listed order.
5. Read every file listed in the work item's `spec_refs` field before editing code or specifications.
6. Read every file listed in `documentation.affected_docs` that has not already been read.
7. Read the relevant code, tests, build configuration, ADRs, and evidence required by the active role and profiles.

Do not duplicate or override project rules in this file. If this file conflicts with `AGENTS.md`, follow `AGENTS.md` and record/report the conflict in the active work item.

Do not guess the active work item when multiple work items exist. Use the work item explicitly selected for the current task or the repository's documented selection mechanism.

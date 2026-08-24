# Claude Code Bootstrap

Before doing any work in this repository:

1. Read the root `AGENTS.md` in full and treat it as the project-wide operating contract.
2. Determine whether an active `.agents/work-items/<work-item-id>/state.yaml` exists for the user's requested change.
   - If it exists, read it in full.
   - If it does not exist, follow `AGENTS.md` Bootstrap Mode: inspect the repository and create a new work item from `.agents/work-items/_template/state.yaml` with `current_phase: specification` and `current_role: specification`.
3. Read `.agents/roles/<current_role>.md`, where `<current_role>` is taken from the active work item.
4. Read every profile explicitly listed in the work item's `profiles` field, in listed order.
   - `profiles: []` is valid and means the common workflow applies without technology-specific extensions.
   - If a listed profile file is missing, do not silently ignore it; follow the missing-profile rule in `AGENTS.md`.
5. Read every existing file listed in `spec_refs` before editing code or specifications.
   - During Bootstrap/Specification, planned missing normative documents may be created according to `documentation.action: create` before Specification handoff.
6. Read every existing file listed in `documentation.affected_docs` that has not already been read.
7. Read the relevant code, tests, build configuration, ADRs, and evidence required by the active role and profiles.

Do not duplicate or override project rules in this file. If this file conflicts with `AGENTS.md`, follow `AGENTS.md` and record/report the conflict in the active work item.

Do not guess the active work item when multiple work items already exist. Use the work item explicitly selected for the current task or the repository's documented selection mechanism. Creating a new work item is allowed only when the requested change does not already have an active work item and Bootstrap Mode applies.

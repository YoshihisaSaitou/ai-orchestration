create table if not exists routing_policy_deployments (
    id text primary key,
    scope_type text not null check (scope_type in ('global', 'project')),
    scope_id text not null,
    slot text not null check (slot in ('active', 'shadow')),
    policy_version_id text not null references routing_policy_versions(id) on delete restrict,
    activated_at text not null,
    deactivated_at text null,
    approved_by_ref text not null,
    reason text not null,
    metrics_snapshot_id text null
) strict;

create unique index if not exists ux_routing_policy_deployments_live_slot
    on routing_policy_deployments(scope_type, scope_id, slot)
    where deactivated_at is null;

create unique index if not exists ux_routing_decisions_active_run
    on routing_decisions(run_id)
    where decision_kind = 'active';

create trigger if not exists trg_routing_decisions_run_insert
before insert on routing_decisions
when not exists (select 1 from app_runs where id = new.run_id)
begin
    select raise(abort, 'routing decision run does not exist');
end;

create trigger if not exists trg_routing_decisions_selected_candidate_update
before update of selected_candidate_id on routing_decisions
when new.selected_candidate_id is not null
 and not exists (
    select 1 from routing_candidates
    where id = new.selected_candidate_id and decision_id = new.id
 )
begin
    select raise(abort, 'selected routing candidate does not belong to decision');
end;

create trigger if not exists trg_app_runs_routing_decision_update
before update of routing_decision_id, route on app_runs
when new.routing_decision_id is not null
 and not exists (
    select 1
    from routing_decisions d
    join routing_candidates c on c.id = d.selected_candidate_id
    where d.id = new.routing_decision_id
      and d.run_id = new.id
      and c.route = new.route
 )
begin
    select raise(abort, 'run routing decision and route do not match');
end;

insert into routing_feature_schemas(
    id, schema_key, version, json_schema, content_hash, status, created_at)
values (
    'rfs_complexity_v1',
    'complexity-routing',
    'complexity-routing-v1',
    '{"schema_version":1,"features":[{"name":"task_count_score","min":0,"max":3,"missing":"max"},{"name":"tool_dependency_score","min":0,"max":2,"missing":"max"},{"name":"domain_breadth_score","min":0,"max":2,"missing":"max"},{"name":"verification_score","min":0,"max":2,"missing":"max"},{"name":"risk_score","min":0,"max":4,"missing":"max"},{"name":"context_size_score","min":0,"max":2,"missing":"max"}]}',
    'sha256:8d29af5c856f27729c04c525f2a467932c1c5c4446f4320522aa5239b00a9c11',
    'active',
    '2026-08-26T00:00:00.0000000+00:00')
on conflict do nothing;

insert into routing_policy_versions(
    id, policy_key, version, policy_type, feature_schema_id, config, content_hash, status, created_at)
values (
    'rpv_deterministic_v1',
    'deterministic-routing',
    'deterministic-routing-v1',
    'deterministic',
    'rfs_complexity_v1',
    '{"schema_version":1,"simple_max":3,"standard_max":7,"missing_feature_behavior":"conservative_max","tie_break":"base_score_desc_candidate_key_asc","fallback":"higher_complexity_only"}',
    'sha256:bb020d9547d11c4f0bd2dadc92c4f0a332afd2d08a71b3a2a2ec42da106f2983',
    'active',
    '2026-08-26T00:00:00.0000000+00:00')
on conflict do nothing;

insert into routing_policy_deployments(
    id, scope_type, scope_id, slot, policy_version_id, activated_at,
    deactivated_at, approved_by_ref, reason, metrics_snapshot_id)
values (
    'rpd_global_active_v1', 'global', 'global', 'active', 'rpv_deterministic_v1',
    '2026-08-26T00:00:00.0000000+00:00', null, 'builtin_release_policy',
    'Built-in deterministic MVP routing policy.', null)
on conflict do nothing;

insert into app_schema_migrations(migration_id, applied_at)
values ('006_routing_decision_execution', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
on conflict (migration_id) do nothing;

pragma user_version = 6;

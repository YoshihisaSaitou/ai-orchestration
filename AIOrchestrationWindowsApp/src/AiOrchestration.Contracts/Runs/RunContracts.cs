using System.Text.Json.Serialization;

namespace AiOrchestration.Contracts.Runs;

public sealed record RunAcceptedResponseV1(
    [property: JsonPropertyName("message_id")] string MessageId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("events_url")] string EventsUrl,
    [property: JsonPropertyName("branch_id")] string BranchId,
    [property: JsonPropertyName("chat_version")] long ChatVersion);

public sealed record RunFailureV1(string Role, string Code, string? AgentName = null, int? AttemptNumber = null,
    [property: JsonPropertyName("modelName"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ModelName = null);

// Absent means legacy. An explicit null filename means no session was identified.
public sealed record GenerationModelV1([property: JsonPropertyName("fileName")] string? FileName)
{
    public static bool ValidFileName(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 255
        && name is not ("." or "..") && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && !name.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '\u2028' or '\u2029');

    public void Validate()
    {
        if (FileName != null && !ValidFileName(FileName))
            throw new ArgumentException("Invalid generation model filename.");
    }
}

public sealed record RunSnapshotResponseV1(
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("project_id")] string ProjectId,
    [property: JsonPropertyName("chat_id")] string ChatId,
    [property: JsonPropertyName("branch_id")] string BranchId,
    [property: JsonPropertyName("request_message_id")] string RequestMessageId,
    [property: JsonPropertyName("system_prompt_version_id")] string? SystemPromptVersionId,
    [property: JsonPropertyName("reasoning_mode")] string ReasoningMode,
    [property: JsonPropertyName("execution_profile")] string ExecutionProfile,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("completion_reason")] string? CompletionReason,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt,
    [property: JsonPropertyName("version")] long Version,
    [property: JsonPropertyName("failure"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RunFailureV1? Failure = null);

public sealed record RunEventV1(
    long Sequence,
    string EventType,
    string Data);

public sealed record WorkerLeaseRequestV1(
    [property: JsonPropertyName("worker_id")] string WorkerId,
    [property: JsonPropertyName("lease_duration_seconds")] int LeaseDurationSeconds,
    [property: JsonPropertyName("work_types")] IReadOnlyList<string>? WorkTypes = null,
    [property: JsonPropertyName("supports_role_models")] bool SupportsRoleModels = false,
    [property: JsonPropertyName("supports_agent_selection")] bool SupportsAgentSelection = false,
    [property: JsonPropertyName("supports_user_agents")] bool SupportsUserAgents = false);

public sealed record WorkerAcquireResponseV1(
    [property: JsonPropertyName("work_item")] WorkerWorkItemV1? WorkItem);

public sealed record WorkerWorkItemV1(
    [property: JsonPropertyName("work_item_id")] string WorkItemId,
    [property: JsonPropertyName("work_type")] string WorkType,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("payload")] System.Text.Json.JsonElement Payload,
    [property: JsonPropertyName("attempt_count")] int AttemptCount,
    [property: JsonPropertyName("max_attempts")] int MaxAttempts,
    [property: JsonPropertyName("lease_expires_at")] DateTimeOffset LeaseExpiresAt,
    [property: JsonPropertyName("run_state")] string RunState,
    [property: JsonPropertyName("run_version")] long RunVersion,
    [property: JsonPropertyName("role_models"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Models.RoleModelsV1? RoleModels = null);

public sealed record WorkerRoutingRequestV1(
    [property: JsonPropertyName("worker_id")] string WorkerId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("expected_run_version")] long ExpectedRunVersion);

public sealed record WorkerRoutingDecisionRequestV1(
    [property: JsonPropertyName("worker_id")] string WorkerId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("expected_run_version")] long ExpectedRunVersion);

public sealed record WorkerRoutingDecisionResponseV1(
    [property: JsonPropertyName("decision_id")] string DecisionId,
    [property: JsonPropertyName("policy_version")] string PolicyVersion,
    [property: JsonPropertyName("feature_schema_version")] string FeatureSchemaVersion,
    [property: JsonPropertyName("selected_candidate_key")] string SelectedCandidateKey,
    [property: JsonPropertyName("route")] string Route,
    [property: JsonPropertyName("reason_codes")] IReadOnlyList<string> ReasonCodes,
    [property: JsonPropertyName("run_state")] string RunState,
    [property: JsonPropertyName("run_version")] long RunVersion);

public sealed record WorkerPlanTaskRequestV1(
    [property: JsonPropertyName("task_key")] string TaskKey,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("objective")] string Objective,
    [property: JsonPropertyName("dependencies")] IReadOnlyList<string> Dependencies,
    [property: JsonPropertyName("required_capabilities")] IReadOnlyList<string> RequiredCapabilities,
    [property: JsonPropertyName("acceptance_criteria")] IReadOnlyList<string> AcceptanceCriteria,
    [property: JsonPropertyName("risk_level")] string RiskLevel,
    [property: JsonPropertyName("max_attempts")] int MaxAttempts);

public sealed record WorkerPlanCommitRequestV1(
    [property: JsonPropertyName("worker_id")] string WorkerId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("expected_run_version")] long ExpectedRunVersion,
    [property: JsonPropertyName("plan_schema_version")] string PlanSchemaVersion,
    [property: JsonPropertyName("tasks")] IReadOnlyList<WorkerPlanTaskRequestV1> Tasks);

public sealed record WorkerPlanTaskResponseV1(
    [property: JsonPropertyName("task_id")] string TaskId,
    [property: JsonPropertyName("task_key")] string TaskKey,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("dependencies")] IReadOnlyList<string> Dependencies);

public sealed record WorkerPlanCommitResponseV1(
    [property: JsonPropertyName("plan_id")] string PlanId,
    [property: JsonPropertyName("plan_schema_version")] string PlanSchemaVersion,
    [property: JsonPropertyName("content_hash")] string ContentHash,
    [property: JsonPropertyName("run_state")] string RunState,
    [property: JsonPropertyName("run_version")] long RunVersion,
    [property: JsonPropertyName("tasks")] IReadOnlyList<WorkerPlanTaskResponseV1> Tasks);

public sealed record WorkerPlannerContextRequestV1(
    [property: JsonPropertyName("worker_id")] string WorkerId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("expected_run_version")] long ExpectedRunVersion,
    [property: JsonPropertyName("context_schema_version")] string ContextSchemaVersion);

public sealed record WorkerPlannerContextResponseV1(
    [property: JsonPropertyName("context_schema_version")] string ContextSchemaVersion,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("run_version")] long RunVersion,
    [property: JsonPropertyName("request_text")] string RequestText,
    [property: JsonPropertyName("reasoning_mode")] string ReasoningMode);

public sealed record WorkerPlanFailureRequestV1(
    [property: JsonPropertyName("worker_id")] string WorkerId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("expected_run_version")] long ExpectedRunVersion,
    [property: JsonPropertyName("result_schema_version")] string ResultSchemaVersion,
    [property: JsonPropertyName("error_code")] string ErrorCode,
    [property: JsonPropertyName("generation_model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GenerationModelV1? GenerationModel = null);

public sealed record WorkerPlanFailureResponseV1(
    [property: JsonPropertyName("run_state")] string RunState,
    [property: JsonPropertyName("run_version")] long RunVersion,
    [property: JsonPropertyName("work_item_state")] string WorkItemState,
    [property: JsonPropertyName("error_code")] string ErrorCode);

public sealed record WorkerTaskAcquireRequestV1(
    [property: JsonPropertyName("worker_id")] string WorkerId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("expected_run_version")] long ExpectedRunVersion);

public sealed record WorkerTaskAttemptV1(
    [property: JsonPropertyName("attempt_id")] string AttemptId,
    [property: JsonPropertyName("task_id")] string TaskId,
    [property: JsonPropertyName("task_key")] string TaskKey,
    [property: JsonPropertyName("attempt_number")] int AttemptNumber,
    [property: JsonPropertyName("task_state")] string TaskState,
    [property: JsonPropertyName("task_version")] long TaskVersion,
    [property: JsonPropertyName("lease_expires_at")] DateTimeOffset LeaseExpiresAt,
    [property: JsonPropertyName("task_type")] string? TaskType = null,
    [property: JsonPropertyName("objective")] string? Objective = null,
    [property: JsonPropertyName("acceptance_criteria")] IReadOnlyList<string>? AcceptanceCriteria = null,
    [property: JsonPropertyName("reasoning_mode")] string? ReasoningMode = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Rag.RagContextV1? Rag { get; init; }
}

public sealed record WorkerTaskAcquireResponseV1(
    [property: JsonPropertyName("run_state")] string RunState,
    [property: JsonPropertyName("run_version")] long RunVersion,
    [property: JsonPropertyName("task_attempt")] WorkerTaskAttemptV1? TaskAttempt);

public sealed record WorkerTaskCompleteRequestV1(
    [property: JsonPropertyName("worker_id")] string WorkerId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("task_id")] string TaskId,
    [property: JsonPropertyName("expected_run_version")] long ExpectedRunVersion,
    [property: JsonPropertyName("expected_task_version")] long ExpectedTaskVersion,
    [property: JsonPropertyName("result_schema_version")] string ResultSchemaVersion,
    [property: JsonPropertyName("outcome")] string Outcome,
    [property: JsonPropertyName("result_code")] string? ResultCode,
    [property: JsonPropertyName("error_code")] string? ErrorCode,
    [property: JsonPropertyName("runtime_model_id")] string? RuntimeModelId = null,
    [property: JsonPropertyName("prompt_template_version")] string? PromptTemplateVersion = null,
    [property: JsonPropertyName("public_output")] string? PublicOutput = null,
    [property: JsonPropertyName("finish_reason")] string? FinishReason = null,
    [property: JsonPropertyName("usage")] WorkerTaskUsageV1? Usage = null,
    [property: JsonPropertyName("failed_role"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FailedRole = null,
    [property: JsonPropertyName("generation_model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GenerationModelV1? GenerationModel = null);

public sealed record WorkerTaskUsageV1(
    [property: JsonPropertyName("input_tokens")] int InputTokens,
    [property: JsonPropertyName("output_tokens")] int OutputTokens,
    [property: JsonPropertyName("total_tokens")] int TotalTokens);

public sealed record WorkerTaskCompleteResponseV1(
    [property: JsonPropertyName("attempt_id")] string AttemptId,
    [property: JsonPropertyName("attempt_number")] int AttemptNumber,
    [property: JsonPropertyName("attempt_state")] string AttemptState,
    [property: JsonPropertyName("task_id")] string TaskId,
    [property: JsonPropertyName("task_state")] string TaskState,
    [property: JsonPropertyName("task_version")] long TaskVersion,
    [property: JsonPropertyName("completion_hash")] string CompletionHash,
    [property: JsonPropertyName("newly_ready_task_ids")] IReadOnlyList<string> NewlyReadyTaskIds,
    [property: JsonPropertyName("public_output_hash")] string? PublicOutputHash = null,
    [property: JsonPropertyName("failed_role"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FailedRole = null,
    [property: JsonPropertyName("generation_model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GenerationModelV1? GenerationModel = null);

public sealed record WorkerRunOutcomeRequestV1(
    [property: JsonPropertyName("worker_id")] string WorkerId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("expected_run_version")] long ExpectedRunVersion,
    [property: JsonPropertyName("outcome_schema_version")] string OutcomeSchemaVersion);

public sealed record WorkerRunOutcomeResponseV1(
    [property: JsonPropertyName("run_state")] string RunState,
    [property: JsonPropertyName("run_version")] long RunVersion,
    [property: JsonPropertyName("work_item_state")] string WorkItemState,
    [property: JsonPropertyName("outcome_hash")] string OutcomeHash,
    [property: JsonPropertyName("answer_candidate_id")] string? AnswerCandidateId,
    [property: JsonPropertyName("answer_candidate_output_hash")] string? AnswerCandidateOutputHash);

public sealed record WorkerCriticContextRequestV1(
    [property: JsonPropertyName("worker_id")] string WorkerId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("expected_run_version")] long ExpectedRunVersion,
    [property: JsonPropertyName("context_schema_version")] string ContextSchemaVersion);

public sealed record WorkerCriticRequirementV1(
    [property: JsonPropertyName("task_key")] string TaskKey,
    [property: JsonPropertyName("objective")] string Objective,
    [property: JsonPropertyName("acceptance_criteria")] IReadOnlyList<string> AcceptanceCriteria);

public sealed record WorkerCriticContextResponseV1(
    [property: JsonPropertyName("context_schema_version")] string ContextSchemaVersion,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("run_version")] long RunVersion,
    [property: JsonPropertyName("answer_candidate_id")] string AnswerCandidateId,
    [property: JsonPropertyName("answer_candidate_output_hash")] string AnswerCandidateOutputHash,
    [property: JsonPropertyName("request_text")] string RequestText,
    [property: JsonPropertyName("candidate_text")] string CandidateText,
    [property: JsonPropertyName("requirements")] IReadOnlyList<WorkerCriticRequirementV1> Requirements,
    [property: JsonPropertyName("revision_count")] int RevisionCount,
    [property: JsonPropertyName("max_revisions")] int MaxRevisions)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Rag.RagContextV1? Rag { get; init; }
}

public sealed record WorkerCriticFindingV1(
    [property: JsonPropertyName("finding_key")] string FindingKey,
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("evidence_gap")] bool EvidenceGap,
    [property: JsonPropertyName("revision_instruction")] string? RevisionInstruction = null);

public sealed record WorkerCriticResultRequestV1(
    [property: JsonPropertyName("worker_id")] string WorkerId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("expected_run_version")] long ExpectedRunVersion,
    [property: JsonPropertyName("answer_candidate_id")] string AnswerCandidateId,
    [property: JsonPropertyName("answer_candidate_output_hash")] string AnswerCandidateOutputHash,
    [property: JsonPropertyName("result_schema_version")] string ResultSchemaVersion,
    [property: JsonPropertyName("decision")] string Decision,
    [property: JsonPropertyName("findings")] IReadOnlyList<WorkerCriticFindingV1> Findings,
    [property: JsonPropertyName("generation_model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GenerationModelV1? GenerationModel = null);

public sealed record WorkerCriticResultResponseV1(
    [property: JsonPropertyName("review_id")] string ReviewId,
    [property: JsonPropertyName("review_hash")] string ReviewHash,
    [property: JsonPropertyName("decision")] string Decision,
    [property: JsonPropertyName("run_state")] string RunState,
    [property: JsonPropertyName("run_version")] long RunVersion,
    [property: JsonPropertyName("revision_count")] int RevisionCount,
    [property: JsonPropertyName("work_item_state")] string WorkItemState,
    [property: JsonPropertyName("next_work_item_id")] string? NextWorkItemId,
    [property: JsonPropertyName("next_work_type")] string? NextWorkType,
    [property: JsonPropertyName("completion_reason")] string? CompletionReason);

public sealed record WorkerCriticFailureRequestV1(
    [property: JsonPropertyName("worker_id")] string WorkerId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("expected_run_version")] long ExpectedRunVersion,
    [property: JsonPropertyName("result_schema_version")] string ResultSchemaVersion,
    [property: JsonPropertyName("error_code")] string ErrorCode,
    [property: JsonPropertyName("generation_model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GenerationModelV1? GenerationModel = null);

public sealed record WorkerCriticFailureResponseV1(
    [property: JsonPropertyName("run_state")] string RunState,
    [property: JsonPropertyName("run_version")] long RunVersion,
    [property: JsonPropertyName("work_item_state")] string WorkItemState,
    [property: JsonPropertyName("error_code")] string ErrorCode);

public sealed record WorkerVerifierContextRequestV1(
    [property: JsonPropertyName("worker_id")] string WorkerId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("expected_run_version")] long ExpectedRunVersion,
    [property: JsonPropertyName("context_schema_version")] string ContextSchemaVersion);

public sealed record WorkerVerifierContextResponseV1(
    [property: JsonPropertyName("context_schema_version")] string ContextSchemaVersion,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("run_version")] long RunVersion,
    [property: JsonPropertyName("answer_candidate_id")] string AnswerCandidateId,
    [property: JsonPropertyName("answer_candidate_output_hash")] string AnswerCandidateOutputHash,
    [property: JsonPropertyName("candidate_text")] string CandidateText,
    [property: JsonPropertyName("source_review_id")] string? SourceReviewId);

public sealed record WorkerVerificationClaimV1(
    [property: JsonPropertyName("claim_key")] string ClaimKey,
    [property: JsonPropertyName("claim_text")] string ClaimText,
    [property: JsonPropertyName("claim_type")] string ClaimType,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("observed")] string? Observed);

public sealed record WorkerVerifierResultRequestV1(
    [property: JsonPropertyName("worker_id")] string WorkerId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("expected_run_version")] long ExpectedRunVersion,
    [property: JsonPropertyName("answer_candidate_id")] string AnswerCandidateId,
    [property: JsonPropertyName("answer_candidate_output_hash")] string AnswerCandidateOutputHash,
    [property: JsonPropertyName("result_schema_version")] string ResultSchemaVersion,
    [property: JsonPropertyName("verifier_version")] string VerifierVersion,
    [property: JsonPropertyName("claims")] IReadOnlyList<WorkerVerificationClaimV1> Claims);

public sealed record WorkerVerifierResultResponseV1(
    [property: JsonPropertyName("verification_batch_id")] string VerificationBatchId,
    [property: JsonPropertyName("verification_hash")] string VerificationHash,
    [property: JsonPropertyName("run_state")] string RunState,
    [property: JsonPropertyName("run_version")] long RunVersion,
    [property: JsonPropertyName("work_item_state")] string WorkItemState,
    [property: JsonPropertyName("next_work_item_id")] string? NextWorkItemId,
    [property: JsonPropertyName("next_work_type")] string? NextWorkType,
    [property: JsonPropertyName("status_counts")] IReadOnlyDictionary<string, int> StatusCounts);

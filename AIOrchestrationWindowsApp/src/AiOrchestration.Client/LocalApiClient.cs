using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AiOrchestration.Contracts.Api;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Contracts.Operations;
using AiOrchestration.Contracts.Runs;

namespace AiOrchestration.Client;

public sealed record LocalApiResponse<T>(T Value, long? Version, string? CorrelationId);

public sealed class LocalApiException(HttpStatusCode statusCode, ApiErrorV1 error) : Exception(error.Message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;

    public ApiErrorV1 Error { get; } = error;
}

public interface ILocalApiClient
{
    Task<LocalApiResponse<MessageActionResultV1>> ChangeMessagesAsync(string chatId, long version,
        string messageId, bool fork, string key, CancellationToken token);

    Task<LocalApiResponse<ProjectResponseV1>> CreateProjectAsync(
        CreateProjectRequestV1 request,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<LocalApiResponse<ChatResponseV1>> CreateChatAsync(
        string projectId,
        CreateChatRequestV1 request,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<LocalApiResponse<ChatHistoryPageV1>> ListHistoryAsync(string? cursor, CancellationToken cancellationToken = default);

    Task<LocalApiResponse<ChatRunContextV1>> GetChatRunContextAsync(string chatId, CancellationToken cancellationToken = default);

    Task<LocalApiResponse<ChatResponseV1>> GetChatAsync(
        string chatId,
        CancellationToken cancellationToken = default);

    Task<LocalApiResponse<ChatFolderListResponseV1>> ListChatFoldersAsync(
        string projectId,
        CancellationToken cancellationToken = default);

    Task<LocalApiResponse<ChatFolderResponseV1>> CreateChatFolderAsync(
        string projectId,
        CreateChatFolderRequestV1 request,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<LocalApiResponse<ChatFolderResponseV1>> UpdateChatFolderAsync(
        string folderId,
        long expectedVersion,
        UpdateChatFolderRequestV1 request,
        CancellationToken cancellationToken = default);

    Task<LocalApiResponse<ChatFolderResponseV1>> DeleteChatFolderAsync(
        string folderId,
        long expectedVersion,
        CancellationToken cancellationToken = default);

    Task<LocalApiResponse<ChatResponseV1>> RenameChatAsync(string id, long version, string title, CancellationToken token);
    Task<LocalApiResponse<bool>> MoveChatsAsync(string projectId, MoveChatsRequestV1 request, string key, CancellationToken token);
    Task<LocalApiResponse<bool>> DeleteChatAsync(string id, long version, CancellationToken token);

    Task<LocalApiResponse<ChatResponseV1>> MoveChatAsync(
        string chatId,
        long expectedVersion,
        MoveChatRequestV1 request,
        CancellationToken cancellationToken = default);

    Task<LocalApiResponse<SystemPromptVersionResponseV1>> AddSystemPromptAsync(
        string chatId,
        long expectedVersion,
        CreateSystemPromptVersionRequestV1 request,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<LocalApiResponse<RunAcceptedResponseV1>> AppendMessageAsync(
        string chatId,
        long expectedVersion,
        AppendMessageRequestV1 request,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<LocalApiResponse<RunAcceptedResponseV1>> EditMessageAsync(
        string messageId,
        long expectedVersion,
        EditMessageRequestV1 request,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<LocalApiResponse<RunAcceptedResponseV1>> RegenerateMessageAsync(
        string messageId,
        long expectedVersion,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<LocalApiResponse<RunAcceptedResponseV1>> RegenerateMessageAsync(
        string messageId,
        long expectedVersion,
        RegenerateMessageRequestV1 request,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<LocalApiResponse<RunSnapshotResponseV1>> GetRunAsync(
        string runId,
        CancellationToken cancellationToken = default);

    Task<LocalApiResponse<RunSnapshotResponseV1>> CancelRunAsync(
        string runId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<RunEventV1> WatchRunEventsAsync(
        string runId,
        long afterSequence = 0,
        CancellationToken cancellationToken = default);

    Task<LocalApiResponse<ApplicationLogPageV1>> QueryLogsAsync(
        ApplicationLogQueryV1 query,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<ApplicationLogRecordV1> WatchLogEventsAsync(
        ApplicationLogQueryV1 query,
        CancellationToken cancellationToken = default);
}

public sealed partial class LocalApiClient(HttpClient httpClient, Uri baseAddress, string sessionToken) : ILocalApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly Uri _baseAddress = ValidateBaseAddress(baseAddress);
    private readonly string _sessionToken = string.IsNullOrWhiteSpace(sessionToken)
        ? throw new ArgumentException("A Local Host session token is required.", nameof(sessionToken))
        : sessionToken;

    public Task<LocalApiResponse<ProjectResponseV1>> CreateProjectAsync(
        CreateProjectRequestV1 request,
        string idempotencyKey,
        CancellationToken cancellationToken = default) =>
        SendAsync<ProjectResponseV1>(
            HttpMethod.Post,
            "projects",
            request,
            idempotencyKey,
            null,
            cancellationToken);

    public Task<LocalApiResponse<ChatResponseV1>> CreateChatAsync(
        string projectId,
        CreateChatRequestV1 request,
        string idempotencyKey,
        CancellationToken cancellationToken = default) =>
        SendAsync<ChatResponseV1>(
            HttpMethod.Post,
            $"projects/{Escape(projectId)}/chats",
            request,
            idempotencyKey,
            null,
            cancellationToken);

    public Task<LocalApiResponse<ChatHistoryPageV1>> ListHistoryAsync(string? cursor, CancellationToken cancellationToken = default) =>
        SendAsync<ChatHistoryPageV1>(HttpMethod.Get, cursor is null ? "chats" : $"chats?cursor={Escape(cursor)}",
            null, null, null, cancellationToken);

    public Task<LocalApiResponse<ChatRunContextV1>> GetChatRunContextAsync(string chatId, CancellationToken cancellationToken = default) =>
        SendAsync<ChatRunContextV1>(HttpMethod.Get, $"chats/{Escape(chatId)}/current-run",
            null, null, null, cancellationToken);

    public Task<LocalApiResponse<ChatResponseV1>> GetChatAsync(
        string chatId,
        CancellationToken cancellationToken = default) =>
        SendAsync<ChatResponseV1>(
            HttpMethod.Get,
            $"chats/{Escape(chatId)}",
            null,
            null,
            null,
            cancellationToken);

    public Task<LocalApiResponse<ChatFolderListResponseV1>> ListChatFoldersAsync(
        string projectId,
        CancellationToken cancellationToken = default) =>
        SendAsync<ChatFolderListResponseV1>(
            HttpMethod.Get,
            $"projects/{Escape(projectId)}/chat-folders",
            null,
            null,
            null,
            cancellationToken);

    public Task<LocalApiResponse<ChatFolderResponseV1>> CreateChatFolderAsync(
        string projectId,
        CreateChatFolderRequestV1 request,
        string idempotencyKey,
        CancellationToken cancellationToken = default) =>
        SendAsync<ChatFolderResponseV1>(
            HttpMethod.Post,
            $"projects/{Escape(projectId)}/chat-folders",
            request,
            idempotencyKey,
            null,
            cancellationToken);

    public Task<LocalApiResponse<ChatFolderResponseV1>> UpdateChatFolderAsync(
        string folderId,
        long expectedVersion,
        UpdateChatFolderRequestV1 request,
        CancellationToken cancellationToken = default) =>
        SendAsync<ChatFolderResponseV1>(
            HttpMethod.Patch,
            $"chat-folders/{Escape(folderId)}",
            request,
            null,
            expectedVersion,
            cancellationToken);

    public Task<LocalApiResponse<ChatFolderResponseV1>> DeleteChatFolderAsync(
        string folderId,
        long expectedVersion,
        CancellationToken cancellationToken = default) =>
        SendAsync<ChatFolderResponseV1>(
            HttpMethod.Delete,
            $"chat-folders/{Escape(folderId)}",
            null,
            null,
            expectedVersion,
            cancellationToken);

    public Task<LocalApiResponse<MessageActionResultV1>> ChangeMessagesAsync(string chatId, long version,
        string messageId, bool fork, string key, CancellationToken token) =>
        SendAsync<MessageActionResultV1>(HttpMethod.Post, $"chats/{Escape(chatId)}/{(fork ? "forks" : "message-removals")}",
            new MessageActionRequestV1(messageId), key, version, token);

    public Task<LocalApiResponse<ChatResponseV1>> RenameChatAsync(string id, long version, string title, CancellationToken token) =>
        SendAsync<ChatResponseV1>(HttpMethod.Put, $"chats/{Escape(id)}/title", new CreateChatRequestV1(title), null, version, token);

    public Task<LocalApiResponse<bool>> MoveChatsAsync(string projectId, MoveChatsRequestV1 request, string key, CancellationToken token) =>
        SendAsync<bool>(HttpMethod.Post, $"projects/{Escape(projectId)}/chats/move", request, key, null, token);

    public Task<LocalApiResponse<bool>> DeleteChatAsync(string id, long version, CancellationToken token) =>
        SendAsync<bool>(HttpMethod.Delete, $"chats/{Escape(id)}", null, null, version, token);

    public Task<LocalApiResponse<ChatResponseV1>> MoveChatAsync(
        string chatId,
        long expectedVersion,
        MoveChatRequestV1 request,
        CancellationToken cancellationToken = default) =>
        SendAsync<ChatResponseV1>(
            HttpMethod.Patch,
            $"chats/{Escape(chatId)}",
            request,
            null,
            expectedVersion,
            cancellationToken);

    public Task<LocalApiResponse<SystemPromptVersionResponseV1>> AddSystemPromptAsync(
        string chatId,
        long expectedVersion,
        CreateSystemPromptVersionRequestV1 request,
        string idempotencyKey,
        CancellationToken cancellationToken = default) =>
        SendAsync<SystemPromptVersionResponseV1>(
            HttpMethod.Post,
            $"chats/{Escape(chatId)}/system-prompts",
            request,
            idempotencyKey,
            expectedVersion,
            cancellationToken);

    public Task<LocalApiResponse<RunAcceptedResponseV1>> AppendMessageAsync(
        string chatId,
        long expectedVersion,
        AppendMessageRequestV1 request,
        string idempotencyKey,
        CancellationToken cancellationToken = default) =>
        SendAsync<RunAcceptedResponseV1>(
            HttpMethod.Post,
            $"chats/{Escape(chatId)}/messages",
            request,
            idempotencyKey,
            expectedVersion,
            cancellationToken);

    public Task<LocalApiResponse<RunAcceptedResponseV1>> EditMessageAsync(
        string messageId,
        long expectedVersion,
        EditMessageRequestV1 request,
        string idempotencyKey,
        CancellationToken cancellationToken = default) =>
        SendAsync<RunAcceptedResponseV1>(
            HttpMethod.Post,
            $"messages/{Escape(messageId)}/edits",
            request,
            idempotencyKey,
            expectedVersion,
            cancellationToken);

    public Task<LocalApiResponse<RunAcceptedResponseV1>> RegenerateMessageAsync(
        string messageId,
        long expectedVersion,
        string idempotencyKey,
        CancellationToken cancellationToken = default) =>
        RegenerateMessageAsync(
            messageId,
            expectedVersion,
            new RegenerateMessageRequestV1(),
            idempotencyKey,
            cancellationToken);

    public Task<LocalApiResponse<RunAcceptedResponseV1>> RegenerateMessageAsync(
        string messageId,
        long expectedVersion,
        RegenerateMessageRequestV1 request,
        string idempotencyKey,
        CancellationToken cancellationToken = default) =>
        SendAsync<RunAcceptedResponseV1>(
            HttpMethod.Post,
            $"messages/{Escape(messageId)}/regenerations",
            request,
            idempotencyKey,
            expectedVersion,
            cancellationToken);

    public Task<LocalApiResponse<RunSnapshotResponseV1>> GetRunAsync(
        string runId,
        CancellationToken cancellationToken = default) =>
        SendAsync<RunSnapshotResponseV1>(
            HttpMethod.Get,
            $"runs/{Escape(runId)}",
            null,
            null,
            null,
            cancellationToken);

    public Task<LocalApiResponse<RunSnapshotResponseV1>> CancelRunAsync(
        string runId,
        string idempotencyKey,
        CancellationToken cancellationToken = default) =>
        SendAsync<RunSnapshotResponseV1>(
            HttpMethod.Post,
            $"runs/{Escape(runId)}/cancel",
            null,
            idempotencyKey,
            null,
            cancellationToken);

    public Task<LocalApiResponse<WorkerAcquireResponseV1>> AcquireWorkerWorkAsync(
        WorkerLeaseRequestV1 request,
        CancellationToken cancellationToken = default) =>
        SendAsync<WorkerAcquireResponseV1>(
            HttpMethod.Post,
            "worker/work-items/acquire",
            request,
            null,
            null,
            cancellationToken);

    public Task<LocalApiResponse<WorkerWorkItemV1>> RenewWorkerLeaseAsync(
        string workItemId,
        WorkerLeaseRequestV1 request,
        CancellationToken cancellationToken = default) =>
        SendAsync<WorkerWorkItemV1>(
            HttpMethod.Post,
            $"worker/work-items/{Escape(workItemId)}/lease",
            request,
            null,
            null,
            cancellationToken);

    public Task<LocalApiResponse<RunSnapshotResponseV1>> StartWorkerRoutingAsync(
        string workItemId,
        WorkerRoutingRequestV1 request,
        CancellationToken cancellationToken = default) =>
        SendAsync<RunSnapshotResponseV1>(
            HttpMethod.Post,
            $"worker/work-items/{Escape(workItemId)}/routing",
            request,
            null,
            null,
            cancellationToken);

    public Task<LocalApiResponse<WorkerRoutingDecisionResponseV1>> DecideWorkerRoutingAsync(
        string workItemId,
        WorkerRoutingDecisionRequestV1 request,
        CancellationToken cancellationToken = default) =>
        SendAsync<WorkerRoutingDecisionResponseV1>(
            HttpMethod.Post,
            $"worker/work-items/{Escape(workItemId)}/routing/decision",
            request,
            null,
            null,
            cancellationToken);

    public Task<LocalApiResponse<WorkerPlanCommitResponseV1>> CommitWorkerPlanAsync(
        string workItemId,
        WorkerPlanCommitRequestV1 request,
        CancellationToken cancellationToken = default) =>
        SendAsync<WorkerPlanCommitResponseV1>(
            HttpMethod.Post,
            $"worker/work-items/{Escape(workItemId)}/plan",
            request,
            null,
            null,
            cancellationToken);

    public Task<LocalApiResponse<WorkerPlannerContextResponseV1>> GetWorkerPlannerContextAsync(
        string workItemId,
        WorkerPlannerContextRequestV1 request,
        CancellationToken cancellationToken = default) =>
        SendAsync<WorkerPlannerContextResponseV1>(
            HttpMethod.Post,
            $"worker/work-items/{Escape(workItemId)}/planner/context",
            request,
            null,
            null,
            cancellationToken);

    public Task<LocalApiResponse<WorkerPlanFailureResponseV1>> CommitWorkerPlanFailureAsync(
        string workItemId,
        WorkerPlanFailureRequestV1 request,
        CancellationToken cancellationToken = default) =>
        SendAsync<WorkerPlanFailureResponseV1>(
            HttpMethod.Post,
            $"worker/work-items/{Escape(workItemId)}/plan/failure",
            request,
            null,
            null,
            cancellationToken);

    public Task<LocalApiResponse<WorkerTaskAcquireResponseV1>> AcquireWorkerTaskAsync(
        string workItemId,
        WorkerTaskAcquireRequestV1 request,
        CancellationToken cancellationToken = default) =>
        SendAsync<WorkerTaskAcquireResponseV1>(
            HttpMethod.Post,
            $"worker/work-items/{Escape(workItemId)}/tasks/acquire",
            request,
            null,
            null,
            cancellationToken);

    public Task<LocalApiResponse<WorkerTaskCompleteResponseV1>> CompleteWorkerTaskAsync(
        string workItemId,
        string attemptId,
        WorkerTaskCompleteRequestV1 request,
        CancellationToken cancellationToken = default) =>
        SendAsync<WorkerTaskCompleteResponseV1>(
            HttpMethod.Post,
            $"worker/work-items/{Escape(workItemId)}/task-attempts/{Escape(attemptId)}/complete",
            request,
            null,
            null,
            cancellationToken);

    public Task<LocalApiResponse<WorkerRunOutcomeResponseV1>> CommitWorkerRunOutcomeAsync(
        string workItemId,
        WorkerRunOutcomeRequestV1 request,
        CancellationToken cancellationToken = default) =>
        SendAsync<WorkerRunOutcomeResponseV1>(
            HttpMethod.Post,
            $"worker/work-items/{Escape(workItemId)}/run-outcome",
            request,
            null,
            null,
            cancellationToken);

    public Task<LocalApiResponse<WorkerCriticContextResponseV1>> GetWorkerCriticContextAsync(
        string workItemId,
        WorkerCriticContextRequestV1 request,
        CancellationToken cancellationToken = default) =>
        SendAsync<WorkerCriticContextResponseV1>(
            HttpMethod.Post,
            $"worker/work-items/{Escape(workItemId)}/critic/context",
            request,
            null,
            null,
            cancellationToken);

    public Task<LocalApiResponse<WorkerCriticResultResponseV1>> CommitWorkerCriticResultAsync(
        string workItemId,
        WorkerCriticResultRequestV1 request,
        CancellationToken cancellationToken = default) =>
        SendAsync<WorkerCriticResultResponseV1>(
            HttpMethod.Post,
            $"worker/work-items/{Escape(workItemId)}/critic/result",
            request,
            null,
            null,
            cancellationToken);

    public Task<LocalApiResponse<WorkerCriticFailureResponseV1>> CommitWorkerCriticFailureAsync(
        string workItemId,
        WorkerCriticFailureRequestV1 request,
        CancellationToken cancellationToken = default) =>
        SendAsync<WorkerCriticFailureResponseV1>(
            HttpMethod.Post,
            $"worker/work-items/{Escape(workItemId)}/critic/failure",
            request,
            null,
            null,
            cancellationToken);

    public Task<LocalApiResponse<JudgeContextV1>> ReadJudgeContextAsync(string work, WorkerRoutingRequestV1 request, CancellationToken ct) =>
        SendAsync<JudgeContextV1>(HttpMethod.Post, $"worker/work-items/{Escape(work)}/judge/context", request, null, null, ct);

    public Task<LocalApiResponse<JudgeOutcomeV1>> CommitJudgeAsync(string work, JudgeResultV1 request, CancellationToken ct) =>
        SendAsync<JudgeOutcomeV1>(HttpMethod.Post, $"worker/work-items/{Escape(work)}/judge/result", request, null, null, ct);

    public Task<LocalApiResponse<WorkerVerifierContextResponseV1>> GetWorkerVerifierContextAsync(
        string workItemId,
        WorkerVerifierContextRequestV1 request,
        CancellationToken cancellationToken = default) =>
        SendAsync<WorkerVerifierContextResponseV1>(
            HttpMethod.Post,
            $"worker/work-items/{Escape(workItemId)}/verifier/context",
            request,
            null,
            null,
            cancellationToken);

    public Task<LocalApiResponse<WorkerVerifierResultResponseV1>> CommitWorkerVerifierResultAsync(
        string workItemId,
        WorkerVerifierResultRequestV1 request,
        CancellationToken cancellationToken = default) =>
        SendAsync<WorkerVerifierResultResponseV1>(
            HttpMethod.Post,
            $"worker/work-items/{Escape(workItemId)}/verifier/result",
            request,
            null,
            null,
            cancellationToken);

    public async IAsyncEnumerable<RunEventV1> WatchRunEventsAsync(
        string runId,
        long afterSequence = 0,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (afterSequence < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(afterSequence));
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri(_baseAddress, $"runs/{Escape(runId)}/events?after_sequence={afterSequence}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _sessionToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.TryAddWithoutValidation("X-Correlation-Id", $"cor_{Guid.CreateVersion7():N}");
        using var response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        await ThrowIfFailureAsync(response, cancellationToken);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        long? sequence = null;
        string? eventType = null;
        var data = new StringBuilder();
        var lastAppliedSequence = afterSequence;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.Length == 0)
            {
                if (sequence is not null
                    && sequence.Value > lastAppliedSequence
                    && eventType is not null)
                {
                    lastAppliedSequence = sequence.Value;
                    yield return new RunEventV1(sequence.Value, eventType, data.ToString());
                }

                sequence = null;
                eventType = null;
                data.Clear();
                continue;
            }

            if (line[0] == ':')
            {
                continue;
            }

            var separator = line.IndexOf(':');
            var field = separator < 0 ? line : line[..separator];
            var value = separator < 0 ? string.Empty : line[(separator + 1)..].TrimStart(' ');
            switch (field)
            {
                case "id" when long.TryParse(value, out var parsed):
                    sequence = parsed;
                    break;
                case "event":
                    eventType = value;
                    break;
                case "data":
                    if (data.Length > 0)
                    {
                        data.Append('\n');
                    }

                    data.Append(value);
                    break;
            }
        }
    }

    public Task<LocalApiResponse<ApplicationLogPageV1>> QueryLogsAsync(
        ApplicationLogQueryV1 query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return SendAsync<ApplicationLogPageV1>(
            HttpMethod.Get,
            BuildLogPath("logs", query),
            null,
            null,
            null,
            cancellationToken);
    }

    public async IAsyncEnumerable<ApplicationLogRecordV1> WatchLogEventsAsync(
        ApplicationLogQueryV1 query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri(_baseAddress, BuildLogPath("logs/events", query)));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _sessionToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.TryAddWithoutValidation("X-Correlation-Id", $"cor_{Guid.CreateVersion7():N}");
        if (query.AfterSequence > 0)
        {
            request.Headers.TryAddWithoutValidation("Last-Event-ID", query.AfterSequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        using var response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        await ThrowIfFailureAsync(response, cancellationToken);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        long? sequence = null;
        string? eventType = null;
        var data = new StringBuilder();
        var lastAppliedSequence = query.AfterSequence;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.Length == 0)
            {
                if (sequence is not null
                    && sequence.Value > lastAppliedSequence
                    && string.Equals(eventType, "application.log.v1", StringComparison.Ordinal))
                {
                    var record = JsonSerializer.Deserialize<ApplicationLogRecordV1>(data.ToString(), JsonOptions)
                        ?? throw new InvalidOperationException("The Local Host returned an empty log event.");
                    if (record.Sequence != sequence.Value)
                    {
                        throw new InvalidOperationException("The Local Host returned a log event with a mismatched sequence.");
                    }

                    lastAppliedSequence = sequence.Value;
                    yield return record;
                }

                sequence = null;
                eventType = null;
                data.Clear();
                continue;
            }

            if (line[0] == ':')
            {
                continue;
            }

            var separator = line.IndexOf(':');
            var field = separator < 0 ? line : line[..separator];
            var value = separator < 0 ? string.Empty : line[(separator + 1)..].TrimStart(' ');
            switch (field)
            {
                case "id" when long.TryParse(value, out var parsed):
                    sequence = parsed;
                    break;
                case "event":
                    eventType = value;
                    break;
                case "data":
                    if (data.Length > 0)
                    {
                        data.Append('\n');
                    }

                    data.Append(value);
                    break;
            }
        }
    }

    private async Task<LocalApiResponse<T>> SendAsync<T>(
        HttpMethod method,
        string relativePath,
        object? body,
        string? idempotencyKey,
        long? expectedVersion,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(_baseAddress, relativePath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _sessionToken);
        request.Headers.TryAddWithoutValidation("X-Correlation-Id", $"cor_{Guid.CreateVersion7():N}");
        if (idempotencyKey is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        }

        if (expectedVersion is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", $"\"{expectedVersion.Value}\"");
        }

        if (body is not null)
        {
            request.Content = body as HttpContent ?? JsonContent.Create(body, body.GetType(), options: JsonOptions);
        }

        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await ThrowIfFailureAsync(response, cancellationToken);

        var value = await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
            ?? throw new InvalidOperationException("The Local Host returned an empty response.");
        return new LocalApiResponse<T>(
            value,
            ReadVersion(response.Headers.ETag),
            response.Headers.TryGetValues("X-Correlation-Id", out var correlations)
                ? correlations.FirstOrDefault()
                : null);
    }

    private static async Task ThrowIfFailureAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var failure = await response.Content.ReadFromJsonAsync<ApiErrorResponseV1>(JsonOptions, cancellationToken);
        throw new LocalApiException(
            response.StatusCode,
            failure?.Error ?? new ApiErrorV1(
                "LOCAL_API_INVALID_ERROR",
                "The Local Host returned an invalid error response.",
                false,
                response.Headers.TryGetValues("X-Correlation-Id", out var values)
                    ? values.FirstOrDefault() ?? string.Empty
                    : string.Empty,
                new Dictionary<string, object?>()));
    }

    private static Uri ValidateBaseAddress(Uri value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!value.IsAbsoluteUri
            || !string.Equals(value.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || !(string.Equals(value.Host, "localhost", StringComparison.OrdinalIgnoreCase)
                || (IPAddress.TryParse(value.Host, out var address) && IPAddress.IsLoopback(address))))
        {
            throw new ArgumentException("The Local API base address must be an absolute loopback HTTP URI.", nameof(value));
        }

        var text = value.AbsoluteUri.EndsWith("/", StringComparison.Ordinal) ? value.AbsoluteUri : $"{value.AbsoluteUri}/";
        return new Uri(text, UriKind.Absolute);
    }

    private static long? ReadVersion(EntityTagHeaderValue? value) =>
        value is not null && long.TryParse(value.Tag.Trim('"'), out var version) ? version : null;

    private static string Escape(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return Uri.EscapeDataString(value);
    }

    private static string BuildLogPath(string route, ApplicationLogQueryV1 query)
    {
        var values = new List<string>
        {
            $"level={Uri.EscapeDataString(query.Level)}",
            $"after_sequence={query.AfterSequence.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            $"limit={query.Limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
        };
        if (query.Since is not null)
        {
            values.Add($"since={Uri.EscapeDataString(query.Since.Value.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture))}");
        }

        if (query.CorrelationId is not null)
        {
            values.Add($"correlation_id={Uri.EscapeDataString(query.CorrelationId)}");
        }

        if (query.Component is not null)
        {
            values.Add($"component={Uri.EscapeDataString(query.Component)}");
        }

        return $"{route}?{string.Join('&', values)}";
    }
}

using System.Net;
using System.Text;
using System.Text.Json;
using AiOrchestration.Application.Ports;
using AiOrchestration.Infrastructure.Models;

namespace AiOrchestration.Integration.Tests;

public sealed class OpenAiCompatibleLocalModelRuntimeTests
{
    [Theory]
    [InlineData("http://localhost:1234/v1/")]
    [InlineData("http://192.168.1.10:1234/v1/")]
    [InlineData("http://0.0.0.0:1234/v1/")]
    [InlineData("http://127.0.0.1/v1/")]
    [InlineData("http://user@127.0.0.1:1234/v1/")]
    [InlineData("http://127.0.0.1:1234/v1/?target=remote")]
    public void ConstructorRejectsNonLiteralNonLoopbackOrAmbiguousEndpoints(string endpoint)
    {
        using var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        Assert.Throws<ArgumentException>(() => new OpenAiCompatibleLocalModelRuntime(
            new Uri(endpoint),
            handler));
    }

    [Fact]
    public async Task ProbeListsOnlyTheRequestedLocalModelAndNormalizesCapabilities()
    {
        using var handler = new StubHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("http://127.0.0.1:1234/v1/models", request.RequestUri!.AbsoluteUri);
            var response = JsonResponse("""
                {"data":[{"id":"model-a"},{"id":"model-b"}]}
                """);
            response.Headers.Add("x-runtime-version", "runtime-1.2.3");
            return Task.FromResult(response);
        });
        using var runtime = new OpenAiCompatibleLocalModelRuntime(
            new Uri("http://127.0.0.1:1234/v1/"),
            handler);

        var probe = await runtime.ProbeAsync(
            new LocalModelProbeRequest("model-b", TimeSpan.FromSeconds(2)),
            default);

        Assert.Equal("healthy", probe.Health);
        Assert.Equal("model-b", probe.ModelId);
        Assert.Equal("openai-chat-completions-v1", probe.ApiVersion);
        Assert.Equal("runtime-1.2.3", probe.RuntimeVersion);
        Assert.True(probe.Capabilities.Streaming);
        Assert.False(probe.Capabilities.StructuredOutput);
        Assert.False(probe.Capabilities.ImageInput);
        Assert.Equal([LocalModelReasoningMode.ModelDefault], probe.Capabilities.ReasoningModes);
        Assert.Null(probe.ErrorCode);
    }

    [Fact]
    public async Task ProbeReturnsUnavailableWhenRequestedModelIsNotListed()
    {
        using var handler = new StubHandler((_, _) => Task.FromResult(JsonResponse("{\"data\":[]}")));
        using var runtime = new OpenAiCompatibleLocalModelRuntime(
            new Uri("http://[::1]:1234/v1/"),
            handler);

        var probe = await runtime.ProbeAsync(
            new LocalModelProbeRequest("missing", TimeSpan.FromSeconds(2)),
            default);

        Assert.Equal("unavailable", probe.Health);
        Assert.Equal("MODEL_NOT_AVAILABLE", probe.ErrorCode);
    }

    [Fact]
    public async Task AuthorizationIsAppliedToProbeAndGenerationWithoutEnteringTheBody()
    {
        var requests = new List<(string? Scheme, string? Parameter, string? Body)>();
        using var handler = new StubHandler(async (request, cancellationToken) =>
        {
            requests.Add((
                request.Headers.Authorization?.Scheme,
                request.Headers.Authorization?.Parameter,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
            return request.Method == HttpMethod.Get
                ? JsonResponse("{\"data\":[{\"id\":\"model-a\"}]}")
                : SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
        });
        var authorization = new StaticAuthorization("test-bearer-value");
        using var runtime = new OpenAiCompatibleLocalModelRuntime(
            new Uri("http://127.0.0.1:1234/v1/"),
            handler,
            authorization: authorization);

        var probe = await runtime.ProbeAsync(
            new LocalModelProbeRequest("model-a", TimeSpan.FromSeconds(2)),
            default);
        var events = await ReadAllAsync(runtime.GenerateAsync(CreateRequest(), default));

        Assert.Equal("healthy", probe.Health);
        Assert.Equal("completed", events[^1].Type);
        Assert.Equal(2, requests.Count);
        Assert.All(requests, item =>
        {
            Assert.Equal("Bearer", item.Scheme);
            Assert.Equal("test-bearer-value", item.Parameter);
            Assert.DoesNotContain("test-bearer-value", item.Body ?? string.Empty, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task CredentialFailureIsNormalizedBeforeTransport()
    {
        var calls = 0;
        using var handler = new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(JsonResponse("{\"data\":[]}"));
        });
        using var runtime = new OpenAiCompatibleLocalModelRuntime(
            new Uri("http://127.0.0.1:1234/v1/"),
            handler,
            authorization: new FailingAuthorization());

        var error = await Assert.ThrowsAsync<LocalModelRuntimeException>(() => runtime.ProbeAsync(
            new LocalModelProbeRequest("model-a", TimeSpan.FromSeconds(2)),
            default));

        Assert.Equal("MODEL_RUNTIME_AUTHENTICATION_FAILED", error.Code);
        Assert.False(error.Retryable);
        Assert.Equal(0, calls);
        Assert.DoesNotContain("credential-value", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProbeRejectsOversizedProviderOutputWithoutReturningItsBody()
    {
        var oversized = new string('x', 1024 * 1024 + 1);
        using var handler = new StubHandler((_, _) => Task.FromResult(JsonResponse(oversized)));
        using var runtime = new OpenAiCompatibleLocalModelRuntime(
            new Uri("http://127.0.0.1:1234/v1/"),
            handler);

        var error = await Assert.ThrowsAsync<LocalModelRuntimeException>(() => runtime.ProbeAsync(
            new LocalModelProbeRequest("model-a", TimeSpan.FromSeconds(2)),
            default));

        Assert.Equal("MODEL_INVALID_OUTPUT", error.Code);
        Assert.DoesNotContain(oversized[..100], error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerationEmitsOnlyPublicDeltasAndNormalizedTerminalUsage()
    {
        string? requestJson = null;
        using var handler = new StubHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("http://127.0.0.1:1234/v1/chat/completions", request.RequestUri!.AbsoluteUri);
            requestJson = await request.Content!.ReadAsStringAsync(cancellationToken);
            return SseResponse("""
                data: {"choices":[{"index":0,"delta":{"content":"Hello","reasoning_content":"private-one"},"finish_reason":null}]}

                data: {"choices":[{"index":0,"delta":{"content":" world","thinking":"private-two"},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5}}

                data: [DONE]

                """);
        });
        using var runtime = new OpenAiCompatibleLocalModelRuntime(
            new Uri("http://127.0.0.1:1234/v1/"),
            handler);

        var events = await ReadAllAsync(runtime.GenerateAsync(CreateRequest(), default));

        Assert.Equal(["output_delta", "output_delta", "completed"], events.Select(item => item.Type));
        Assert.Equal("Hello world", string.Concat(events.Select(item => item.PublicText)));
        var completed = events[^1];
        Assert.Equal(new LocalModelUsage(3, 2, 5), completed.Usage);
        Assert.Equal("stop", completed.FinishReason);
        Assert.DoesNotContain("private-one", JsonSerializer.Serialize(events), StringComparison.Ordinal);
        Assert.DoesNotContain("private-two", JsonSerializer.Serialize(events), StringComparison.Ordinal);

        using var body = JsonDocument.Parse(requestJson!);
        Assert.Equal("model-a", body.RootElement.GetProperty("model").GetString());
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal(64, body.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.False(body.RootElement.TryGetProperty("reasoning", out _));
        Assert.False(body.RootElement.TryGetProperty("thinking", out _));
    }

    [Fact]
    public async Task UnsupportedReasoningAndStructuredOutputFailBeforeTransport()
    {
        var calls = 0;
        using var handler = new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        using var runtime = new OpenAiCompatibleLocalModelRuntime(
            new Uri("http://127.0.0.1:1234/v1/"),
            handler);

        var reasoning = await Assert.ThrowsAsync<LocalModelRuntimeException>(() => ReadAllAsync(
            runtime.GenerateAsync(
                CreateRequest() with { ReasoningMode = LocalModelReasoningMode.Enabled },
                default)));
        var schema = await Assert.ThrowsAsync<LocalModelRuntimeException>(() => ReadAllAsync(
            runtime.GenerateAsync(CreateRequest() with { JsonSchema = "{\"type\":\"object\"}" }, default)));

        Assert.Equal("MODEL_REASONING_MODE_UNSUPPORTED", reasoning.Code);
        Assert.Equal("MODEL_STRUCTURED_OUTPUT_UNSUPPORTED", schema.Code);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task RedirectTransientStatusMalformedStreamAndCancellationRemainDistinct()
    {
        await AssertRuntimeFailureAsync(
            new HttpResponseMessage(HttpStatusCode.TemporaryRedirect),
            "MODEL_ENDPOINT_REDIRECT_REJECTED",
            retryable: false);
        await AssertRuntimeFailureAsync(
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "MODEL_RUNTIME_UNAVAILABLE",
            retryable: true);
        await AssertRuntimeFailureAsync(
            SseResponse("data: {invalid}\n\ndata: [DONE]\n\n"),
            "MODEL_INVALID_OUTPUT",
            retryable: false);

        using var cancellationHandler = new StubHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var cancellationRuntime = new OpenAiCompatibleLocalModelRuntime(
            new Uri("http://127.0.0.1:1234/v1/"),
            cancellationHandler);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAllAsync(
            cancellationRuntime.GenerateAsync(CreateRequest(), cancellation.Token)));
    }

    [Fact]
    public async Task AdapterDeadlineAndConnectionFailureUseSafeRetryableCodes()
    {
        using var deadlineHandler = new StubHandler((_, cancellationToken) =>
            throw new OperationCanceledException(cancellationToken));
        using var deadlineRuntime = new OpenAiCompatibleLocalModelRuntime(
            new Uri("http://127.0.0.1:1234/v1/"),
            deadlineHandler);
        var timeout = await Assert.ThrowsAsync<LocalModelRuntimeException>(() => ReadAllAsync(
            deadlineRuntime.GenerateAsync(CreateRequest(), default)));
        Assert.Equal("MODEL_TIMEOUT", timeout.Code);
        Assert.True(timeout.Retryable);

        using var connectionHandler = new StubHandler((_, _) =>
            throw new HttpRequestException("provider body and address must not escape"));
        using var connectionRuntime = new OpenAiCompatibleLocalModelRuntime(
            new Uri("http://127.0.0.1:1234/v1/"),
            connectionHandler);
        var unavailable = await Assert.ThrowsAsync<LocalModelRuntimeException>(() => ReadAllAsync(
            connectionRuntime.GenerateAsync(CreateRequest(), default)));
        Assert.Equal("MODEL_RUNTIME_UNAVAILABLE", unavailable.Code);
        Assert.True(unavailable.Retryable);
        Assert.DoesNotContain("provider body", unavailable.Message, StringComparison.Ordinal);
    }

    private static async Task AssertRuntimeFailureAsync(
        HttpResponseMessage response,
        string expectedCode,
        bool retryable)
    {
        using var handler = new StubHandler((_, _) => Task.FromResult(response));
        using var runtime = new OpenAiCompatibleLocalModelRuntime(
            new Uri("http://127.0.0.1:1234/v1/"),
            handler);

        var error = await Assert.ThrowsAsync<LocalModelRuntimeException>(() => ReadAllAsync(
            runtime.GenerateAsync(CreateRequest(), default)));

        Assert.Equal(expectedCode, error.Code);
        Assert.Equal(retryable, error.Retryable);
        Assert.DoesNotContain("data:", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, RoleOutputFormat.Planner, 1024, 32)]
    [InlineData(true, RoleOutputFormat.Planner, 63, 31)]
    [InlineData(true, RoleOutputFormat.Planner, 1, 0)]
    [InlineData(true, RoleOutputFormat.Critic, 1024, 64)]
    [InlineData(true, RoleOutputFormat.Critic, 127, 63)]
    [InlineData(true, RoleOutputFormat.Critic, 1, 0)]
    [InlineData(true, RoleOutputFormat.Judge, 256, 128)]
    [InlineData(true, RoleOutputFormat.Judge, 1024, 512)]
    [InlineData(true, null, 256, null)]
    [InlineData(false, RoleOutputFormat.Judge, 256, null)]
    [InlineData(false, RoleOutputFormat.Planner, 1024, null)]
    [InlineData(false, RoleOutputFormat.Critic, 1024, null)]
    public async Task OnlyManagedRoleRequestsUseFixedResponseSchema(bool managed, RoleOutputFormat? role,
        int maxTokens, int? expectedReasoningBudget)
    {
        using var handler = new StubHandler(async (request, ct) =>
        {
            using var body = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            bool hasFormat = body.RootElement.TryGetProperty("response_format", out var format);
            bool hasReasoningBudget = body.RootElement.TryGetProperty("reasoning_budget_tokens", out var reasoningBudget);
            Assert.Equal(maxTokens, body.RootElement.GetProperty("max_tokens").GetInt32());
            Assert.Equal(expectedReasoningBudget.HasValue, hasReasoningBudget);
            if (expectedReasoningBudget is int expected)
                Assert.Equal(expected, reasoningBudget.GetInt32());
            Assert.Equal(hasFormat, body.RootElement.TryGetProperty("temperature", out var temperature));
            if (hasFormat) Assert.Equal(0, temperature.GetInt32());
            Assert.Equal(managed && role.HasValue, hasFormat);
            if (hasFormat)
            {
                Assert.Equal("json_schema", format.GetProperty("type").GetString());
                var definition = format.GetProperty("json_schema");
                Assert.Equal(role.ToString(), definition.GetProperty("name").GetString());
                var schema = definition.GetProperty("schema");
                var properties = schema.GetProperty("properties");
                Assert.Equal(properties.EnumerateObject().Select(p => p.Name),
                    schema.GetProperty("required").EnumerateArray().Select(p => p.GetString()));
                Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
                if (role == RoleOutputFormat.Critic)
                    Assert.Contains("rejected", properties.GetProperty("decision").GetProperty("enum").EnumerateArray().Select(v => v.GetString()));
                if (role == RoleOutputFormat.Judge)
                    Assert.Equal("boolean", properties.GetProperty("safety").GetProperty("type").GetString());
            }
            return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
        });
        using var runtime = new OpenAiCompatibleLocalModelRuntime(new Uri("http://127.0.0.1:1234/v1/"),
            handler, new OpenAiCompatibleRuntimeOptions { UseManagedRoleFormats = managed });
        await ReadAllAsync(runtime.GenerateAsync(CreateRequest() with { OutputFormat = role, MaxOutputTokens = maxTokens }, default));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task WebAnswerAndPromptWarmupUseOnlyManagedSettingsWithoutSchema(bool managed, bool web)
    {
        using var handler = new StubHandler(async (request, ct) =>
        {
            var json = await request.Content!.ReadAsStringAsync(ct);
            using var body = JsonDocument.Parse(json);
            var root = body.RootElement;
            Assert.Equal(1, root.GetProperty("max_tokens").GetInt32());
            Assert.Equal(managed, root.TryGetProperty("chat_template_kwargs", out var template));
            Assert.Equal(managed, root.TryGetProperty("reasoning_budget_tokens", out var budget));
            Assert.Equal(managed, root.TryGetProperty("temperature", out var temperature));
            if (managed)
            {
                Assert.False(template.GetProperty("enable_thinking").GetBoolean());
                Assert.Equal(0, budget.GetInt32());
                Assert.Equal(0, temperature.GetInt32());
            }
            Assert.False(root.TryGetProperty("response_format", out _));
            Assert.False(root.TryGetProperty("grammar", out _));
            Assert.DoesNotContain("IsWebAnswer", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("IsPromptWarmup", json, StringComparison.OrdinalIgnoreCase);
            return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"x\"},\"finish_reason\":\"length\"}]}\n\ndata: [DONE]\n\n");
        });
        using var runtime = new OpenAiCompatibleLocalModelRuntime(new Uri("http://127.0.0.1:1234/v1/"),
            handler, new OpenAiCompatibleRuntimeOptions { UseManagedRoleFormats = managed });
        await ReadAllAsync(runtime.GenerateAsync(CreateRequest() with { IsPromptWarmup = !web, IsWebAnswer = web, MaxOutputTokens = 1 }, default));
    }

    [Theory]
    [InlineData(true, false, 128, 32)]
    [InlineData(true, false, 64, 32)]
    [InlineData(true, false, 63, 31)]
    [InlineData(true, false, 1, 0)]
    [InlineData(false, false, 128, null)]
    [InlineData(true, true, 1024, 64)]
    [InlineData(true, true, 127, 63)]
    [InlineData(true, true, 1, 0)]
    [InlineData(false, true, 1024, null)]
    [InlineData(true, false, 16, 0, true)]
    [InlineData(false, false, 16, null, true)]
    [InlineData(true, true, 32, 0, true)]
    [InlineData(true, true, 1, 0, true)]
    [InlineData(false, true, 32, null, true, false)]
    [InlineData(true, true, 13, 0, true, false)]
    [InlineData(false, true, 1024, null, true)]
    public async Task OnlyManagedQuotationWriterConstrainsSupportDecision(bool managed, bool writer, int limit,
        int? expected, bool singleQuote = false, bool advised = true)
    {
        var agent = CreateRequest() with
        {
            AgentId = writer ? null : $"agent_{Guid.CreateVersion7():N}",
            AgentName = writer ? null : "custom-adviser",
            HasAgentAdvice = writer && advised,
            IsSingleSentenceQuote = singleQuote,
            MaxOutputTokens = limit
        };
        using var handler = new StubHandler(async (request, ct) =>
        {
            var json = await request.Content!.ReadAsStringAsync(ct);
            using var body = System.Text.Json.JsonDocument.Parse(json);
            var root = body.RootElement;
            Assert.Equal(expected.HasValue, root.TryGetProperty("reasoning_budget_tokens", out var budget));
            if (expected.HasValue) Assert.Equal(expected.Value, budget.GetInt32());
            Assert.Equal(limit, root.GetProperty("max_tokens").GetInt32());
            bool constrained = managed && singleQuote && writer;
            bool compact = managed && singleQuote && (!writer || advised);
            Assert.Equal(compact, root.TryGetProperty("chat_template_kwargs", out var template));
            if (compact) Assert.False(template.GetProperty("enable_thinking").GetBoolean());
            Assert.Equal(constrained && advised, root.TryGetProperty("grammar", out var grammar));
            if (constrained && advised) Assert.Equal("root ::= \"true\" | \"false\"", grammar.GetString());
            Assert.Equal(constrained && !advised, root.TryGetProperty("response_format", out var format));
            Assert.Equal(managed && singleQuote, root.TryGetProperty("temperature", out var temperature));
            if (managed && singleQuote) Assert.Equal(0, temperature.GetInt32());
            if (constrained && !advised)
            {
                var schema = format.GetProperty("json_schema").GetProperty("schema");
                Assert.Equal("object", schema.GetProperty("type").GetString());
                Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
                Assert.Equal("supports", schema.GetProperty("required")[0].GetString());
                Assert.Equal("boolean", schema.GetProperty("properties").GetProperty("supports").GetProperty("type").GetString());
            }
            Assert.DoesNotContain("HasAgentAdvice", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("IsSingleSentenceQuote", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("custom-adviser", json);
            if (agent.AgentId != null) Assert.DoesNotContain(agent.AgentId, json);
            return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
        });
        using var runtime = new OpenAiCompatibleLocalModelRuntime(new Uri("http://127.0.0.1:1234/v1/"),
            handler, new OpenAiCompatibleRuntimeOptions { UseManagedRoleFormats = managed });
        await ReadAllAsync(runtime.GenerateAsync(agent, default));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task CriticSerializesConsecutiveRequirementsInOrder(bool managed, bool repair)
    {
        List<LocalModelMessage> input =
        [
            new("system", "Review"), new("user", "Request"), new("assistant", "Candidate"),
            new("user", "Task one"), new("user", "Task two"),
        ];
        if (repair)
            input.Add(new("assistant", "Invalid output"));
        input.Add(new("user", repair ? "Repair" : "Evaluate"));

        using var handler = new StubHandler(async (request, token) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var turns = body.RootElement.GetProperty("messages").EnumerateArray()
                .Select(m => new LocalModelMessage(m.GetProperty("role").GetString()!, m.GetProperty("content").GetString()!))
                .ToArray();
            if (managed)
            {
                Assert.Equal(input.Take(3), turns.Take(3));
                Assert.Equal(new("user", repair ? "Task one\n\nTask two" : "Task one\n\nTask two\n\nEvaluate"), turns[3]);
                Assert.Equal(repair ? input.Skip(5) : Enumerable.Empty<LocalModelMessage>(), turns.Skip(4));
            }
            else
            {
                Assert.Equal(input, turns);
            }
            return SseResponse("data: [DONE]\n\n");
        });
        using var runtime = new OpenAiCompatibleLocalModelRuntime(new Uri("http://127.0.0.1:1234/v1/"),
            handler, new OpenAiCompatibleRuntimeOptions { UseManagedRoleFormats = managed });
        await ReadAllAsync(runtime.GenerateAsync(CreateRequest() with { Messages = input, OutputFormat = RoleOutputFormat.Critic }, default));
    }

    private static LocalModelGenerationRequest CreateRequest() => new(
        "request-1",
        "model-a",
        [new LocalModelMessage("user", "Public prompt")],
        LocalModelReasoningMode.ModelDefault,
        64,
        null,
        DateTimeOffset.UtcNow.AddMinutes(1));

    private static async Task<IReadOnlyList<LocalModelGenerationEvent>> ReadAllAsync(
        IAsyncEnumerable<LocalModelGenerationEvent> source)
    {
        var result = new List<LocalModelGenerationEvent>();
        await foreach (var item in source)
        {
            result.Add(item);
        }

        return result;
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage SseResponse(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(text, Encoding.UTF8, "text/event-stream"),
    };

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => handler(request, cancellationToken);
    }

    private sealed class StaticAuthorization(string value) : IRuntimeRequestAuthorization
    {
        public ValueTask ApplyAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", value);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailingAuthorization : IRuntimeRequestAuthorization
    {
        public ValueTask ApplyAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            ValueTask.FromException(new UnauthorizedAccessException("credential-value"));
    }
}

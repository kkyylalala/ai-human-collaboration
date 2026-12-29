using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Contracts;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.ModelProviders.Protocols;
using Xunit;

namespace AI.HumanCollaboration.Tests;

public sealed class TaskSessionHeaderTests
{
    [Fact]
    public async Task TaskModelCalls_ReuseSameSessionHeaderAcrossTurns_AndDistinctTasksUseDistinctSessions()
    {
        var handler = new SessionCaptureHandler();
        var resolver = new SessionHeaderResolver(handler);
        await using var host = await TestEngineHost.CreateWithResolverAsync(resolver);
        Register(host, TwoCallsExecutor.TypeName, new TwoCallsExecutor());
        var tasks = host.Get<ITaskManager>();

        var first = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = TwoCallsExecutor.TypeName,
            Input = Input(),
            ModelProfile = SessionHeaderResolver.ProfileName,
        });
        var firstCompleted = await tasks.StartAsync(first.TaskId);
        Assert.Equal(TaskStatus.Completed, firstCompleted.Status);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.Equal(first.TaskId.ToString("D"), request.SessionId));
        Assert.All(handler.Requests, request => Assert.Equal("Bearer test-secret", request.Authorization));

        var second = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = TwoCallsExecutor.TypeName,
            Input = Input(),
            ModelProfile = SessionHeaderResolver.ProfileName,
        });
        var secondCompleted = await tasks.StartAsync(second.TaskId);
        Assert.Equal(TaskStatus.Completed, secondCompleted.Status);
        Assert.Equal(4, handler.Requests.Count);
        var secondRequests = handler.Requests.Skip(2).ToArray();
        Assert.Equal(2, secondRequests.Length);
        Assert.All(secondRequests, request => Assert.Equal(second.TaskId.ToString("D"), request.SessionId));
        Assert.NotEqual(first.TaskId, second.TaskId);
        Assert.NotEqual(handler.Requests[0].SessionId, secondRequests[0].SessionId);
    }

    [Fact]
    public async Task PausedTask_ResumesWithSameSessionHeader()
    {
        var handler = new SessionCaptureHandler(blockFirstRequest: true);
        var resolver = new SessionHeaderResolver(handler);
        await using var host = await TestEngineHost.CreateWithResolverAsync(resolver);
        Register(host, TwoCallsExecutor.TypeName, new TwoCallsExecutor());
        var tasks = host.Get<ITaskManager>();
        var created = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = TwoCallsExecutor.TypeName,
            Input = Input(),
            ModelProfile = SessionHeaderResolver.ProfileName,
        });

        var startTask = tasks.StartAsync(created.TaskId);
        await handler.FirstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var paused = await tasks.PauseAsync(created.TaskId);
        await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TaskStatus.Paused, paused.Status);

        var resumed = await tasks.ResumeAsync(created.TaskId);
        Assert.Equal(TaskStatus.Completed, resumed.Status);
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.Equal(created.TaskId.ToString("D"), request.SessionId));
    }

    [Fact]
    public async Task WaitingTask_AfterEngineRestart_ResumesWithSameSessionHeader()
    {
        var handler = new SessionCaptureHandler();
        var resolver = new SessionHeaderResolver(handler);
        await using var host = await TestEngineHost.CreateWithResolverAsync(resolver);
        Register(host, AskThenCallsExecutor.TypeName, new AskThenCallsExecutor());
        var tasks = host.Get<ITaskManager>();
        var created = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = AskThenCallsExecutor.TypeName,
            Input = Input(),
            ModelProfile = SessionHeaderResolver.ProfileName,
        });
        var waiting = await tasks.StartAsync(created.TaskId);
        Assert.Equal(TaskStatus.WaitingForUser, waiting.Status);
        Assert.Single(handler.Requests);

        await host.ReopenAsync();
        Register(host, AskThenCallsExecutor.TypeName, new AskThenCallsExecutor());
        tasks = host.Get<ITaskManager>();
        var interactions = host.Get<IInteractionService>();
        var pending = Assert.Single(await interactions.GetPendingAsync(created.TaskId));
        await interactions.SubmitAsync(new InteractionSubmission
        {
            InteractionId = pending.InteractionId,
            Response = InteractionResponse.ForText("continue"),
        });

        var completed = (await tasks.GetTaskAsync(created.TaskId))!;
        Assert.Equal(TaskStatus.Completed, completed.Status);
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.Equal(created.TaskId.ToString("D"), request.SessionId));
    }

    private static JsonElement Input() => JsonSerializer.SerializeToElement(new { goal = "session test" });

    private static void Register(TestEngineHost host, string taskType, ITaskExecutor executor)
    {
        host.Get<ITaskDefinitionCatalog>().Register(new TaskDefinition
        {
            DefinitionId = taskType + ".v1",
            TaskType = taskType,
            TaskName = "Session header test",
            Version = "1.0.0",
            Enabled = true,
            InputSchema = JsonSchema.Any,
            OutputSchema = JsonSchema.Any,
            Prompt = new PromptDefinition { UserTemplate = "${InputContent}" },
        });
        host.Get<ITaskExecutorRegistry>().Register(executor);
    }

    private sealed class TwoCallsExecutor : ITaskExecutor
    {
        public const string TypeName = "tests.session-header-two-calls";
        public string TaskType => TypeName;

        public async Task<TaskResult> ExecuteAsync(ITaskExecutionContext context, CancellationToken cancellationToken)
        {
            _ = await context.CallModelAsync(cancellationToken: cancellationToken);
            _ = await context.CallModelAsync(cancellationToken: cancellationToken);
            return new TaskResult
            {
                TaskId = context.TaskId,
                TaskType = TaskType,
                Status = TaskStatus.Completed,
                Summary = "done",
            };
        }
    }

    private sealed class AskThenCallsExecutor : ITaskExecutor
    {
        public const string TypeName = "tests.session-header-wait";
        public string TaskType => TypeName;

        public async Task<TaskResult> ExecuteAsync(ITaskExecutionContext context, CancellationToken cancellationToken)
        {
            _ = await context.CallModelAsync(cancellationToken: cancellationToken);
            _ = await context.AskAsync(new InteractionRequestDraft
            {
                Key = "session:wait",
                Title = "等待继续",
                Description = "用于验证重启后 Session ID 保持稳定。",
                Type = InteractionType.TextInput,
                Required = true,
            }, cancellationToken);
            _ = await context.CallModelAsync(cancellationToken: cancellationToken);
            return new TaskResult
            {
                TaskId = context.TaskId,
                TaskType = TaskType,
                Status = TaskStatus.Completed,
                Summary = "done",
            };
        }
    }

    private sealed class SessionHeaderResolver : IModelProviderResolver, IModelProviderSnapshotResolver
    {
        public const string ProfileName = "session-test-profile";
        private readonly ModelProtocolProvider _provider;

        public SessionHeaderResolver(SessionCaptureHandler handler)
        {
            _provider = new ModelProtocolProvider(
                new ModelProtocolModelOptions
                {
                    ProviderId = "session-test-provider",
                    Protocol = ModelApiProtocol.OpenAiResponses,
                    ModelName = "session-test-model",
                    BaseUrl = "https://session.test/v1",
                    TimeoutSeconds = 10,
                    CustomHeaders =
                    [
                        new ModelRequestHeader
                        {
                            Name = "x-opencode-session",
                            ValueSource = ModelRequestHeaderValueSource.SessionId,
                        },
                    ],
                },
                () => "test-secret",
                new HttpClient(handler));
        }

        public IReadOnlyCollection<string> ProfileNames => [ProfileName];
        public string DefaultProfileName => ProfileName;

        public ModelProviderSelection Resolve(string? profileName = null) => Build(null);

        public ModelProviderSelection ResolveSnapshot(string profileName, string? profileVersion, string? snapshotJson) =>
            Build(snapshotJson);

        private ModelProviderSelection Build(string? snapshotJson)
        {
            var snapshot = new ModelProfileSnapshot
            {
                ProfileId = ProfileName,
                DisplayName = "Session Test Model",
                Version = "1",
                Provider = "openai-responses",
                Model = "session-test-model",
                Endpoint = "https://session.test/v1",
                ModelId = "session-test-model",
                ProviderId = "session-test-provider",
                ProviderName = "Session Test Provider",
                Protocol = ModelApiProtocol.OpenAiResponses.ToString(),
                BaseUrl = "https://session.test/v1",
                CustomHeaders =
                [
                    new ModelRequestHeader
                    {
                        Name = "x-opencode-session",
                        ValueSource = ModelRequestHeaderValueSource.SessionId,
                    },
                ],
                ModelParameters = new ModelParameters { Temperature = 0.1, MaxTokens = 128 },
            };
            var snapshotJsonValue = snapshotJson ?? JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                Converters = { new JsonStringEnumConverter() },
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
            return new ModelProviderSelection
            {
                ProfileName = ProfileName,
                ProfileDisplayName = "Session Test Model",
                ProfileVersion = "1",
                ProfileSnapshotJson = snapshotJsonValue,
                Provider = _provider,
                ModelName = "session-test-model",
                Temperature = 0.1,
                MaxTokens = 128,
                ModelId = "session-test-model",
                ProviderId = "session-test-provider",
                ProviderDisplayName = "Session Test Provider",
                Protocol = ModelApiProtocol.OpenAiResponses,
                BaseUrl = "https://session.test/v1",
                ModelParameters = snapshot.ModelParameters,
            };
        }
    }

    private sealed record CapturedSessionRequest(string SessionId, string Authorization);

    private sealed class SessionCaptureHandler(bool blockFirstRequest = false) : HttpMessageHandler
    {
        private readonly object _sync = new();
        private int _count;
        public TaskCompletionSource FirstRequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<CapturedSessionRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var sessions = request.Headers.TryGetValues("x-opencode-session", out var values)
                ? string.Join(",", values)
                : string.Empty;
            var index = Interlocked.Increment(ref _count);
            lock (_sync)
            {
                Requests.Add(new CapturedSessionRequest(
                    sessions,
                    request.Headers.Authorization?.ToString() ?? string.Empty));
            }

            if (blockFirstRequest && index == 1)
            {
                FirstRequestStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"id\":\"resp-session\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"OK\"}]}],\"usage\":{\"input_tokens\":1,\"output_tokens\":1,\"total_tokens\":2}}",
                    Encoding.UTF8,
                    "application/json"),
            };
        }
    }
}

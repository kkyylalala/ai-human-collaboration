using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Contracts;
using AI.HumanCollaboration.Abstractions.Models;
using AI.HumanCollaboration.Examples.TaskDefinitions;
using AI.HumanCollaboration.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AI.HumanCollaboration.Tests;

public sealed class TaskMetadataTests
{
    [Fact]
    public async Task AdditiveMetadata_SnapshotSwitchSourceQuery_AndExecution_AreConsistent()
    {
        var resolver = new SnapshotTestResolver();
        await using var host = await TestEngineHost.CreateAsync(resolverOverride: resolver);
        var tasks = host.Get<ITaskManager>();
        var switcher = host.Get<ITaskModelSwitchService>();
        var input = TestEngineHost.RequirementInput();

        var free = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = ExampleTaskTypes.RequirementImport,
            TaskName = "free",
            Input = input,
            ModelProfile = "profile-1",
            SourceType = TaskSourceType.User,
        });
        Assert.Equal(TaskSourceType.User, free.Task.SourceType);
        Assert.Null(free.Task.BusinessModuleId);
        Assert.Equal("profile-1", free.Task.ModelProfile);
        Assert.Equal("1", free.Task.ModelProfileVersion);
        Assert.Contains("First Profile", free.Task.ModelProfileSnapshotJson);

        var business = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = ExampleTaskTypes.RequirementImport,
            TaskName = "business",
            Input = input,
            ModelProfile = "profile-1",
            SourceType = TaskSourceType.BusinessModule,
            BusinessModuleId = "module-a",
            BusinessObjectId = "object-1",
            ModelSelectionMode = ModelSelectionPolicyMode.Selectable,
            AllowedModelProfileIdsJson = "[\"profile-1\",\"profile-2\"]",
        });

        var filtered = await tasks.QueryTasksAsync(new TaskQuery
        {
            SourceType = TaskSourceType.BusinessModule,
            BusinessModuleId = "module-a",
            BusinessObjectId = "object-1",
        });
        var selected = Assert.Single(filtered);
        Assert.Equal(business.TaskId, selected.TaskId);
        Assert.Equal("module-a", selected.BusinessModuleId);
        Assert.Equal("object-1", selected.BusinessObjectId);
        Assert.Equal(ModelSelectionPolicyMode.Selectable, selected.ModelSelectionMode);
        var userTasks = await tasks.QueryTasksAsync(new TaskQuery { SourceType = TaskSourceType.User });
        Assert.Equal(free.TaskId, Assert.Single(userTasks).TaskId);

        var switched = await switcher.UpdateModelBeforeStartAsync(business.TaskId, "profile-2");
        Assert.Equal("profile-2", switched.ModelProfile);
        Assert.Equal("2", switched.ModelProfileVersion);
        Assert.Contains("Second Profile", switched.ModelProfileSnapshotJson);
        await Assert.ThrowsAsync<TaskCreationDeniedException>(() =>
            switcher.UpdateModelBeforeStartAsync(business.TaskId, "profile-3"));

        var completed = await tasks.StartAsync(business.TaskId);
        Assert.Equal(TaskStatus.Completed, completed.Status);
        Assert.True(resolver.SnapshotResolutions >= 2);
        Assert.Contains("profile-2", resolver.LastSnapshotProfile);
        await Assert.ThrowsAsync<TaskStateException>(() =>
            switcher.UpdateModelBeforeStartAsync(business.TaskId, "profile-1"));

        var calls = await tasks.GetModelCallsAsync(business.TaskId);
        Assert.NotEmpty(calls);
        Assert.All(calls, call =>
        {
            Assert.Equal("2", call.ProfileVersion);
            Assert.Contains("Second Profile", call.ProfileSnapshotJson);
        });
    }

    [Fact]
    public async Task CreationPolicy_IsCalledBeforePersistingTasks()
    {
        var denied = false;
        await using var host = await TestEngineHost.CreateAsync(configureServices: services =>
            services.AddSingleton<ITaskCreationPolicy>(new DenyPolicy(() => denied = true)));
        var tasks = host.Get<ITaskManager>();
        await Assert.ThrowsAsync<TaskCreationDeniedException>(() => tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = ExampleTaskTypes.RequirementImport,
            Input = TestEngineHost.RequirementInput(),
            SourceType = TaskSourceType.User,
        }));
        Assert.True(denied);
        Assert.Empty(await tasks.QueryTasksAsync());
    }

    [Fact]
    public async Task ExistingDatabaseWithoutNewColumns_IsUpgradedInPlaceAndKeepsRows()
    {
        var root = Path.Combine(Path.GetTempPath(), "AI.HumanCollaboration.Tests", "legacy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "legacy.db");
        var taskId = Guid.NewGuid();
        var created = DateTime.UtcNow.AddMinutes(-5).ToString("O");
        try
        {
            await using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE tasks (
                        task_id TEXT PRIMARY KEY, task_type TEXT NOT NULL, task_name TEXT NOT NULL,
                        definition_id TEXT NOT NULL, definition_version TEXT NOT NULL, definition_snapshot_json TEXT NOT NULL,
                        status TEXT NOT NULL, created_time TEXT NOT NULL, started_time TEXT NULL, completed_time TEXT NULL,
                        updated_time TEXT NOT NULL, input_snapshot_json TEXT NOT NULL, business_context_json TEXT NULL,
                        model_profile TEXT NULL, current_stage TEXT NULL, progress REAL NOT NULL DEFAULT 0,
                        checkpoint_json TEXT NOT NULL DEFAULT '{}', pending_interaction_id TEXT NULL,
                        result_json TEXT NULL, error_json TEXT NULL
                    );
                    """;
                await command.ExecuteNonQueryAsync();
                command.CommandText = """
                    INSERT INTO tasks (task_id, task_type, task_name, definition_id, definition_version, definition_snapshot_json,
                        status, created_time, updated_time, input_snapshot_json, model_profile, checkpoint_json)
                    VALUES ($id, 'legacy', 'Legacy task', 'legacy.v1', '1.0.0', '{}', 'Completed', $time, $time, '{}', 'offline', '{}');
                    """;
                command.Parameters.AddWithValue("$id", taskId.ToString("D"));
                command.Parameters.AddWithValue("$time", created);
                await command.ExecuteNonQueryAsync();
            }

            var store = new SqliteTaskStore(path);
            await store.InitializeAsync();
            await store.InitializeAsync();
            var task = await store.GetTaskAsync(taskId);
            Assert.NotNull(task);
            Assert.Equal("Legacy task", task!.TaskName);
            Assert.Equal("offline", task.ModelProfile);
            Assert.Null(task.SourceType);
            Assert.Null(task.ModelProfileSnapshotJson);
            Assert.Null(task.ReasoningLevel);
            Assert.Null(task.AllowedReasoningLevelsJson);
            Assert.Equal(TaskStatus.Completed, task.Status);

            await using var verify = new SqliteConnection($"Data Source={path};Pooling=False");
            await verify.OpenAsync();
            await using var columns = verify.CreateCommand();
            columns.CommandText = "PRAGMA table_info(tasks);";
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using var reader = await columns.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                names.Add(reader.GetString(1));
            }

            Assert.Contains("source_type", names);
            Assert.Contains("business_object_id", names);
            Assert.Contains("model_profile_snapshot_json", names);
            Assert.Contains("model_selection_mode", names);
            Assert.Contains("reasoning_level", names);
            Assert.Contains("allowed_reasoning_levels_json", names);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task RequirementImportExample_AcceptsModelQuestionOptionsAsStrings_AndContinuesAfterAnswer()
    {
        var provider = new FlexibleEnvelopeProvider();
        await using var host = await TestEngineHost.CreateAsync(resolverOverride: new SingleEnvelopeResolver(provider));
        var tasks = host.Get<ITaskManager>();
        var interactions = host.Get<IInteractionService>();
        var input = TestEngineHost.RequirementInput();

        var created = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = ExampleTaskTypes.RequirementImport,
            Input = input,
        });
        var waiting = await tasks.StartAsync(created.TaskId);
        Assert.Equal(TaskStatus.WaitingForUser, waiting.Status);

        var pending = Assert.Single(await interactions.GetPendingAsync(created.TaskId));
        Assert.Equal(InteractionType.SingleChoice, pending.Type);
        Assert.Equal(["A", "B"], pending.Options.Select(option => option.Title).ToArray());
        await interactions.SubmitAsync(new InteractionSubmission
        {
            InteractionId = pending.InteractionId,
            Response = InteractionResponse.ForChoice("opt-2"),
        });

        var finished = await tasks.GetTaskAsync(created.TaskId);
        Assert.Equal(TaskStatus.Completed, finished!.Status);
        Assert.Equal("final summary", finished.Result?.Summary);
        Assert.Equal(2, provider.CallCount);
    }

    [Fact]
    public async Task LengthLimitedModelResponse_IsSurfacedWithoutAlteringContentOrAutoContinuing()
    {
        var provider = new FlexibleEnvelopeProvider { FinalFinishReason = "length" };
        await using var host = await TestEngineHost.CreateAsync(resolverOverride: new SingleEnvelopeResolver(provider));
        var tasks = host.Get<ITaskManager>();
        var interactions = host.Get<IInteractionService>();

        var created = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = ExampleTaskTypes.RequirementImport,
            Input = TestEngineHost.RequirementInput(),
        });
        await tasks.StartAsync(created.TaskId);
        var pending = Assert.Single(await interactions.GetPendingAsync(created.TaskId));
        await interactions.SubmitAsync(new InteractionSubmission
        {
            InteractionId = pending.InteractionId,
            Response = InteractionResponse.ForChoice("opt-2"),
        });

        var finished = await tasks.GetTaskAsync(created.TaskId);
        Assert.Equal(TaskStatus.Completed, finished!.Status);
        Assert.Equal(2, provider.CallCount);
        var messages = await tasks.GetMessagesAsync(created.TaskId);
        var finalText = messages.Last(message => message.Type == MessageType.Text);
        Assert.Contains("\"final summary\"", finalText.Content, StringComparison.Ordinal);
        using (var metadata = JsonDocument.Parse(finalText.MetadataJson!))
        {
            Assert.True(TryGetBoolean(metadata.RootElement, "truncated"));
            Assert.Equal("length", TryGetString(metadata.RootElement, "finishReason"));
        }

        Assert.Contains(messages, message =>
            message.Type == MessageType.Status
            && message.Content.Contains("finish_reason=length", StringComparison.Ordinal)
            && message.Content.Contains("Token 上限", StringComparison.Ordinal)
            && message.Content.Contains("不会自动续写", StringComparison.Ordinal));
        Assert.Contains(finished.Result!.Warnings, warning =>
            warning.Contains("Token 上限", StringComparison.Ordinal)
            && warning.Contains("未自动续写", StringComparison.Ordinal));
    }

    private sealed class SnapshotTestResolver : IModelProviderResolver, IModelProviderSnapshotResolver
    {
        public int SnapshotResolutions { get; private set; }
        public string? LastSnapshotProfile { get; private set; }
        public IReadOnlyCollection<string> ProfileNames { get; } = ["profile-1", "profile-2", "profile-3"];
        public string DefaultProfileName => "profile-1";

        public ModelProviderSelection Resolve(string? profileName = null)
        {
            var name = string.IsNullOrWhiteSpace(profileName) ? DefaultProfileName : profileName!;
            return Build(name, name == "profile-2" ? 2 : name == "profile-3" ? 3 : 1);
        }

        public ModelProviderSelection ResolveSnapshot(string profileName, string? profileVersion, string? snapshotJson)
        {
            SnapshotResolutions++;
            LastSnapshotProfile = snapshotJson;
            var version = string.IsNullOrWhiteSpace(profileVersion) ? 1 : int.Parse(profileVersion);
            return Build(profileName, version);
        }

        private ModelProviderSelection Build(string profileName, int version)
        {
            var display = profileName == "profile-2" ? "Second Profile" : profileName == "profile-3" ? "Third Profile" : "First Profile";
            var snapshot = JsonSerializer.Serialize(new ModelProfileSnapshot
            {
                ProfileId = profileName,
                DisplayName = display,
                Version = version.ToString(),
                Provider = "openai-compatible",
                Model = "test-model",
                Endpoint = "http://localhost/v1",
                Temperature = 0,
                MaxTokens = 1024,
                TimeoutSeconds = 30,
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return new ModelProviderSelection
            {
                ProfileName = profileName,
                ProfileDisplayName = display,
                ProfileVersion = version.ToString(),
                ProfileSnapshotJson = snapshot,
                Provider = new EnvelopeProvider(),
                ModelName = "test-model",
                Temperature = 0,
                MaxTokens = 1024,
            };
        }
    }

    private sealed class EnvelopeProvider : IModelProvider
    {
        public string ProviderId => "test-envelope";

        public Task<ModelResponse> GenerateAsync(ModelRequest request, CancellationToken cancellationToken)
        {
            var text = request.Messages.LastOrDefault()?.Content ?? string.Empty;
            var content = text.Contains("StageKey=requirement.analysis", StringComparison.Ordinal)
                ? """{"status":"ready","summary":"分析完成","questions":[],"candidates":[]}"""
                : """
                  {"summary":"已完成","candidates":[{"id":"C-1","title":"候选","description":"候选描述","source":"test","priority":"High","confidence":0.8}]}
                  """;
            return Task.FromResult(new ModelResponse
            {
                Content = content,
                FinishReason = "stop",
                Usage = new ModelUsage { PromptTokens = 10, CompletionTokens = 10, TotalTokens = 20 },
            });
        }
    }

    private sealed class DenyPolicy(Action markDenied) : ITaskCreationPolicy
    {
        public ValueTask AuthorizeAsync(CreateTaskRequest request, CancellationToken cancellationToken = default)
        {
            markDenied();
            throw new TaskCreationDeniedException("denied by test policy");
        }
    }

    private sealed class SingleEnvelopeResolver(IModelProvider provider) : IModelProviderResolver
    {
        public IReadOnlyCollection<string> ProfileNames { get; } = ["offline"];
        public string DefaultProfileName => "offline";

        public ModelProviderSelection Resolve(string? profileName = null) => new()
        {
            ProfileName = "offline",
            Provider = provider,
            ModelName = "test-model",
            Temperature = 0,
            MaxTokens = 1024,
        };
    }

    private sealed class FlexibleEnvelopeProvider : IModelProvider
    {
        public string ProviderId => "test-flexible-envelope";
        public int CallCount { get; private set; }
        public string FinalFinishReason { get; init; } = "stop";

        public Task<ModelResponse> GenerateAsync(ModelRequest request, CancellationToken cancellationToken)
        {
            CallCount++;
            var text = request.Messages.LastOrDefault()?.Content ?? string.Empty;
            var isAnalysis = text.Contains("StageKey=requirement.analysis", StringComparison.Ordinal);
            var content = isAnalysis
                ? """
                  {"status":"needs_info","summary":"needs info","questions":[{"id":"Q1","type":"SingleChoice","question":"Choose one","options":["A","B"]}],"candidates":[]}
                  """
                : """
                  {"summary":"final summary","candidates":[{"id":"C-1","title":"Candidate","description":"Description","source":"test","priority":"High","confidence":0.8}]}
                  """;
            return Task.FromResult(new ModelResponse
            {
                Content = content,
                FinishReason = isAnalysis ? "stop" : FinalFinishReason,
                Usage = new ModelUsage { PromptTokens = 10, CompletionTokens = 10, TotalTokens = 20 },
            });
        }
    }

    private static bool TryGetBoolean(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.True)
            {
                return true;
            }
        }

        return false;
    }

    private static string? TryGetString(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString();
            }
        }

        return null;
    }
}

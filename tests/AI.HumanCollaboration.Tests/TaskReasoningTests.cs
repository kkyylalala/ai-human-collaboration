using System.Text.Json;
using System.Text.Json.Serialization;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Contracts;
using AI.HumanCollaboration.Abstractions.Models;
using Xunit;

namespace AI.HumanCollaboration.Tests;

public sealed class TaskReasoningTests
{
    [Fact]
    public async Task CreateAndExecute_FreezesReasoningMappingInSnapshot_AndRecordsCallMetadata()
    {
        var resolver = new ReasoningTestResolver
        {
            Reasoning = ModelCapabilityStatus.Supported,
            MappingConfirmed = true,
        };
        resolver.Mappings[ReasoningLevel.High] = Mapping("high");
        await using var host = await TestEngineHost.CreateAsync(resolverOverride: resolver);
        Register(host);
        var tasks = host.Get<ITaskManager>();

        var created = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = ReasoningTestExecutor.TypeName,
            Input = Input(),
            ModelProfile = "model-a",
            ReasoningLevel = "High",
        });
        Assert.Equal("model-a", created.Task.ModelProfile);
        Assert.Equal("High", created.Task.ReasoningLevel);
        using (var snapshot = JsonDocument.Parse(created.Task.ModelProfileSnapshotJson!))
        {
            Assert.Equal("High", snapshot.RootElement.GetProperty("reasoningLevel").GetString());
            Assert.Equal("high", snapshot.RootElement.GetProperty("reasoningMapping").GetProperty("parameterValue").GetString());
            Assert.Equal(1, snapshot.RootElement.GetProperty("configurationVersion").GetInt32());
        }

        // Current configuration changes after task creation. The task must execute with its snapshot.
        resolver.Version = 2;
        resolver.Mappings[ReasoningLevel.High] = Mapping("changed-after-create");

        var completed = await tasks.StartAsync(created.TaskId);
        Assert.Equal(TaskStatus.Completed, completed.Status);
        Assert.NotNull(resolver.LastRequest);
        Assert.Equal(ReasoningLevel.High, resolver.LastRequest!.ReasoningLevel);
        Assert.NotNull(resolver.LastSelection?.ReasoningMapping);
        Assert.Equal("high", resolver.LastSelection!.ReasoningMapping!.ParameterValue);
        Assert.Equal(1, resolver.GenerateCalls);

        var call = Assert.Single(await tasks.GetModelCallsAsync(created.TaskId));
        Assert.Equal("provider-1", call.ProviderId);
        Assert.Equal("model-a", call.ModelId);
        Assert.Equal("Fake Provider", call.ProviderName);
        Assert.Equal(ModelApiProtocol.OpenAiChatCompletions, call.Protocol);
        Assert.Equal(ReasoningLevel.High, call.ReasoningLevel);
        using var request = JsonDocument.Parse(call.RequestJson);
        Assert.Equal("High", request.RootElement.GetProperty("reasoningLevel").GetString());
        Assert.Equal("OpenAiChatCompletions", request.RootElement.GetProperty("protocol").GetString());
    }

    [Fact]
    public async Task Off_OmitsReasoningParameter_AndMissingMappingBlocksNonOff()
    {
        var resolver = new ReasoningTestResolver
        {
            Reasoning = ModelCapabilityStatus.Supported,
            MappingConfirmed = true,
        };
        resolver.Mappings[ReasoningLevel.High] = Mapping("high");
        await using var host = await TestEngineHost.CreateAsync(resolverOverride: resolver);
        Register(host);
        var tasks = host.Get<ITaskManager>();

        var off = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = ReasoningTestExecutor.TypeName,
            Input = Input(),
            ModelProfile = "model-a",
            ReasoningLevel = "Off",
        });
        var completed = await tasks.StartAsync(off.TaskId);
        Assert.Equal(TaskStatus.Completed, completed.Status);
        Assert.Equal(ReasoningLevel.Off, resolver.LastRequest!.ReasoningLevel);
        Assert.Null(resolver.LastSelection!.ReasoningMapping);
        Assert.Equal(ReasoningLevel.Off, Assert.Single(await tasks.GetModelCallsAsync(off.TaskId)).ReasoningLevel);

        resolver.Mappings.Clear();
        await Assert.ThrowsAsync<ModelConfigurationException>(() => tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = ReasoningTestExecutor.TypeName,
            Input = Input(),
            ModelProfile = "model-a",
            ReasoningLevel = "High",
        }));
    }

    [Fact]
    public async Task UnconfirmedCapability_BlocksJsonRequestBeforeProviderCall()
    {
        var resolver = new ReasoningTestResolver
        {
            Json = ModelCapabilityStatus.Unknown,
        };
        await using var host = await TestEngineHost.CreateAsync(resolverOverride: resolver);
        Register(host, requestJson: true);
        var tasks = host.Get<ITaskManager>();
        var created = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = ReasoningTestExecutor.TypeName,
            Input = Input(),
            ModelProfile = "model-a",
            ReasoningLevel = "Off",
        });
        var failed = await tasks.StartAsync(created.TaskId);
        Assert.Equal(TaskStatus.Failed, failed.Status);
        Assert.Contains("JSON 输出", failed.Error!.Message, StringComparison.Ordinal);
        Assert.Equal(0, resolver.GenerateCalls);
    }

    [Fact]
    public async Task PreStartSwitch_ChangesModelAndReasoning_ThenLocksAfterStart()
    {
        var resolver = new ReasoningTestResolver
        {
            Reasoning = ModelCapabilityStatus.Supported,
            MappingConfirmed = true,
        };
        resolver.Mappings[ReasoningLevel.Low] = Mapping("low", "reasoning_effort", ReasoningLevel.Low);
        await using var host = await TestEngineHost.CreateAsync(resolverOverride: resolver);
        Register(host);
        var tasks = host.Get<ITaskManager>();
        var switches = host.Get<ITaskModelSwitchService>();
        var created = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = ReasoningTestExecutor.TypeName,
            Input = Input(),
            ModelProfile = "model-a",
            ReasoningLevel = "Off",
        });

        var updated = await switches.UpdateExecutionConfigurationBeforeStartAsync(created.TaskId, "model-b", "Low");
        Assert.Equal("model-b", updated.ModelProfile);
        Assert.Equal("Low", updated.ReasoningLevel);
        using (var snapshot = JsonDocument.Parse(updated.ModelProfileSnapshotJson!))
        {
            Assert.Equal("model-b", snapshot.RootElement.GetProperty("model").GetString());
            Assert.Equal("Low", snapshot.RootElement.GetProperty("reasoningLevel").GetString());
        }

        var completed = await tasks.StartAsync(created.TaskId);
        Assert.Equal(TaskStatus.Completed, completed.Status);
        Assert.Equal("model-b", resolver.LastRequest!.ModelName);
        Assert.Equal(ReasoningLevel.Low, resolver.LastRequest.ReasoningLevel);

        await Assert.ThrowsAsync<TaskStateException>(() =>
            switches.UpdateExecutionConfigurationBeforeStartAsync(created.TaskId, "model-a", "Off"));
    }

    [Fact]
    public async Task PreStartSwitch_RejectedWhileWaitingForUser()
    {
        var resolver = new ReasoningTestResolver();
        await using var host = await TestEngineHost.CreateAsync(resolverOverride: resolver);
        Register(host);
        host.Get<ITaskExecutorRegistry>().Register(new WaitingExecutor());
        var tasks = host.Get<ITaskManager>();
        var switches = host.Get<ITaskModelSwitchService>();
        var created = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = ReasoningTestExecutor.TypeName,
            Input = Input(),
            ModelProfile = "model-a",
            ReasoningLevel = "Off",
        });
        var waiting = await tasks.StartAsync(created.TaskId);
        Assert.Equal(TaskStatus.WaitingForUser, waiting.Status);
        await Assert.ThrowsAsync<TaskStateException>(() =>
            switches.UpdateExecutionConfigurationBeforeStartAsync(created.TaskId, "model-b", "Off"));
    }

    [Fact]
    public async Task BusinessTask_EnforcesModelAndReasoningAllowLists()
    {
        var resolver = new ReasoningTestResolver
        {
            Reasoning = ModelCapabilityStatus.Supported,
            MappingConfirmed = true,
        };
        resolver.Mappings[ReasoningLevel.Low] = Mapping("low", level: ReasoningLevel.Low);
        resolver.Mappings[ReasoningLevel.High] = Mapping("high");
        await using var host = await TestEngineHost.CreateAsync(resolverOverride: resolver);
        Register(host);
        var tasks = host.Get<ITaskManager>();
        var switches = host.Get<ITaskModelSwitchService>();

        var created = await tasks.CreateTaskAsync(new CreateTaskRequest
        {
            TaskType = ReasoningTestExecutor.TypeName,
            Input = Input(),
            ModelProfile = "model-a",
            ReasoningLevel = "Off",
            SourceType = TaskSourceType.BusinessModule,
            BusinessModuleId = "module",
            BusinessObjectId = "object",
            ModelSelectionMode = ModelSelectionPolicyMode.Fixed,
            AllowedReasoningLevelsJson = "[\"Off\",\"Low\"]",
        });

        await Assert.ThrowsAsync<TaskCreationDeniedException>(() =>
            switches.UpdateExecutionConfigurationBeforeStartAsync(created.TaskId, "model-a", "High"));
        await Assert.ThrowsAsync<TaskCreationDeniedException>(() =>
            switches.UpdateExecutionConfigurationBeforeStartAsync(created.TaskId, "model-b", "Off"));

        var updated = await switches.UpdateExecutionConfigurationBeforeStartAsync(created.TaskId, "model-a", "Low");
        Assert.Equal("Low", updated.ReasoningLevel);
        Assert.Equal("model-a", updated.ModelProfile);
    }

    private static void Register(TestEngineHost host, bool requestJson = false)
    {
        var definition = new TaskDefinition
        {
            DefinitionId = "reasoning-test.v1",
            TaskType = ReasoningTestExecutor.TypeName,
            TaskName = "Reasoning test",
            Version = "1.0.0",
            Enabled = true,
            InputSchema = JsonSchema.Any,
            OutputSchema = JsonSchema.Any,
            Prompt = new PromptDefinition { Role = "test", UserTemplate = "${InputContent}" },
        };
        host.Get<ITaskDefinitionCatalog>().Register(definition);
        host.Get<ITaskExecutorRegistry>().Register(new ReasoningTestExecutor(requestJson));
    }

    private static JsonElement Input() => JsonSerializer.SerializeToElement(new { value = "test" });

    private static ModelReasoningMapping Mapping(
        string value,
        string name = "reasoning.effort",
        ReasoningLevel level = ReasoningLevel.High) => new()
    {
        Level = level,
        ParameterName = name,
        ParameterValue = value,
        IsConfirmed = true,
    };

    private sealed class ReasoningTestExecutor(bool requestJson) : ITaskExecutor
    {
        public const string TypeName = "reasoning-test";
        public string TaskType => ReasoningTestExecutor.TypeName;

        public async Task<TaskResult> ExecuteAsync(ITaskExecutionContext context, CancellationToken cancellationToken)
        {
            _ = await context.CallModelAsync(
                null,
                requestJson ? "{\"type\":\"object\"}" : null,
                cancellationToken).ConfigureAwait(false);
            return new TaskResult
            {
                TaskId = context.TaskId,
                TaskType = TaskType,
                Status = TaskStatus.Completed,
                Summary = "done",
            };
        }
    }

    private sealed class WaitingExecutor : ITaskExecutor
    {
        public string TaskType => ReasoningTestExecutor.TypeName;

        public async Task<TaskResult> ExecuteAsync(ITaskExecutionContext context, CancellationToken cancellationToken)
        {
            _ = await context.AskAsync(new InteractionRequestDraft
            {
                Key = "reasoning-wait",
                Title = "等待用户输入",
                Description = "用于验证 WaitingForUser 状态下不能切换任务配置。",
                Type = InteractionType.TextInput,
                Required = true,
            }, cancellationToken).ConfigureAwait(false);
            return new TaskResult
            {
                TaskId = context.TaskId,
                TaskType = TaskType,
                Status = TaskStatus.Completed,
                Summary = "done",
            };
        }
    }

    private sealed class RecordingProvider(ReasoningTestResolver owner) : IModelProvider
    {
        public string ProviderId => "provider-1";

        public Task<ModelResponse> GenerateAsync(ModelRequest request, CancellationToken cancellationToken)
        {
            owner.GenerateCalls++;
            owner.LastRequest = request;
            return Task.FromResult(new ModelResponse
            {
                Content = "ok",
                FinishReason = "stop",
                Usage = new ModelUsage { PromptTokens = 3, CompletionTokens = 1, TotalTokens = 4 },
            });
        }
    }

    private sealed class ReasoningTestResolver : IModelProviderResolver, IModelProviderReasoningResolver, IModelProviderSnapshotResolver
    {
        private static readonly JsonSerializerOptions SnapshotJsonOptions = new(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() },
        };

        private ModelCapabilities _capabilities = new()
        {
            TextInput = ModelCapabilityStatus.Supported,
            JsonOutput = ModelCapabilityStatus.Unknown,
            Reasoning = ModelCapabilityStatus.Unknown,
        };
        private readonly RecordingProvider _provider;

        public ReasoningTestResolver()
        {
            _provider = new RecordingProvider(this);
        }

        public IReadOnlyCollection<string> ProfileNames => ["model-a", "model-b"];
        public string DefaultProfileName => "model-a";
        public int Version { get; set; } = 1;
        public bool MappingConfirmed { get; set; }
        public Dictionary<ReasoningLevel, ModelReasoningMapping> Mappings { get; } = [];
        public ModelRequest? LastRequest { get; set; }
        public ModelProviderSelection? LastSelection { get; private set; }
        public int GenerateCalls { get; set; }

        public ModelCapabilityStatus Reasoning
        {
            get => _capabilities.Reasoning;
            set => _capabilities = _capabilities with { Reasoning = value };
        }

        public ModelCapabilityStatus Json
        {
            get => _capabilities.JsonOutput;
            set => _capabilities = _capabilities with { JsonOutput = value };
        }

        public ModelProviderSelection Resolve(string? profileName = null) =>
            Build(profileName ?? DefaultProfileName, null, null, Version);

        public ModelProviderSelection Resolve(string? profileName, ReasoningLevel? reasoningLevel)
        {
            var selected = reasoningLevel ?? ReasoningLevel.Off;
            ModelReasoningMapping? mapping = null;
            if (selected != ReasoningLevel.Off)
            {
                if (Reasoning != ModelCapabilityStatus.Supported)
                {
                    throw new ModelConfigurationException("推理能力未确认或不支持。");
                }

                if (!MappingConfirmed || !Mappings.TryGetValue(selected, out mapping) || !mapping.IsConfirmed)
                {
                    throw new ModelConfigurationException($"未确认推理等级 {selected} 的映射。");
                }
            }

            return Build(profileName ?? DefaultProfileName, selected, mapping, Version);
        }

        public ModelProviderSelection ResolveSnapshot(string profileName, string? profileVersion, string? snapshotJson)
        {
            var snapshot = JsonSerializer.Deserialize<ModelProfileSnapshot>(snapshotJson!, SnapshotJsonOptions)
                ?? throw new ModelConfigurationException("snapshot missing");
            return Build(
                snapshot.ModelId ?? profileName,
                snapshot.ReasoningLevel is null ? null : Enum.Parse<ReasoningLevel>(snapshot.ReasoningLevel, ignoreCase: true),
                snapshot.ReasoningMapping,
                int.TryParse(snapshot.Version, out var version) ? version : 1,
                snapshotJson!);
        }

        private ModelProviderSelection Build(
            string profileName,
            ReasoningLevel? level,
            ModelReasoningMapping? mapping,
            int version,
            string? existingSnapshotJson = null)
        {
            var snapshot = new ModelProfileSnapshot
            {
                ProfileId = profileName,
                DisplayName = profileName,
                Version = version.ToString(),
                Provider = "openai-compatible",
                Model = profileName,
                Endpoint = "http://localhost",
                ModelId = profileName,
                ProviderId = "provider-1",
                ProviderName = "Fake Provider",
                Protocol = ModelApiProtocol.OpenAiChatCompletions.ToString(),
                BaseUrl = "http://localhost",
                ReasoningLevel = level?.ToString(),
                ReasoningMapping = mapping,
                ReasoningConfiguration = new ModelReasoningConfiguration
                {
                    SupportStatus = Reasoning,
                    MappingConfirmed = MappingConfirmed,
                    Levels = Mappings.Values.ToArray(),
                },
                Capabilities = _capabilities,
                ModelParameters = new ModelParameters { Temperature = 0.1, MaxTokens = 128 },
                ConfigurationVersion = version,
                SnapshotTime = DateTime.UtcNow,
            };
            var selection = new ModelProviderSelection
            {
                ProfileName = profileName,
                ProfileDisplayName = profileName,
                ProfileVersion = version.ToString(),
                ProfileSnapshotJson = existingSnapshotJson ?? JsonSerializer.Serialize(snapshot, SnapshotJsonOptions),
                Provider = _provider,
                ModelName = profileName,
                Temperature = 0.1,
                MaxTokens = 128,
                ModelId = profileName,
                ProviderId = "provider-1",
                ProviderDisplayName = "Fake Provider",
                Protocol = ModelApiProtocol.OpenAiChatCompletions,
                BaseUrl = "http://localhost",
                ReasoningLevel = level,
                ReasoningMapping = mapping,
                Capabilities = _capabilities,
                ModelParameters = snapshot.ModelParameters,
            };
            LastSelection = selection;
            return selection;
        }
    }
}

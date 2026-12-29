using System.Globalization;
using System.Text;
using System.Text.Json;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Contracts;
using AI.HumanCollaboration.Abstractions.Models;
using Microsoft.Data.Sqlite;

namespace AI.HumanCollaboration.Infrastructure.Persistence;

/// <summary>SQLite implementation of the replaceable task store. All values are parameterized.</summary>
public sealed class SqliteTaskStore : ITaskStore
{
    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public SqliteTaskStore(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("数据库路径不能为空。", nameof(databasePath));
        }

        _databasePath = Path.GetFullPath(databasePath);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            ForeignKeys = true,
        }.ToString();
    }

    public string DatabasePath => _databasePath;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = Path.GetDirectoryName(_databasePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA journal_mode=WAL;";
                await pragma.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var sql in Schema)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // Additive, in-place schema upgrades for already existing databases. Existing rows
            // remain untouched and nullable fields fall back to the legacy behavior.
            foreach (var (column, definition) in TaskUpgradeColumns)
            {
                await EnsureColumnAsync(connection, "tasks", column, definition, cancellationToken).ConfigureAwait(false);
            }

            foreach (var (column, definition) in ModelCallUpgradeColumns)
            {
                await EnsureColumnAsync(connection, "model_calls", column, definition, cancellationToken).ConfigureAwait(false);
            }

            await using (var index = connection.CreateCommand())
            {
                index.CommandText = "CREATE INDEX IF NOT EXISTS ix_tasks_source_scope ON tasks(source_type, business_module_id, business_object_id);";
                await index.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (SqliteException exception)
        {
            throw new PersistenceException($"无法初始化 SQLite 任务数据库：{exception.Message}", exception);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public Task SaveTaskAsync(TaskRecord task, bool isNew, CancellationToken cancellationToken = default)
    {
        return WriteAsync(async (connection, ct) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO tasks (
                    task_id, task_type, task_name, definition_id, definition_version, definition_snapshot_json,
                    status, created_time, started_time, completed_time, updated_time, input_snapshot_json,
                    business_context_json, model_profile, source_type, business_module_id, business_object_id,
                    model_profile_version, model_profile_snapshot_json, model_selection_mode,
                    allowed_model_profile_ids_json, reasoning_level, allowed_reasoning_levels_json,
                    current_stage, progress, checkpoint_json,
                    pending_interaction_id, result_json, error_json)
                VALUES (
                    $id, $type, $name, $defid, $defver, $defjson, $status, $created, $started, $completed,
                    $updated, $input, $context, $profile, $sourcetype, $module, $businessobject,
                    $profileversion, $profilesnapshot, $selectionmode, $allowedprofiles,
                    $reasoning, $allowedreasoning,
                    $stage, $progress, $checkpoint, $pending, $result, $error)
                ON CONFLICT(task_id) DO UPDATE SET
                    task_type=excluded.task_type, task_name=excluded.task_name, definition_id=excluded.definition_id,
                    definition_version=excluded.definition_version, definition_snapshot_json=excluded.definition_snapshot_json,
                    status=excluded.status, created_time=excluded.created_time, started_time=excluded.started_time,
                    completed_time=excluded.completed_time, updated_time=excluded.updated_time, input_snapshot_json=excluded.input_snapshot_json,
                    business_context_json=excluded.business_context_json, model_profile=excluded.model_profile,
                    source_type=excluded.source_type, business_module_id=excluded.business_module_id,
                    business_object_id=excluded.business_object_id,
                    model_profile_version=excluded.model_profile_version,
                    model_profile_snapshot_json=excluded.model_profile_snapshot_json,
                    model_selection_mode=excluded.model_selection_mode,
                    allowed_model_profile_ids_json=excluded.allowed_model_profile_ids_json,
                    reasoning_level=excluded.reasoning_level,
                    allowed_reasoning_levels_json=excluded.allowed_reasoning_levels_json,
                    current_stage=excluded.current_stage, progress=excluded.progress, checkpoint_json=excluded.checkpoint_json,
                    pending_interaction_id=excluded.pending_interaction_id, result_json=excluded.result_json, error_json=excluded.error_json;
                """;
            Add(command, "$id", task.TaskId.ToString("D"));
            Add(command, "$type", task.TaskType);
            Add(command, "$name", task.TaskName);
            Add(command, "$defid", task.TaskDefinitionId);
            Add(command, "$defver", task.TaskDefinitionVersion);
            Add(command, "$defjson", task.DefinitionSnapshotJson);
            Add(command, "$status", task.Status.ToString());
            Add(command, "$created", DbDate(task.CreatedTime));
            Add(command, "$started", DbDate(task.StartedTime));
            Add(command, "$completed", DbDate(task.CompletedTime));
            Add(command, "$updated", DbDate(task.UpdatedTime));
            Add(command, "$input", task.InputSnapshotJson);
            Add(command, "$context", task.BusinessContextJson);
            Add(command, "$profile", task.ModelProfile);
            Add(command, "$sourcetype", task.SourceType?.ToString());
            Add(command, "$module", task.BusinessModuleId);
            Add(command, "$businessobject", task.BusinessObjectId);
            Add(command, "$profileversion", task.ModelProfileVersion);
            Add(command, "$profilesnapshot", task.ModelProfileSnapshotJson);
            Add(command, "$selectionmode", task.ModelSelectionMode?.ToString());
            Add(command, "$allowedprofiles", task.AllowedModelProfileIdsJson);
            Add(command, "$reasoning", task.ReasoningLevel);
            Add(command, "$allowedreasoning", task.AllowedReasoningLevelsJson);
            Add(command, "$stage", task.CurrentStage);
            Add(command, "$progress", task.Progress);
            Add(command, "$checkpoint", task.CheckpointJson);
            Add(command, "$pending", task.PendingInteractionId?.ToString("D"));
            Add(command, "$result", task.Result is null ? null : JsonDefaults.Serialize(task.Result));
            Add(command, "$error", task.Error is null ? null : JsonDefaults.Serialize(task.Error));
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken);
    }

    public async Task<TaskRecord?> GetTaskAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT * FROM tasks WHERE task_id = $id;";
            Add(command, "$id", taskId.ToString("D"));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadTask(reader) : null;
        }
        catch (SqliteException exception)
        {
            throw new PersistenceException($"读取任务失败：{exception.Message}", exception);
        }
    }

    public async Task<IReadOnlyList<TaskRecord>> QueryTasksAsync(TaskQuery? query = null, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            var sql = new StringBuilder("SELECT * FROM tasks WHERE 1=1");
            if (!string.IsNullOrWhiteSpace(query?.SearchText))
            {
                sql.Append(" AND instr(lower(coalesce(task_name,'') || ' ' || coalesce(task_type,'') || ' ' || coalesce(definition_id,'') || ' ' || coalesce(input_snapshot_json,'') || ' ' || coalesce(business_context_json,'') || ' ' || coalesce(result_json,'')), lower($search)) > 0");
                Add(command, "$search", query!.SearchText!.Trim());
            }

            if (query?.Status is { } status)
            {
                sql.Append(" AND status = $status");
                Add(command, "$status", status.ToString());
            }

            if (query?.SourceType is { } sourceType)
            {
                sql.Append(" AND source_type = $sourcetype");
                Add(command, "$sourcetype", sourceType.ToString());
            }

            if (!string.IsNullOrWhiteSpace(query?.BusinessModuleId))
            {
                sql.Append(" AND business_module_id = $module");
                Add(command, "$module", query!.BusinessModuleId!.Trim());
            }

            if (!string.IsNullOrWhiteSpace(query?.BusinessObjectId))
            {
                sql.Append(" AND business_object_id = $businessobject");
                Add(command, "$businessobject", query!.BusinessObjectId!.Trim());
            }

            sql.Append(" ORDER BY updated_time DESC, created_time DESC;");
            command.CommandText = sql.ToString();
            var result = new List<TaskRecord>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                result.Add(ReadTask(reader));
            }

            return result;
        }
        catch (SqliteException exception)
        {
            throw new PersistenceException($"查询任务失败：{exception.Message}", exception);
        }
    }

    public Task<long> AppendMessageAsync(TaskMessage message, CancellationToken cancellationToken = default)
    {
        return WriteAsync(async (connection, ct) =>
        {
            long sequence;
            await using (var maxCommand = connection.CreateCommand())
            {
                maxCommand.CommandText = "SELECT COALESCE(MAX(sequence), 0) + 1 FROM messages WHERE task_id = $task;";
                Add(maxCommand, "$task", message.TaskId.ToString("D"));
                sequence = Convert.ToInt64(await maxCommand.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
            }

            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO messages (task_id, sequence, message_id, role, type, content, created_time, interaction_id, metadata_json) VALUES ($task,$seq,$id,$role,$type,$content,$created,$interaction,$metadata);";
            Add(command, "$task", message.TaskId.ToString("D"));
            Add(command, "$seq", sequence);
            Add(command, "$id", message.MessageId.ToString("D"));
            Add(command, "$role", message.Role.ToString());
            Add(command, "$type", message.Type.ToString());
            Add(command, "$content", message.Content);
            Add(command, "$created", DbDate(message.CreatedTime));
            Add(command, "$interaction", message.InteractionId);
            Add(command, "$metadata", message.MetadataJson);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return sequence;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<TaskMessage>> GetMessagesAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT * FROM messages WHERE task_id = $task ORDER BY sequence;";
            Add(command, "$task", taskId.ToString("D"));
            var result = new List<TaskMessage>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                result.Add(new TaskMessage
                {
                    MessageId = Guid.Parse(Str(reader, "message_id")),
                    TaskId = Guid.Parse(Str(reader, "task_id")),
                    Sequence = reader.GetInt64(reader.GetOrdinal("sequence")),
                    Role = ParseEnum<MessageRole>(Str(reader, "role")),
                    Type = ParseEnum<MessageType>(Str(reader, "type")),
                    Content = Str(reader, "content"),
                    CreatedTime = ParseDate(Str(reader, "created_time")),
                    InteractionId = StrOrNull(reader, "interaction_id"),
                    MetadataJson = StrOrNull(reader, "metadata_json"),
                });
            }

            return result;
        }
        catch (SqliteException exception)
        {
            throw new PersistenceException($"读取消息失败：{exception.Message}", exception);
        }
    }

    public Task SaveInteractionAsync(InteractionRequest interaction, CancellationToken cancellationToken = default)
    {
        return WriteAsync(async (connection, ct) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO interactions (interaction_id, task_id, key, title, description, type, options_json, fields_json, constraints_json, required, created_time, expires_at, status, response_json, answered_time)
                VALUES ($id,$task,$key,$title,$description,$type,$options,$fields,$constraints,$required,$created,$expires,$status,$response,$answered)
                ON CONFLICT(interaction_id) DO UPDATE SET
                    key=excluded.key, title=excluded.title, description=excluded.description, type=excluded.type,
                    options_json=excluded.options_json, fields_json=excluded.fields_json, constraints_json=excluded.constraints_json,
                    required=excluded.required, expires_at=excluded.expires_at, status=excluded.status, response_json=excluded.response_json,
                    answered_time=excluded.answered_time;
                """;
            Add(command, "$id", interaction.InteractionId.ToString("D"));
            Add(command, "$task", interaction.TaskId.ToString("D"));
            Add(command, "$key", interaction.Key);
            Add(command, "$title", interaction.Title);
            Add(command, "$description", interaction.Description);
            Add(command, "$type", interaction.Type.ToString());
            Add(command, "$options", JsonDefaults.Serialize(interaction.Options));
            Add(command, "$fields", JsonDefaults.Serialize(interaction.Fields));
            Add(command, "$constraints", interaction.Constraints is null ? null : JsonDefaults.Serialize(interaction.Constraints));
            Add(command, "$required", interaction.Required ? 1 : 0);
            Add(command, "$created", DbDate(interaction.CreatedTime));
            Add(command, "$expires", DbDate(interaction.ExpiresAt));
            Add(command, "$status", interaction.Status.ToString());
            Add(command, "$response", interaction.Response is null ? null : JsonDefaults.Serialize(interaction.Response));
            Add(command, "$answered", DbDate(interaction.AnsweredTime));
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken);
    }

    public async Task<InteractionRequest?> GetInteractionAsync(Guid interactionId, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT * FROM interactions WHERE interaction_id = $id;";
            Add(command, "$id", interactionId.ToString("D"));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadInteraction(reader) : null;
        }
        catch (SqliteException exception)
        {
            throw new PersistenceException($"读取交互请求失败：{exception.Message}", exception);
        }
    }

    public async Task<InteractionRequest?> FindInteractionByKeyAsync(Guid taskId, string key, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT * FROM interactions WHERE task_id = $task AND key = $key LIMIT 1;";
            Add(command, "$task", taskId.ToString("D"));
            Add(command, "$key", key);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadInteraction(reader) : null;
        }
        catch (SqliteException exception)
        {
            throw new PersistenceException($"按幂等键读取交互请求失败：{exception.Message}", exception);
        }
    }

    public async Task<IReadOnlyList<InteractionRequest>> QueryInteractionsAsync(Guid? taskId = null, InteractionStatus? status = null, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            var sql = new StringBuilder("SELECT * FROM interactions WHERE 1=1");
            if (taskId is { } id)
            {
                sql.Append(" AND task_id = $task");
                Add(command, "$task", id.ToString("D"));
            }

            if (status is { } interactionStatus)
            {
                sql.Append(" AND status = $status");
                Add(command, "$status", interactionStatus.ToString());
            }

            sql.Append(" ORDER BY created_time, interaction_id;");
            command.CommandText = sql.ToString();
            var result = new List<InteractionRequest>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                result.Add(ReadInteraction(reader));
            }

            return result;
        }
        catch (SqliteException exception)
        {
            throw new PersistenceException($"查询交互请求失败：{exception.Message}", exception);
        }
    }

    public Task SaveToolCallAsync(ToolCallRecord call, CancellationToken cancellationToken = default)
    {
        return WriteAsync(async (connection, ct) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO tool_calls (tool_call_id, task_id, step_key, tool_id, tool_name, permission, arguments_json, status, started_time, completed_time, result_json, summary, error, approval_interaction_id, was_approved)
                VALUES ($id,$task,$step,$tool,$name,$permission,$args,$status,$started,$completed,$result,$summary,$error,$approval,$approved)
                ON CONFLICT(tool_call_id) DO UPDATE SET
                    tool_id=excluded.tool_id, tool_name=excluded.tool_name, permission=excluded.permission, arguments_json=excluded.arguments_json,
                    status=excluded.status, started_time=excluded.started_time, completed_time=excluded.completed_time, result_json=excluded.result_json,
                    summary=excluded.summary, error=excluded.error, approval_interaction_id=excluded.approval_interaction_id, was_approved=excluded.was_approved;
                """;
            Add(command, "$id", call.ToolCallId.ToString("D"));
            Add(command, "$task", call.TaskId.ToString("D"));
            Add(command, "$step", call.StepKey);
            Add(command, "$tool", call.ToolId);
            Add(command, "$name", call.ToolName);
            Add(command, "$permission", call.Permission.ToString());
            Add(command, "$args", call.ArgumentsJson);
            Add(command, "$status", call.Status.ToString());
            Add(command, "$started", DbDate(call.StartedTime));
            Add(command, "$completed", DbDate(call.CompletedTime));
            Add(command, "$result", call.ResultJson);
            Add(command, "$summary", call.Summary);
            Add(command, "$error", call.Error);
            Add(command, "$approval", call.ApprovalInteractionId?.ToString("D"));
            Add(command, "$approved", call.WasApproved ? 1 : 0);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken);
    }

    public async Task<ToolCallRecord?> GetToolCallAsync(Guid toolCallId, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT * FROM tool_calls WHERE tool_call_id = $id;";
            Add(command, "$id", toolCallId.ToString("D"));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadToolCall(reader) : null;
        }
        catch (SqliteException exception)
        {
            throw new PersistenceException($"读取工具调用失败：{exception.Message}", exception);
        }
    }

    public async Task<ToolCallRecord?> FindToolCallAsync(Guid taskId, string stepKey, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT * FROM tool_calls WHERE task_id = $task AND step_key = $step LIMIT 1;";
            Add(command, "$task", taskId.ToString("D"));
            Add(command, "$step", stepKey);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadToolCall(reader) : null;
        }
        catch (SqliteException exception)
        {
            throw new PersistenceException($"按步骤读取工具调用失败：{exception.Message}", exception);
        }
    }

    public async Task<IReadOnlyList<ToolCallRecord>> GetToolCallsAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT * FROM tool_calls WHERE task_id = $task ORDER BY started_time, tool_call_id;";
            Add(command, "$task", taskId.ToString("D"));
            var result = new List<ToolCallRecord>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                result.Add(ReadToolCall(reader));
            }

            return result;
        }
        catch (SqliteException exception)
        {
            throw new PersistenceException($"读取工具调用列表失败：{exception.Message}", exception);
        }
    }

    public Task SaveModelCallAsync(ModelCallRecord call, CancellationToken cancellationToken = default)
    {
        return WriteAsync(async (connection, ct) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO model_calls (model_call_id, task_id, provider_id, model_name, model_id, provider_name, protocol, reasoning_level, profile_name, profile_version, profile_snapshot_json, request_json, response_content, prompt_tokens, completion_tokens, total_tokens, status, started_time, completed_time, duration_ms, error_code, error_message)
                VALUES ($id,$task,$provider,$model,$modelid,$providername,$protocol,$reasoning,$profile,$profileversion,$profilesnapshot,$request,$response,$prompt,$completion,$total,$status,$started,$completed,$duration,$errorcode,$errormessage)
                ON CONFLICT(model_call_id) DO UPDATE SET
                    response_content=excluded.response_content, prompt_tokens=excluded.prompt_tokens, completion_tokens=excluded.completion_tokens,
                    total_tokens=excluded.total_tokens, status=excluded.status, completed_time=excluded.completed_time, duration_ms=excluded.duration_ms,
                    error_code=excluded.error_code, error_message=excluded.error_message;
                """;
            Add(command, "$id", call.ModelCallId.ToString("D"));
            Add(command, "$task", call.TaskId.ToString("D"));
            Add(command, "$provider", call.ProviderId);
            Add(command, "$model", call.ModelName);
            Add(command, "$modelid", call.ModelId);
            Add(command, "$providername", call.ProviderName);
            Add(command, "$protocol", call.Protocol?.ToString());
            Add(command, "$reasoning", call.ReasoningLevel?.ToString());
            Add(command, "$profile", call.ProfileName);
            Add(command, "$profileversion", call.ProfileVersion);
            Add(command, "$profilesnapshot", call.ProfileSnapshotJson);
            Add(command, "$request", call.RequestJson);
            Add(command, "$response", call.ResponseContent);
            Add(command, "$prompt", call.Usage.PromptTokens);
            Add(command, "$completion", call.Usage.CompletionTokens);
            Add(command, "$total", call.Usage.TotalTokens);
            Add(command, "$status", call.Status.ToString());
            Add(command, "$started", DbDate(call.StartedTime));
            Add(command, "$completed", DbDate(call.CompletedTime));
            Add(command, "$duration", call.DurationMs);
            Add(command, "$errorcode", call.ErrorCode);
            Add(command, "$errormessage", call.ErrorMessage);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<ModelCallRecord>> GetModelCallsAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT * FROM model_calls WHERE task_id = $task ORDER BY started_time, model_call_id;";
            Add(command, "$task", taskId.ToString("D"));
            var result = new List<ModelCallRecord>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                result.Add(new ModelCallRecord
                {
                    ModelCallId = Guid.Parse(Str(reader, "model_call_id")),
                    TaskId = Guid.Parse(Str(reader, "task_id")),
                    ProviderId = Str(reader, "provider_id"),
                    ModelName = Str(reader, "model_name"),
                    ModelId = StrOrNull(reader, "model_id"),
                    ProviderName = StrOrNull(reader, "provider_name"),
                    Protocol = ParseNullableEnum<ModelApiProtocol>(StrOrNull(reader, "protocol")),
                    ReasoningLevel = ParseNullableEnum<ReasoningLevel>(StrOrNull(reader, "reasoning_level")),
                    ProfileName = StrOrNull(reader, "profile_name"),
                    ProfileVersion = StrOrNull(reader, "profile_version"),
                    ProfileSnapshotJson = StrOrNull(reader, "profile_snapshot_json"),
                    RequestJson = Str(reader, "request_json"),
                    ResponseContent = StrOrNull(reader, "response_content"),
                    Usage = new ModelUsage
                    {
                        PromptTokens = (int)reader.GetInt64(reader.GetOrdinal("prompt_tokens")),
                        CompletionTokens = (int)reader.GetInt64(reader.GetOrdinal("completion_tokens")),
                        TotalTokens = (int)reader.GetInt64(reader.GetOrdinal("total_tokens")),
                    },
                    Status = ParseEnum<ModelCallStatus>(Str(reader, "status")),
                    StartedTime = ParseDate(Str(reader, "started_time")),
                    CompletedTime = StrOrNull(reader, "completed_time") is { } completed ? ParseDate(completed) : null,
                    DurationMs = reader.GetInt64(reader.GetOrdinal("duration_ms")),
                    ErrorCode = StrOrNull(reader, "error_code"),
                    ErrorMessage = StrOrNull(reader, "error_message"),
                });
            }

            return result;
        }
        catch (SqliteException exception)
        {
            throw new PersistenceException($"读取模型调用记录失败：{exception.Message}", exception);
        }
    }

    public Task SaveArtifactAsync(Artifact artifact, CancellationToken cancellationToken = default)
    {
        return WriteAsync(async (connection, ct) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO artifacts (artifact_id, task_id, type, name, description, content, storage_reference, created_time, metadata_json)
                VALUES ($id,$task,$type,$name,$description,$content,$storage,$created,$metadata)
                ON CONFLICT(artifact_id) DO UPDATE SET
                    type=excluded.type, name=excluded.name, description=excluded.description, content=excluded.content,
                    storage_reference=excluded.storage_reference, metadata_json=excluded.metadata_json;
                """;
            Add(command, "$id", artifact.ArtifactId.ToString("D"));
            Add(command, "$task", artifact.TaskId.ToString("D"));
            Add(command, "$type", artifact.Type.ToString());
            Add(command, "$name", artifact.Name);
            Add(command, "$description", artifact.Description);
            Add(command, "$content", artifact.Content);
            Add(command, "$storage", artifact.StorageReference);
            Add(command, "$created", DbDate(artifact.CreatedTime));
            Add(command, "$metadata", JsonDefaults.Serialize(artifact.Metadata));
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<Artifact>> GetArtifactsAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT * FROM artifacts WHERE task_id = $task ORDER BY created_time, artifact_id;";
            Add(command, "$task", taskId.ToString("D"));
            var result = new List<Artifact>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var metadataJson = StrOrNull(reader, "metadata_json");
                result.Add(new Artifact
                {
                    ArtifactId = Guid.Parse(Str(reader, "artifact_id")),
                    TaskId = Guid.Parse(Str(reader, "task_id")),
                    Type = ParseEnum<ArtifactType>(Str(reader, "type")),
                    Name = Str(reader, "name"),
                    Description = Str(reader, "description"),
                    Content = StrOrNull(reader, "content"),
                    StorageReference = StrOrNull(reader, "storage_reference"),
                    CreatedTime = ParseDate(Str(reader, "created_time")),
                    Metadata = metadataJson is null
                        ? new Dictionary<string, string>()
                        : JsonDefaults.Deserialize<Dictionary<string, string>>(metadataJson) ?? new Dictionary<string, string>(),
                });
            }

            return result;
        }
        catch (SqliteException exception)
        {
            throw new PersistenceException($"读取成果列表失败：{exception.Message}", exception);
        }
    }

    public Task SaveDefinitionAsync(TaskDefinition definition, CancellationToken cancellationToken = default)
    {
        return WriteAsync(async (connection, ct) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO task_definitions (definition_id, version, task_type, name, enabled, json, created_time)
                VALUES ($id,$version,$type,$name,$enabled,$json,$created)
                ON CONFLICT(definition_id, version) DO UPDATE SET
                    task_type=excluded.task_type, name=excluded.name, enabled=excluded.enabled, json=excluded.json;
                """;
            Add(command, "$id", definition.DefinitionId);
            Add(command, "$version", definition.Version);
            Add(command, "$type", definition.TaskType);
            Add(command, "$name", definition.TaskName);
            Add(command, "$enabled", definition.Enabled ? 1 : 0);
            Add(command, "$json", JsonDefaults.Serialize(definition));
            Add(command, "$created", DbDate(DateTime.UtcNow));
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken);
    }

    public async Task<TaskDefinition?> GetDefinitionAsync(string definitionId, string? version = null, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = string.IsNullOrWhiteSpace(version)
                ? "SELECT json FROM task_definitions WHERE definition_id = $id ORDER BY created_time DESC LIMIT 1;"
                : "SELECT json FROM task_definitions WHERE definition_id = $id AND version = $version LIMIT 1;";
            Add(command, "$id", definitionId);
            if (!string.IsNullOrWhiteSpace(version))
            {
                Add(command, "$version", version);
            }

            var json = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            return JsonDefaults.Deserialize<TaskDefinition>(json);
        }
        catch (SqliteException exception)
        {
            throw new PersistenceException($"读取任务定义失败：{exception.Message}", exception);
        }
    }

    public async Task<IReadOnlyList<TaskDefinition>> GetDefinitionsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT json FROM task_definitions ORDER BY task_type, name, created_time;";
            var result = new List<TaskDefinition>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var definition = JsonDefaults.Deserialize<TaskDefinition>(Str(reader, "json"));
                if (definition is not null)
                {
                    result.Add(definition);
                }
            }

            return result;
        }
        catch (SqliteException exception)
        {
            throw new PersistenceException($"读取任务定义列表失败：{exception.Message}", exception);
        }
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;";
        await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private async Task WriteAsync(Func<SqliteConnection, CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await action(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException exception)
        {
            throw new PersistenceException($"写入 SQLite 任务数据库失败：{exception.Message}", exception);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task<T> WriteAsync<T>(Func<SqliteConnection, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            return await action(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException exception)
        {
            throw new PersistenceException($"写入 SQLite 任务数据库失败：{exception.Message}", exception);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static void Add(SqliteCommand command, string name, object? value) =>
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);

    private static string Str(SqliteDataReader reader, string column) =>
        reader.IsDBNull(reader.GetOrdinal(column)) ? string.Empty : reader.GetString(reader.GetOrdinal(column));

    private static string? StrOrNull(SqliteDataReader reader, string column) =>
        reader.IsDBNull(reader.GetOrdinal(column)) ? null : reader.GetString(reader.GetOrdinal(column));

    private static string? DbDate(DateTime? value) =>
        value?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTime ParseDate(string value) =>
        DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();

    private static T ParseEnum<T>(string value) where T : struct, Enum => Enum.Parse<T>(value, ignoreCase: true);

    private static T? ParseNullableEnum<T>(string? value) where T : struct, Enum =>
        string.IsNullOrWhiteSpace(value) ? null : Enum.Parse<T>(value, ignoreCase: true);

    private static TaskRecord ReadTask(SqliteDataReader reader)
    {
        var resultJson = StrOrNull(reader, "result_json");
        var errorJson = StrOrNull(reader, "error_json");
        return new TaskRecord
        {
            TaskId = Guid.Parse(Str(reader, "task_id")),
            TaskType = Str(reader, "task_type"),
            TaskName = Str(reader, "task_name"),
            TaskDefinitionId = Str(reader, "definition_id"),
            TaskDefinitionVersion = Str(reader, "definition_version"),
            DefinitionSnapshotJson = Str(reader, "definition_snapshot_json"),
            Status = ParseEnum<TaskStatus>(Str(reader, "status")),
            CreatedTime = ParseDate(Str(reader, "created_time")),
            StartedTime = StrOrNull(reader, "started_time") is { } started ? ParseDate(started) : null,
            CompletedTime = StrOrNull(reader, "completed_time") is { } completed ? ParseDate(completed) : null,
            UpdatedTime = ParseDate(Str(reader, "updated_time")),
            InputSnapshotJson = Str(reader, "input_snapshot_json"),
            BusinessContextJson = StrOrNull(reader, "business_context_json"),
            ModelProfile = StrOrNull(reader, "model_profile"),
            SourceType = StrOrNull(reader, "source_type") is { } sourceType ? ParseEnum<TaskSourceType>(sourceType) : null,
            BusinessModuleId = StrOrNull(reader, "business_module_id"),
            BusinessObjectId = StrOrNull(reader, "business_object_id"),
            ModelProfileVersion = StrOrNull(reader, "model_profile_version"),
            ModelProfileSnapshotJson = StrOrNull(reader, "model_profile_snapshot_json"),
            ModelSelectionMode = StrOrNull(reader, "model_selection_mode") is { } selectionMode ? ParseEnum<ModelSelectionPolicyMode>(selectionMode) : null,
            AllowedModelProfileIdsJson = StrOrNull(reader, "allowed_model_profile_ids_json"),
            ReasoningLevel = StrOrNull(reader, "reasoning_level"),
            AllowedReasoningLevelsJson = StrOrNull(reader, "allowed_reasoning_levels_json"),
            CurrentStage = StrOrNull(reader, "current_stage"),
            Progress = reader.GetDouble(reader.GetOrdinal("progress")),
            CheckpointJson = Str(reader, "checkpoint_json"),
            PendingInteractionId = StrOrNull(reader, "pending_interaction_id") is { } pending ? Guid.Parse(pending) : null,
            Result = JsonDefaults.Deserialize<TaskResult>(resultJson),
            Error = JsonDefaults.Deserialize<TaskError>(errorJson),
        };
    }

    private static InteractionRequest ReadInteraction(SqliteDataReader reader) => new()
    {
        InteractionId = Guid.Parse(Str(reader, "interaction_id")),
        TaskId = Guid.Parse(Str(reader, "task_id")),
        Key = Str(reader, "key"),
        Title = Str(reader, "title"),
        Description = Str(reader, "description"),
        Type = ParseEnum<InteractionType>(Str(reader, "type")),
        Options = JsonDefaults.Deserialize<List<InteractionOption>>(StrOrNull(reader, "options_json")) ?? [],
        Fields = JsonDefaults.Deserialize<List<FormFieldDefinition>>(StrOrNull(reader, "fields_json")) ?? [],
        Constraints = JsonDefaults.Deserialize<InputConstraints>(StrOrNull(reader, "constraints_json")),
        Required = reader.GetInt64(reader.GetOrdinal("required")) != 0,
        CreatedTime = ParseDate(Str(reader, "created_time")),
        ExpiresAt = StrOrNull(reader, "expires_at") is { } expires ? ParseDate(expires) : null,
        Status = ParseEnum<InteractionStatus>(Str(reader, "status")),
        Response = JsonDefaults.Deserialize<InteractionResponse>(StrOrNull(reader, "response_json")),
        AnsweredTime = StrOrNull(reader, "answered_time") is { } answered ? ParseDate(answered) : null,
    };

    private static ToolCallRecord ReadToolCall(SqliteDataReader reader) => new()
    {
        ToolCallId = Guid.Parse(Str(reader, "tool_call_id")),
        TaskId = Guid.Parse(Str(reader, "task_id")),
        StepKey = Str(reader, "step_key"),
        ToolId = Str(reader, "tool_id"),
        ToolName = Str(reader, "tool_name"),
        Permission = ParseEnum<ToolPermission>(Str(reader, "permission")),
        ArgumentsJson = Str(reader, "arguments_json"),
        Status = ParseEnum<ToolCallStatus>(Str(reader, "status")),
        StartedTime = ParseDate(Str(reader, "started_time")),
        CompletedTime = StrOrNull(reader, "completed_time") is { } completed ? ParseDate(completed) : null,
        ResultJson = StrOrNull(reader, "result_json"),
        Summary = StrOrNull(reader, "summary"),
        Error = StrOrNull(reader, "error"),
        ApprovalInteractionId = StrOrNull(reader, "approval_interaction_id") is { } approval ? Guid.Parse(approval) : null,
        WasApproved = reader.GetInt64(reader.GetOrdinal("was_approved")) != 0,
    };

    private static readonly (string Column, string Definition)[] TaskUpgradeColumns =
    [
        ("source_type", "TEXT NULL"),
        ("business_module_id", "TEXT NULL"),
        ("business_object_id", "TEXT NULL"),
        ("model_profile_version", "TEXT NULL"),
        ("model_profile_snapshot_json", "TEXT NULL"),
        ("model_selection_mode", "TEXT NULL"),
        ("allowed_model_profile_ids_json", "TEXT NULL"),
        ("reasoning_level", "TEXT NULL"),
        ("allowed_reasoning_levels_json", "TEXT NULL"),
    ];

    private static readonly (string Column, string Definition)[] ModelCallUpgradeColumns =
    [
        ("profile_version", "TEXT NULL"),
        ("profile_snapshot_json", "TEXT NULL"),
        ("model_id", "TEXT NULL"),
        ("provider_name", "TEXT NULL"),
        ("protocol", "TEXT NULL"),
        ("reasoning_level", "TEXT NULL"),
    ];

    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        string table,
        string column,
        string definition,
        CancellationToken cancellationToken)
    {
        var exists = false;
        await using (var info = connection.CreateCommand())
        {
            info.CommandText = $"PRAGMA table_info({table});";
            await using var reader = await info.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
        }

        if (exists)
        {
            return;
        }

        await using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static readonly string[] Schema =
    [
        """
        CREATE TABLE IF NOT EXISTS tasks (
            task_id TEXT PRIMARY KEY, task_type TEXT NOT NULL, task_name TEXT NOT NULL,
            definition_id TEXT NOT NULL, definition_version TEXT NOT NULL, definition_snapshot_json TEXT NOT NULL,
            status TEXT NOT NULL, created_time TEXT NOT NULL, started_time TEXT NULL, completed_time TEXT NULL,
            updated_time TEXT NOT NULL, input_snapshot_json TEXT NOT NULL, business_context_json TEXT NULL,
            model_profile TEXT NULL, source_type TEXT NULL, business_module_id TEXT NULL, business_object_id TEXT NULL,
            model_profile_version TEXT NULL, model_profile_snapshot_json TEXT NULL,
            model_selection_mode TEXT NULL, allowed_model_profile_ids_json TEXT NULL,
            reasoning_level TEXT NULL, allowed_reasoning_levels_json TEXT NULL,
            current_stage TEXT NULL, progress REAL NOT NULL DEFAULT 0,
            checkpoint_json TEXT NOT NULL DEFAULT '{}', pending_interaction_id TEXT NULL,
            result_json TEXT NULL, error_json TEXT NULL
        );
        """,
        """
        CREATE TABLE IF NOT EXISTS messages (
            task_id TEXT NOT NULL, sequence INTEGER NOT NULL, message_id TEXT NOT NULL, role TEXT NOT NULL,
            type TEXT NOT NULL, content TEXT NOT NULL, created_time TEXT NOT NULL, interaction_id TEXT NULL,
            metadata_json TEXT NULL, PRIMARY KEY (task_id, sequence), FOREIGN KEY (task_id) REFERENCES tasks(task_id) ON DELETE CASCADE
        );
        """,
        """
        CREATE TABLE IF NOT EXISTS interactions (
            interaction_id TEXT PRIMARY KEY, task_id TEXT NOT NULL, key TEXT NOT NULL, title TEXT NOT NULL,
            description TEXT NOT NULL, type TEXT NOT NULL, options_json TEXT NOT NULL, fields_json TEXT NOT NULL,
            constraints_json TEXT NULL, required INTEGER NOT NULL, created_time TEXT NOT NULL, expires_at TEXT NULL,
            status TEXT NOT NULL, response_json TEXT NULL, answered_time TEXT NULL,
            FOREIGN KEY (task_id) REFERENCES tasks(task_id) ON DELETE CASCADE
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_interactions_task_key ON interactions(task_id, key);
        CREATE INDEX IF NOT EXISTS ix_interactions_task_status ON interactions(task_id, status);
        """,
        """
        CREATE TABLE IF NOT EXISTS tool_calls (
            tool_call_id TEXT PRIMARY KEY, task_id TEXT NOT NULL, step_key TEXT NOT NULL, tool_id TEXT NOT NULL,
            tool_name TEXT NOT NULL, permission TEXT NOT NULL, arguments_json TEXT NOT NULL, status TEXT NOT NULL,
            started_time TEXT NOT NULL, completed_time TEXT NULL, result_json TEXT NULL, summary TEXT NULL,
            error TEXT NULL, approval_interaction_id TEXT NULL, was_approved INTEGER NOT NULL DEFAULT 0,
            FOREIGN KEY (task_id) REFERENCES tasks(task_id) ON DELETE CASCADE
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_tool_calls_task_step ON tool_calls(task_id, step_key);
        """,
        """
        CREATE TABLE IF NOT EXISTS model_calls (
            model_call_id TEXT PRIMARY KEY, task_id TEXT NOT NULL, provider_id TEXT NOT NULL, model_name TEXT NOT NULL,
            model_id TEXT NULL, provider_name TEXT NULL, protocol TEXT NULL, reasoning_level TEXT NULL,
            profile_name TEXT NULL, profile_version TEXT NULL, profile_snapshot_json TEXT NULL,
            request_json TEXT NOT NULL, response_content TEXT NULL, prompt_tokens INTEGER NOT NULL DEFAULT 0,
            completion_tokens INTEGER NOT NULL DEFAULT 0, total_tokens INTEGER NOT NULL DEFAULT 0, status TEXT NOT NULL,
            started_time TEXT NOT NULL, completed_time TEXT NULL, duration_ms INTEGER NOT NULL DEFAULT 0,
            error_code TEXT NULL, error_message TEXT NULL, FOREIGN KEY (task_id) REFERENCES tasks(task_id) ON DELETE CASCADE
        );
        """,
        """
        CREATE TABLE IF NOT EXISTS artifacts (
            artifact_id TEXT PRIMARY KEY, task_id TEXT NOT NULL, type TEXT NOT NULL, name TEXT NOT NULL,
            description TEXT NOT NULL, content TEXT NULL, storage_reference TEXT NULL, created_time TEXT NOT NULL,
            metadata_json TEXT NOT NULL, FOREIGN KEY (task_id) REFERENCES tasks(task_id) ON DELETE CASCADE
        );
        """,
        """
        CREATE TABLE IF NOT EXISTS task_definitions (
            definition_id TEXT NOT NULL, version TEXT NOT NULL, task_type TEXT NOT NULL, name TEXT NOT NULL,
            enabled INTEGER NOT NULL, json TEXT NOT NULL, created_time TEXT NOT NULL, PRIMARY KEY (definition_id, version)
        );
        """,
    ];
}

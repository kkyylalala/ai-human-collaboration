using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.ModelProviders.Protocols;

public sealed class OpenAiResponsesAdapter : IModelProtocolAdapter
{
    public ModelApiProtocol Protocol => ModelApiProtocol.OpenAiResponses;
    public string ProtocolId => "openai-responses";

    public HttpRequestMessage CreateRequest(ModelRequest request, ModelProtocolCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var normalizedBase = context.BaseUrl.Trim().TrimEnd('/');
        var uri = normalizedBase.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)
            ? new Uri(normalizedBase)
            : ProtocolRequestHelpers.BuildUri(normalizedBase, "responses", stream: false);
        uri = ProtocolReasoning.ApplyQuery(uri, context.ReasoningMapping);

        var instructions = string.Join("\n\n", request.Messages
            .Where(message => message.Role == MessageRole.System)
            .Select(message => message.Content));
        var input = new JsonArray();
        foreach (var message in request.Messages)
        {
            if (message.Role == MessageRole.System)
            {
                continue;
            }

            if (message.Role == MessageRole.Tool)
            {
                input.Add(new JsonObject
                {
                    ["type"] = "function_call_output",
                    ["call_id"] = message.ToolCallId ?? string.Empty,
                    ["output"] = message.Content,
                });
                continue;
            }

            var role = message.Role == MessageRole.Assistant ? "assistant" : "user";
            if (message.ContentParts.Count > 0)
            {
                var parts = new JsonArray();
                foreach (var part in message.ContentParts)
                {
                    if (part.Type == ModelInputType.Text)
                    {
                        parts.Add(new JsonObject { ["type"] = role == "assistant" ? "output_text" : "input_text", ["text"] = part.Text });
                    }
                    else if (part.Type == ModelInputType.Image && role != "assistant")
                    {
                        parts.Add(new JsonObject { ["type"] = "input_image", ["image_url"] = part.Uri ?? TakeDataUri(part) });
                    }
                    else
                    {
                        throw new ModelConfigurationException("OpenAI Responses 适配器当前仅支持文本和图片输入；File 输入请先完成专用文件转换。");
                    }
                }

                input.Add(new JsonObject { ["role"] = role, ["content"] = parts });
            }
            else
            {
                input.Add(new JsonObject { ["role"] = role, ["content"] = message.Content });
            }

            foreach (var call in message.ToolCalls)
            {
                input.Add(new JsonObject
                {
                    ["type"] = "function_call",
                    ["call_id"] = call.Id,
                    ["name"] = call.Name,
                    ["arguments"] = string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson,
                });
            }
        }

        var body = new JsonObject
        {
            ["model"] = context.ModelName,
            ["input"] = input,
        };
        if (!string.IsNullOrWhiteSpace(instructions))
        {
            body["instructions"] = instructions;
        }

        if (request.Temperature is { } temperature)
        {
            body["temperature"] = temperature;
        }

        if (request.TopP is { } topP)
        {
            body["top_p"] = topP;
        }

        if (request.MaxTokens is { } maxTokens)
        {
            body["max_output_tokens"] = maxTokens;
        }

        if (request.OutputFormat == ModelOutputFormat.JsonObject)
        {
            var schema = ProtocolJson.TryParse(request.JsonSchema);
            body["text"] = new JsonObject
            {
                ["format"] = schema is JsonObject schemaObject
                    ? new JsonObject
                    {
                        ["type"] = "json_schema",
                        ["name"] = "response",
                        ["strict"] = true,
                        ["schema"] = schemaObject,
                    }
                    : new JsonObject { ["type"] = "json_object" },
            };
        }

        if (request.Tools.Count > 0)
        {
            var tools = new JsonArray();
            foreach (var tool in request.Tools)
            {
                tools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = ProtocolJson.TryParse(tool.ParametersSchemaJson) ?? new JsonObject(),
                });
            }

            body["tools"] = tools;
        }

        if (context.IsStreaming)
        {
            body["stream"] = true;
        }

        ProtocolReasoning.ApplyBody(body, context.ReasoningMapping);
        var httpRequest = ProtocolRequestHelpers.JsonPost(uri, body, bearerToken: context.ApiKey);
        if (context.IsStreaming)
        {
            httpRequest.Headers.Accept.Clear();
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        }

        return httpRequest;
    }

    public async Task<ModelResponse> ParseResponseAsync(HttpResponseMessage response, ModelProtocolCallContext context, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var (content, toolCalls) = ReadOutput(root);
            if (string.IsNullOrEmpty(content) && toolCalls.Count == 0)
            {
                throw new ModelProviderException("OpenAI Responses 响应缺少文本与工具调用内容。", (int)response.StatusCode, category: ModelProviderErrorCategory.ProtocolMismatch);
            }

            var status = ReadStatus(root);
            return new ModelResponse
            {
                Content = content,
                StructuredContent = context.OutputFormat == ModelOutputFormat.JsonObject && !string.IsNullOrWhiteSpace(content)
                    ? StructuredOutputParser.Parse(content)
                    : null,
                Usage = ReadUsage(root),
                FinishReason = status,
                ResponseId = root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null,
                ToolCalls = toolCalls,
            };
        }
        catch (JsonException exception)
        {
            throw new ModelProviderException($"OpenAI Responses 响应不是有效 JSON：{exception.Message}", (int)response.StatusCode, category: ModelProviderErrorCategory.ProtocolMismatch);
        }
    }

    public async IAsyncEnumerable<ModelStreamChunk> ParseStreamAsync(
        HttpResponseMessage response,
        ModelProtocolCallContext context,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var (eventName, data) in ProtocolStreaming.ReadSseAsync(response.Content, cancellationToken).ConfigureAwait(false))
        {
            if (data == "[DONE]")
            {
                yield return new ModelStreamChunk { IsCompleted = true };
                yield break;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(data);
            }
            catch (JsonException)
            {
                continue;
            }

            using (document)
            {
                var root = document.RootElement;
                var type = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() ?? eventName : eventName;
                if (type == "response.output_text.delta" && root.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.String)
                {
                    yield return new ModelStreamChunk { ContentDelta = delta.GetString() };
                }
                else if (type is "response.completed" or "response.incomplete" or "response.failed")
                {
                    if (type == "response.failed")
                    {
                        throw new ModelProviderException("OpenAI Responses 流式响应失败。", category: ModelProviderErrorCategory.ServerError);
                    }

                    if (!root.TryGetProperty("response", out var responseElement) || responseElement.ValueKind != JsonValueKind.Object)
                    {
                        throw new ModelProviderException("OpenAI Responses 流式完成事件缺少 response。", category: ModelProviderErrorCategory.ProtocolMismatch);
                    }

                    yield return new ModelStreamChunk
                    {
                        FinishReason = ReadStatus(responseElement),
                        Usage = ReadUsage(responseElement),
                        IsCompleted = true,
                    };
                    yield break;
                }
                else if (type == "error")
                {
                    var message = root.TryGetProperty("message", out var messageElement) ? messageElement.GetString() : "unknown error";
                    throw new ModelProviderException($"OpenAI Responses 流式错误：{message}", category: ModelProviderErrorCategory.ServerError);
                }
            }
        }
    }

    private static (string Content, IReadOnlyList<ModelToolCall> ToolCalls) ReadOutput(JsonElement root)
    {
        var builder = new System.Text.StringBuilder();
        var calls = new List<ModelToolCall>();
        if (root.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in output.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var type = item.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : string.Empty;
                if (type == "message" && item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                {
                    foreach (var part in content.EnumerateArray())
                    {
                        if (part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                        {
                            builder.Append(text.GetString());
                        }
                    }
                }
                else if (type == "function_call")
                {
                    calls.Add(new ModelToolCall
                    {
                        Id = item.TryGetProperty("call_id", out var callId) ? callId.GetString() ?? string.Empty
                            : item.TryGetProperty("id", out var id) ? id.GetString() ?? string.Empty : string.Empty,
                        Name = item.TryGetProperty("name", out var name) ? name.GetString() ?? string.Empty : string.Empty,
                        ArgumentsJson = item.TryGetProperty("arguments", out var arguments) ? arguments.GetString() ?? "{}" : "{}",
                    });
                }
            }
        }

        if (builder.Length == 0 && root.TryGetProperty("output_text", out var outputText) && outputText.ValueKind == JsonValueKind.String)
        {
            builder.Append(outputText.GetString());
        }

        return (builder.ToString(), calls);
    }

    private static string ReadStatus(JsonElement root)
    {
        var status = root.TryGetProperty("status", out var statusElement) ? statusElement.GetString() ?? string.Empty : string.Empty;
        if (status == "incomplete")
        {
            if (root.TryGetProperty("incomplete_details", out var details)
                && details.ValueKind == JsonValueKind.Object
                && details.TryGetProperty("reason", out var reason)
                && reason.ValueKind == JsonValueKind.String
                && string.Equals(reason.GetString(), "max_output_tokens", StringComparison.OrdinalIgnoreCase))
            {
                return "length";
            }

            return "incomplete";
        }

        return status == "completed" ? "stop" : status;
    }

    private static ModelUsage ReadUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return new ModelUsage();
        }

        var prompt = ReadInt(usage, "input_tokens");
        var completion = ReadInt(usage, "output_tokens");
        var total = ReadInt(usage, "total_tokens");
        return new ModelUsage { PromptTokens = prompt, CompletionTokens = completion, TotalTokens = total > 0 ? total : prompt + completion };
    }

    private static int ReadInt(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.TryGetInt32(out var number) ? number : 0;

    private static string? TakeDataUri(ModelContentPart part) =>
        string.IsNullOrWhiteSpace(part.Uri) ? null : part.Uri;
}

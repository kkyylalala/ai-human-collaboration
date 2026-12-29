using System.Net.Http.Headers;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.ModelProviders.Protocols;

public sealed class AnthropicMessagesAdapter : IModelProtocolAdapter
{
    public ModelApiProtocol Protocol => ModelApiProtocol.AnthropicMessages;
    public string ProtocolId => "anthropic-messages";

    public HttpRequestMessage CreateRequest(ModelRequest request, ModelProtocolCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var normalizedBase = context.BaseUrl.Trim().TrimEnd('/');
        var uri = normalizedBase.EndsWith("/messages", StringComparison.OrdinalIgnoreCase)
            ? new Uri(normalizedBase)
            : ProtocolRequestHelpers.BuildUri(normalizedBase, "messages", stream: false);
        uri = ProtocolReasoning.ApplyQuery(uri, context.ReasoningMapping);

        var systemParts = new List<string>();
        foreach (var message in request.Messages.Where(message => message.Role == MessageRole.System))
        {
            if (!string.IsNullOrWhiteSpace(message.Content))
            {
                systemParts.Add(message.Content);
            }
        }

        if (request.OutputFormat == ModelOutputFormat.JsonObject)
        {
            var constraint = "Return only one valid JSON value and no Markdown code fences or commentary.";
            if (!string.IsNullOrWhiteSpace(request.JsonSchema))
            {
                constraint += " Follow this JSON Schema: " + request.JsonSchema;
            }

            systemParts.Add(constraint);
        }

        var messages = new JsonArray();
        foreach (var message in request.Messages)
        {
            if (message.Role == MessageRole.System)
            {
                continue;
            }

            var role = message.Role == MessageRole.Assistant ? "assistant" : "user";
            var blocks = new JsonArray();
            if (message.Role == MessageRole.Tool)
            {
                blocks.Add(new JsonObject
                {
                    ["type"] = "tool_result",
                    ["tool_use_id"] = message.ToolCallId ?? string.Empty,
                    ["content"] = message.Content,
                });
            }
            else if (message.ContentParts.Count > 0)
            {
                foreach (var part in message.ContentParts)
                {
                    blocks.Add(BuildContentBlock(part));
                }
            }
            else
            {
                blocks.Add(new JsonObject { ["type"] = "text", ["text"] = message.Content });
            }

            if (message.Role == MessageRole.Assistant)
            {
                foreach (var call in message.ToolCalls)
                {
                    blocks.Add(new JsonObject
                    {
                        ["type"] = "tool_use",
                        ["id"] = call.Id,
                        ["name"] = call.Name,
                        ["input"] = ProtocolJson.TryParse(call.ArgumentsJson) ?? new JsonObject(),
                    });
                }
            }

            if (messages.Count > 0
                && messages[^1] is JsonObject last
                && string.Equals(last["role"]?.GetValue<string>(), role, StringComparison.Ordinal)
                && last["content"] is JsonArray lastBlocks)
            {
                foreach (var block in blocks.ToArray())
                {
                    blocks.Remove(block);
                    lastBlocks.Add(block);
                }
            }
            else
            {
                messages.Add(new JsonObject { ["role"] = role, ["content"] = blocks });
            }
        }

        var body = new JsonObject
        {
            ["model"] = context.ModelName,
            ["max_tokens"] = request.MaxTokens is { } maxTokens ? maxTokens : 4096,
            ["messages"] = messages,
        };
        if (systemParts.Count > 0)
        {
            body["system"] = string.Join("\n\n", systemParts);
        }

        if (request.Temperature is { } temperature)
        {
            body["temperature"] = temperature;
        }

        if (request.TopP is { } topP)
        {
            body["top_p"] = topP;
        }

        if (request.Tools.Count > 0)
        {
            var tools = new JsonArray();
            foreach (var tool in request.Tools)
            {
                tools.Add(new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["input_schema"] = ProtocolJson.TryParse(tool.ParametersSchemaJson) ?? new JsonObject(),
                });
            }

            body["tools"] = tools;
        }

        if (context.IsStreaming)
        {
            body["stream"] = true;
        }

        ProtocolReasoning.ApplyBody(body, context.ReasoningMapping);
        // Extended thinking requires max_tokens to be greater than budget_tokens. When the
        // user selected a low output cap (or left it empty and the adapter defaulted to 4096),
        // do not let a valid High/Max reasoning mapping fail solely because of that default.
        if (body["thinking"] is JsonObject thinking
            && string.Equals(thinking["type"]?.ToString(), "enabled", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(thinking["budget_tokens"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var budgetTokens)
            && budgetTokens >= (request.MaxTokens is { } configuredMax ? configuredMax : 4096))
        {
            body["max_tokens"] = budgetTokens + 1024;
        }

        var httpRequest = ProtocolRequestHelpers.JsonPost(uri, body, headerName: "x-api-key", headerValue: context.ApiKey);
        httpRequest.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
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
            var (content, toolCalls) = ReadContent(root);
            if (string.IsNullOrEmpty(content) && toolCalls.Count == 0)
            {
                throw new ModelProviderException("Anthropic Messages 响应缺少 content 文本或 tool_use 块。", (int)response.StatusCode, category: ModelProviderErrorCategory.ProtocolMismatch);
            }

            var (prompt, completion) = ReadUsage(root);
            return new ModelResponse
            {
                Content = content,
                StructuredContent = context.OutputFormat == ModelOutputFormat.JsonObject && !string.IsNullOrWhiteSpace(content)
                    ? StructuredOutputParser.Parse(content)
                    : null,
                Usage = new ModelUsage { PromptTokens = prompt, CompletionTokens = completion, TotalTokens = prompt + completion },
                FinishReason = MapStopReason(root.TryGetProperty("stop_reason", out var stop) ? stop.GetString() : null),
                ResponseId = root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null,
                ToolCalls = toolCalls,
            };
        }
        catch (JsonException exception)
        {
            throw new ModelProviderException($"Anthropic Messages 响应不是有效 JSON：{exception.Message}", (int)response.StatusCode, category: ModelProviderErrorCategory.ProtocolMismatch);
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
                switch (type)
                {
                    case "message_start":
                        if (root.TryGetProperty("message", out var startMessage)
                            && startMessage.TryGetProperty("usage", out var startUsage)
                            && startUsage.TryGetProperty("input_tokens", out var inputTokens)
                            && inputTokens.TryGetInt32(out var promptTokens))
                        {
                            yield return new ModelStreamChunk
                            {
                                Usage = new ModelUsage { PromptTokens = promptTokens, TotalTokens = promptTokens },
                            };
                        }
                        break;
                    case "content_block_delta":
                        if (root.TryGetProperty("delta", out var deltaElement)
                            && deltaElement.ValueKind == JsonValueKind.Object
                            && deltaElement.TryGetProperty("type", out var deltaType)
                            && deltaType.GetString() == "text_delta"
                            && deltaElement.TryGetProperty("text", out var text)
                            && text.ValueKind == JsonValueKind.String)
                        {
                            yield return new ModelStreamChunk { ContentDelta = text.GetString() };
                        }
                        break;
                    case "message_delta":
                        {
                            string? finish = null;
                            if (root.TryGetProperty("delta", out var delta)
                                && delta.TryGetProperty("stop_reason", out var stopReason)
                                && stopReason.ValueKind == JsonValueKind.String)
                            {
                                finish = MapStopReason(stopReason.GetString());
                            }

                            ModelUsage? usage = null;
                            if (root.TryGetProperty("usage", out var usageElement)
                                && usageElement.TryGetProperty("output_tokens", out var outputTokens)
                                && outputTokens.TryGetInt32(out var completionTokens))
                            {
                                usage = new ModelUsage { CompletionTokens = completionTokens, TotalTokens = completionTokens };
                            }

                            if (finish is not null || usage is not null)
                            {
                                yield return new ModelStreamChunk { FinishReason = finish, Usage = usage };
                            }
                        }
                        break;
                    case "message_stop":
                        yield return new ModelStreamChunk { IsCompleted = true };
                        yield break;
                    case "error":
                        {
                            var message = root.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var messageElement)
                                ? messageElement.GetString()
                                : "unknown error";
                            throw new ModelProviderException($"Anthropic Messages 流式错误：{message}", category: ModelProviderErrorCategory.ServerError);
                        }
                }
            }
        }
    }

    private static JsonObject BuildContentBlock(ModelContentPart part)
    {
        if (part.Type == ModelInputType.Text)
        {
            return new JsonObject { ["type"] = "text", ["text"] = part.Text };
        }

        if (part.Type == ModelInputType.Image)
        {
            var (mediaType, data) = ProtocolRequestHelpers.ParseDataUri(part.Uri);
            if (!string.IsNullOrWhiteSpace(data))
            {
                return new JsonObject
                {
                    ["type"] = "image",
                    ["source"] = new JsonObject
                    {
                        ["type"] = "base64",
                        ["media_type"] = mediaType ?? part.MediaType ?? "image/png",
                        ["data"] = data,
                    },
                };
            }

            if (!string.IsNullOrWhiteSpace(part.Uri)
                && Uri.TryCreate(part.Uri, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                return new JsonObject
                {
                    ["type"] = "image",
                    ["source"] = new JsonObject { ["type"] = "url", ["url"] = part.Uri },
                };
            }

            throw new ModelConfigurationException("Anthropic 图片输入需要 http(s) URL 或 base64 data URI。");
        }

        throw new ModelConfigurationException("Anthropic Messages 适配器不直接上传 File 输入；请先完成文件内容提取或使用支持文件的专用流程。");
    }

    private static (string Content, IReadOnlyList<ModelToolCall> ToolCalls) ReadContent(JsonElement root)
    {
        var builder = new System.Text.StringBuilder();
        var calls = new List<ModelToolCall>();
        if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                var type = block.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : string.Empty;
                if (type == "text" && block.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                {
                    builder.Append(text.GetString());
                }
                else if (type == "tool_use")
                {
                    calls.Add(new ModelToolCall
                    {
                        Id = block.TryGetProperty("id", out var id) ? id.GetString() ?? string.Empty : string.Empty,
                        Name = block.TryGetProperty("name", out var name) ? name.GetString() ?? string.Empty : string.Empty,
                        ArgumentsJson = block.TryGetProperty("input", out var input) ? input.GetRawText() : "{}",
                    });
                }
            }
        }

        return (builder.ToString(), calls);
    }

    private static (int Prompt, int Completion) ReadUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return (0, 0);
        }

        return (
            usage.TryGetProperty("input_tokens", out var input) && input.TryGetInt32(out var prompt) ? prompt : 0,
            usage.TryGetProperty("output_tokens", out var output) && output.TryGetInt32(out var completion) ? completion : 0);
    }

    private static string MapStopReason(string? stopReason) => stopReason switch
    {
        "max_tokens" or "model_context_window_exceeded" => "length",
        "tool_use" => "tool_calls",
        "refusal" => "refusal",
        null or "" => string.Empty,
        _ => "stop",
    };
}

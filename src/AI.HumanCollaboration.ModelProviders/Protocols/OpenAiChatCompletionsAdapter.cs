using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.ModelProviders.Protocols;

public sealed class OpenAiChatCompletionsAdapter : IModelProtocolAdapter
{
    public ModelApiProtocol Protocol => ModelApiProtocol.OpenAiChatCompletions;
    public string ProtocolId => "openai-chat-completions";

    public HttpRequestMessage CreateRequest(ModelRequest request, ModelProtocolCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var normalizedBase = context.BaseUrl.Trim().TrimEnd('/');
        var uri = normalizedBase.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? new Uri(normalizedBase)
            : ProtocolRequestHelpers.BuildUri(normalizedBase, "chat/completions", stream: false);
        uri = ProtocolReasoning.ApplyQuery(uri, context.ReasoningMapping);

        var messages = new JsonArray();
        foreach (var message in request.Messages)
        {
            var item = new JsonObject
            {
                ["role"] = message.Role switch
                {
                    MessageRole.System => "system",
                    MessageRole.Assistant => "assistant",
                    MessageRole.Tool => "tool",
                    _ => "user",
                },
            };
            if (message.Role == MessageRole.Tool)
            {
                item["tool_call_id"] = message.ToolCallId ?? string.Empty;
                item["content"] = message.Content;
            }
            else
            {
                var parts = ProtocolRequestHelpers.BuildOpenAiStyleContent(message);
                if (parts.Count > 0)
                {
                    item["content"] = parts;
                }
                else if (!string.IsNullOrEmpty(message.Content) || message.ToolCalls.Count == 0)
                {
                    item["content"] = message.Content;
                }

                if (message.ToolCalls.Count > 0)
                {
                    item["tool_calls"] = new JsonArray(message.ToolCalls.Select(call => (JsonNode)new JsonObject
                    {
                        ["id"] = call.Id,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = call.Name,
                            ["arguments"] = string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson,
                        },
                    }).ToArray());
                }
            }

            messages.Add(item);
        }

        var body = new JsonObject
        {
            ["model"] = context.ModelName,
            ["messages"] = messages,
        };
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
            body["max_tokens"] = maxTokens;
        }

        if (context.UseResponseFormat && request.OutputFormat == ModelOutputFormat.JsonObject)
        {
            body["response_format"] = new JsonObject { ["type"] = "json_object" };
        }

        if (request.Tools.Count > 0)
        {
            var tools = new JsonArray();
            foreach (var tool in request.Tools)
            {
                tools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = ProtocolJson.TryParse(tool.ParametersSchemaJson) ?? new JsonObject(),
                    },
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
            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                throw new ModelProviderException("OpenAI Chat Completions 响应缺少 choices[0]。", (int)response.StatusCode, category: ModelProviderErrorCategory.ProtocolMismatch);
            }

            var choice = choices[0];
            if (!choice.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
            {
                throw new ModelProviderException("OpenAI Chat Completions 响应缺少 choices[0].message。", (int)response.StatusCode, category: ModelProviderErrorCategory.ProtocolMismatch);
            }

            var content = ReadContent(message);
            var toolCalls = ReadToolCalls(message);
            if (string.IsNullOrEmpty(content) && toolCalls.Count == 0)
            {
                throw new ModelProviderException("OpenAI Chat Completions 响应既不包含文本也不包含工具调用。", (int)response.StatusCode, category: ModelProviderErrorCategory.ProtocolMismatch);
            }

            var usage = root.TryGetProperty("usage", out var usageElement) && usageElement.ValueKind == JsonValueKind.Object
                ? new ModelUsage
                {
                    PromptTokens = ReadInt(usageElement, "prompt_tokens"),
                    CompletionTokens = ReadInt(usageElement, "completion_tokens"),
                    TotalTokens = ReadInt(usageElement, "total_tokens") is var total ? total : 0,
                }
                : new ModelUsage();
            if (usage.TotalTokens == 0)
            {
                usage = usage with { TotalTokens = usage.PromptTokens + usage.CompletionTokens };
            }

            return new ModelResponse
            {
                Content = content,
                StructuredContent = context.OutputFormat == ModelOutputFormat.JsonObject && !string.IsNullOrWhiteSpace(content)
                    ? StructuredOutputParser.Parse(content)
                    : null,
                Usage = usage,
                FinishReason = choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind == JsonValueKind.String
                    ? finish.GetString() ?? string.Empty
                    : string.Empty,
                ResponseId = root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null,
                ToolCalls = toolCalls,
            };
        }
        catch (JsonException exception)
        {
            throw new ModelProviderException($"OpenAI Chat Completions 响应不是有效 JSON：{exception.Message}", (int)response.StatusCode, category: ModelProviderErrorCategory.ProtocolMismatch);
        }
    }

    public async IAsyncEnumerable<ModelStreamChunk> ParseStreamAsync(
        HttpResponseMessage response,
        ModelProtocolCallContext context,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var (_, data) in ProtocolStreaming.ReadSseAsync(response.Content, cancellationToken).ConfigureAwait(false))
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
                string? delta = null;
                string? finish = null;
                ModelUsage? usage = null;
                if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
                {
                    var choice = choices[0];
                    if (choice.TryGetProperty("delta", out var deltaElement)
                        && deltaElement.ValueKind == JsonValueKind.Object
                        && deltaElement.TryGetProperty("content", out var contentElement)
                        && contentElement.ValueKind == JsonValueKind.String)
                    {
                        delta = contentElement.GetString();
                    }

                    if (choice.TryGetProperty("finish_reason", out var finishElement) && finishElement.ValueKind == JsonValueKind.String)
                    {
                        finish = finishElement.GetString();
                    }
                }

                if (root.TryGetProperty("usage", out var usageElement) && usageElement.ValueKind == JsonValueKind.Object)
                {
                    var prompt = ReadInt(usageElement, "prompt_tokens");
                    var completion = ReadInt(usageElement, "completion_tokens");
                    usage = new ModelUsage
                    {
                        PromptTokens = prompt,
                        CompletionTokens = completion,
                        TotalTokens = ReadInt(usageElement, "total_tokens") is var total && total > 0 ? total : prompt + completion,
                    };
                }

                if (delta is not null || finish is not null || usage is not null)
                {
                    yield return new ModelStreamChunk { ContentDelta = delta, FinishReason = finish, Usage = usage };
                }
            }
        }
    }

    private static string ReadContent(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var contentElement))
        {
            return string.Empty;
        }

        if (contentElement.ValueKind == JsonValueKind.String)
        {
            return contentElement.GetString() ?? string.Empty;
        }

        if (contentElement.ValueKind == JsonValueKind.Array)
        {
            return string.Concat(contentElement.EnumerateArray().Select(part =>
                part.ValueKind == JsonValueKind.Object && part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                    ? text.GetString()
                    : string.Empty));
        }

        return string.Empty;
    }

    private static IReadOnlyList<ModelToolCall> ReadToolCalls(JsonElement message)
    {
        if (!message.TryGetProperty("tool_calls", out var calls) || calls.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<ModelToolCall>();
        foreach (var call in calls.EnumerateArray())
        {
            if (call.ValueKind != JsonValueKind.Object
                || !call.TryGetProperty("function", out var function)
                || function.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            result.Add(new ModelToolCall
            {
                Id = call.TryGetProperty("id", out var id) ? id.GetString() ?? string.Empty : string.Empty,
                Name = function.TryGetProperty("name", out var name) ? name.GetString() ?? string.Empty : string.Empty,
                ArgumentsJson = function.TryGetProperty("arguments", out var arguments) ? arguments.GetString() ?? "{}" : "{}",
            });
        }

        return result;
    }

    private static int ReadInt(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.TryGetInt32(out var number) ? number : 0;
}

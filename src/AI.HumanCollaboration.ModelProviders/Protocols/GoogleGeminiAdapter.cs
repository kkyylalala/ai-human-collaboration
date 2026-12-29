using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.ModelProviders.Protocols;

public sealed class GoogleGeminiAdapter : IModelProtocolAdapter
{
    public ModelApiProtocol Protocol => ModelApiProtocol.GoogleGemini;
    public string ProtocolId => "google-gemini";

    public HttpRequestMessage CreateRequest(ModelRequest request, ModelProtocolCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var baseUrl = context.BaseUrl.Trim().TrimEnd('/');
        var action = context.IsStreaming ? "streamGenerateContent" : "generateContent";
        var modelPath = baseUrl.EndsWith("/models", StringComparison.OrdinalIgnoreCase)
            ? baseUrl + "/" + Uri.EscapeDataString(context.ModelName)
            : baseUrl + "/models/" + Uri.EscapeDataString(context.ModelName);
        var uri = new Uri(modelPath + ":" + action + (context.IsStreaming ? "?alt=sse" : string.Empty));
        uri = ProtocolReasoning.ApplyQuery(uri, context.ReasoningMapping);

        var systemText = string.Join("\n\n", request.Messages
            .Where(message => message.Role == MessageRole.System)
            .Select(message => message.Content)
            .Where(text => !string.IsNullOrWhiteSpace(text)));
        var contents = new JsonArray();
        foreach (var message in request.Messages)
        {
            if (message.Role == MessageRole.System)
            {
                continue;
            }

            var role = message.Role == MessageRole.Assistant ? "model" : "user";
            if (message.Role == MessageRole.Tool)
            {
                contents.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = new JsonArray(new JsonObject
                    {
                        ["functionResponse"] = new JsonObject
                        {
                            ["name"] = message.ToolCallId ?? "tool",
                            ["response"] = new JsonObject { ["result"] = message.Content },
                        },
                    }),
                });
                continue;
            }

            var parts = new JsonArray();
            if (message.ContentParts.Count > 0)
            {
                foreach (var part in message.ContentParts)
                {
                    switch (part.Type)
                    {
                        case ModelInputType.Text:
                            parts.Add(new JsonObject { ["text"] = part.Text });
                            break;
                        case ModelInputType.Image:
                        case ModelInputType.File:
                            parts.Add(BuildGeminiFilePart(part));
                            break;
                    }
                }
            }
            else
            {
                parts.Add(new JsonObject { ["text"] = message.Content });
            }

            if (message.Role == MessageRole.Assistant)
            {
                foreach (var call in message.ToolCalls)
                {
                    parts.Add(new JsonObject
                    {
                        ["functionCall"] = new JsonObject
                        {
                            ["name"] = call.Name,
                            ["args"] = ProtocolJson.TryParse(call.ArgumentsJson) ?? new JsonObject(),
                        },
                    });
                }
            }

            contents.Add(new JsonObject { ["role"] = role, ["parts"] = parts });
        }

        var generationConfig = new JsonObject();
        if (request.Temperature is { } temperature)
        {
            generationConfig["temperature"] = temperature;
        }

        if (request.TopP is { } topP)
        {
            generationConfig["topP"] = topP;
        }

        if (request.MaxTokens is { } maxTokens)
        {
            generationConfig["maxOutputTokens"] = maxTokens;
        }

        if (request.OutputFormat == ModelOutputFormat.JsonObject)
        {
            generationConfig["responseMimeType"] = "application/json";
            if (ProtocolJson.TryParse(request.JsonSchema) is JsonObject schema)
            {
                generationConfig["responseSchema"] = schema;
            }
        }

        var body = new JsonObject
        {
            ["contents"] = contents,
        };
        if (!string.IsNullOrWhiteSpace(systemText))
        {
            body["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray(new JsonObject { ["text"] = systemText }),
            };
        }

        if (generationConfig.Count > 0)
        {
            body["generationConfig"] = generationConfig;
        }

        if (request.Tools.Count > 0)
        {
            var declarations = new JsonArray();
            foreach (var tool in request.Tools)
            {
                declarations.Add(new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = ProtocolJson.TryParse(tool.ParametersSchemaJson) ?? new JsonObject(),
                });
            }

            body["tools"] = new JsonArray(new JsonObject { ["functionDeclarations"] = declarations });
        }

        ProtocolReasoning.ApplyBody(body, context.ReasoningMapping);
        var httpRequest = ProtocolRequestHelpers.JsonPost(uri, body, headerName: "x-goog-api-key", headerValue: context.ApiKey);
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
            var (content, toolCalls, finishReason) = ReadCandidate(root);
            if (string.IsNullOrEmpty(content) && toolCalls.Count == 0)
            {
                var blockReason = root.TryGetProperty("promptFeedback", out var feedback)
                    && feedback.TryGetProperty("blockReason", out var block)
                    ? block.GetString()
                    : null;
                if (!string.IsNullOrWhiteSpace(blockReason))
                {
                    throw new ModelProviderException($"Gemini 响应被阻止：{blockReason}。", (int)response.StatusCode, category: ModelProviderErrorCategory.ParameterUnsupported);
                }

                throw new ModelProviderException("Gemini 响应缺少 candidates[0].content.parts。", (int)response.StatusCode, category: ModelProviderErrorCategory.ProtocolMismatch);
            }

            return new ModelResponse
            {
                Content = content,
                StructuredContent = context.OutputFormat == ModelOutputFormat.JsonObject && !string.IsNullOrWhiteSpace(content)
                    ? StructuredOutputParser.Parse(content)
                    : null,
                Usage = ReadUsage(root),
                FinishReason = finishReason,
                ResponseId = root.TryGetProperty("responseId", out var responseId) && responseId.ValueKind == JsonValueKind.String
                    ? responseId.GetString()
                    : null,
                ToolCalls = toolCalls,
            };
        }
        catch (JsonException exception)
        {
            throw new ModelProviderException($"Gemini 响应不是有效 JSON：{exception.Message}", (int)response.StatusCode, category: ModelProviderErrorCategory.ProtocolMismatch);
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
                var (content, _, finishReason) = ReadCandidate(root);
                var usage = ReadUsage(root);
                if (!string.IsNullOrEmpty(content) || !string.IsNullOrEmpty(finishReason) || usage.TotalTokens > 0)
                {
                    yield return new ModelStreamChunk
                    {
                        ContentDelta = string.IsNullOrEmpty(content) ? null : content,
                        FinishReason = string.IsNullOrEmpty(finishReason) ? null : finishReason,
                        Usage = usage.TotalTokens > 0 ? usage : null,
                    };
                }
            }
        }

        yield return new ModelStreamChunk { IsCompleted = true };
    }

    private static JsonObject BuildGeminiFilePart(ModelContentPart part)
    {
        var (mediaType, data) = ProtocolRequestHelpers.ParseDataUri(part.Uri);
        if (!string.IsNullOrWhiteSpace(data))
        {
            return new JsonObject
            {
                ["inlineData"] = new JsonObject
                {
                    ["mimeType"] = mediaType ?? part.MediaType ?? "application/octet-stream",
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
                ["fileData"] = new JsonObject
                {
                    ["mimeType"] = part.MediaType ?? GuessMediaType(part),
                    ["fileUri"] = part.Uri,
                },
            };
        }

        throw new ModelConfigurationException("Gemini 图片/文件输入需要 http(s) URL、base64 data URI 或已上传的 file URI。");
    }

    private static string GuessMediaType(ModelContentPart part) =>
        part.Type == ModelInputType.Image ? "image/png" : "application/octet-stream";

    private static (string Content, IReadOnlyList<ModelToolCall> ToolCalls, string FinishReason) ReadCandidate(JsonElement root)
    {
        if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0)
        {
            return (string.Empty, [], string.Empty);
        }

        var candidate = candidates[0];
        var builder = new System.Text.StringBuilder();
        var calls = new List<ModelToolCall>();
        if (candidate.TryGetProperty("content", out var content)
            && content.TryGetProperty("parts", out var parts)
            && parts.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var part in parts.EnumerateArray())
            {
                index++;
                if (part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                {
                    builder.Append(text.GetString());
                }
                else if (part.TryGetProperty("functionCall", out var functionCall) && functionCall.ValueKind == JsonValueKind.Object)
                {
                    calls.Add(new ModelToolCall
                    {
                        Id = "gemini-call-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        Name = functionCall.TryGetProperty("name", out var name) ? name.GetString() ?? string.Empty : string.Empty,
                        ArgumentsJson = functionCall.TryGetProperty("args", out var args) ? args.GetRawText() : "{}",
                    });
                }
            }
        }

        var finishReason = candidate.TryGetProperty("finishReason", out var finish) && finish.ValueKind == JsonValueKind.String
            ? MapFinishReason(finish.GetString())
            : string.Empty;
        return (builder.ToString(), calls, finishReason);
    }

    private static ModelUsage ReadUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usageMetadata", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return new ModelUsage();
        }

        var prompt = ReadInt(usage, "promptTokenCount");
        var completion = ReadInt(usage, "candidatesTokenCount");
        var total = ReadInt(usage, "totalTokenCount");
        return new ModelUsage { PromptTokens = prompt, CompletionTokens = completion, TotalTokens = total > 0 ? total : prompt + completion };
    }

    private static int ReadInt(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.TryGetInt32(out var number) ? number : 0;

    private static string MapFinishReason(string? finishReason) => finishReason?.ToUpperInvariant() switch
    {
        "STOP" => "stop",
        "MAX_TOKENS" => "length",
        "SAFETY" or "RECITATION" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII" => "content_filter",
        null or "" => string.Empty,
        _ => finishReason!.ToLowerInvariant(),
    };
}

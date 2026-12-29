using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AI.HumanCollaboration.Abstractions.Common;

namespace AI.HumanCollaboration.Core.Common;

public sealed record SchemaValidationResult(bool IsValid, IReadOnlyList<string> Errors);

/// <summary>
/// Small, intentionally documented JSON Schema subset validator used for task inputs, tool arguments
/// and declarative output constraints. It does not claim full JSON Schema 2020-12 coverage.
/// Supported: type, required, properties, additionalProperties(bool), items, enum, const,
/// minimum, maximum, minLength, maxLength, pattern, minItems, maxItems.
/// </summary>
public static class SimpleJsonSchemaValidator
{
    public static SchemaValidationResult Validate(JsonElement instance, string? schemaJson)
    {
        if (string.IsNullOrWhiteSpace(schemaJson) || schemaJson.Trim() == "{}")
        {
            return new SchemaValidationResult(true, []);
        }

        JsonDocument schemaDocument;
        try
        {
            schemaDocument = JsonDocument.Parse(schemaJson);
        }
        catch (JsonException exception)
        {
            return new SchemaValidationResult(false, [$"Schema 不是有效 JSON：{exception.Message}"]);
        }

        using (schemaDocument)
        {
            var errors = new List<string>();
            ValidateNode(instance, schemaDocument.RootElement, "$", errors);
            return new SchemaValidationResult(errors.Count == 0, errors);
        }
    }

    public static void EnsureValid(JsonElement instance, string? schemaJson, string context)
    {
        var result = Validate(instance, schemaJson);
        if (!result.IsValid)
        {
            throw new TaskDefinitionException($"{context} 校验失败：{string.Join("；", result.Errors)}");
        }
    }

    private static void ValidateNode(JsonElement instance, JsonElement schema, string path, List<string> errors)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (schema.TryGetProperty("type", out var typeElement))
        {
            var expected = typeElement.ValueKind == JsonValueKind.Array
                ? typeElement.EnumerateArray().Select(x => x.GetString() ?? string.Empty).ToArray()
                : [typeElement.GetString() ?? string.Empty];
            if (!expected.Any(type => MatchesType(instance, type)))
            {
                errors.Add($"{path} 期望类型为 {string.Join("/", expected)}，实际为 {instance.ValueKind}");
                return;
            }
        }

        if (schema.TryGetProperty("enum", out var enumElement) && enumElement.ValueKind == JsonValueKind.Array)
        {
            if (!enumElement.EnumerateArray().Any(item => JsonElementEquals(item, instance)))
            {
                errors.Add($"{path} 不在允许的枚举值中");
            }
        }

        if (schema.TryGetProperty("const", out var constElement) && !JsonElementEquals(constElement, instance))
        {
            errors.Add($"{path} 必须等于指定常量");
        }

        switch (instance.ValueKind)
        {
            case JsonValueKind.Object:
                ValidateObject(instance, schema, path, errors);
                break;
            case JsonValueKind.Array:
                ValidateArray(instance, schema, path, errors);
                break;
            case JsonValueKind.String:
                ValidateString(instance, schema, path, errors);
                break;
            case JsonValueKind.Number:
                ValidateNumber(instance, schema, path, errors);
                break;
        }
    }

    private static void ValidateObject(JsonElement instance, JsonElement schema, string path, List<string> errors)
    {
        var properties = schema.TryGetProperty("properties", out var propertiesElement) && propertiesElement.ValueKind == JsonValueKind.Object
            ? propertiesElement
            : default;

        if (schema.TryGetProperty("required", out var requiredElement) && requiredElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var required in requiredElement.EnumerateArray())
            {
                var name = required.GetString();
                if (!string.IsNullOrEmpty(name) && !instance.TryGetProperty(name, out _))
                {
                    errors.Add($"{path}.{name} 为必填字段");
                }
            }
        }

        if (schema.TryGetProperty("additionalProperties", out var additionalElement) && additionalElement.ValueKind == JsonValueKind.False
            && properties.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in instance.EnumerateObject())
            {
                if (!properties.TryGetProperty(property.Name, out _))
                {
                    errors.Add($"{path}.{property.Name} 不是允许的字段");
                }
            }
        }

        if (properties.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var property in instance.EnumerateObject())
        {
            if (properties.TryGetProperty(property.Name, out var propertySchema))
            {
                ValidateNode(property.Value, propertySchema, $"{path}.{property.Name}", errors);
            }
        }
    }

    private static void ValidateArray(JsonElement instance, JsonElement schema, string path, List<string> errors)
    {
        var count = instance.GetArrayLength();
        if (schema.TryGetProperty("minItems", out var minItems) && minItems.TryGetInt32(out var min) && count < min)
        {
            errors.Add($"{path} 至少需要 {min} 项");
        }

        if (schema.TryGetProperty("maxItems", out var maxItems) && maxItems.TryGetInt32(out var max) && count > max)
        {
            errors.Add($"{path} 最多允许 {max} 项");
        }

        if (schema.TryGetProperty("items", out var itemSchema) && itemSchema.ValueKind == JsonValueKind.Object)
        {
            var index = 0;
            foreach (var item in instance.EnumerateArray())
            {
                ValidateNode(item, itemSchema, $"{path}[{index}]", errors);
                index++;
            }
        }
    }

    private static void ValidateString(JsonElement instance, JsonElement schema, string path, List<string> errors)
    {
        var value = instance.GetString() ?? string.Empty;
        if (schema.TryGetProperty("minLength", out var minLengthElement) && minLengthElement.TryGetInt32(out var minLength) && value.Length < minLength)
        {
            errors.Add($"{path} 长度不能小于 {minLength}");
        }

        if (schema.TryGetProperty("maxLength", out var maxLengthElement) && maxLengthElement.TryGetInt32(out var maxLength) && value.Length > maxLength)
        {
            errors.Add($"{path} 长度不能大于 {maxLength}");
        }

        if (schema.TryGetProperty("pattern", out var patternElement) && patternElement.GetString() is { Length: > 0 } pattern)
        {
            try
            {
                if (!Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                {
                    errors.Add($"{path} 不匹配格式约束 {pattern}");
                }
            }
            catch (ArgumentException)
            {
                errors.Add($"{path} 的 Schema pattern 无效");
            }
        }
    }

    private static void ValidateNumber(JsonElement instance, JsonElement schema, string path, List<string> errors)
    {
        if (!TryGetNumber(instance, out var value))
        {
            errors.Add($"{path} 不是有效数字");
            return;
        }

        if (schema.TryGetProperty("minimum", out var minimum) && TryGetNumber(minimum, out var minValue) && value < minValue)
        {
            errors.Add($"{path} 不能小于 {minValue.ToString(CultureInfo.InvariantCulture)}");
        }

        if (schema.TryGetProperty("maximum", out var maximum) && TryGetNumber(maximum, out var maxValue) && value > maxValue)
        {
            errors.Add($"{path} 不能大于 {maxValue.ToString(CultureInfo.InvariantCulture)}");
        }
    }

    private static bool MatchesType(JsonElement instance, string expected) => expected switch
    {
        "object" => instance.ValueKind == JsonValueKind.Object,
        "array" => instance.ValueKind == JsonValueKind.Array,
        "string" => instance.ValueKind == JsonValueKind.String,
        "number" => instance.ValueKind == JsonValueKind.Number,
        "integer" => instance.ValueKind == JsonValueKind.Number && instance.TryGetInt64(out _),
        "boolean" => instance.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => instance.ValueKind == JsonValueKind.Null,
        _ => true,
    };

    private static bool TryGetNumber(JsonElement element, out double value)
    {
        if (element.ValueKind == JsonValueKind.Number)
        {
            return element.TryGetDouble(out value);
        }

        value = default;
        return false;
    }

    private static bool JsonElementEquals(JsonElement left, JsonElement right) => left.GetRawText() == right.GetRawText();
}

using System.Globalization;
using System.Text.Json;

namespace SearchService.Contract.Tests.Fixtures;

internal static class ContractValidator
{
    public static IReadOnlyList<string> Validate(JsonElement schema, JsonElement message)
    {
        var errors = new List<string>();
        Validate(schema, message, "$", errors);
        return errors;
    }

    private static void Validate(JsonElement schema, JsonElement value, string path, ICollection<string> errors)
    {
        if (schema.TryGetProperty("type", out var types) && !MatchesAnyType(types, value))
        {
            errors.Add($"{path}: value does not match the declared type.");
            return;
        }

        if (schema.TryGetProperty("const", out var constant) && value.GetRawText() != constant.GetRawText())
        {
            errors.Add($"{path}: value does not match the contract constant.");
        }

        if (schema.TryGetProperty("enum", out var values)
            && !values.EnumerateArray().Any(candidate => candidate.GetRawText() == value.GetRawText()))
        {
            errors.Add($"{path}: value is not a supported contract value.");
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            ValidateString(schema, value, path, errors);
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            ValidateNumber(schema, value, path, errors);
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            ValidateObject(schema, value, path, errors);
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            ValidateArray(schema, value, path, errors);
        }
    }

    private static void ValidateString(JsonElement schema, JsonElement value, string path, ICollection<string> errors)
    {
        var text = value.GetString() ?? string.Empty;
        if (schema.TryGetProperty("minLength", out var minimumLength) && text.Length < minimumLength.GetInt32())
        {
            errors.Add($"{path}: string is shorter than the contract minimum.");
        }

        var isValid = !schema.TryGetProperty("format", out var format) || format.GetString() switch
        {
            "uuid" => Guid.TryParse(text, out _),
            "date-time" => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _),
            _ => true,
        };
        if (!isValid)
        {
            errors.Add($"{path}: string does not match the contract format.");
        }
    }

    private static void ValidateNumber(JsonElement schema, JsonElement value, string path, ICollection<string> errors)
    {
        var number = value.GetDouble();
        if (schema.TryGetProperty("minimum", out var minimum) && number < minimum.GetDouble())
        {
            errors.Add($"{path}: value is below the contract minimum.");
        }

        if (schema.TryGetProperty("maximum", out var maximum) && number > maximum.GetDouble())
        {
            errors.Add($"{path}: value is above the contract maximum.");
        }
    }

    private static void ValidateObject(JsonElement schema, JsonElement value, string path, ICollection<string> errors)
    {
        if (!schema.TryGetProperty("properties", out var properties))
        {
            return;
        }

        if (schema.TryGetProperty("required", out var required))
        {
            foreach (var name in required.EnumerateArray().Select(item => item.GetString() ?? string.Empty))
            {
                if (!value.TryGetProperty(name, out _))
                {
                    errors.Add($"{path}.{name}: required by the contract.");
                }
            }
        }

        var allowsAdditionalProperties = !schema.TryGetProperty("additionalProperties", out var additional)
            || additional.ValueKind != JsonValueKind.False;
        foreach (var property in value.EnumerateObject())
        {
            if (!properties.TryGetProperty(property.Name, out var propertySchema))
            {
                if (!allowsAdditionalProperties)
                {
                    errors.Add($"{path}.{property.Name}: property is not allowed by the contract.");
                }

                continue;
            }

            Validate(propertySchema, property.Value, $"{path}.{property.Name}", errors);
        }
    }

    private static void ValidateArray(JsonElement schema, JsonElement value, string path, ICollection<string> errors)
    {
        if (schema.TryGetProperty("uniqueItems", out var uniqueItems) && uniqueItems.ValueKind == JsonValueKind.True)
        {
            var items = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in value.EnumerateArray())
            {
                if (!items.Add(item.GetRawText()))
                {
                    errors.Add($"{path}: duplicate array item is not allowed by the contract.");
                    break;
                }
            }
        }

        if (!schema.TryGetProperty("items", out var itemSchema))
        {
            return;
        }

        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            Validate(itemSchema, item, $"{path}[{index++}]", errors);
        }
    }

    private static bool MatchesAnyType(JsonElement types, JsonElement value) => types.ValueKind switch
    {
        JsonValueKind.String => MatchesType(types.GetString() ?? string.Empty, value),
        JsonValueKind.Array => types.EnumerateArray().Any(type => MatchesType(type.GetString() ?? string.Empty, value)),
        _ => true,
    };

    private static bool MatchesType(string type, JsonElement value) => type switch
    {
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null,
        "number" => value.ValueKind == JsonValueKind.Number,
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
        _ => true,
    };
}

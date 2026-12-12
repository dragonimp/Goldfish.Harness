using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace Goldfish.Harness;

internal static class ToolResultContext
{
    private const string RetryHint = "Request fewer fields or a smaller page from the original query. Retained rows are a preview.";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    public static string Format(string value, int limit)
    {
        if (string.IsNullOrEmpty(value))
            return value;

        var trimmed = value.AsSpan().TrimStart();
        if (!trimmed.IsEmpty && trimmed[0] is '{' or '[' or '"')
        {
            try
            {
                using var document = JsonDocument.Parse(value);
                var root = document.RootElement;
                var compact = JsonSerializer.Serialize(root, JsonOptions);
                return compact.Length <= limit ? compact : Preview(root, limit);
            }
            catch (JsonException)
            {
                // Text and partly formatted results retain the plain-text fallback.
            }
        }

        return value.Length <= limit ? value : TruncateText(value, limit);
    }

    private static string Preview(JsonElement root, int limit)
    {
        // Reserve room for the envelope and omission metadata.
        var budget = limit - 1024;
        var data = new StringBuilder();
        var omittedItems = 0L;
        var omittedFields = 0;
        if (root.ValueKind == JsonValueKind.Array)
        {
            omittedItems = AppendArray(root, data, budget);
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            data.Append('{');
            var arrayFields = new List<JsonProperty>();
            foreach (var property in root.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Array)
                {
                    arrayFields.Add(property);
                    continue;
                }

                var name = JsonSerializer.Serialize(property.Name, JsonOptions);
                var contents = JsonSerializer.Serialize(property.Value, JsonOptions);
                if (contents.Length > 2048 || data.Length + name.Length + contents.Length + 3 > budget)
                {
                    omittedFields++;
                    continue;
                }

                AppendFieldName(data, name);
                data.Append(contents);
            }

            for (var index = 0; index < arrayFields.Count; index++)
            {
                var property = arrayFields[index];
                var name = JsonSerializer.Serialize(property.Name, JsonOptions);
                var available = (budget - data.Length) / (arrayFields.Count - index) - name.Length - 3;
                if (available < 2)
                {
                    omittedFields++;
                    omittedItems += property.Value.GetArrayLength();
                    continue;
                }

                AppendFieldName(data, name);
                omittedItems += AppendArray(property.Value, data, available);
            }

            data.Append('}');
        }
        else
        {
            data.Append("null");
        }

        return $"{{\"runtimeTruncated\":true,\"omittedItems\":{omittedItems},\"omittedFields\":{omittedFields},\"hint\":\"{RetryHint}\",\"data\":{data}}}";
    }

    private static int AppendArray(JsonElement array, StringBuilder result, int budget)
    {
        var start = result.Length;
        result.Append('[');
        var retained = 0;
        foreach (var item in array.EnumerateArray())
        {
            var contents = JsonSerializer.Serialize(item, JsonOptions);
            if (result.Length - start + contents.Length + 2 > budget)
                break;

            if (retained > 0)
                result.Append(',');
            result.Append(contents);
            retained++;
        }

        result.Append(']');
        return array.GetArrayLength() - retained;
    }

    private static void AppendFieldName(StringBuilder data, string name)
    {
        if (data.Length > 1)
            data.Append(',');
        data.Append(name).Append(':');
    }

    private static string TruncateText(string value, int limit)
    {
        const string notice = "\n\n[Tool result truncated. Request a narrower result for the omitted content.]\n\n";
        var available = limit - notice.Length;
        var head = available * 3 / 4;
        var tail = value.Length - (available - head);
        if (char.IsHighSurrogate(value[head - 1]))
            head--;
        if (char.IsLowSurrogate(value[tail]))
            tail++;
        return value[..head] + notice + value[tail..];
    }
}

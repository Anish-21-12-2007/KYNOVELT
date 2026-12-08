using System.Globalization;
using System.Text.Json;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

internal static class JsonValueCheck
{
    private static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false, MaxDepth = 64 };

    internal static void Validate(string path, string? pointer, string? expected)
    {
        if (!Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase) ||
            pointer == null || pointer.Length > 240 || pointer.Any(char.IsControl) ||
            pointer.Length != 0 && (pointer[0] != '/' || pointer.Count(character => character == '/') > 16) ||
            expected == null || expected.Length > 2048)
            throw new RejectedRequest("JSON value checks require a .json file, a JSON Pointer and one bounded expected JSON value.");
        for (int index = 0; index < pointer.Length; index++)
            if (pointer[index] == '~' && (++index >= pointer.Length || pointer[index] is not ('0' or '1')))
                throw new RejectedRequest("Escape JSON Pointer tokens using ~0 or ~1.");
        try { using var parsed = JsonDocument.Parse(expected, Options); }
        catch (JsonException) { throw new RejectedRequest("Expected must encode one unambiguous JSON value."); }
    }

    internal static RequirementState Observe(string text, string pointer, string expected)
    {
        try
        {
            using var document = JsonDocument.Parse(text, Options);
            using var comparison = JsonDocument.Parse(expected, Options);
            var value = document.RootElement;
            foreach (string segment in pointer.Split('/').Skip(1))
            {
                string key = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var field)) value = field;
                else if (value.ValueKind == JsonValueKind.Array && key.Length > 0 && (key.Length == 1 || key[0] != '0') &&
                    key.All(char.IsAsciiDigit) && int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out int index) &&
                    index < value.GetArrayLength()) value = value[index];
                else return RequirementState.Failed;
            }
            return JsonElement.DeepEquals(value, comparison.RootElement) ? RequirementState.Verified : RequirementState.Failed;
        }
        catch (JsonException) { return RequirementState.Failed; }
    }
}

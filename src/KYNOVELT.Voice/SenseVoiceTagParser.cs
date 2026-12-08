using System.Text.Json;
using System.Text.RegularExpressions;

namespace KYNOVELT.Voice;

/// <summary>
/// Parses SenseVoiceSmall rich transcription tags (&lt;|en|&gt;, &lt;|HAPPY|&gt;, &lt;|Speech|&gt;, etc.)
/// and Sherpa-ONNX JSON metadata into structured transcripts.
/// </summary>
public static partial class SenseVoiceTagParser
{
    [GeneratedRegex(@"<\|([^|<>]+)\|>", RegexOptions.Compiled)]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"\s{2,}", RegexOptions.Compiled)]
    private static partial Regex MultiSpaceRegex();

    private static readonly HashSet<string> KnownLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        "zh", "en", "yue", "ja", "ko", "nospeech", "auto"
    };

    private static readonly Dictionary<string, VoiceEmotion> EmotionMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["NEUTRAL"] = VoiceEmotion.Neutral,
        ["HAPPY"] = VoiceEmotion.Happy,
        ["SAD"] = VoiceEmotion.Sad,
        ["ANGRY"] = VoiceEmotion.Angry,
        ["FEARFUL"] = VoiceEmotion.Fearful,
        ["DISGUSTED"] = VoiceEmotion.Disgusted,
        ["SURPRISED"] = VoiceEmotion.Surprised,
        ["EMO_UNKNOWN"] = VoiceEmotion.Unknown,
        ["UNK"] = VoiceEmotion.Unknown
    };

    private static readonly HashSet<string> IgnoredControlTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "withitn", "woitn", "itn", "noitn", "lang", "Event_UNK"
    };

    /// <summary>
    /// Parses either raw SenseVoice tagged text or Sherpa-ONNX JSON output into a <see cref="SenseVoiceTranscript"/>.
    /// </summary>
    public static SenseVoiceTranscript Parse(string? rawText, string? resultJson = null)
    {
        string textSource = rawText ?? string.Empty;
        string detectedLanguage = "unknown";
        VoiceEmotion detectedEmotion = VoiceEmotion.Unknown;
        var events = new List<string>();

        if (!string.IsNullOrWhiteSpace(resultJson))
        {
            TryExtractJsonMetadata(resultJson, ref textSource, ref detectedLanguage, ref detectedEmotion, events);
        }

        string effectiveRaw = textSource;
        foreach (Match match in TagRegex().Matches(textSource))
        {
            string tag = match.Groups[1].Value.Trim();
            if (string.IsNullOrEmpty(tag))
                continue;

            if (EmotionMap.TryGetValue(tag, out VoiceEmotion mappedEmotion))
            {
                if (mappedEmotion != VoiceEmotion.Unknown || detectedEmotion == VoiceEmotion.Unknown)
                    detectedEmotion = mappedEmotion;
            }
            else if (KnownLanguages.Contains(tag))
            {
                detectedLanguage = tag.ToLowerInvariant();
            }
            else if (!IgnoredControlTags.Contains(tag))
            {
                AddUniqueEvent(events, tag);
            }
        }

        string cleaned = TagRegex().Replace(textSource, " ");
        cleaned = MultiSpaceRegex().Replace(cleaned, " ").Trim();

        return new SenseVoiceTranscript(
            Text: cleaned,
            RawText: effectiveRaw,
            Emotion: detectedEmotion,
            Language: detectedLanguage,
            Events: events.AsReadOnly(),
            RawJson: resultJson);
    }

    /// <summary>
    /// Maps a SenseVoice emotion tag string (with or without &lt;|...|&gt; delimiters) to <see cref="VoiceEmotion"/>.
    /// </summary>
    public static VoiceEmotion ParseEmotion(string? emotionTag)
    {
        if (string.IsNullOrWhiteSpace(emotionTag))
            return VoiceEmotion.Unknown;

        string normalized = emotionTag.Trim();
        if (normalized.StartsWith("<|", StringComparison.Ordinal) && normalized.EndsWith("|>", StringComparison.Ordinal) && normalized.Length > 4)
            normalized = normalized[2..^2].Trim();

        return EmotionMap.TryGetValue(normalized, out VoiceEmotion emotion) ? emotion : VoiceEmotion.Unknown;
    }

    private static void TryExtractJsonMetadata(
        string json,
        ref string textSource,
        ref string language,
        ref VoiceEmotion emotion,
        List<string> events)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            if (string.IsNullOrWhiteSpace(textSource) &&
                root.TryGetProperty("text", out JsonElement textElem) &&
                textElem.ValueKind == JsonValueKind.String)
            {
                textSource = textElem.GetString() ?? string.Empty;
            }

            if (root.TryGetProperty("lang", out JsonElement langElem) && langElem.ValueKind == JsonValueKind.String)
            {
                string? rawLang = langElem.GetString();
                string cleanedLang = StripAngleDelimiters(rawLang);
                if (!string.IsNullOrWhiteSpace(cleanedLang))
                    language = cleanedLang.ToLowerInvariant();
            }

            if (root.TryGetProperty("emotion", out JsonElement emoElem) && emoElem.ValueKind == JsonValueKind.String)
            {
                VoiceEmotion parsed = ParseEmotion(emoElem.GetString());
                if (parsed != VoiceEmotion.Unknown)
                    emotion = parsed;
            }

            if (root.TryGetProperty("event", out JsonElement evtElem) && evtElem.ValueKind == JsonValueKind.String)
            {
                string cleanedEvent = StripAngleDelimiters(evtElem.GetString());
                if (!string.IsNullOrWhiteSpace(cleanedEvent) && !IgnoredControlTags.Contains(cleanedEvent))
                    AddUniqueEvent(events, cleanedEvent);
            }
        }
        catch (JsonException)
        {
            // Ignore malformed JSON and rely on regex tag extraction.
        }
    }

    private static string StripAngleDelimiters(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        string trimmed = value.Trim();
        if (trimmed.StartsWith("<|", StringComparison.Ordinal) && trimmed.EndsWith("|>", StringComparison.Ordinal) && trimmed.Length > 4)
            trimmed = trimmed[2..^2].Trim();

        return trimmed;
    }

    private static void AddUniqueEvent(List<string> events, string eventName)
    {
        if (!events.Contains(eventName, StringComparer.OrdinalIgnoreCase))
            events.Add(eventName);
    }
}

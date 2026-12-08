using KYNOVELT.Voice;

namespace KYNOVELT.Voice.Tests;

public sealed class SenseVoiceTagParserTests
{
    [Theory]
    [InlineData("<|en|><|HAPPY|><|Speech|><|withitn|>Hello Kynovelt!", "Hello Kynovelt!", VoiceEmotion.Happy, "en", new[] { "Speech" })]
    [InlineData("<|zh|><|SAD|><|Cry|>我有点难过", "我有点难过", VoiceEmotion.Sad, "zh", new[] { "Cry" })]
    [InlineData("<|en|><|ANGRY|><|Speech|>Stop doing that right now", "Stop doing that right now", VoiceEmotion.Angry, "en", new[] { "Speech" })]
    [InlineData("<|ja|><|NEUTRAL|><|BGM|><|Speech|>こんにちは", "こんにちは", VoiceEmotion.Neutral, "ja", new[] { "BGM", "Speech" })]
    [InlineData("<|ko|><|SURPRISED|><|Applause|>정말 대단하네요", "정말 대단하네요", VoiceEmotion.Surprised, "ko", new[] { "Applause" })]
    [InlineData("<|en|><|FEARFUL|>Watch out", "Watch out", VoiceEmotion.Fearful, "en", new string[0])]
    [InlineData("<|en|><|DISGUSTED|>That is awful", "That is awful", VoiceEmotion.Disgusted, "en", new string[0])]
    public void ParsesInlineSenseVoiceTagsAndCleansTranscript(
        string raw,
        string expectedText,
        VoiceEmotion expectedEmotion,
        string expectedLanguage,
        string[] expectedEvents)
    {
        SenseVoiceTranscript result = SenseVoiceTagParser.Parse(raw);

        Assert.Equal(expectedText, result.Text);
        Assert.Equal(raw, result.RawText);
        Assert.Equal(expectedEmotion, result.Emotion);
        Assert.Equal(expectedLanguage, result.Language);
        Assert.Equal(expectedEvents, result.Events);
    }

    [Fact]
    public void ParsesStructuredJsonFieldsFromSherpaOnnx()
    {
        const string json = """
            {"lang":"<|en|>","emotion":"<|ANGRY|>","event":"<|Laughter|>","text":"<|en|><|ANGRY|>Why did that happen?"}
            """;

        SenseVoiceTranscript result = SenseVoiceTagParser.Parse(string.Empty, json);

        Assert.Equal("Why did that happen?", result.Text);
        Assert.Equal(VoiceEmotion.Angry, result.Emotion);
        Assert.Equal("en", result.Language);
        Assert.Contains("Laughter", result.Events);
        Assert.Equal(json, result.RawJson);
    }

    [Fact]
    public void HandlesMalformedJsonGracefully()
    {
        SenseVoiceTranscript result = SenseVoiceTagParser.Parse("<|en|><|HAPPY|>Good morning", "{not-valid-json");

        Assert.Equal("Good morning", result.Text);
        Assert.Equal(VoiceEmotion.Happy, result.Emotion);
        Assert.Equal("en", result.Language);
    }
}

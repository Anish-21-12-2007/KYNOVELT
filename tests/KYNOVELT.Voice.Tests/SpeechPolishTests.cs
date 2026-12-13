using KYNOVELT.Voice;

namespace KYNOVELT.Voice.Tests;

public class SpeechPolishTests
{
    [Theory]
    [InlineData("**LegionSpace**", "LegionSpace")]
    [InlineData("*Google Gemini*", "Google Gemini")]
    [InlineData("\u0060git push\u0060", "git push")]
    [InlineData("[KYNOVELT](https://github.com/abc)", "KYNOVELT")]
    [InlineData("## Today\n- __First__\n* _Next_", "Today\nFirst\nNext")]
    [InlineData("Here \u0060\u0060\u0060cs\nreturn x * 4;\n\u0060\u0060\u0060", "Here code snippet")]
    public void SpeaksFormattingAsWords(string input, string output)
    {
        Assert.Equal(output, TtsTextSanitizer.Sanitize(input));
        Assert.All(VoiceSessionCoordinator.SplitIntoSpeechChunks(input), s => Assert.DoesNotContain("*", s));
    }

    [Theory]
    [InlineData("Gino weld", "KYNOVELT")]
    [InlineData("Knovelt Trepo", "KYNOVELT repo")]
    [InlineData("select ukpale rish", "select Uppala Anish")]
    [InlineData("Open legionspace on git hub", "Open LegionSpace on GitHub")]
    [InlineData("perplexity and kynovalt", "Perplexity and KYNOVELT")]
    public void CorrectsNames(string heard, string expected) => Assert.Equal(expected, SpeechNames.Correct(heard, null));

    [Theory]
    [InlineData(null, "Local test")]
    [InlineData("Gino weld", "Cloud OpenAI")]
    public async Task DiagnosticNamesActualEngine(string? cloudText, string engine)
    {
        var result = await MicrophoneDiagnostics.RecognizeAsync(new(), new byte[96000], .2f, (audio, _) =>
        {
            Assert.Equal("audio/wav", audio.MediaType);
            Assert.Equal(96044, audio.Data.Length);
            return Task.FromResult(cloudText);
        }, () => Task.FromResult(("Local test", "Gino weld")), default);
        Assert.Equal(engine, result.Engine);
        Assert.Equal("Gino weld", result.Transcript);
        Assert.Equal("KYNOVELT", SpeechNames.Correct(result.Transcript, null));
    }

    [Fact]
    public void UsesOnlyConfiguredTerms()
    {
        Assert.Equal("Gino weld, Alex", SpeechNames.Correct("Gino weld, alecks", "alecks -> Alex"));
        Assert.Equal("Alex", SpeechNames.Prompt("alecks -> Alex"));
    }
}

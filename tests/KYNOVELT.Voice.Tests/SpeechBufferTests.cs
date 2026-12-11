using KYNOVELT.Core;
using KYNOVELT.Voice;

namespace KYNOVELT.Voice.Tests;

public sealed class SpeechBufferTests
{
    [Fact]
    public void NativeSegmentGetsFourHundredMillisecondsOfEarlierAudioWithoutOverlap()
    {
        var history = new SpeechPreRoll(20000);
        float[] earlier = Enumerable.Range(0, 12000).Select(i => i / 16000f).ToArray();
        float[] speech = Enumerable.Repeat(0.9f, 5000).ToArray();
        history.Append(earlier);
        history.Append(speech);
        history.Append(new float[6000]); // Delivery can lag speech onset and end.
        var result = history.Prepend(12000, speech);
        Assert.Equal(6400 + speech.Length, result.Length);
        Assert.Equal(earlier[^6400..], result[..6400]);
        Assert.Equal(speech, result[6400..]);
        Assert.Empty(history.Prepend(12000, speech));
        float[] overlappingSegment = [.. speech[^400..], .. Enumerable.Repeat(0.7f, 600)];
        // The next VAD segment starts inside already-emitted audio. Only its new samples survive.
        Assert.Equal(overlappingSegment[400..], history.Prepend(16600, overlappingSegment));
        history.Reset();
        history.Append(speech);
        Assert.Equal(speech, history.Prepend(0, speech));
    }

    [Fact]
    public void EnergyVadPreservesQuietOpeningAndDoesNotCountSilenceAsSpeech()
    {
        using var vad = new EnergyVoiceActivityDetector(silenceTimeoutMs: 300);
        float[] quiet = Enumerable.Repeat(0.015f, 400).ToArray();
        float[] loud = Enumerable.Repeat(0.1f, 400).ToArray();
        for (int i = 0; i < 16; i++) Assert.False(vad.AcceptFrame(quiet));
        for (int i = 0; i < 12; i++) vad.AcceptFrame(loud);
        for (int i = 0; i < 12; i++) vad.AcceptFrame(new float[400]);
        Assert.True(vad.TryPopSpeechSegment(out var utterance));
        Assert.Equal(11200, utterance.Length);
        Assert.All(utterance[..6400], sample => Assert.Equal(0.015f, sample));

        vad.AcceptFrame(loud);
        for (int i = 0; i < 36; i++) vad.AcceptFrame(new float[400]);
        Assert.False(vad.TryPopSpeechSegment(out _));
    }

    [Fact]
    public void SilenceUnderEightHundredMillisecondsDoesNotCutOffTheUtterance()
    {
        using var vad = new EnergyVoiceActivityDetector();
        float[] opening = Enumerable.Repeat(0.12f, 400).ToArray();
        float[] suffix = Enumerable.Repeat(0.30f, 400).ToArray();
        float[] silence = new float[400];
        for (int i = 0; i < 12; i++) vad.AcceptFrame(opening);
        for (int i = 0; i < 31; i++)
        {
            Assert.True(vad.AcceptFrame(silence)); // 775 ms without clipping or emitting.
            Assert.False(vad.TryPopSpeechSegment(out _));
        }
        for (int i = 0; i < 4; i++) vad.AcceptFrame(suffix);
        for (int i = 0; i < 31; i++) Assert.True(vad.AcceptFrame(silence));
        Assert.False(vad.TryPopSpeechSegment(out _));
        Assert.False(vad.AcceptFrame(silence));
        Assert.True(vad.TryPopSpeechSegment(out var utterance));
        Assert.Equal(4 * suffix.Length, utterance.Count(sample => sample == 0.30f));
        Assert.Equal(12 * opening.Length, utterance.Count(sample => sample == 0.12f));
    }

    [Fact]
    public void NativeSpeechPaddingPreservesQuietSuffixWithoutRepeatingIt()
    {
        var history = new SpeechPreRoll(16000);
        float[] speech = Enumerable.Repeat(0.12f, 6400).ToArray();
        float[] quietEnding = Enumerable.Repeat(0.012f, 1000).ToArray();
        history.Append(speech);
        history.Append(quietEnding);
        var padded = history.Prepend(0, speech, tailSamples: 3200);
        Assert.Equal(quietEnding, padded[^quietEnding.Length..]);
        Assert.Empty(history.Prepend(speech.Length, quietEnding));
    }

    [Theory]
    [InlineData("Close Microsoft E.", "Close Microsoft Edge.")]
    [InlineData("Open Copi.", "Open Copilot.")]
    [InlineData("Focus Lenov van", "Focus Lenovo Vantage")]
    [InlineData("and copied the text", "and copied the text")]
    [InlineData("open copied files", "open copied files")]
    public void VocabularyCorrectsKnownAppCommands(string recognized, string expected)
    {
        Assert.Equal(expected, DesktopSpeechVocabulary.Apply(recognized, english: true));
        Assert.Equal(recognized, DesktopSpeechVocabulary.Apply(recognized, english: false));
    }

    [Fact]
    public void PlaybackQueueKeepsNativeRateAndSpansSentenceBoundaryWithoutPadding()
    {
        const int rate = 24000;
        EncodedAudio Audio(float value) => new("audio/wav",
            PcmAudioUtilities.Float32ToWav(Enumerable.Repeat(value, 1000).ToArray(), rate));
        var queue = new SpeechPlaybackQueue([Audio(0.5f), Audio(-0.5f)]);
        Assert.Equal(rate, queue.SampleRate);
        Assert.Equal(1, queue.Channels);

        // One device buffer spans both sentences.
        var first = PcmAudioUtilities.Pcm16ToFloat32(queue.Read(2400));
        var rest = PcmAudioUtilities.Pcm16ToFloat32(queue.Read(2400));
        Assert.Equal(1200, first.Length);
        Assert.Equal(800, rest.Length);
        Assert.Equal(0f, first[0]);
        Assert.InRange(first[100], 0.22f, 0.25f);
        Assert.InRange(first[500], 0.49f, 0.51f);
        Assert.Equal(0f, first[999]);
        Assert.Equal(0f, first[1000]);
        Assert.InRange(rest[100], -0.51f, -0.49f);
        Assert.Equal(0f, rest[^1]);
        Assert.True(queue.IsEmpty);
    }
}

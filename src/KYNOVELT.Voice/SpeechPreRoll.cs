using System;

namespace KYNOVELT.Voice;

/// <summary>Retains the most recent PCM samples and their absolute stream offsets.</summary>
internal sealed class SpeechPreRoll(int capacity)
{
    internal const int SampleRate = PcmAudioUtilities.TargetSampleRate;
    internal const int PreRollSamples = SampleRate * 400 / 1000;
    internal const int MinimumCommandMs = 200;
    internal const float MinimumSpeechRms = 0.008f;

    private readonly float[] buffer = new float[capacity];
    private long end;
    private int count;
    private long consumedThrough;

    internal long End => end;

    internal void Append(ReadOnlySpan<float> samples)
    {
        foreach (float sample in samples)
        {
            buffer[(int)(end % buffer.Length)] = sample;
            end++;
        }
        count += Math.Min(samples.Length, buffer.Length - count);
    }

    internal float[] Prepend(long start, ReadOnlySpan<float> speech, int tailSamples = 0)
    {
        if (start < 0 || start > end || speech.Length > end - start)
            return [];

        long speechEnd = start + speech.Length;
        // The prefix and native segment share sample offsets. Trim both against the same watermark.
        int overlap = (int)Math.Min(speech.Length, Math.Max(0, consumedThrough - start));
        speech = speech[overlap..];
        start += overlap;
        if (start < consumedThrough || (overlap > 0 && speech.IsEmpty))
            return [];

        long first = Math.Min(start, Math.Max(Math.Max(start - PreRollSamples, end - count), consumedThrough));
        int prefixLength = (int)(start - first);
        int tailLength = (int)Math.Min(tailSamples, end - speechEnd);
        var result = new float[prefixLength + speech.Length + tailLength];
        for (int i = 0; i < prefixLength; i++)
            result[i] = buffer[(int)((first + i) % buffer.Length)];
        speech.CopyTo(result.AsSpan(prefixLength));
        for (int i = 0; i < tailLength; i++)
            result[prefixLength + speech.Length + i] = buffer[(int)((speechEnd + i) % buffer.Length)];
        consumedThrough = speechEnd + tailLength;
        return result;
    }

    internal void Reset()
    {
        Array.Clear(buffer);
        end = 0;
        count = 0;
        consumedThrough = 0;
    }
}

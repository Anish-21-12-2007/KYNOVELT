using System;

namespace KYNOVELT.Voice;

/// <summary>Retains the most recent PCM samples and their absolute stream offsets.</summary>
internal sealed class SpeechPreRoll(int capacity)
{
    internal const int SampleRate = PcmAudioUtilities.TargetSampleRate;
    internal const int PreRollSamples = SampleRate * 400 / 1000;
    internal const int MinimumSpeechMs = 300;
    internal const float MinimumSpeechRms = 0.008f;

    private readonly float[] buffer = new float[capacity];
    private long end;
    private int count;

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

    internal float[] Prepend(long start, ReadOnlySpan<float> speech, long previousSpeechEnd = 0)
    {
        long first = Math.Max(Math.Max(start - PreRollSamples, end - count), previousSpeechEnd);
        first = Math.Min(first, start);
        int prefixLength = (int)(start - first);
        var result = new float[prefixLength + speech.Length];
        for (int i = 0; i < prefixLength; i++)
            result[i] = buffer[(int)((first + i) % buffer.Length)];
        speech.CopyTo(result.AsSpan(prefixLength));
        return result;
    }

    internal void Reset()
    {
        Array.Clear(buffer);
        end = 0;
        count = 0;
    }
}

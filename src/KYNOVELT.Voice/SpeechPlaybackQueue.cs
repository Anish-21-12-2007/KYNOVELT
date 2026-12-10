using System.Buffers.Binary;
using KYNOVELT.Core;

namespace KYNOVELT.Voice;

/// <summary>One continuous PCM stream assembled from a synthesized speech batch.</summary>
internal sealed class SpeechPlaybackQueue
{
    private readonly Queue<byte[]> buffers = new();
    private int offset;

    internal SpeechPlaybackQueue(IReadOnlyList<EncodedAudio> batch)
    {
        foreach (EncodedAudio audio in batch)
        {
            ReadOnlySpan<byte> data = audio.Data.Span;
            if (data.IsEmpty) continue;
            if (!PcmAudioUtilities.TryParseWav(data, out int rate, out short channels, out short bits, out var pcm))
                (rate, channels, bits) = (16000, 1, 16);
            if (pcm.IsEmpty && !data.StartsWith("RIFF"u8)) pcm = data;

            if (bits != 16 || pcm.Length % (channels * sizeof(short)) != 0)
                throw new InvalidOperationException("Playback requires whole PCM16 frames.");

            if (SampleRate != 0 && (SampleRate != rate || Channels != channels))
                throw new InvalidOperationException("Audio format changed during the speech batch.");
            SampleRate = rate;
            Channels = channels;
            if (pcm.IsEmpty) continue;

            byte[] segment = pcm.ToArray();
            ApplyEnvelope(segment, rate, channels);
            buffers.Enqueue(segment);
        }
    }

    internal int SampleRate { get; }
    internal short Channels { get; }
    internal bool IsEmpty => buffers.Count == 0;

    internal byte[] Read(int maximumBytes)
    {
        var output = new byte[maximumBytes];
        int filled = 0;
        while (filled < output.Length && buffers.TryPeek(out byte[]? segment))
        {
            int length = Math.Min(output.Length - filled, segment.Length - offset);
            segment.AsSpan(offset, length).CopyTo(output.AsSpan(filled));
            filled += length;
            offset += length;
            if (offset == segment.Length)
            {
                buffers.Dequeue();
                offset = 0;
            }
        }
        return filled == output.Length ? output : output[..filled];
    }

    private static void ApplyEnvelope(Span<byte> bytes, int rate, int channels)
    {
        int frameBytes = channels * sizeof(short);
        int frameCount = bytes.Length / frameBytes;
        int fade = Math.Min(rate * 9 / 1000, frameCount / 2);
        for (int i = 0; i < fade; i++)
        {
            float gain = fade == 1 ? 0f : (float)i / (fade - 1);
            ScaleFrame(bytes.Slice(i * frameBytes, frameBytes), gain);
            ScaleFrame(bytes.Slice((frameCount - i - 1) * frameBytes, frameBytes), gain);
        }
    }

    private static void ScaleFrame(Span<byte> frame, float gain)
    {
        for (int i = 0; i < frame.Length; i += sizeof(short))
        {
            short value = BinaryPrimitives.ReadInt16LittleEndian(frame[i..]);
            BinaryPrimitives.WriteInt16LittleEndian(frame[i..], (short)MathF.Round(value * gain));
        }
    }
}

using System.Buffers.Binary;
using KYNOVELT.Core;
using KYNOVELT.Voice;
using NAudio.Wave;

namespace KYNOVELT.Voice.Tests;

public sealed class PcmAudioUtilitiesTests
{
    [Theory]
    [InlineData(48000, true)]
    [InlineData(44100, false)]
    public void MicrophonePacketsDownmixAndResampleContinuously(int sourceRate, bool floatInput)
    {
        WaveFormat format = floatInput
            ? WaveFormat.CreateIeeeFloatWaveFormat(sourceRate, 2)
            : new WaveFormat(sourceRate, 16, 2);
        var converter = new MicrophonePcmConverter(format);
        var mono = new List<byte>();
        int frames = sourceRate / 100;
        int packetCount = 20;
        for (int packet = 0; packet < packetCount; packet++)
        {
            var bytes = new byte[frames * format.BlockAlign];
            for (int frame = 0; frame < frames; frame++)
            {
                float tone = 0.5f * MathF.Sin(2 * MathF.PI * 440 * (packet * frames + frame) / sourceRate);
                Span<byte> left = bytes.AsSpan(frame * format.BlockAlign);
                if (floatInput)
                    BinaryPrimitives.WriteSingleLittleEndian(left, tone);
                else
                    BinaryPrimitives.WriteInt16LittleEndian(left, (short)(tone * 32767));
            }
            mono.AddRange(converter.Convert(bytes));
        }

        float[] samples = PcmAudioUtilities.Pcm16ToFloat32(mono.ToArray());
        // A streaming FIR retains its final half-window until the next capture packet.
        Assert.InRange(samples.Length, 3187, 3190);
        Assert.InRange(PcmAudioUtilities.CalculateRms(samples), 0.17f, 0.18f);
        int positiveCrossings = 0;
        for (int i = 1; i < samples.Length; i++)
            if (samples[i - 1] < 0 && samples[i] >= 0) positiveCrossings++;
        Assert.InRange(positiveCrossings, 87, 89);
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void MicrophoneResamplerRejectsTonesAboveTargetNyquist(int rate)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
        var converter = new MicrophonePcmConverter(format);
        var converted = new List<byte>();
        for (int packet = 0; packet < 30; packet++)
        {
            var data = new byte[rate / 100 * format.BlockAlign];
            for (int frame = 0; frame < rate / 100; frame++)
            {
                float value = 0.8f * MathF.Sin(2 * MathF.PI * 12000 * (packet * (rate / 100) + frame) / rate);
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(frame * format.BlockAlign), value);
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(frame * format.BlockAlign + sizeof(float)), value);
            }
            converted.AddRange(converter.Convert(data));
        }
        float[] samples = PcmAudioUtilities.Pcm16ToFloat32(converted.ToArray());
        Assert.InRange(samples.Length, 4787, 4790);
        Assert.InRange(PcmAudioUtilities.CalculateRms(samples.AsSpan(100)), 0f, 0.005f);
        Assert.All(samples, sample => Assert.InRange(sample, -1f, 1f));
    }

    [Fact]
    public void CalculateRmsComputesExactLevelsForSilenceSquareAndSine()
    {
        Assert.Equal(0f, PcmAudioUtilities.CalculateRms(ReadOnlySpan<byte>.Empty));
        Assert.Equal(0f, PcmAudioUtilities.CalculateRms(new byte[320]));

        // Full-scale alternating square wave (+32767 / -32767) -> RMS ~ 1.0
        var square = new byte[100 * 2];
        for (int i = 0; i < 100; i++)
        {
            short val = (i % 2 == 0) ? (short)32767 : (short)-32767;
            BinaryPrimitives.WriteInt16LittleEndian(square.AsSpan(i * 2, 2), val);
        }
        float squareRms = PcmAudioUtilities.CalculateRms(square);
        Assert.InRange(squareRms, 0.99f, 1.0f);

        // Half-amplitude sine wave -> RMS ~ 0.5 / sqrt(2) = 0.3535
        var sine = new float[1600];
        for (int i = 0; i < sine.Length; i++)
            sine[i] = 0.5f * MathF.Sin(2f * MathF.PI * 440f * i / 16000f);

        float floatRms = PcmAudioUtilities.CalculateRms(sine);
        Assert.InRange(floatRms, 0.34f, 0.37f);

        byte[] pcm = PcmAudioUtilities.Float32ToPcm16(sine);
        float pcmRms = PcmAudioUtilities.CalculateRms(pcm);
        Assert.InRange(pcmRms, 0.34f, 0.37f);
    }

    [Fact]
    public void WrapAndParseWavRoundTripsAndSkipsExtraSubchunks()
    {
        var samples = new float[800];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = 0.25f * MathF.Sin(2f * MathF.PI * 300f * i / 16000f);

        byte[] wav = PcmAudioUtilities.Float32ToWav(samples, 16000);
        Assert.True(PcmAudioUtilities.TryParseWav(wav, out int rate, out short channels, out short bits, out ReadOnlySpan<byte> pcm));
        Assert.Equal(16000, rate);
        Assert.Equal((short)1, channels);
        Assert.Equal((short)16, bits);
        Assert.Equal(samples.Length * 2, pcm.Length);

        float[] decoded = PcmAudioUtilities.DecodeToMono16kFloat(new EncodedAudio("audio/wav", wav));
        Assert.Equal(samples.Length, decoded.Length);
        Assert.InRange(MathF.Abs(decoded[100] - samples[100]), 0f, 0.001f);
    }

    [Fact]
    public void DecodeResamplesHigherSampleRateAndDownmixesStereo()
    {
        // 32kHz stereo (2 channels) -> 0.1s = 3200 frames -> downsampled to 1600 mono 16kHz samples
        int sourceRate = 32000;
        short channels = 2;
        int frames = 3200;
        var pcm = new byte[frames * channels * 2];
        for (int f = 0; f < frames; f++)
        {
            short left = 16384;
            short right = 0;
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(f * 4, 2), left);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(f * 4 + 2, 2), right);
        }

        byte[] wav = PcmAudioUtilities.WrapWav(pcm, sourceRate, channels, 16);
        float[] mono16k = PcmAudioUtilities.DecodeToMono16kFloat(new EncodedAudio("audio/wav", wav));

        Assert.Equal(1600, mono16k.Length);
        Assert.InRange(mono16k[500], 0.23f, 0.27f);
    }
}

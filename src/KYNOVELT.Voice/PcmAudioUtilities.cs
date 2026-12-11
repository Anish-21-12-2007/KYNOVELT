using System.Buffers.Binary;
using System.Text;
using KYNOVELT.Core;

namespace KYNOVELT.Voice;

/// <summary>
/// Pure PCM/WAV conversion, RMS metering, and resampling utilities for 16kHz mono audio pipelines.
/// </summary>
public static class PcmAudioUtilities
{
    public const int TargetSampleRate = 16000;
    public const int DefaultSpectrumBandCount = 32;
    private const int SpectrumFftSize = 512;

    /// <summary>
    /// Computes normalized log-spaced multi-band frequency energy levels in [0.0f, 1.0f]
    /// from little-endian 16-bit signed PCM bytes using a 512-point Hann-windowed FFT.
    /// </summary>
    public static float[] ComputeSpectrumBands(
        ReadOnlySpan<byte> pcm16,
        int sampleRate = TargetSampleRate,
        int bandCount = DefaultSpectrumBandCount,
        short channels = 1,
        float gain = 1.0f)
    {
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (bandCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(bandCount));

        if (pcm16.Length < 2 || gain <= 0f)
            return new float[bandCount];

        short safeChannels = channels <= 0 ? (short)1 : channels;
        float[] mono = DownmixPcm16ToMono(pcm16, safeChannels);
        return ComputeSpectrumBands(mono.AsSpan(), sampleRate, bandCount, gain);
    }

    /// <summary>
    /// Computes normalized log-spaced multi-band frequency energy levels in [0.0f, 1.0f]
    /// from float32 mono samples using a 512-point Hann-windowed FFT.
    /// </summary>
    public static float[] ComputeSpectrumBands(
        ReadOnlySpan<float> samples,
        int sampleRate = TargetSampleRate,
        int bandCount = DefaultSpectrumBandCount,
        float gain = 1.0f)
    {
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (bandCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(bandCount));

        var bands = new float[bandCount];
        if (samples.IsEmpty || gain <= 0f)
            return bands;

        int n = SpectrumFftSize;
        int start = samples.Length > n ? samples.Length - n : 0;
        int count = Math.Min(samples.Length, n);

        Span<float> real = stackalloc float[SpectrumFftSize];
        Span<float> imag = stackalloc float[SpectrumFftSize];
        real.Clear();
        imag.Clear();

        float maxAbs = 0f;
        float windowDenom = Math.Max(1, count - 1);
        for (int i = 0; i < count; i++)
        {
            float sample = Math.Clamp(samples[start + i], -1.0f, 1.0f);
            float abs = MathF.Abs(sample);
            if (abs > maxAbs)
                maxAbs = abs;

            float hann = count > 1
                ? 0.5f * (1.0f - MathF.Cos(2.0f * MathF.PI * i / windowDenom))
                : 1.0f;
            real[i] = sample * hann;
        }

        if (maxAbs < 1e-6f)
            return bands;

        InPlaceRadix2Fft(real, imag);

        int halfN = n / 2;
        float normFactor = Math.Max(1.0f, count * 0.25f);
        Span<float> magnitudes = stackalloc float[halfN];
        magnitudes[0] = 0f;
        for (int k = 1; k < halfN; k++)
        {
            magnitudes[k] = MathF.Sqrt(real[k] * real[k] + imag[k] * imag[k]) / normFactor;
        }

        float minFreq = 80f;
        float maxFreq = MathF.Max(minFreq * 2f, MathF.Min(7600f, sampleRate * 0.48f));
        float ratio = maxFreq / minFreq;
        float binHz = (float)sampleRate / n;

        for (int b = 0; b < bandCount; b++)
        {
            float fLow = minFreq * MathF.Pow(ratio, (float)b / bandCount);
            float fHigh = minFreq * MathF.Pow(ratio, (float)(b + 1) / bandCount);

            int kStart = Math.Clamp((int)MathF.Ceiling(fLow / binHz), 1, halfN - 1);
            int kEnd = Math.Clamp((int)MathF.Floor(fHigh / binHz), 1, halfN - 1);

            float bandMag;
            if (kEnd < kStart)
            {
                float binCenter = Math.Clamp(((fLow + fHigh) * 0.5f) / binHz, 1f, halfN - 1.001f);
                int k0 = (int)MathF.Floor(binCenter);
                int k1 = Math.Min(k0 + 1, halfN - 1);
                float frac = binCenter - k0;
                bandMag = magnitudes[k0] * (1.0f - frac) + magnitudes[k1] * frac;
            }
            else
            {
                float sumSq = 0f;
                int bins = kEnd - kStart + 1;
                for (int k = kStart; k <= kEnd; k++)
                    sumSq += magnitudes[k] * magnitudes[k];
                bandMag = MathF.Sqrt(sumSq / bins);
            }

            float scaled = bandMag * gain;
            if (scaled <= 1e-4f)
            {
                bands[b] = 0f;
                continue;
            }

            float db = 20.0f * MathF.Log10(scaled);
            bands[b] = Math.Clamp((db + 54.0f) / 51.0f, 0.0f, 1.0f);
        }

        return bands;
    }

    private static void InPlaceRadix2Fft(Span<float> real, Span<float> imag)
    {
        int n = real.Length;
        int j = 0;
        for (int i = 1; i < n; i++)
        {
            int bit = n >> 1;
            while ((j & bit) != 0)
            {
                j ^= bit;
                bit >>= 1;
            }
            j ^= bit;

            if (i < j)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imag[i], imag[j]) = (imag[j], imag[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            float angle = -2.0f * MathF.PI / len;
            float wLenRe = MathF.Cos(angle);
            float wLenIm = MathF.Sin(angle);
            int halfLen = len >> 1;

            for (int i = 0; i < n; i += len)
            {
                float wRe = 1.0f;
                float wIm = 0.0f;
                for (int k = 0; k < halfLen; k++)
                {
                    int even = i + k;
                    int odd = even + halfLen;

                    float oddRe = real[odd] * wRe - imag[odd] * wIm;
                    float oddIm = real[odd] * wIm + imag[odd] * wRe;

                    real[odd] = real[even] - oddRe;
                    imag[odd] = imag[even] - oddIm;
                    real[even] += oddRe;
                    imag[even] += oddIm;

                    float nextWRe = wRe * wLenRe - wIm * wLenIm;
                    wIm = wRe * wLenIm + wIm * wLenRe;
                    wRe = nextWRe;
                }
            }
        }
    }

    /// <summary>
    /// Computes normalized Root-Mean-Square amplitude in [0.0f, 1.0f] for little-endian 16-bit signed PCM bytes.
    /// </summary>
    public static float CalculateRms(ReadOnlySpan<byte> pcm16)
    {
        int sampleCount = pcm16.Length / 2;
        if (sampleCount == 0)
            return 0f;

        double sumSquares = 0;
        for (int i = 0; i < sampleCount; i++)
        {
            short sample = BinaryPrimitives.ReadInt16LittleEndian(pcm16.Slice(i * 2, 2));
            double normalized = sample / 32768.0;
            sumSquares += normalized * normalized;
        }

        double rms = Math.Sqrt(sumSquares / sampleCount);
        return (float)Math.Clamp(rms, 0.0, 1.0);
    }

    /// <summary>
    /// Computes normalized RMS amplitude in [0.0f, 1.0f] for 16-bit signed PCM samples.
    /// </summary>
    public static float CalculateRms(ReadOnlySpan<short> samples)
    {
        if (samples.IsEmpty)
            return 0f;

        double sumSquares = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double normalized = samples[i] / 32768.0;
            sumSquares += normalized * normalized;
        }

        double rms = Math.Sqrt(sumSquares / samples.Length);
        return (float)Math.Clamp(rms, 0.0, 1.0);
    }

    /// <summary>
    /// Computes normalized RMS amplitude in [0.0f, 1.0f] for float32 audio samples.
    /// </summary>
    public static float CalculateRms(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
            return 0f;

        double sumSquares = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double clamped = Math.Clamp(samples[i], -1.0, 1.0);
            sumSquares += clamped * clamped;
        }

        double rms = Math.Sqrt(sumSquares / samples.Length);
        return (float)Math.Clamp(rms, 0.0, 1.0);
    }

    /// <summary>
    /// Converts little-endian 16-bit signed PCM bytes into normalized [-1.0, 1.0] float32 samples.
    /// </summary>
    public static float[] Pcm16ToFloat32(ReadOnlySpan<byte> pcm16)
    {
        int sampleCount = pcm16.Length / 2;
        if (sampleCount == 0)
            return [];

        var output = new float[sampleCount];
        for (int i = 0; i < sampleCount; i++)
        {
            short sample = BinaryPrimitives.ReadInt16LittleEndian(pcm16.Slice(i * 2, 2));
            output[i] = sample / 32768.0f;
        }

        return output;
    }

    /// <summary>
    /// Converts [-1.0, 1.0] float32 samples into little-endian 16-bit signed PCM bytes.
    /// </summary>
    public static byte[] Float32ToPcm16(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
            return [];

        var output = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            float clamped = float.IsFinite(samples[i]) ? Math.Clamp(samples[i], -1.0f, 1.0f) : 0f;
            short pcm = (short)Math.Clamp(MathF.Round(clamped * 32768f), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(i * 2, 2), pcm);
        }

        return output;
    }

    /// <summary>
    /// Wraps raw PCM bytes in a standard RIFF/WAVE header.
    /// </summary>
    public static byte[] WrapWav(ReadOnlySpan<byte> pcmBytes, int sampleRate = TargetSampleRate, short channels = 1, short bitsPerSample = 16)
    {
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels <= 0)
            throw new ArgumentOutOfRangeException(nameof(channels));
        if (bitsPerSample is not (8 or 16 or 24 or 32))
            throw new ArgumentOutOfRangeException(nameof(bitsPerSample));

        int blockAlign = channels * (bitsPerSample / 8);
        int byteRate = sampleRate * blockAlign;
        int dataSize = pcmBytes.Length;
        var wav = new byte[44 + dataSize];
        Span<byte> header = wav.AsSpan(0, 44);

        Encoding.ASCII.GetBytes("RIFF", header[..4]);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(4, 4), 36 + dataSize);
        Encoding.ASCII.GetBytes("WAVE", header.Slice(8, 4));
        Encoding.ASCII.GetBytes("fmt ", header.Slice(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(header.Slice(20, 2), 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(header.Slice(22, 2), channels);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(28, 4), byteRate);
        BinaryPrimitives.WriteInt16LittleEndian(header.Slice(32, 2), (short)blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(header.Slice(34, 2), bitsPerSample);
        Encoding.ASCII.GetBytes("data", header.Slice(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(40, 4), dataSize);

        pcmBytes.CopyTo(wav.AsSpan(44));
        return wav;
    }

    /// <summary>
    /// Encodes float32 mono samples as a 16-bit PCM WAV byte array.
    /// </summary>
    public static byte[] Float32ToWav(ReadOnlySpan<float> samples, int sampleRate)
    {
        byte[] pcm = Float32ToPcm16(samples);
        return WrapWav(pcm, sampleRate, channels: 1, bitsPerSample: 16);
    }

    /// <summary>
    /// Parses a RIFF/WAVE payload, scanning subchunks cleanly to locate fmt and data.
    /// </summary>
    public static bool TryParseWav(
        ReadOnlySpan<byte> wavBytes,
        out int sampleRate,
        out short channels,
        out short bitsPerSample,
        out ReadOnlySpan<byte> pcmData)
    {
        sampleRate = 0;
        channels = 0;
        bitsPerSample = 0;
        pcmData = default;

        if (wavBytes.Length < 44)
            return false;

        if (!wavBytes[..4].SequenceEqual("RIFF"u8) || !wavBytes.Slice(8, 4).SequenceEqual("WAVE"u8))
            return false;

        bool foundFmt = false;
        short audioFormat = 0;
        int offset = 12;

        while (offset + 8 <= wavBytes.Length)
        {
            ReadOnlySpan<byte> chunkId = wavBytes.Slice(offset, 4);
            int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(wavBytes.Slice(offset + 4, 4));
            offset += 8;

            if (chunkSize < 0 || offset + chunkSize > wavBytes.Length)
                return false;

            if (chunkId.SequenceEqual("fmt "u8) && chunkSize >= 16)
            {
                audioFormat = BinaryPrimitives.ReadInt16LittleEndian(wavBytes.Slice(offset, 2));
                channels = BinaryPrimitives.ReadInt16LittleEndian(wavBytes.Slice(offset + 2, 2));
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(wavBytes.Slice(offset + 4, 4));
                bitsPerSample = BinaryPrimitives.ReadInt16LittleEndian(wavBytes.Slice(offset + 14, 2));
                foundFmt = true;
            }
            else if (chunkId.SequenceEqual("data"u8) && foundFmt)
            {
                if (audioFormat != 1 || channels <= 0 || sampleRate <= 0)
                    return false;

                pcmData = wavBytes.Slice(offset, chunkSize);
                return true;
            }

            offset += chunkSize + (chunkSize & 1);
        }

        return false;
    }

    /// <summary>
    /// Decodes <see cref="EncodedAudio"/> (WAV or raw 16kHz mono PCM16) into 16kHz mono float32 samples.
    /// </summary>
    public static float[] DecodeToMono16kFloat(EncodedAudio audio)
    {
        ArgumentNullException.ThrowIfNull(audio);

        ReadOnlySpan<byte> raw = audio.Data.Span;
        if (raw.IsEmpty)
            return [];

        if (TryParseWav(raw, out int sampleRate, out short channels, out short bitsPerSample, out ReadOnlySpan<byte> pcm))
        {
            if (bitsPerSample != 16)
                throw new NotSupportedException($"Unsupported WAV bit depth: {bitsPerSample}. Expected 16-bit PCM.");

            float[] mono = DownmixPcm16ToMono(pcm, channels);
            return sampleRate == TargetSampleRate ? mono : ResampleSpeech(mono, sampleRate);
        }

        if (audio.MediaType.Contains("pcm", StringComparison.OrdinalIgnoreCase) ||
            audio.MediaType.Contains("l16", StringComparison.OrdinalIgnoreCase))
        {
            int parsedRate = ParseSampleRateFromMediaType(audio.MediaType) ?? TargetSampleRate;
            float[] mono = Pcm16ToFloat32(raw);
            return parsedRate == TargetSampleRate ? mono : ResampleSpeech(mono, parsedRate);
        }

        throw new NotSupportedException($"Unsupported audio media type '{audio.MediaType}'. Expected audio/wav or audio/pcm.");
    }

    private static float[] DownmixPcm16ToMono(ReadOnlySpan<byte> pcm, short channels)
    {
        if (channels == 1)
            return Pcm16ToFloat32(pcm);

        int frameBytes = channels * 2;
        int frameCount = pcm.Length / frameBytes;
        if (frameCount == 0)
            return [];

        var mono = new float[frameCount];
        for (int frame = 0; frame < frameCount; frame++)
        {
            double sum = 0;
            for (int ch = 0; ch < channels; ch++)
            {
                int byteIndex = frame * frameBytes + ch * 2;
                short sample = BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(byteIndex, 2));
                sum += sample / 32768.0;
            }

            mono[frame] = (float)(sum / channels);
        }

        return mono;
    }

    internal static NAudio.Dsp.WdlResampler CreateSpeechResampler(int sourceRate)
    {
        var resampler = new NAudio.Dsp.WdlResampler();
        resampler.SetMode(interp: true, filtercnt: 0, sinc: true, sinc_size: 64);
        resampler.SetFeedMode(true);
        resampler.SetRates(sourceRate, TargetSampleRate);
        return resampler;
    }

    private static float[] ResampleSpeech(float[] input, int sourceRate)
    {
        if (input.Length == 0) return [];
        var resampler = CreateSpeechResampler(sourceRate);
        int targetLength = Math.Max(1, (int)Math.Round((double)input.Length * TargetSampleRate / sourceRate));
        var output = new float[targetLength];
        // One extra requested input sample makes WDL flush the FIR tail at end of stream.
        resampler.ResamplePrepare(input.Length + 1, 1, out float[] prepared, out int offset);
        input.CopyTo(prepared, offset);
        int written = resampler.ResampleOut(output, 0, input.Length, output.Length, 1);
        for (int i = 0; i < written; i++)
            output[i] = Math.Clamp(output[i], -1f, 1f);
        return output[..written];
    }

    private static int? ParseSampleRateFromMediaType(string mediaType)
    {
        foreach (string part in mediaType.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("rate=", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(part.AsSpan(5), out int rate) &&
                rate > 0)
            {
                return rate;
            }
        }

        return null;
    }
}

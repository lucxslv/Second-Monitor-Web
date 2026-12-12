using System.Buffers.Binary;
using Concentus;

namespace SecondMonitor.Agent.Audio;

/// <summary>Formato das amostras que o WASAPI entrega (mix do Windows).</summary>
public enum AudioSampleFormat
{
    Float32,
    Pcm16,
    Pcm24,
    Pcm32,
}

/// <summary>
/// Converte o mix do Windows (quantos canais e a taxa que a placa usar) para
/// estéreo float intercalado a 48 kHz, o formato do Opus.
///
/// O mix compartilhado quase sempre já é float 48 kHz estéreo e passa direto;
/// 44,1 kHz é reamostrado (resampler do Concentus) e 5.1/7.1 é reduzido a
/// estéreo pela ordem padrão do Windows (FL, FR, FC, LFE, BL, BR, SL, SR).
/// </summary>
public sealed class StereoAudioConverter
{
    public const int OutputSampleRate = 48000;
    private const float CenterGain = 0.7071f;
    private const float SurroundGain = 0.7071f;

    private readonly int _channels;
    private readonly AudioSampleFormat _format;
    private readonly int _bytesPerFrame;
    private readonly IResampler? _resampler;
    private float[] _stereo = Array.Empty<float>();
    private float[] _resampled = Array.Empty<float>();

    public StereoAudioConverter(int sampleRate, int channels, AudioSampleFormat format)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));

        SourceSampleRate = sampleRate;
        _channels = channels;
        _format = format;
        _bytesPerFrame = channels * BytesPerSample(format);
        if (sampleRate != OutputSampleRate)
        {
            // Qualidade 5: o padrão do Speex para áudio de desktop; custo baixo.
            _resampler = ResamplerFactory.CreateResampler(2, sampleRate, OutputSampleRate, 5);
            _resampler.SkipZeroes();
        }
    }

    public int SourceSampleRate { get; }

    public static int BytesPerSample(AudioSampleFormat format) => format switch
    {
        AudioSampleFormat.Pcm16 => 2,
        AudioSampleFormat.Pcm24 => 3,
        _ => 4,
    };

    /// <summary>
    /// Converte um bloco do WASAPI. Devolve as amostras estéreo intercaladas a
    /// 48 kHz (válidas até a próxima chamada).
    /// </summary>
    public ReadOnlySpan<float> Convert(ReadOnlySpan<byte> input)
    {
        int frames = input.Length / _bytesPerFrame;
        if (frames == 0)
        {
            return ReadOnlySpan<float>.Empty;
        }

        EnsureCapacity(ref _stereo, frames * 2);
        int sampleBytes = BytesPerSample(_format);
        for (int f = 0; f < frames; f++)
        {
            var frame = input.Slice(f * _bytesPerFrame, _bytesPerFrame);
            float left;
            float right;
            if (_channels == 1)
            {
                left = right = ReadSample(frame, 0, sampleBytes);
            }
            else
            {
                left = ReadSample(frame, 0, sampleBytes);
                right = ReadSample(frame, 1, sampleBytes);
                if (_channels >= 3)
                {
                    float center = ReadSample(frame, 2, sampleBytes) * CenterGain;
                    left += center;
                    right += center;
                }
                if (_channels >= 6)
                {
                    left += ReadSample(frame, 4, sampleBytes) * SurroundGain;
                    right += ReadSample(frame, 5, sampleBytes) * SurroundGain;
                }
                if (_channels >= 8)
                {
                    left += ReadSample(frame, 6, sampleBytes) * SurroundGain;
                    right += ReadSample(frame, 7, sampleBytes) * SurroundGain;
                }
            }

            _stereo[2 * f] = Math.Clamp(left, -1f, 1f);
            _stereo[2 * f + 1] = Math.Clamp(right, -1f, 1f);
        }

        if (_resampler is null)
        {
            return _stereo.AsSpan(0, frames * 2);
        }

        // Folga para o arredondamento do resampler.
        int maxOut = (int)((long)frames * OutputSampleRate / SourceSampleRate) + 16;
        EnsureCapacity(ref _resampled, maxOut * 2);
        int inLen = frames;
        int outLen = maxOut;
        _resampler.ProcessInterleaved(_stereo.AsSpan(0, frames * 2), ref inLen, _resampled.AsSpan(0, maxOut * 2), ref outLen);
        return _resampled.AsSpan(0, outLen * 2);
    }

    private float ReadSample(ReadOnlySpan<byte> frame, int channel, int sampleBytes)
    {
        var s = frame.Slice(channel * sampleBytes, sampleBytes);
        return _format switch
        {
            AudioSampleFormat.Float32 => BinaryPrimitives.ReadSingleLittleEndian(s),
            AudioSampleFormat.Pcm16 => BinaryPrimitives.ReadInt16LittleEndian(s) / 32768f,
            AudioSampleFormat.Pcm24 => ((s[0] << 8) | (s[1] << 16) | (s[2] << 24)) / 2147483648f,
            _ => BinaryPrimitives.ReadInt32LittleEndian(s) / 2147483648f,
        };
    }

    private static void EnsureCapacity(ref float[] buffer, int length)
    {
        if (buffer.Length < length)
        {
            buffer = new float[length];
        }
    }
}

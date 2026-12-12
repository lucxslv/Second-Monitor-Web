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
/// 44,1 kHz é reamostrado (resampler do Concentus) e mais de dois canais são
/// reduzidos a estéreo pela máscara de alto-falantes do formato (quadrifônico,
/// 5.1, 7.1...). Os canais vêm na ordem dos bits da máscara; sem máscara,
/// vale a disposição padrão do Windows para aquele número de canais.
/// </summary>
public sealed class StereoAudioConverter
{
    public const int OutputSampleRate = 48000;
    private const float SideGain = 0.7071f;

    // SPEAKER_* do ksmedia.h, na ordem em que os canais aparecem no quadro.
    public const int SpeakerFrontLeft = 0x1;
    public const int SpeakerFrontRight = 0x2;
    public const int SpeakerFrontCenter = 0x4;
    public const int SpeakerLowFrequency = 0x8;
    public const int SpeakerBackLeft = 0x10;
    public const int SpeakerBackRight = 0x20;
    public const int SpeakerFrontLeftOfCenter = 0x40;
    public const int SpeakerFrontRightOfCenter = 0x80;
    public const int SpeakerBackCenter = 0x100;
    public const int SpeakerSideLeft = 0x200;
    public const int SpeakerSideRight = 0x400;

    // Ganho (esquerda, direita) de cada canal do quadro.
    private readonly float[] _leftGain;
    private readonly float[] _rightGain;

    private readonly int _channels;
    private readonly AudioSampleFormat _format;
    private readonly int _bytesPerFrame;
    private readonly IResampler? _resampler;
    private float[] _stereo = Array.Empty<float>();
    private float[] _resampled = Array.Empty<float>();

    public StereoAudioConverter(int sampleRate, int channels, AudioSampleFormat format, int channelMask = 0)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));

        SourceSampleRate = sampleRate;
        _channels = channels;
        _format = format;
        _bytesPerFrame = channels * BytesPerSample(format);
        (_leftGain, _rightGain) = BuildDownmix(channels, channelMask);
        if (sampleRate != OutputSampleRate)
        {
            // Qualidade 5: o padrão do Speex para áudio de desktop; custo baixo.
            _resampler = ResamplerFactory.CreateResampler(2, sampleRate, OutputSampleRate, 5);
            _resampler.SkipZeroes();
        }
    }

    public int SourceSampleRate { get; }

    /// <summary>Disposição padrão do Windows (KSAUDIO_SPEAKER_*) por número de canais.</summary>
    public static int DefaultChannelMask(int channels) => channels switch
    {
        1 => SpeakerFrontCenter,
        2 => SpeakerFrontLeft | SpeakerFrontRight,
        3 => SpeakerFrontLeft | SpeakerFrontRight | SpeakerFrontCenter,
        4 => SpeakerFrontLeft | SpeakerFrontRight | SpeakerBackLeft | SpeakerBackRight,          // quadrifônico
        5 => SpeakerFrontLeft | SpeakerFrontRight | SpeakerFrontCenter | SpeakerBackLeft | SpeakerBackRight,
        6 => 0x3F,                                                                               // 5.1
        7 => 0x13F,                                                                              // 6.1
        8 => 0x63F,                                                                              // 7.1 surround
        _ => 0,
    };

    private static (float[] Left, float[] Right) BuildDownmix(int channels, int channelMask)
    {
        var left = new float[channels];
        var right = new float[channels];
        if (channels == 1)
        {
            left[0] = right[0] = 1f;
            return (left, right);
        }

        int mask = channelMask != 0 && System.Numerics.BitOperations.PopCount((uint)channelMask) >= channels
            ? channelMask
            : DefaultChannelMask(channels);
        int channel = 0;
        for (int bit = 0; bit < 32 && channel < channels && mask != 0; bit++)
        {
            int speaker = 1 << bit;
            if ((mask & speaker) == 0) continue;
            (left[channel], right[channel]) = speaker switch
            {
                SpeakerFrontLeft or SpeakerFrontLeftOfCenter => (1f, 0f),
                SpeakerFrontRight or SpeakerFrontRightOfCenter => (0f, 1f),
                SpeakerFrontCenter or SpeakerBackCenter => (SideGain, SideGain),
                SpeakerBackLeft or SpeakerSideLeft => (SideGain, 0f),
                SpeakerBackRight or SpeakerSideRight => (0f, SideGain),
                _ => (0f, 0f), // LFE e alto-falantes de teto ficam de fora
            };
            channel++;
        }

        if (channel < channels && mask == 0)
        {
            // Mais de 8 canais sem máscara: só os dois primeiros.
            left[0] = 1f;
            right[1] = 1f;
        }
        return (left, right);
    }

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
            float left = 0f;
            float right = 0f;
            for (int c = 0; c < _channels; c++)
            {
                float lg = _leftGain[c];
                float rg = _rightGain[c];
                if (lg == 0f && rg == 0f) continue;
                float v = ReadSample(frame, c, sampleBytes);
                left += v * lg;
                right += v * rg;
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

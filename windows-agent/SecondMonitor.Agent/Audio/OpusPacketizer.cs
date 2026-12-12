using Concentus;
using Concentus.Enums;

namespace SecondMonitor.Agent.Audio;

/// <summary>
/// Junta o áudio estéreo de 48 kHz em quadros de 20 ms e codifica cada um em
/// Opus, com o timestamp RTP (relógio de 48 kHz) de cada pacote.
///
/// O áudio chega no ritmo da placa de som (blocos de ~10 ms), então o
/// timestamp avança 960 por quadro sem depender do relógio do PC. Quando o
/// Windows para de entregar blocos (nada tocando em algumas placas, som
/// desligado pelo cliente), o tempo parado é somado ao timestamp: sem isso o
/// navegador veria o áudio novo "colado" no antigo e o buffer dele se
/// confundiria. A sobra de menos de 20 ms de antes da pausa é descartada.
/// </summary>
public sealed class OpusPacketizer
{
    public const int SampleRate = StereoAudioConverter.OutputSampleRate;
    public const int Channels = 2;
    public const int FrameSamples = SampleRate / 50; // 20 ms
    public const int MaxPacketBytes = 1275;          // maior pacote Opus (RFC 6716)
    public const int DefaultBitrate = 128_000;

    // Sem bloco novo por mais que isto: pausa (os blocos normais vêm a cada ~10 ms).
    public const double GapThresholdMs = 100;

    private readonly IOpusEncoder _encoder;
    private readonly float[] _pending = new float[FrameSamples * Channels];
    private readonly byte[] _packet = new byte[MaxPacketBytes];
    private int _pendingFrames;
    private uint _timestamp;
    private long _lastPushTicks;
    private readonly long _ticksPerSecond;

    public OpusPacketizer(uint initialTimestamp = 0, long ticksPerSecond = 0, int bitrate = DefaultBitrate)
    {
        _timestamp = initialTimestamp;
        _ticksPerSecond = ticksPerSecond > 0 ? ticksPerSecond : System.Diagnostics.Stopwatch.Frequency;
        _encoder = OpusCodecFactory.CreateEncoder(SampleRate, Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        _encoder.Bitrate = bitrate;
        // 8 custa ~0,35 ms por quadro de 20 ms (Concentus, Ryzen 5 5600) e soa
        // igual ao 10 para música e vídeo.
        _encoder.Complexity = 8;
        _encoder.SignalType = OpusSignal.OPUS_SIGNAL_MUSIC;
        _encoder.UseVBR = true;
        // FEC: cada pacote leva uma cópia grosseira do anterior; no Wi-Fi um
        // pacote perdido vira um trecho mais pobre em vez de um estalo.
        _encoder.UseInbandFEC = true;
        _encoder.PacketLossPercent = 5;
        _encoder.UseDTX = false;
    }

    /// <summary>Timestamp RTP do próximo quadro.</summary>
    public uint NextTimestamp => _timestamp;

    public int Bitrate
    {
        get => _encoder.Bitrate;
        set => _encoder.Bitrate = value;
    }

    /// <summary>
    /// Recebe amostras estéreo intercaladas a 48 kHz e chama <paramref name="emit"/>
    /// para cada quadro de 20 ms completo (timestamp RTP, pacote Opus).
    /// O pacote só vale durante a chamada.
    /// </summary>
    public void Push(ReadOnlySpan<float> stereo, long nowTicks, PacketHandler emit)
    {
        if (_lastPushTicks != 0)
        {
            double sinceLastMs = (nowTicks - _lastPushTicks) * 1000.0 / _ticksPerSecond;
            if (sinceLastMs > GapThresholdMs)
            {
                SkipGap(sinceLastMs);
            }
        }
        _lastPushTicks = nowTicks;

        int frames = stereo.Length / Channels;
        int offset = 0;
        while (frames > 0)
        {
            int take = Math.Min(frames, FrameSamples - _pendingFrames);
            stereo.Slice(offset * Channels, take * Channels).CopyTo(_pending.AsSpan(_pendingFrames * Channels));
            _pendingFrames += take;
            offset += take;
            frames -= take;

            if (_pendingFrames == FrameSamples)
            {
                int length = _encoder.Encode(_pending, FrameSamples, _packet, _packet.Length);
                if (length > 0)
                {
                    emit(_timestamp, _packet.AsSpan(0, length));
                }
                _timestamp += FrameSamples;
                _pendingFrames = 0;
            }
        }
    }

    /// <summary>Esquece o ritmo anterior (o próximo bloco não conta como pausa).</summary>
    public void ResetClock() => _lastPushTicks = 0;

    private void SkipGap(double gapMs)
    {
        // O trecho incompleto já é passado: descartado. O silêncio vira avanço
        // de timestamp em quadros inteiros, como se tivessem sido enviados.
        long gapSamples = (long)(gapMs * SampleRate / 1000.0);
        long frames = Math.Max(1, (gapSamples + FrameSamples / 2) / FrameSamples);
        _timestamp += (uint)(frames * FrameSamples);
        _pendingFrames = 0;
    }

    public delegate void PacketHandler(uint rtpTimestamp, ReadOnlySpan<byte> packet);
}

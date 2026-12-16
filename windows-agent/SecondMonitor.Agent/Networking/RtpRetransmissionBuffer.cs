using System.Diagnostics;

namespace SecondMonitor.Agent.Networking;

internal enum RetransmissionDecision
{
    /// <summary>Reenviar agora.</summary>
    Send,

    /// <summary>Saiu do histórico ou passou da idade máxima.</summary>
    Unavailable,

    /// <summary>Já foi reenviado há menos de um RTT: o reenvio ainda está a caminho.</summary>
    TooSoon,

    /// <summary>A cota de reenvio acabou (rede congestionada).</summary>
    OverBudget,
}

/// <summary>
/// Histórico curto dos pacotes de vídeo enviados, para atender os NACKs do
/// navegador, e os limites de reenvio.
///
/// Guarda o pacote SRTP pronto, já cifrado. Reenviar os mesmos bytes mantém
/// sequência, timestamp, marcador e extensões. Cifrar de novo quebraria o vídeo
/// na volta da sequência: o SRTP do SIPSorcery 8.0.23 usa o contador de voltas
/// (ROC) atual para qualquer pacote e soma 1 nele toda vez que passa o 65535.
///
/// Não é thread-safe: quem usa segura o _sendLock da sessão.
/// </summary>
internal sealed class RtpRetransmissionBuffer
{
    /// <summary>Pacote mais velho que isto não é reenviado: o PLI resolve.</summary>
    public const double MaxAgeMs = 1000;

    // 1 s no bitrate máximo (30 Mbps em pacotes de 1200 bytes) são ~3100
    // pacotes. Potência de 2 para a posição acompanhar a volta da sequência.
    private const int Capacity = 4096;

    // Limites do intervalo entre dois reenvios do mesmo pacote.
    private const double MinResendIntervalMs = 10;
    private const double MaxResendIntervalMs = 500;

    // Cota: 25% do bitrate do vídeo, com folga para uma rajada do tamanho de um
    // keyframe grande (60-90 KB). Passou disso a rede está perdendo demais e
    // reenviar só aumenta a fila.
    private const double BudgetShare = 0.25;
    private const int MaxBurstBytes = 96 * 1024;

    private readonly Slot[] _slots = new Slot[Capacity];
    private double _budgetBytes = MaxBurstBytes;
    private long _budgetTicks;

    private struct Slot
    {
        public byte[]? Buffer;
        public int Length;
        public ushort SequenceNumber;
        public long SentTicks;
        public long ResentTicks;
    }

    public void Record(ushort sequenceNumber, ReadOnlySpan<byte> packet, long nowTicks)
    {
        ref var slot = ref _slots[sequenceNumber % Capacity];
        if (slot.Buffer is null || slot.Buffer.Length < packet.Length)
        {
            // Tamanho fixo para o pacote cheio: a posição é reaproveitada a cada
            // volta sem alocar de novo.
            slot.Buffer = new byte[Math.Max(1280, packet.Length)];
        }

        packet.CopyTo(slot.Buffer);
        slot.Length = packet.Length;
        slot.SequenceNumber = sequenceNumber;
        slot.SentTicks = nowTicks;
        slot.ResentTicks = 0;
    }

    /// <summary>
    /// Decide se o pacote pedido deve ser reenviado agora. Em
    /// <see cref="RetransmissionDecision.Send"/>, <paramref name="packet"/> é uma
    /// cópia própria (o envio do socket é assíncrono e a posição do histórico
    /// pode ser reescrita antes de ele terminar).
    /// </summary>
    public RetransmissionDecision TryTake(
        ushort sequenceNumber,
        long nowTicks,
        double rttMs,
        int videoBitrateKbps,
        out byte[]? packet)
    {
        packet = null;
        ref var slot = ref _slots[sequenceNumber % Capacity];
        if (slot.Length == 0 || slot.SequenceNumber != sequenceNumber ||
            Stopwatch.GetElapsedTime(slot.SentTicks, nowTicks).TotalMilliseconds > MaxAgeMs)
        {
            return RetransmissionDecision.Unavailable;
        }

        double resendIntervalMs = Math.Clamp(rttMs, MinResendIntervalMs, MaxResendIntervalMs);
        if (slot.ResentTicks != 0 &&
            Stopwatch.GetElapsedTime(slot.ResentTicks, nowTicks).TotalMilliseconds < resendIntervalMs)
        {
            return RetransmissionDecision.TooSoon;
        }

        if (_budgetTicks != 0)
        {
            double bytesPerSecond = videoBitrateKbps * 1000.0 / 8 * BudgetShare;
            _budgetBytes = Math.Min(
                MaxBurstBytes,
                _budgetBytes + (Stopwatch.GetElapsedTime(_budgetTicks, nowTicks).TotalSeconds * bytesPerSecond));
        }

        _budgetTicks = nowTicks;
        if (_budgetBytes < slot.Length)
        {
            return RetransmissionDecision.OverBudget;
        }

        _budgetBytes -= slot.Length;
        slot.ResentTicks = nowTicks;
        packet = slot.Buffer.AsSpan(0, slot.Length).ToArray();
        return RetransmissionDecision.Send;
    }
}

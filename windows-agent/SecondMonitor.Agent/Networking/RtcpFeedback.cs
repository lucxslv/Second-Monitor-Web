using System.Buffers.Binary;

namespace SecondMonitor.Agent.Networking;

/// <summary>
/// Leitura dos pedidos que o navegador manda por RTCP: keyframe (PLI/FIR) e
/// reenvio de pacotes (NACK genérico, RFC 4585 §6.2.1). Recebe o pacote
/// composto já descriptografado (ver
/// <see cref="SipsorceryVideoStreamSession"/>, HandleRawTransportPacket).
/// </summary>
internal static class RtcpFeedback
{
    private const byte TransportFeedback = 205;
    private const byte PayloadSpecificFeedback = 206;
    private const int FmtGenericNack = 1;
    private const int FmtPli = 1;
    private const int FmtFir = 4;

    /// <summary>True se o pacote contém PLI (PSFB FMT 1) ou FIR (PSFB FMT 4).</summary>
    public static bool ContainsKeyFrameRequest(ReadOnlySpan<byte> packet)
    {
        int offset = 0;
        while (TryReadNext(packet, ref offset, out byte packetType, out int fmt, out _))
        {
            if (packetType == PayloadSpecificFeedback && (fmt == FmtPli || fmt == FmtFir))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Junta em <paramref name="sequenceNumbers"/> os pacotes de
    /// <paramref name="mediaSsrc"/> que o navegador diz não ter recebido. Cada
    /// item traz um número (PID) e um mapa de bits (BLP) dos 16 seguintes; a
    /// soma dá a volta em 65535.
    /// </summary>
    public static void ReadNacks(ReadOnlySpan<byte> packet, uint mediaSsrc, List<ushort> sequenceNumbers)
    {
        int offset = 0;
        while (TryReadNext(packet, ref offset, out byte packetType, out int fmt, out var body))
        {
            // Corpo: SSRC de quem envia, SSRC da mídia e os itens de 4 bytes.
            if (packetType != TransportFeedback || fmt != FmtGenericNack || body.Length < 12 ||
                BinaryPrimitives.ReadUInt32BigEndian(body.Slice(4, 4)) != mediaSsrc)
            {
                continue;
            }

            for (var items = body[8..]; items.Length >= 4; items = items[4..])
            {
                ushort pid = BinaryPrimitives.ReadUInt16BigEndian(items);
                int blp = BinaryPrimitives.ReadUInt16BigEndian(items[2..]);
                sequenceNumbers.Add(pid);
                for (int bit = 0; bit < 16; bit++)
                {
                    if ((blp & (1 << bit)) != 0)
                    {
                        sequenceNumbers.Add(unchecked((ushort)(pid + bit + 1)));
                    }
                }
            }
        }
    }

    /// <summary>
    /// Próximo subpacote do RTCP composto. Para no primeiro cabeçalho inválido —
    /// o trailer SRTCP (índice + tag de autenticação) que segue o último
    /// subpacote não é confundido com RTCP.
    /// </summary>
    private static bool TryReadNext(
        ReadOnlySpan<byte> packet,
        ref int offset,
        out byte packetType,
        out int fmt,
        out ReadOnlySpan<byte> body)
    {
        packetType = 0;
        fmt = 0;
        body = default;
        if (offset + 4 > packet.Length)
        {
            return false;
        }

        byte first = packet[offset];
        packetType = packet[offset + 1];

        // Versão 2 e PT na faixa RTCP (RFC 5761 §4); RTP, STUN e DTLS que
        // dividem o socket (BUNDLE + rtcp-mux) param aqui no primeiro byte.
        if ((first >> 6) != 2 || packetType < 192 || packetType > 223)
        {
            return false;
        }

        int length = (BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset + 2, 2)) + 1) * 4;
        if (offset + length > packet.Length)
        {
            return false;
        }

        fmt = first & 0x1F;
        body = packet.Slice(offset + 4, length - 4);
        offset += length;
        return true;
    }
}

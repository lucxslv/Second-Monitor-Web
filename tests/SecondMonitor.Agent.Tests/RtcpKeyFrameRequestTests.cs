using SecondMonitor.Agent.Networking;
using Xunit;

namespace SecondMonitor.Agent.Tests;

/// <summary>
/// Pacotes no formato que o Chrome envia para um video sendonly (SSRC do
/// remetente = 1), ja descriptografados, seguidos do trailer SRTCP. Antes da
/// correcao o PLI dentro deles nunca chegava ao encoder e a tela congelava.
/// </summary>
public sealed class RtcpKeyFrameRequestTests
{
    private const uint ChromeRtcpSsrc = 1;
    private const uint AgentVideoSsrc = 99933531;

    [Fact]
    public void PliFollowedByRemb_IsDetected()
    {
        // O REMB depois do PLI e exatamente o que sobrescrevia o Feedback do SIPSorcery.
        byte[] packet = Concat(ReceiverReport(), Pli(), Remb(), SrtcpTrailer());

        Assert.True(SipsorceryVideoStreamSession.ContainsKeyFrameRequest(packet));
    }

    [Fact]
    public void Fir_IsDetected()
    {
        byte[] packet = Concat(ReceiverReport(), Fir(), SrtcpTrailer());

        Assert.True(SipsorceryVideoStreamSession.ContainsKeyFrameRequest(packet));
    }

    [Fact]
    public void PeriodicReceiverReportWithRemb_IsNotAKeyFrameRequest()
    {
        byte[] packet = Concat(ReceiverReport(), Remb(), SrtcpTrailer());

        Assert.False(SipsorceryVideoStreamSession.ContainsKeyFrameRequest(packet));
    }

    [Fact]
    public void TruncatedOrNonRtcpPackets_AreIgnored()
    {
        byte[] pli = Concat(ReceiverReport(), Pli());

        Assert.False(SipsorceryVideoStreamSession.ContainsKeyFrameRequest(pli.AsSpan(0, pli.Length - 4)));
        Assert.False(SipsorceryVideoStreamSession.ContainsKeyFrameRequest(new byte[] { 0x00, 0x01, 0x00, 0x08 })); // STUN
        Assert.False(SipsorceryVideoStreamSession.ContainsKeyFrameRequest(new byte[] { 0x16, 0xFE, 0xFD, 0x00 })); // DTLS
        Assert.False(SipsorceryVideoStreamSession.ContainsKeyFrameRequest(ReadOnlySpan<byte>.Empty));
    }

    private static byte[] ReceiverReport()
    {
        // RR com um bloco de recepcao: 8 + 24 bytes, length = 7 palavras.
        var rr = new byte[32];
        rr[0] = 0x81; rr[1] = 201; rr[3] = 7;
        WriteUInt32(rr, 4, ChromeRtcpSsrc);
        WriteUInt32(rr, 8, AgentVideoSsrc);
        return rr;
    }

    private static byte[] Pli()
    {
        var pli = new byte[12];
        pli[0] = 0x81; pli[1] = 206; pli[3] = 2; // FMT 1
        WriteUInt32(pli, 4, ChromeRtcpSsrc);
        WriteUInt32(pli, 8, AgentVideoSsrc);
        return pli;
    }

    private static byte[] Fir()
    {
        var fir = new byte[20];
        fir[0] = 0x84; fir[1] = 206; fir[3] = 4; // FMT 4
        WriteUInt32(fir, 4, ChromeRtcpSsrc);
        WriteUInt32(fir, 12, AgentVideoSsrc);
        return fir;
    }

    private static byte[] Remb()
    {
        var remb = new byte[24];
        remb[0] = 0x8F; remb[1] = 206; remb[3] = 5; // FMT 15 (AFB)
        WriteUInt32(remb, 4, ChromeRtcpSsrc);
        "REMB"u8.CopyTo(remb.AsSpan(12));
        WriteUInt32(remb, 20, AgentVideoSsrc);
        return remb;
    }

    private static byte[] SrtcpTrailer()
    {
        // E-bit + indice (4 bytes) e tag HMAC-SHA1-80 (10 bytes). O tag e
        // escolhido para parecer um cabecalho PSFB/PLI: nao pode ser lido como um.
        return new byte[] { 0x80, 0x00, 0x00, 0x2A, 0x81, 206, 0x00, 0x02, 1, 2, 3, 4, 5, 6 };
    }

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    private static void WriteUInt32(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }
}

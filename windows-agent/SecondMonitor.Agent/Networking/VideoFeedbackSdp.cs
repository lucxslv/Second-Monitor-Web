namespace SecondMonitor.Agent.Networking;

/// <summary>
/// Anúncio do NACK no SDP. O SIPSorcery 8.0.23 escreve só
/// "a=rtcp-fb:96 transport-cc" (valor fixo no código, sem como configurar), e
/// sem "nack" na oferta o Chrome nunca pede o reenvio de um pacote perdido.
/// </summary>
internal static class VideoFeedbackSdp
{
    private static readonly string[] FeedbackTypes = ["nack", "nack pli"];

    /// <summary>Acrescenta "nack" e "nack pli" a cada VP8 da seção de vídeo.</summary>
    public static string AddNack(string sdp)
    {
        var lines = sdp.Split("\r\n").ToList();
        bool inVideo = false;
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].StartsWith("m=", StringComparison.Ordinal))
            {
                inVideo = lines[i].StartsWith("m=video", StringComparison.Ordinal);
            }

            if (!inVideo || Vp8PayloadType(lines[i]) is not { } payloadType)
            {
                continue;
            }

            foreach (string type in FeedbackTypes)
            {
                string line = $"a=rtcp-fb:{payloadType} {type}";
                if (!lines.Contains(line))
                {
                    lines.Insert(++i, line);
                }
            }
        }

        return string.Join("\r\n", lines);
    }

    /// <summary>True se a resposta do navegador aceitou o NACK para o VP8.</summary>
    public static bool AcceptsNack(string sdp)
    {
        var lines = sdp.Split('\n').Select(l => l.TrimEnd('\r')).ToHashSet();
        return lines.Any(l => Vp8PayloadType(l) is { } payloadType && lines.Contains($"a=rtcp-fb:{payloadType} nack"));
    }

    private static string? Vp8PayloadType(string line)
    {
        const string Prefix = "a=rtpmap:";
        int space = line.IndexOf(' ');
        return line.StartsWith(Prefix, StringComparison.Ordinal) && space > Prefix.Length &&
            line.AsSpan(space + 1).StartsWith("VP8/", StringComparison.OrdinalIgnoreCase)
                ? line[Prefix.Length..space]
                : null;
    }
}

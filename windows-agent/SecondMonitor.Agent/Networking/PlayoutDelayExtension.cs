using SIPSorcery.Net;

namespace SecondMonitor.Agent.Networking;

/// <summary>Quanto o navegador pode segurar o vídeo antes de exibir.</summary>
public enum PlayoutLatencyMode
{
    /// <summary>
    /// Exibe cada quadro assim que ele é decodificado (renderizador de baixa
    /// latência do Chrome). Corta o jitter buffer — na rede local, 15-30 ms;
    /// no Wi-Fi, bem mais. Com rede instável o movimento fica menos regular.
    /// </summary>
    Low,

    /// <summary>
    /// Jitter buffer adaptativo do navegador (o comportamento até a 1.0.4):
    /// o vídeo espera o necessário para sair em ritmo regular.
    /// </summary>
    Stable,
}

public static class PlayoutLatencyModes
{
    public static bool TryParse(string? value, out PlayoutLatencyMode mode)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "low":
            case "minimal":
                mode = PlayoutLatencyMode.Low;
                return true;
            case "stable":
                mode = PlayoutLatencyMode.Stable;
                return true;
            default:
                mode = PlayoutLatencyMode.Low;
                return false;
        }
    }

    public static string ToWireName(PlayoutLatencyMode mode) =>
        mode == PlayoutLatencyMode.Stable ? "stable" : "low";
}

/// <summary>
/// Extensão de cabeçalho RTP "playout-delay" do WebRTC: o remetente diz ao
/// receptor o atraso mínimo e máximo de exibição. É a única forma de tirar o
/// jitter buffer do Chrome do caminho — <c>jitterBufferTarget = 0</c> no
/// cliente não muda nada (0 já é o mínimo padrão).
///
/// No Chrome, mínimo 0 com máximo até 500 ms liga o renderizador de baixa
/// latência: o quadro vai para a tela assim que decodifica, com decodificação
/// espaçada em ≥ 8 ms e fila de composição limitada pelo máximo. Máximo acima
/// de 500 ms volta ao jitter buffer adaptativo. O valor vale a partir do
/// próximo quadro, então dá para trocar de modo no meio da sessão.
///
/// Formato (one-byte header, 3 bytes): 12 bits de mínimo e 12 de máximo, em
/// unidades de 10 ms.
/// </summary>
public sealed class PlayoutDelayExtension : RTPHeaderExtension
{
    public const string ExtensionUri = "http://www.webrtc.org/experiments/rtp-hdrext/playout-delay";
    public const int LowMaxDelayMs = 100;
    // O máximo padrão do Chrome (10 s): o jitter buffer volta a se adaptar sozinho.
    public const int StableMaxDelayMs = 10_000;

    private const int PayloadSize = 3;

    private volatile int _mode;

    public PlayoutDelayExtension(int id, PlayoutLatencyMode mode = PlayoutLatencyMode.Low)
        : base(id, ExtensionUri, PayloadSize, RTPHeaderExtensionType.OneByte, SDPMediaTypesEnum.video)
    {
        _mode = (int)mode;
    }

    /// <summary>Pode ser trocado de qualquer thread; vale no próximo pacote.</summary>
    public PlayoutLatencyMode Mode
    {
        get => (PlayoutLatencyMode)_mode;
        set => _mode = (int)value;
    }

    public static (int MinMs, int MaxMs) DelayLimits(PlayoutLatencyMode mode) =>
        mode == PlayoutLatencyMode.Stable ? (0, StableMaxDelayMs) : (0, LowMaxDelayMs);

    public override void Set(object value)
    {
        if (value is PlayoutLatencyMode mode)
        {
            Mode = mode;
        }
    }

    /// <summary>Elemento one-byte completo: cabeçalho (id, tamanho-1) e os 3 bytes.</summary>
    public override byte[] Marshal()
    {
        (int minMs, int maxMs) = DelayLimits(Mode);
        int min = Math.Clamp(minMs / 10, 0, 0xFFF);
        int max = Math.Clamp(maxMs / 10, 0, 0xFFF);
        return
        [
            (byte)((Id << 4) | (PayloadSize - 1)),
            (byte)(min >> 4),
            (byte)(((min & 0xF) << 4) | (max >> 8)),
            (byte)(max & 0xFF),
        ];
    }

    public override object Unmarshal(RTPHeader header, byte[] data) => Mode;
}

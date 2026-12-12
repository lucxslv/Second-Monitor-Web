using System.Reflection;
using System.Runtime.InteropServices;
using SIPSorceryMedia.Encoders;

namespace SecondMonitor.Agent.Networking;

/// <summary>
/// Configura o encoder VP8 (libvpx) que o SIPSorcery cria por dentro.
///
/// O SIPSorcery inicializa o libvpx com a configuracao padrao: 1 thread e
/// timebase 1/30. Dois problemas medidos em producao (sessao de jogo de 30 min):
/// <list type="bullet">
/// <item>Threads: o libvpx so cria as threads de encode na inicializacao.
/// Mudar g_threads depois (o que o agente fazia) e aceito sem erro, mas nao
/// tem efeito; o encode seguia em 1 nucleo, a ~10 ms por quadro em 1360x768,
/// com picos de 40-50 ms em cenas pesadas de jogo, derrubando o stream para
/// 18-36 FPS. Reinicializado com 4 threads: ~3,5 ms.</item>
/// <item>Timebase: o SIPSorcery manda todo quadro com duracao 1, entao o
/// libvpx deduz a taxa de quadros do timebase. Com 1/30 a 60 FPS, o controle
/// de taxa dava a cada quadro o orcamento de 30 FPS: bitrate real = 2x o alvo
/// (picos de 20-29 Mbps), o que estoura a fila do roteador quando o Wi-Fi do
/// cliente pisca e vira rajada de perda.</item>
/// </list>
/// Tudo aqui roda na thread do encode, a unica que toca o contexto nativo.
/// </summary>
public sealed class Vp8EncoderTuner
{
    private const int VpxEncoderAbiVersion = 23; // SIPSorceryMedia.Encoders 8.0.7 (Vp8Codec.VPX_ENCODER_ABI_VERSION)

    // Quantizador maximo: 24 (o valor antigo) segurava a nitidez a qualquer
    // custo e fazia o bitrate explodir em cenas de jogo. Com 36 o controle de
    // taxa ainda batia no teto em movimento forte (rolagem de pagina, jogo):
    // sem poder comprimir mais, o quadro saia 2-3x maior que o orcamento, e
    // quadro grande e o que atrasa no Wi-Fi (mais tempo no ar, fila no
    // roteador, perda). 48 deixa o encoder segurar o tamanho em movimento
    // (WebRTC usa 56). Conteudo parado volta a ficar nitido em poucos quadros:
    // o controle de taxa sobra orcamento e o loop recodifica a tela parada.
    public const uint MaxQuantizer = 48;
    public const uint MinQuantizer = 2;

    // Keyframe limitado a 6x o quadro medio: sem teto, um keyframe de jogo
    // chegava a 500 KB, rajada que o Wi-Fi do Chromebook nao absorve logo
    // depois de uma perda (justamente quando o keyframe e pedido).
    public const int MaxIntraBitratePct = 600;

    // Velocidade fixa 6 (negativo = fixa, sem auto-ajuste). Com threads, 6 custa
    // o mesmo que o antigo 8 e entrega um pouco mais de qualidade por bit.
    public const int CpuUsed = -6;

    private object? _tunedContext;
    private int _tunedWidth;
    private int _tunedHeight;
    private int _tunedFps;

    // O libvpx guarda o PONTEIRO da configuracao (ctx->config.enc): o objeto
    // precisa continuar vivo enquanto o encoder existir.
    private vpxmd.VpxCodecEncCfg? _config;

    public Vp8EncoderTuner(int? threadCount = null)
    {
        ThreadCount = threadCount ?? RecommendedThreadCount(Environment.ProcessorCount);
    }

    public int ThreadCount { get; }

    /// <summary>
    /// Metade dos processadores logicos, entre 1 e 4. Acima de 4 o ganho e
    /// marginal em 1080p ou menos (medido: 4 threads 2,95 ms, 8 threads 2,66 ms)
    /// e as threads extras disputam CPU com o jogo que roda no mesmo PC.
    /// </summary>
    public static int RecommendedThreadCount(int processorCount) =>
        Math.Clamp(processorCount / 2, 1, 4);

    /// <summary>
    /// Garante que o encoder atual esta reconfigurado. Chame depois de cada
    /// quadro: o SIPSorcery so cria o encoder no primeiro quadro. Retorna true
    /// quando reinicializou (o proximo quadro sai keyframe automaticamente).
    /// A resolucao de encode precisa ser fixa durante a sessao: o SIPSorcery
    /// NAO recria o encoder se ela mudar (o libvpx derruba o processo), por isso
    /// o loop redimensiona a captura para o tamanho fixo.
    /// </summary>
    public bool EnsureConfigured(VideoEncoderEndPoint endPoint, int width, int height, int fps, int bitrateKbps) =>
        GetContext(endPoint) is { } ctx && EnsureConfigured(ctx, width, height, fps, bitrateKbps);

    /// <summary>Mesma logica para um encoder sem endpoint (testes).</summary>
    public bool EnsureConfigured(VpxVideoEncoder encoder, int width, int height, int fps, int bitrateKbps) =>
        GetContext(encoder) is { } ctx && EnsureConfigured(ctx, width, height, fps, bitrateKbps);

    private bool EnsureConfigured(vpxmd.VpxCodecCtx ctx, int width, int height, int fps, int bitrateKbps)
    {
        if (ReferenceEquals(ctx, _tunedContext) && width == _tunedWidth && height == _tunedHeight && fps == _tunedFps)
        {
            return false;
        }

        bool reinitialized = Reinitialize(ctx, width, height, fps, bitrateKbps);
        _tunedContext = ctx;
        _tunedWidth = width;
        _tunedHeight = height;
        _tunedFps = fps;
        return reinitialized;
    }

    /// <summary>Novo alvo de bitrate no encoder ja configurado.</summary>
    public void ApplyBitrate(VideoEncoderEndPoint endPoint, int bitrateKbps)
    {
        if (GetContext(endPoint) is not { } ctx)
        {
            return;
        }

        var cfg = ctx.config.Enc;
        if (cfg is null)
        {
            return;
        }

        // So o RcTargetBitrate muda em voo: reescrever a config inteira no meio
        // do stream deixava o libvpx emitindo quadros indecodificaveis.
        cfg.RcTargetBitrate = ClampBitrate(bitrateKbps);
        var result = vpxmd.vpx_encoder.VpxCodecEncConfigSet(ctx, cfg);
        Console.Error.WriteLine($"[encoder] bitrate em voo: {cfg.RcTargetBitrate} kbps (rc={result})");
    }

    private bool Reinitialize(vpxmd.VpxCodecCtx ctx, int width, int height, int fps, int bitrateKbps)
    {
        var iface = vpxmd.vp8cx.VpxCodecVp8Cx();
        var cfg = new vpxmd.VpxCodecEncCfg();
        if (vpxmd.vpx_encoder.VpxCodecEncConfigDefault(iface, cfg, 0) != vpxmd.VpxCodecErrT.VPX_CODEC_OK)
        {
            return false;
        }

        cfg.GW = (uint)width;
        cfg.GH = (uint)height;
        cfg.GThreads = (uint)ThreadCount;
        cfg.GTimebase.Num = 1;
        cfg.GTimebase.Den = Math.Clamp(fps, 1, 240);
        cfg.GLagInFrames = 0;
        cfg.RcTargetBitrate = ClampBitrate(bitrateKbps);
        cfg.RcMinQuantizer = MinQuantizer;
        cfg.RcMaxQuantizer = MaxQuantizer;
        cfg.RcDropframeThresh = 0;
        cfg.RcEndUsage = vpxmd.VpxRcMode.VPX_CBR;
        cfg.KfMode = vpxmd.VpxKfMode.VPX_KF_DISABLED; // keyframe so sob pedido (PLI, arranque, resize)
        // Buffer do controle de taxa em ms de bitrate: quanto o tamanho dos
        // quadros pode oscilar em torno da media. Menor = rajadas menores na
        // rede (menos fila) a custo de um pouco mais de variacao de qualidade.
        // Era 300/400/600 (o WebRTC usa 500/600/1000, pensado para camera).
        cfg.RcBufInitialSz = 200;
        cfg.RcBufOptimalSz = 300;
        cfg.RcBufSz = 500;
        cfg.RcUndershootPct = 95;
        cfg.RcOvershootPct = 105;

        if (vpxmd.vpx_codec.VpxCodecDestroy(ctx) != vpxmd.VpxCodecErrT.VPX_CODEC_OK)
        {
            Console.Error.WriteLine("[encoder] nao consegui liberar o encoder padrao; mantendo a configuracao do SIPSorcery");
            return false;
        }

        var init = vpxmd.vpx_encoder.VpxCodecEncInitVer(ctx, iface, cfg, 0, VpxEncoderAbiVersion);
        if (init != vpxmd.VpxCodecErrT.VPX_CODEC_OK)
        {
            // O encoder antigo ja foi destruido: sem um novo o stream morre.
            // Tenta de novo com 1 thread (a configuracao que sempre funcionou).
            Console.Error.WriteLine($"[encoder] reinicializacao com {ThreadCount} threads falhou ({init}); tentando com 1");
            cfg.GThreads = 1;
            init = vpxmd.vpx_encoder.VpxCodecEncInitVer(ctx, iface, cfg, 0, VpxEncoderAbiVersion);
            if (init != vpxmd.VpxCodecErrT.VPX_CODEC_OK)
            {
                Console.Error.WriteLine($"[encoder] reinicializacao falhou de vez ({init})");
                return false;
            }
        }

        _config = cfg;

        IntPtr native = ctx.__Instance;
        _ = NativeVpx.Control(native, vpxmd.Vp8eEncControlId.VP8E_SET_CPUUSED, CpuUsed);
        // Pula macroblocos sem mudanca (desktop parado custa quase nada).
        _ = NativeVpx.Control(native, vpxmd.Vp8eEncControlId.VP8E_SET_STATIC_THRESHOLD, 100);
        // 8 particoes de tokens: o decoder do Chromebook paraleliza a entropia.
        _ = NativeVpx.Control(native, vpxmd.Vp8eEncControlId.VP8E_SET_TOKEN_PARTITIONS, 3);
        _ = NativeVpx.Control(native, vpxmd.Vp8eEncControlId.VP8E_SET_MAX_INTRA_BITRATE_PCT, MaxIntraBitratePct);

        Console.Error.WriteLine(
            $"[encoder] VP8 reconfigurado: {width}x{height}@{fps} fps, {cfg.GThreads} threads, alvo {cfg.RcTargetBitrate} kbps");
        return true;
    }

    private static uint ClampBitrate(int bitrateKbps) =>
        (uint)Math.Clamp(bitrateKbps > 0 ? bitrateKbps : 6000, 1000, 30000);

    /// <summary>
    /// Contexto nativo do encoder VP8, via reflection (VideoEncoderEndPoint ->
    /// VpxVideoEncoder -> _vp8Encoder -> _vpxEncodeCtx). Nulo antes do primeiro
    /// quadro ou se a reflection falhar.
    /// </summary>
    public static vpxmd.VpxCodecCtx? GetContext(VideoEncoderEndPoint endPoint)
    {
        try
        {
            var encoderField = typeof(VideoEncoderEndPoint).GetField("_videoEncoder", BindingFlags.NonPublic | BindingFlags.Instance);
            return encoderField?.GetValue(endPoint) is VpxVideoEncoder encoder ? GetContext(encoder) : null;
        }
        catch
        {
            return null;
        }
    }

    public static vpxmd.VpxCodecCtx? GetContext(VpxVideoEncoder encoder)
    {
        try
        {
            var vp8Field = encoder.GetType().GetField("_vp8Encoder", BindingFlags.NonPublic | BindingFlags.Instance);
            if (vp8Field?.GetValue(encoder) is not { } vp8)
            {
                return null;
            }

            var ctxField = vp8.GetType().GetField("_vpxEncodeCtx", BindingFlags.NonPublic | BindingFlags.Instance);
            return ctxField?.GetValue(vp8) is vpxmd.VpxCodecCtx ctx && ctx.__Instance != IntPtr.Zero ? ctx : null;
        }
        catch
        {
            return null;
        }
    }

    private static class NativeVpx
    {
        [DllImport("vpxmd.dll", EntryPoint = "vpx_codec_control_", CallingConvention = CallingConvention.Cdecl)]
        private static extern int vpx_codec_control_int(IntPtr ctx, int ctrlId, int val);

        public static int Control(IntPtr ctx, vpxmd.Vp8eEncControlId id, int value) =>
            vpx_codec_control_int(ctx, (int)id, value);
    }
}

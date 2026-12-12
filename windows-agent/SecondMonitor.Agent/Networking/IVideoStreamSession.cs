namespace SecondMonitor.Agent.Networking;

public interface IVideoStreamSession : IAsyncDisposable
{
    event Action<IceCandidateDto>? OnLocalIceCandidate;
    event Action<string>? OnConnectionStateChanged;

    Task<string> InitializeAndCreateOfferAsync(
        int displayIndex,
        int width,
        int height,
        int fps,
        IReadOnlyList<IceServerDto> iceServers,
        string iceTransportPolicy,
        CancellationToken ct);

    Task ApplyRemoteAnswerAsync(string sdpAnswer, CancellationToken ct);

    Task AddRemoteIceCandidateAsync(IceCandidateDto candidate, CancellationToken ct);

    Task SetTargetQualityAsync(int bitrateKbps, int fps, CancellationToken ct);

    Task<string> CreateIceRestartOfferAsync(bool forceRelay, CancellationToken ct);

    void RequestKeyFrame();

    /// <summary>
    /// Quanto o navegador pode segurar o vídeo antes de exibir (extensão RTP
    /// playout-delay). Vale a partir do próximo quadro.
    /// </summary>
    void SetLatencyMode(PlayoutLatencyMode mode)
    {
    }

    /// <summary>
    /// Som do PC ligado ou desligado (o cliente silenciou). Desligado, o agente
    /// nem grava nem codifica.
    /// </summary>
    void SetAudioEnabled(bool enabled)
    {
    }
}

public interface IVideoStreamSessionFactory
{
    IVideoStreamSession CreateSession();
}

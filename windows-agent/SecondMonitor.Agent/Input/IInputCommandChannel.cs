namespace SecondMonitor.Agent.Input;

/// <summary>
/// Contrato preparatório para o Módulo C (Interação Remota — Mouse e Teclado no M2).
/// No M1, a transmissão de vídeo é validada isoladamente; todos os comandos futuros
/// exigirão validação de sessão e reset seguro de teclas em desconexões.
/// </summary>
public interface IInputCommandChannel
{
    bool IsEnabled { get; }
    void ReleaseAllPressedInputs();
}

namespace SecondMonitor.Agent.Input;

/// <summary>
/// Contrato do Módulo C (Interação Remota — Mouse e Teclado no M2).
/// Todos os comandos exigem sessão autenticada em estado Connected, respeitam
/// o modo Controle Ativo vs. Somente Visualização e garantem liberação de teclas/botões.
/// </summary>
public interface IInputCommandChannel
{
    bool IsEnabled { get; }
    void SetEnabled(bool enabled);
    InputCommandResult ProcessCommand(InputCommandDto command, DateTimeOffset nowUtc);
    int ReleaseAllPressedInputs();
    int EvaluateIdleWatchdog(DateTimeOffset nowUtc);
}

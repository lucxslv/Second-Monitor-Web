using System.Diagnostics;
using System.Text;

namespace SecondMonitor.Agent.Session;

/// <summary>
/// Registro em disco de quando e por que cada sessão mudou de estado. O painel
/// guarda só as últimas linhas do log em memória: depois de uma queda (ou de
/// reabrir o app) não sobrava o motivo dela em lugar nenhum.
/// </summary>
public sealed class SessionEventLog
{
    public const string FileName = "sessoes.log";
    private const long MaxBytes = 1024 * 1024;

    private readonly string? _path;
    private readonly object _sync = new();
    private bool _failed;

    public SessionEventLog(string? directory)
    {
        _path = string.IsNullOrWhiteSpace(directory) ? null : Path.Combine(directory, FileName);
    }

    /// <summary>Escreve no log do painel e no arquivo; nunca lança.</summary>
    public void Write(string message)
    {
        Console.Error.WriteLine(message);
        if (_path is null)
        {
            return;
        }

        try
        {
            using var process = Process.GetCurrentProcess();
            string line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {message} (memória {process.PrivateMemorySize64 / 1048576} MB){Environment.NewLine}";
            lock (_sync)
            {
                // Uma geração anterior basta: são poucas linhas por sessão.
                if (File.Exists(_path) && new FileInfo(_path).Length > MaxBytes)
                {
                    File.Move(_path, _path + ".1", overwrite: true);
                }

                File.AppendAllText(_path, line, Encoding.UTF8);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_failed)
            {
                _failed = true;
                Console.Error.WriteLine($"[session] não gravei em {_path}: {ex.Message}");
            }
        }
    }
}

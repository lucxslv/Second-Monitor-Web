using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using vpxmd;

namespace SecondMonitor.Agent.Networking;

/// <summary>
/// Libera os descritores de buffer que o binding do libvpx deixa para trás.
///
/// O Vp8Codec do SIPSorceryMedia.Encoders 8.0.7 lê <c>pkt.data.Raw</c> duas
/// vezes por quadro, e cada leitura cria um <see cref="VpxFixedBuf"/> registrado
/// num dicionário estático do binding (CppSharp) que só o <c>Dispose()</c> dele
/// esvazia; ninguém chama. A 60 FPS são ~430 mil objetos por hora, para sempre:
/// medido no agente em uso, 32 milhões de objetos e 5,1 GB em 4 dias. Com a
/// memória no arquivo de paginação, o processo inteiro parava por 8 a 11 s de
/// uma vez, e o WebRTC dava a conexão por perdida.
///
/// Quem usa o descritor o lê logo depois de criá-lo, na mesma chamada. Para não
/// liberar um que outra sessão acabou de criar, ele sai do dicionário numa
/// coleta e só é liberado em outra, pelo menos <see cref="Quarantine"/> depois.
/// </summary>
public static class VpxBufferCollector
{
    public static readonly TimeSpan Quarantine = TimeSpan.FromSeconds(1);

    private static readonly object Sync = new();
    private static readonly ConcurrentDictionary<IntPtr, VpxFixedBuf>? Registered = FindRegistry();
    private static List<VpxFixedBuf> _quarantined = new();
    private static long _lastCollectionTicks = Stopwatch.GetTimestamp();

    /// <summary>Falso se uma versão nova do pacote mudou o binding (há teste para isso).</summary>
    public static bool IsAvailable => Registered is not null;

    /// <summary>Descritores vivos: no dicionário do binding ou esperando a próxima coleta.</summary>
    public static int PendingCount
    {
        get
        {
            lock (Sync)
            {
                return (Registered?.Count ?? 0) + _quarantined.Count;
            }
        }
    }

    /// <summary>Chame depois de cada quadro: só trabalha uma vez por <see cref="Quarantine"/>.</summary>
    public static void CollectIfDue()
    {
        if (Registered is null || Stopwatch.GetElapsedTime(Volatile.Read(ref _lastCollectionTicks)) < Quarantine)
        {
            return;
        }

        lock (Sync)
        {
            if (Stopwatch.GetElapsedTime(_lastCollectionTicks) < Quarantine)
            {
                return; // outra sessão acabou de coletar
            }

            foreach (var buffer in _quarantined)
            {
                buffer.Dispose();
            }

            _quarantined.Clear();
            foreach (var key in Registered.Keys)
            {
                if (Registered.TryRemove(key, out var buffer))
                {
                    _quarantined.Add(buffer);
                }
            }

            Volatile.Write(ref _lastCollectionTicks, Stopwatch.GetTimestamp());
        }
    }

    private static ConcurrentDictionary<IntPtr, VpxFixedBuf>? FindRegistry()
    {
        try
        {
            var registry = typeof(VpxFixedBuf)
                .GetField("NativeToManagedMap", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                ?.GetValue(null) as ConcurrentDictionary<IntPtr, VpxFixedBuf>;
            if (registry is null)
            {
                Console.Error.WriteLine("[encoder] registro de buffers do libvpx não encontrado: a memória vai crescer com o uso");
            }

            return registry;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[encoder] registro de buffers do libvpx inacessível: {ex.Message}");
            return null;
        }
    }
}

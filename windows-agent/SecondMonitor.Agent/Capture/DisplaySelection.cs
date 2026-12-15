using System.Runtime.InteropServices;

namespace SecondMonitor.Agent.Capture;

/// <summary>Saída DXGI candidata: adaptador, saída e posição na área de trabalho.</summary>
internal readonly record struct DxgiOutputCandidate(
    uint Adapter,
    uint Output,
    string DeviceName,
    bool Attached,
    int Left,
    int Top,
    int Width,
    int Height);

/// <summary>
/// Qual monitor capturar e qual saída DXGI é dele. "Principal" é escolha do
/// usuário e muda a qualquer hora: nunca serve para identificar um monitor. A
/// identidade é o nome do dispositivo (\\.\DISPLAYn) e, para o monitor
/// virtual, o adaptador que o criou.
/// </summary>
internal static class DisplaySelection
{
    public static string CleanName(string? deviceName) =>
        (deviceName ?? string.Empty).Replace(@"\\.\", "").Trim();

    public static bool SameDevice(string? a, string? b) =>
        string.Equals(CleanName(a), CleanName(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Monitor do índice pedido. Índice que sumiu (o arranjo mudou): o monitor
    /// virtual, seja ele o principal ou não; depois outro monitor que não o
    /// principal; por fim o principal.
    /// </summary>
    public static DisplayInfo Choose(IReadOnlyList<DisplayInfo> displays, int displayIndex, Func<string, bool> isVirtual)
    {
        DisplayInfo? chosen = displays.FirstOrDefault(d => d.Index == displayIndex);
        if (chosen is null && displayIndex != 0)
        {
            chosen = displays.FirstOrDefault(d => isVirtual(d.Name)) ?? displays.FirstOrDefault(d => !d.IsPrimary);
        }

        return chosen
               ?? displays.FirstOrDefault(d => d.IsPrimary)
               ?? (displays.Count > 0 ? displays[0] : new DisplayInfo(0, "DISPLAY1", 1920, 1080, 0, 0, true));
    }

    /// <summary>
    /// Monitor que a sessão mostra e onde o mouse dela anda agora: o que ela
    /// escolheu (<paramref name="sessionDevice"/>) enquanto estiver na área de
    /// trabalho; senão o principal, para onde o Windows leva as janelas quando
    /// um monitor é desligado.
    /// </summary>
    public static DisplayInfo? Follow(IReadOnlyList<DisplayInfo> displays, string? sessionDevice) =>
        displays.FirstOrDefault(d => SameDevice(d.Name, sessionDevice))
        ?? displays.FirstOrDefault(d => d.IsPrimary)
        ?? displays.FirstOrDefault();

    /// <summary>
    /// Saída DXGI do monitor, em qualquer adaptador: nome do dispositivo e, se
    /// nenhum bater, a mesma posição com o mesmo tamanho. Sem correspondência
    /// devolve null: a "primeira saída do primeiro adaptador" pode ser outro
    /// monitor, e transmitir a tela errada é pior que usar o GDI.
    /// </summary>
    public static DxgiOutputCandidate? MatchOutput(IEnumerable<DxgiOutputCandidate> outputs, DisplayInfo display)
    {
        DxgiOutputCandidate? byBounds = null;
        foreach (var output in outputs)
        {
            if (!output.Attached)
            {
                continue; // fora da área de trabalho: não há o que duplicar
            }

            if (SameDevice(output.DeviceName, display.Name))
            {
                return output;
            }

            if (byBounds is null &&
                output.Left == display.BoundsX && output.Top == display.BoundsY &&
                output.Width == display.Width && output.Height == display.Height)
            {
                byBounds = output;
            }
        }

        return byBounds;
    }

    /// <summary>
    /// Posição, tamanho e papel atuais de um monitor pelo nome do dispositivo,
    /// sem listar todos. Null se ele saiu da área de trabalho.
    /// </summary>
    public static DisplayInfo? ReadCurrent(DisplayInfo display)
    {
        var mode = new DEVMODEW { dmSize = (short)Marshal.SizeOf<DEVMODEW>() };
        if (!EnumDisplaySettingsExW(@"\\.\" + CleanName(display.Name), EnumCurrentSettings, ref mode, 0) ||
            mode.dmPelsWidth <= 0 || mode.dmPelsHeight <= 0)
        {
            return null;
        }

        return display with
        {
            Width = mode.dmPelsWidth,
            Height = mode.dmPelsHeight,
            BoundsX = mode.dmPositionX,
            BoundsY = mode.dmPositionY,
            // O Windows sempre põe o monitor principal na origem.
            IsPrimary = mode.dmPositionX == 0 && mode.dmPositionY == 0,
        };
    }

    private const int EnumCurrentSettings = -1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsExW(string lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode, uint dwFlags);
}

/// <summary>
/// Espera entre as tentativas de voltar do GDI para o DXGI. Cresce a cada
/// tentativa que não entrega imagem e só volta ao início quando o DXGI se
/// mantém entregando (antes bastava a duplicação ABRIR: numa saída que abre e
/// não entrega nada, a captura ficava num vaivém de 3 em 3 s para sempre).
/// </summary>
internal sealed class DxgiRetryBackoff
{
    public const int InitialMs = 500;
    public const int MaxMs = 30000;
    /// <summary>Tempo entregando imagem para a volta ao DXGI contar como estável.</summary>
    public const int StableMs = 10000;

    private int _nextMs = InitialMs;

    /// <summary>Espera desta vez; a próxima será o dobro.</summary>
    public int Next()
    {
        int wait = _nextMs;
        _nextMs = Math.Min(_nextMs * 2, MaxMs);
        return wait;
    }

    public void OnImage(double msSinceDxgiStarted)
    {
        if (msSinceDxgiStarted >= StableMs)
        {
            Reset();
        }
    }

    /// <summary>Arranjo de monitores mudou: o motivo da falha pode ter acabado.</summary>
    public void Reset() => _nextMs = InitialMs;
}

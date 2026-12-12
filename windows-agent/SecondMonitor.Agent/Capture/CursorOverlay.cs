using System.Runtime.InteropServices;

namespace SecondMonitor.Agent.Capture;

/// <summary>
/// Desenha o cursor do Windows no quadro BGRA que vai para o encoder.
///
/// Antes, a cada quadro: DrawIconEx num bitmap 64x64 limpo, varredura dos
/// 4096 pixels e, quando só o mouse andava, uma cópia do quadro INTEIRO
/// (4-8 MB) a partir do cache para redesenhar o cursor. Agora:
/// <list type="bullet">
/// <item>a imagem do cursor é renderizada uma vez por formato (handle) e
/// guardada só com a área desenhada;</item>
/// <item>os pixels de baixo do cursor ficam guardados (16 KB no máximo):
/// mover o mouse restaura essa área e desenha na posição nova, sem tocar no
/// resto do quadro;</item>
/// <item>a posição desenhada fica registrada, então quem captura sabe se o
/// cursor mudou de verdade (o encoder não recodifica à toa).</item>
/// </list>
/// Mesma aparência de antes: pixels não nulos do DrawIconEx sobre preto.
/// Não é thread-safe: quem usa já serializa a captura.
/// </summary>
public sealed class CursorOverlay : IDisposable
{
    private const int CursorSize = 64;
    private const int CURSOR_SHOWING = 0x0001;
    private const int DI_NORMAL = 0x0003;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CURSORINFO pci);

    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("user32.dll")]
    private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyHeight, int istepIfAniCur, IntPtr hbrFlickerFreeDraw, int diFlags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, [In] ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    /// <summary>Onde (e qual) cursor aparece no quadro; <see cref="Hidden"/> = nenhum.</summary>
    public readonly record struct Placement(IntPtr Handle, int X, int Y)
    {
        public static readonly Placement Hidden = new(IntPtr.Zero, 0, 0);

        public bool IsVisible => Handle != IntPtr.Zero;
    }

    private IntPtr _dc;
    private IntPtr _bitmap;
    private IntPtr _oldBitmap;
    private IntPtr _bits;

    // Cursor renderizado (por handle), recortado na área com pixels.
    private IntPtr _renderedHandle;
    private int _hotX;
    private int _hotY;
    private readonly uint[] _image = new uint[CursorSize * CursorSize];
    private int _imgX0;
    private int _imgY0;
    private int _imgX1;
    private int _imgY1;

    // Pixels do quadro debaixo do cursor desenhado por Apply.
    private readonly uint[] _under = new uint[CursorSize * CursorSize];
    private int _underX;
    private int _underY;
    private int _underW;
    private int _underH;

    /// <summary>O que <see cref="Apply"/> deixou desenhado no quadro.</summary>
    public Placement Drawn { get; private set; } = Placement.Hidden;

    /// <summary>
    /// Posição do cursor no quadro de <paramref name="width"/> x <paramref name="height"/>
    /// que mostra <paramref name="display"/> (mesma conta de antes: posição e
    /// hotspot reescalados, imagem do cursor no tamanho real).
    /// </summary>
    public Placement Locate(DisplayInfo display, int width, int height)
    {
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || (ci.flags & CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero)
        {
            return Placement.Hidden;
        }

        int relX = ci.ptScreenPos.x - display.BoundsX;
        int relY = ci.ptScreenPos.y - display.BoundsY;
        if (relX < -CursorSize || relY < -CursorSize || relX >= display.Width || relY >= display.Height)
        {
            return Placement.Hidden;
        }

        if (!EnsureRendered(ci.hCursor))
        {
            return Placement.Hidden;
        }

        int hotX = _hotX;
        int hotY = _hotY;
        if (width != display.Width || height != display.Height)
        {
            relX = (int)((double)relX * width / display.Width);
            relY = (int)((double)relY * height / display.Height);
            hotX = (int)((double)hotX * width / display.Width);
            hotY = (int)((double)hotY * height / display.Height);
        }

        return new Placement(ci.hCursor, relX - hotX, relY - hotY);
    }

    /// <summary>
    /// Tira o cursor desenhado antes (restaura os pixels de baixo) e desenha em
    /// <paramref name="placement"/>, guardando os pixels de baixo.
    /// </summary>
    public void Apply(byte[] frame, int width, int height, int stride, Placement placement)
    {
        Erase(frame, stride);
        if (!placement.IsVisible || placement.Handle != _renderedHandle)
        {
            return;
        }

        Draw(frame, width, height, stride, placement, saveUnder: true);
        Drawn = placement;
    }

    /// <summary>Desenha sem guardar nada (quadro avulso que não volta a ser usado).</summary>
    public void DrawOnce(byte[] frame, int width, int height, int stride, Placement placement)
    {
        if (placement.IsVisible && placement.Handle == _renderedHandle)
        {
            Draw(frame, width, height, stride, placement, saveUnder: false);
        }
    }

    /// <summary>Restaura os pixels de baixo do cursor desenhado por <see cref="Apply"/>.</summary>
    public unsafe void Erase(byte[] frame, int stride)
    {
        if (_underW > 0 && _underH > 0)
        {
            fixed (byte* pFrame = frame)
            fixed (uint* pUnder = _under)
            {
                for (int y = 0; y < _underH; y++)
                {
                    uint* dst = (uint*)(pFrame + ((long)(_underY + y) * stride)) + _underX;
                    Buffer.MemoryCopy(pUnder + (y * CursorSize), dst, _underW * 4, _underW * 4);
                }
            }
        }

        _underW = 0;
        _underH = 0;
        Drawn = Placement.Hidden;
    }

    /// <summary>O quadro foi reescrito por inteiro: o cursor antigo não está mais lá.</summary>
    public void Forget()
    {
        _underW = 0;
        _underH = 0;
        Drawn = Placement.Hidden;
    }

    private unsafe void Draw(byte[] frame, int width, int height, int stride, Placement placement, bool saveUnder)
    {
        // Retângulo com pixels do cursor, recortado ao quadro.
        int x0 = Math.Max(placement.X + _imgX0, 0);
        int y0 = Math.Max(placement.Y + _imgY0, 0);
        int x1 = Math.Min(placement.X + _imgX1, width);
        int y1 = Math.Min(placement.Y + _imgY1, height);
        if (x0 >= x1 || y0 >= y1 || (long)(y1 - 1) * stride + (x1 * 4) > frame.Length)
        {
            return;
        }

        fixed (byte* pFrame = frame)
        fixed (uint* pImage = _image)
        fixed (uint* pUnder = _under)
        {
            for (int y = y0; y < y1; y++)
            {
                uint* row = (uint*)(pFrame + ((long)y * stride));
                uint* src = pImage + ((y - placement.Y) * CursorSize) - placement.X;
                if (saveUnder)
                {
                    Buffer.MemoryCopy(row + x0, pUnder + ((y - y0) * CursorSize), (x1 - x0) * 4, (x1 - x0) * 4);
                }

                for (int x = x0; x < x1; x++)
                {
                    uint pixel = src[x];
                    if (pixel != 0)
                    {
                        row[x] = pixel;
                    }
                }
            }
        }

        if (saveUnder)
        {
            _underX = x0;
            _underY = y0;
            _underW = x1 - x0;
            _underH = y1 - y0;
        }
    }

    /// <summary>Renderiza <paramref name="cursor"/> (uma vez por handle) para Apply/DrawOnce.</summary>
    internal unsafe bool EnsureRendered(IntPtr cursor)
    {
        if (cursor == _renderedHandle)
        {
            return true;
        }

        if (_dc == IntPtr.Zero)
        {
            _dc = CreateCompatibleDC(IntPtr.Zero);
            var bmi = new BITMAPINFO();
            bmi.bmiHeader.biSize = Marshal.SizeOf<BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = CursorSize;
            bmi.bmiHeader.biHeight = -CursorSize;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            _bitmap = CreateDIBSection(_dc, ref bmi, 0, out _bits, IntPtr.Zero, 0);
            if (_dc == IntPtr.Zero || _bitmap == IntPtr.Zero || _bits == IntPtr.Zero)
            {
                ReleaseGdi();
                return false;
            }

            _oldBitmap = SelectObject(_dc, _bitmap);
        }

        int hotX = 0;
        int hotY = 0;
        if (GetIconInfo(cursor, out var ii))
        {
            hotX = ii.xHotspot;
            hotY = ii.yHotspot;
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
        }

        var pixels = new Span<uint>((void*)_bits, CursorSize * CursorSize);
        pixels.Clear();
        DrawIconEx(_dc, 0, 0, cursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
        GdiFlush();
        pixels.CopyTo(_image);

        int x0 = CursorSize, y0 = CursorSize, x1 = 0, y1 = 0;
        for (int y = 0; y < CursorSize; y++)
        {
            for (int x = 0; x < CursorSize; x++)
            {
                if (_image[(y * CursorSize) + x] != 0)
                {
                    if (x < x0) x0 = x;
                    if (x >= x1) x1 = x + 1;
                    if (y < y0) y0 = y;
                    y1 = y + 1;
                }
            }
        }

        if (x0 >= x1)
        {
            x0 = y0 = x1 = y1 = 0; // cursor sem pixels (transparente)
        }

        _imgX0 = x0;
        _imgY0 = y0;
        _imgX1 = x1;
        _imgY1 = y1;
        _hotX = hotX;
        _hotY = hotY;
        _renderedHandle = cursor;
        return true;
    }

    private void ReleaseGdi()
    {
        if (_dc != IntPtr.Zero)
        {
            if (_oldBitmap != IntPtr.Zero)
            {
                SelectObject(_dc, _oldBitmap);
                _oldBitmap = IntPtr.Zero;
            }

            DeleteDC(_dc);
            _dc = IntPtr.Zero;
        }

        if (_bitmap != IntPtr.Zero)
        {
            DeleteObject(_bitmap);
            _bitmap = IntPtr.Zero;
        }

        _bits = IntPtr.Zero;
        _renderedHandle = IntPtr.Zero;
    }

    public void Dispose()
    {
        ReleaseGdi();
        Forget();
    }
}

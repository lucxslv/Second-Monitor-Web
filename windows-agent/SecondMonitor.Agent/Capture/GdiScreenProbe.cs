using System.Runtime.InteropServices;

namespace SecondMonitor.Agent.Capture;

/// <summary>
/// Foto avulsa de um monitor pelo GDI, usada só para conferir se o DXGI parou
/// de entregar quadros (ver DxgiScreenCapture.DetectStall). Guarda o DIB entre
/// as chamadas; uma foto de 1080p custa poucos milissegundos e só acontece
/// depois de segundos de tela aparentemente parada.
/// </summary>
internal sealed class GdiScreenProbe : IDisposable
{
    private const uint SRCCOPY = 0x00CC0020;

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
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height, IntPtr hdcSrc, int xSrc, int ySrc, uint rop);

    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, [In] ref BITMAPINFO pbmi, uint usage, out IntPtr bits, IntPtr section, uint offset);

    private IntPtr _memDc;
    private IntPtr _bitmap;
    private IntPtr _oldBitmap;
    private IntPtr _bits;
    private int _width;
    private int _height;

    /// <summary>
    /// Fração (0 a 1) dos pontos amostrados em que a tela agora difere do
    /// quadro em cache (BGRA, já na resolução da transmissão); -1 se a foto falhou.
    /// </summary>
    public unsafe double CompareWithScreen(
        DisplayInfo display, int sourceWidth, int sourceHeight,
        byte[] cachedFrame, int cachedBytes, int targetWidth, int targetHeight, int targetStride)
    {
        if (!Capture(display.BoundsX, display.BoundsY, sourceWidth, sourceHeight))
        {
            return -1;
        }

        var screen = new ReadOnlySpan<byte>((void*)_bits, sourceWidth * sourceHeight * 4);
        return FrameSampling.MismatchFraction(
            cachedFrame.AsSpan(0, cachedBytes), targetWidth, targetHeight, targetStride,
            screen, sourceWidth, sourceHeight, sourceWidth * 4);
    }

    private bool Capture(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            if (!EnsureBitmap(screenDc, width, height))
            {
                return false;
            }

            bool ok = BitBlt(_memDc, 0, 0, width, height, screenDc, x, y, SRCCOPY);
            GdiFlush();
            return ok;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private bool EnsureBitmap(IntPtr screenDc, int width, int height)
    {
        if (_bitmap != IntPtr.Zero && _width == width && _height == height)
        {
            return true;
        }

        Release();
        _memDc = CreateCompatibleDC(screenDc);
        if (_memDc == IntPtr.Zero)
        {
            return false;
        }

        var bmi = new BITMAPINFO();
        bmi.bmiHeader.biSize = Marshal.SizeOf<BITMAPINFOHEADER>();
        bmi.bmiHeader.biWidth = width;
        bmi.bmiHeader.biHeight = -height; // de cima para baixo, como o quadro do DXGI
        bmi.bmiHeader.biPlanes = 1;
        bmi.bmiHeader.biBitCount = 32;

        _bitmap = CreateDIBSection(_memDc, ref bmi, 0, out _bits, IntPtr.Zero, 0);
        if (_bitmap == IntPtr.Zero || _bits == IntPtr.Zero)
        {
            Release();
            return false;
        }

        _oldBitmap = SelectObject(_memDc, _bitmap);
        _width = width;
        _height = height;
        return true;
    }

    public void Release()
    {
        if (_memDc != IntPtr.Zero)
        {
            if (_oldBitmap != IntPtr.Zero)
            {
                SelectObject(_memDc, _oldBitmap);
            }

            DeleteDC(_memDc);
        }

        if (_bitmap != IntPtr.Zero)
        {
            DeleteObject(_bitmap);
        }

        _memDc = IntPtr.Zero;
        _bitmap = IntPtr.Zero;
        _oldBitmap = IntPtr.Zero;
        _bits = IntPtr.Zero;
        _width = 0;
        _height = 0;
    }

    public void Dispose() => Release();
}

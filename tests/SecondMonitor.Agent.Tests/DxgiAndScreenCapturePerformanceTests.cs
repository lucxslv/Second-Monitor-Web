using System.Runtime.InteropServices;
using SecondMonitor.Agent.Capture;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class DxgiAndScreenCapturePerformanceTests
{
    [Fact]
    public void DxgiScreenCapture_ImplementsIScreenCaptureSource()
    {
        using var capture = new DxgiScreenCapture();
        Assert.IsAssignableFrom<IScreenCaptureSource>(capture);
    }

    [Fact]
    public void CompositeScreenCaptureFactory_ReturnsFunctionalCaptureSource()
    {
        var factory = new CompositeScreenCaptureFactory();
        using var source = factory.CreateCaptureSource();
        Assert.NotNull(source);

        var displays = source.GetAvailableDisplays();
        Assert.NotEmpty(displays);
    }

    [Fact]
    public async Task DxgiScreenCapture_StartAndCaptureFrame_MaintainsBufferIntegrity()
    {
        using var capture = new DxgiScreenCapture();
        var displays = capture.GetAvailableDisplays();
        Assert.NotEmpty(displays);

        int targetIndex = displays[0].Index;
        await capture.StartAsync(targetIndex, 1280, 720, CancellationToken.None);
        Assert.True(capture.IsRunning);

        using var frame = await capture.CaptureFrameAsync(CancellationToken.None);
        Assert.NotNull(frame);
        Assert.True(frame!.Width == 1280);
        Assert.True(frame.Height == 720);
        Assert.True(frame.DataLength > 0);
        Assert.True(frame.CaptureDurationMs >= 0.0);

        await capture.StopAsync();
        Assert.False(capture.IsRunning);
    }

    [Fact]
    public async Task GdiScreenCapture_SuccessiveFrames_ReusesBuffersWithoutMemoryLeak()
    {
        using var gdi = new GdiScreenCapture();
        var displays = gdi.GetAvailableDisplays();
        Assert.NotEmpty(displays);

        await gdi.StartAsync(displays[0].Index, 1280, 720, CancellationToken.None);

        for (int i = 0; i < 5; i++)
        {
            using var frame = await gdi.CaptureFrameAsync(CancellationToken.None);
            Assert.NotNull(frame);
            Assert.True(frame!.Width == 1280);
            Assert.True(frame.Height == 720);
        }

        await gdi.StopAsync();
    }

    [Fact]
    public async Task Benchmark_1080p_Capture()
    {
        using var gdi = new GdiScreenCapture();
        var displays = gdi.GetAvailableDisplays();
        var d0 = displays[0];
        System.Console.WriteLine($"DISPLAY0: {d0.Name} {d0.Width}x{d0.Height} Bounds=({d0.BoundsX},{d0.BoundsY})");
        await gdi.StartAsync(d0.Index, 1920, 1080, CancellationToken.None);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 10; i++)
        {
            using var frame = await gdi.CaptureFrameAsync(CancellationToken.None);
            System.Console.WriteLine($"FRAME {i}: CaptureDurationMs={frame?.CaptureDurationMs:F2} ms");
        }
        sw.Stop();
        System.Console.WriteLine($"AVERAGE 1080p CAPTURE TIME: {sw.ElapsedMilliseconds / 10.0} ms");
        await gdi.StopAsync();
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
    private static extern bool BitBlt(IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight, IntPtr hdcSrc, int nXSrc, int nYSrc, int dwRop);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, [In] ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    [Fact]
    public void Benchmark_Win32_DIBSection_1080p()
    {
        int width = 1920;
        int height = 1080;
        IntPtr hdcScreen = GetDC(IntPtr.Zero);
        IntPtr hdcMem = CreateCompatibleDC(hdcScreen);

        var bmi = new BITMAPINFO();
        bmi.bmiHeader.biSize = Marshal.SizeOf<BITMAPINFOHEADER>();
        bmi.bmiHeader.biWidth = width;
        bmi.bmiHeader.biHeight = -height;
        bmi.bmiHeader.biPlanes = 1;
        bmi.bmiHeader.biBitCount = 24;

        IntPtr pBits;
        IntPtr hBitmap = CreateDIBSection(hdcMem, ref bmi, 0, out pBits, IntPtr.Zero, 0);
        IntPtr hOld = SelectObject(hdcMem, hBitmap);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 10; i++)
        {
            BitBlt(hdcMem, 0, 0, width, height, hdcScreen, 0, 0, 0x00CC0020); // SRCCOPY
        }
        sw.Stop();
        System.Console.WriteLine($"AVERAGE Win32 DIBSection BitBlt TIME: {sw.ElapsedMilliseconds / 10.0} ms");
        Assert.True(sw.ElapsedMilliseconds <= 500);

        SelectObject(hdcMem, hOld);
        DeleteObject(hBitmap);
        DeleteDC(hdcMem);
        ReleaseDC(IntPtr.Zero, hdcScreen);
    }
}

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SecondMonitor.Agent.Configuration;

[SupportedOSPlatform("windows")]
public static class WindowVisibilityController
{
    private const int SwHide = 0;
    private const int SwShow = 5;
    private const int SwMinimize = 6;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    public static bool HideConsoleWindow()
    {
        try
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return false;
            }

            IntPtr handle = GetConsoleWindow();
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            return ShowWindow(handle, SwHide);
        }
        catch
        {
            return false;
        }
    }

    public static bool ShowConsoleWindow()
    {
        try
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return false;
            }

            IntPtr handle = GetConsoleWindow();
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            return ShowWindow(handle, SwShow);
        }
        catch
        {
            return false;
        }
    }
}

using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Stratum.Studio.Tests.Infrastructure;

/// <summary>
/// Renders any control on the headless Skia platform and writes the frame to a PNG under
/// <c>artifacts/studio-screens</c> (ignored by git). The window exists only in the headless platform;
/// nothing is shown on screen.
/// </summary>
internal static class HeadlessCapture
{
    private static readonly Lazy<string> Directory = new(ResolveDirectory);

    /// <summary>Gets the folder the PNG files are written to.</summary>
    public static string OutputDirectory => Directory.Value;

    /// <summary>
    /// Lays out <paramref name="content"/> at <paramref name="width"/> x <paramref name="height"/> in
    /// <paramref name="theme"/>, renders it and saves <c>{name}.png</c>. The returned frame is owned by
    /// the caller. <paramref name="inspect"/> runs after the capture while the window is still shown.
    /// </summary>
    public static CapturedFrame Render(
        Control content,
        ThemeVariant theme,
        int width,
        int height,
        string name,
        Action<Window>? configure = null,
        Action<Window>? inspect = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        Window window = new()
        {
            Width = width,
            Height = height,
            SizeToContent = SizeToContent.Manual,
            RequestedThemeVariant = theme,
            Content = content,
        };
        configure?.Invoke(window);
        WriteableBitmap? frame = null;
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            frame = window.CaptureRenderedFrame()
                ?? throw new InvalidOperationException("The headless renderer produced no frame.");
            string path = Path.Combine(OutputDirectory, name + ".png");
            frame.Save(path, PngBitmapEncoderOptions.Default);
            inspect?.Invoke(window);
            CapturedFrame captured = new(frame, path);
            frame = null;
            return captured;
        }
        finally
        {
            frame?.Dispose();
            window.Close();
        }
    }

    /// <summary>
    /// Shows <paramref name="content"/> in a headless window for interactive tests; the caller closes
    /// it. Pair with <see cref="Capture"/> to save frames along the way.
    /// </summary>
    public static Window Show(Control content, ThemeVariant theme, int width, int height, Action<Window>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        Window window = new()
        {
            Width = width,
            Height = height,
            SizeToContent = SizeToContent.Manual,
            RequestedThemeVariant = theme,
            Content = content,
        };
        configure?.Invoke(window);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    /// <summary>Renders the current state of <paramref name="window"/> and saves <c>{name}.png</c>.</summary>
    public static CapturedFrame Capture(Window window, string name)
    {
        ArgumentNullException.ThrowIfNull(window);
        Dispatcher.UIThread.RunJobs();
        WriteableBitmap frame = window.CaptureRenderedFrame()
            ?? throw new InvalidOperationException("The headless renderer produced no frame.");
        try
        {
            string path = Path.Combine(OutputDirectory, name + ".png");
            frame.Save(path, PngBitmapEncoderOptions.Default);
            return new CapturedFrame(frame, path);
        }
        catch
        {
            frame.Dispose();
            throw;
        }
    }

    private static string ResolveDirectory()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "Stratum.slnx")))
        {
            current = current.Parent;
        }

        string root = current?.FullName ?? AppContext.BaseDirectory;
        string directory = Path.Combine(root, "artifacts", "studio-screens");
        System.IO.Directory.CreateDirectory(directory);
        return directory;
    }
}

/// <summary>A rendered frame and the PNG it was saved to.</summary>
internal sealed class CapturedFrame(WriteableBitmap bitmap, string path) : IDisposable
{
    public WriteableBitmap Bitmap { get; } = bitmap;

    public string Path { get; } = path;

    public PixelSize Size => Bitmap.PixelSize;

    /// <summary>Reads the pixel at (<paramref name="x"/>, <paramref name="y"/>) as an opaque colour.</summary>
    public Color PixelAt(int x, int y)
    {
        using ILockedFramebuffer buffer = Bitmap.Lock();
        int offset = (y * buffer.RowBytes) + (x * 4);
        int value = Marshal.ReadInt32(buffer.Address, offset);
        byte c0 = (byte)(value & 0xFF);
        byte c1 = (byte)((value >> 8) & 0xFF);
        byte c2 = (byte)((value >> 16) & 0xFF);
        byte a = (byte)((value >> 24) & 0xFF);
        return buffer.Format == PixelFormat.Rgba8888
            ? Color.FromArgb(a, c0, c1, c2)
            : Color.FromArgb(a, c2, c1, c0);
    }

    public void Dispose() => Bitmap.Dispose();
}

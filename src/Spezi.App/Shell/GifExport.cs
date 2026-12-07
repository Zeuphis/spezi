using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Spezi.Core;
using Spezi.Core.Recording;

namespace Spezi.App;

// Turns the end of a clip into a looping GIF: about 15 fps, at most 480 px wide.
// Scaling and the 256-color palette come from WIC (through WPF's imaging types);
// GifWriter writes the frames with per-frame delays and an endless loop, which
// WPF's GifBitmapEncoder cannot do. Run on an STA background thread.
static class GifExport
{
    public const double Fps = 15;
    public const int MaxWidth = 480;
    public static readonly TimeSpan MaxLength = TimeSpan.FromSeconds(10);

    public static string Export(string clip, IProgress<double>? progress, CancellationToken cancel)
    {
        var duration = MediaInspector.GetDuration(clip);
        if (duration <= TimeSpan.FromSeconds(0.2))
            throw new InvalidOperationException("The clip length could not be read.");
        var start = duration > MaxLength ? duration - MaxLength : TimeSpan.Zero;
        var span = Math.Max(1, (duration - start).Ticks);
        var target = ClipExport.UniquePath(clip, "", ".gif");
        var partial = target + ".part";
        GifWriter? gif = null;
        var frames = 0;
        try
        {
            using (var stream = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                int width = 0, height = 0;
                double carry = 0;
                var palette = new byte[768];
                byte[] indices = [];
                ClipExport.ReadFrames(clip, start, Fps, cancel, (pixels, sourceWidth, sourceHeight, time) =>
                {
                    if (gif == null)
                    {
                        width = Math.Min(MaxWidth, sourceWidth);
                        height = Math.Max(1, (int)Math.Round(sourceHeight * (width / (double)sourceWidth)));
                        indices = new byte[width * height];
                        gif = new GifWriter(stream, width, height);
                    }
                    var source = BitmapSource.Create(sourceWidth, sourceHeight, 96, 96, PixelFormats.Bgr32, null, pixels, sourceWidth * 4);
                    BitmapSource scaled = width == sourceWidth && height == sourceHeight
                        ? source
                        : new TransformedBitmap(source, new ScaleTransform(width / (double)sourceWidth, height / (double)sourceHeight));
                    // Evaluate the scaler once; palette and conversion both read it.
                    var frame = new WriteableBitmap(scaled);
                    if (frame.PixelWidth != width || frame.PixelHeight != height)
                        return true;
                    var colors = new BitmapPalette(frame, 256);
                    var indexed = new FormatConvertedBitmap(frame, PixelFormats.Indexed8, colors, 0);
                    indexed.CopyPixels(indices, width, 0);
                    Array.Clear(palette);
                    for (var i = 0; i < colors.Colors.Count && i < 256; i++)
                    {
                        palette[i * 3] = colors.Colors[i].R;
                        palette[i * 3 + 1] = colors.Colors[i].G;
                        palette[i * 3 + 2] = colors.Colors[i].B;
                    }
                    // GIF delays are in 1/100 s: alternate 7 and 6 to keep 15 fps on time.
                    carry += 100 / Fps;
                    var delay = (int)Math.Round(carry);
                    carry -= delay;
                    gif.AddFrame(palette, indices, delay);
                    frames++;
                    progress?.Report(Math.Clamp((time - start).Ticks / (double)span, 0, 0.99));
                    return true;
                });
                if (gif == null || frames == 0)
                    throw new InvalidOperationException("The clip has no readable frames.");
                gif.Finish();
            }
            File.Move(partial, target);
            progress?.Report(1);
            AppLog.Info($"Exported GIF: {Path.GetFileName(target)}, {frames} frames, {new FileInfo(target).Length / 1e6:0.0} MB");
            return target;
        }
        catch
        {
            try { File.Delete(partial); } catch { /* nothing to clean */ }
            throw;
        }
    }
}

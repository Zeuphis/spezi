using Spezi.Core.Recording;
using Vortice.MediaFoundation;

namespace Spezi.Core.Trim;

public static class ClipFilm
{
    // Small BGRA pictures spread over the clip. Takes the nearest keyframes, so nothing is decoded in between.
    public static List<(byte[] Pixels, int Width, int Height)> Read(string path, long duration, int count, int height, CancellationToken cancel)
    {
        var result = new List<(byte[], int, int)>();
        for (var i = 0; i < count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var time = (long)((i + 0.5) / count * duration);
            ClipExport.ReadFrames(path, TimeSpan.FromTicks(time), 0, cancel, (pixels, width, fullHeight, _) =>
            {
                var small = Math.Min(height, fullHeight);
                result.Add((Shrink(pixels, width, fullHeight, Math.Max(1, width * small / fullHeight), small), Math.Max(1, width * small / fullHeight), small));
                return false;
            }, fromKeyframe: true);
        }
        return result;
    }

    static byte[] Shrink(byte[] source, int width, int height, int toWidth, int toHeight)
    {
        var result = new byte[toWidth * toHeight * 4];
        for (var y = 0; y < toHeight; y++)
            for (var x = 0; x < toWidth; x++)
            {
                int x0 = x * width / toWidth, x1 = Math.Max(x0 + 1, (x + 1) * width / toWidth), y0 = y * height / toHeight, y1 = Math.Max(y0 + 1, (y + 1) * height / toHeight);
                int b = 0, g = 0, r = 0, n = 0;
                for (var sy = y0; sy < y1; sy += 2)
                    for (var sx = x0; sx < x1; sx += 2)
                    {
                        var at = (sy * width + sx) * 4;
                        b += source[at]; g += source[at + 1]; r += source[at + 2]; n++;
                    }
                var to = (y * toWidth + x) * 4;
                (result[to], result[to + 1], result[to + 2], result[to + 3]) = ((byte)(b / n), (byte)(g / n), (byte)(r / n), 255);
            }
        return result;
    }
}

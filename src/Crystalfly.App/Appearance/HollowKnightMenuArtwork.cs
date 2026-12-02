using System.Runtime.InteropServices;
using SkiaSharp;

namespace Crystalfly.App.Appearance;

internal static class HollowKnightMenuArtwork
{
    private const int Width = 1920;
    private const int Height = 1080;
    private const float CameraX = 13.99f;
    private const float CameraY = 11.86f;
    private const float CameraZ = -38.1f;
    private const float StyleX = 16.326893f;
    private const float StyleY = 9.745415f;
    private const float StyleZ = -3.640625f;

    private readonly record struct CurveKey(float Time, float Value, float Slope);

    // Menu_Title / Menu_Styles[9], Hollow Knight 1.5.78.11833. These are the
    // serialized scene transforms and camera curves, rather than an artistic fit.
    private static readonly CurveKey[][] ColorCurves =
    [
        [new(0, 0, .97736913f), new(.2074959f, .20280008f, 1.0897034f),
            new(.73211694f, .8334143f, .9119487f), new(1, 1, .6218597f)],
        [new(0, 0, .8296998f), new(.51663f, .42864782f, 1.005859f), new(1, 1, 1.1820183f)],
        [new(0, 0, 1.2573514f), new(.14791843f, .18598545f, .9917885f),
            new(.576785f, .49743932f, .95685434f), new(1, 1, 1.1874832f)]
    ];

    public static IReadOnlyList<string> SourceFiles(string dataDirectory) =>
    [
        Path.GetFullPath(Path.Combine(dataDirectory, "globalgamemanagers")),
        Path.GetFullPath(Path.Combine(dataDirectory, "globalgamemanagers.assets")),
        Path.GetFullPath(Path.Combine(dataDirectory, "level1")),
        Path.GetFullPath(Path.Combine(dataDirectory, "sharedassets1.assets")),
        Path.GetFullPath(Path.Combine(dataDirectory, "sharedassets1.assets.resS")),
        Path.GetFullPath(Path.Combine(dataDirectory, "resources.assets")),
        Path.GetFullPath(Path.Combine(dataDirectory, "resources.assets.resS"))
    ];

    public static bool Render(string dataDirectory, string destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(destination) || Directory.EnumerateFileSystemEntries(destination).Any()
            || SourceFiles(dataDirectory).Any(path => !File.Exists(path))) return false;

        var scene = UnityArtworkReader.Read(Path.Combine(dataDirectory, "sharedassets1.assets"),
            ["Voidheart_menu_BG", "vheart_beam"], token);
        IReadOnlyDictionary<string, SKBitmap> common = new Dictionary<string, SKBitmap>();
        try
        {
            common = UnityArtworkReader.Read(Path.Combine(dataDirectory, "resources.assets"),
                ["vignette_large_v01", "default_mote", "wispy_smoke_particle_abyss"], token);
            if (!scene.TryGetValue("Voidheart_menu_BG", out var backdrop)
                || !scene.TryGetValue("vheart_beam", out var beam)
                || !common.TryGetValue("vignette_large_v01", out var vignette)
                || !common.TryGetValue("default_mote", out var mote)
                || backdrop.Width != 2048 || backdrop.Height != 1793
                || beam.Width != 128 || beam.Height != 145
                || vignette.Width != 256 || vignette.Height != 170) return false;

            using var rawBackground = NewLayer(SKColors.Black);
            using (var canvas = new SKCanvas(rawBackground))
                DrawSprite(canvas, backdrop, -2.2f, 3.12f, 77.120003f,
                    2.1930437f, 1.8900416f, 52.157581f);

            using var rawLight = rawBackground.Copy();
            using (var canvas = new SKCanvas(rawLight))
            {
                DrawSprite(canvas, beam, 4.0198002f, 11.974585f, 66.938f,
                    -6.1128097f, 34.60205f, 64, alpha: .666f, blend: SKBlendMode.Screen);
                DrawSprite(canvas, beam, -11.88f, 9.3613f, 65.78f,
                    -5.654344f, 18.332186f, 64, alpha: .534f, blend: SKBlendMode.Screen);
                DrawSprite(canvas, beam, -6.0137f, 11.24f, 61.33f,
                    3.5436578f, 18.332186f, 64, alpha: .666f, blend: SKBlendMode.Screen);
                DrawSprite(canvas, beam, 10.707f, 9.3613f, 61.026f,
                    -5.654344f, 18.332186f, 64, alpha: .666f, blend: SKBlendMode.Screen);
            }

            using var rawForeground = rawLight.Copy();
            using (var canvas = new SKCanvas(rawForeground))
                DrawSprite(canvas, vignette, -1.4f, 7.4f, 21.2f,
                    7.1383157f, 7.2679095f, 6.3849764f, rotation: 84.479f);

            using var background = CorrectColors(rawBackground, token);
            using var lit = CorrectColors(rawLight, token);
            using var finished = CorrectColors(rawForeground, token);
            // Color correction belongs after Unity's compositing. Decompose its
            // result into source-over layers so the UI needs no Unity shader.
            using var light = DifferenceLayer(background, lit, token);
            using var foreground = DifferenceLayer(lit, finished, token);
            Save(background, destination, "background.png", token);
            Save(light, destination, "light.png", token);
            Save(foreground, destination, "foreground.png", token);
            Save(mote, destination, "particle.png", token);
            if (common.TryGetValue("wispy_smoke_particle_abyss", out var smoke))
            {
                // Use the first frame of the original 1 x 5 particle sheet.
                using var mist = new SKBitmap(102, 102, SKColorType.Rgba8888, SKAlphaType.Premul);
                using var canvas = new SKCanvas(mist);
                canvas.Clear(SKColors.Transparent);
                using var image = SKImage.FromBitmap(smoke);
                canvas.DrawImage(image, new SKRect(0, 0, smoke.Width, smoke.Height / 5f),
                    new SKRect(0, 0, 102, 102), new SKSamplingOptions(SKFilterMode.Linear));
                Save(mist, destination, "mist.png", token);
            }
            return true;
        }
        finally
        {
            foreach (var bitmap in scene.Values.Concat(common.Values).Distinct()) bitmap.Dispose();
        }
    }

    private static SKBitmap NewLayer(SKColor color)
    {
        var bitmap = new SKBitmap(Width, Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        bitmap.Erase(color);
        return bitmap;
    }

    private static void DrawSprite(SKCanvas canvas, SKBitmap bitmap,
        float x, float y, float z, float scaleX, float scaleY, float pixelsToUnits,
        float rotation = 0, float alpha = 1, SKBlendMode blend = SKBlendMode.SrcOver)
    {
        var pixelsPerUnit = Height / (2 * (StyleZ + z - CameraZ) * MathF.Tan(12 * MathF.PI / 180));
        using var image = SKImage.FromBitmap(bitmap);
        using var paint = new SKPaint
        {
            Color = SKColors.White.WithAlpha((byte)Math.Clamp((int)MathF.Round(alpha * 255), 0, 255)),
            BlendMode = blend,
            IsAntialias = true
        };
        canvas.Save();
        canvas.Translate(Width / 2f + (StyleX + x - CameraX) * pixelsPerUnit,
            Height / 2f - (StyleY + y - CameraY) * pixelsPerUnit);
        canvas.RotateDegrees(-rotation);
        canvas.Scale(scaleX * pixelsPerUnit / pixelsToUnits, scaleY * pixelsPerUnit / pixelsToUnits);
        canvas.DrawImage(image, new SKRect(-bitmap.Width / 2f, -bitmap.Height / 2f,
            bitmap.Width / 2f, bitmap.Height / 2f), new SKSamplingOptions(SKFilterMode.Linear), paint);
        canvas.Restore();
    }

    private static SKBitmap CorrectColors(SKBitmap source, CancellationToken token)
    {
        var pixels = source.Bytes;
        var lookup = ColorCurves.Select(curve => Enumerable.Range(0, 256)
            .Select(value => MathF.Round(Evaluate(curve, value / 255f) * 255) / 255f).ToArray()).ToArray();
        for (var row = 0; row < Height; row++)
        {
            token.ThrowIfCancellationRequested();
            for (var i = row * Width * 4; i < (row + 1) * Width * 4; i += 4)
            {
                var red = lookup[0][pixels[i]];
                var green = lookup[1][pixels[i + 1]];
                var blue = lookup[2][pixels[i + 2]];
                // Hidden/ColorCorrectionCurvesSimple's actual luminance weights.
                var gray = .22f * red + .707f * green + .071f * blue;
                pixels[i] = ToByte(gray + .72f * (red - gray));
                pixels[i + 1] = ToByte(gray + .72f * (green - gray));
                pixels[i + 2] = ToByte(gray + .72f * (blue - gray));
            }
        }
        return FromPixels(pixels, SKAlphaType.Premul);
    }

    private static float Evaluate(CurveKey[] curve, float value)
    {
        var index = 0;
        while (index < curve.Length - 2 && value > curve[index + 1].Time) index++;
        var left = curve[index];
        var right = curve[index + 1];
        var duration = right.Time - left.Time;
        var t = Math.Clamp((value - left.Time) / duration, 0, 1);
        var t2 = t * t;
        var t3 = t2 * t;
        return Math.Clamp((2 * t3 - 3 * t2 + 1) * left.Value
            + (t3 - 2 * t2 + t) * duration * left.Slope
            + (-2 * t3 + 3 * t2) * right.Value
            + (t3 - t2) * duration * right.Slope, 0, 1);
    }

    private static SKBitmap DifferenceLayer(SKBitmap under, SKBitmap target, CancellationToken token)
    {
        var bottom = under.Bytes;
        var top = target.Bytes;
        var pixels = new byte[top.Length];
        for (var row = 0; row < Height; row++)
        {
            token.ThrowIfCancellationRequested();
            for (var i = row * Width * 4; i < (row + 1) * Width * 4; i += 4)
            {
                var alpha = 0f;
                for (var channel = 0; channel < 3; channel++)
                {
                    var start = bottom[i + channel];
                    var end = top[i + channel];
                    if (end > start) alpha = Math.Max(alpha, (end - start) / (255f - start));
                    else if (end < start) alpha = Math.Max(alpha, (start - end) / (float)start);
                }
                var alphaByte = (byte)Math.Clamp((int)MathF.Ceiling(alpha * 255), 0, 255);
                if (alphaByte == 0) continue;
                alpha = alphaByte / 255f;
                for (var channel = 0; channel < 3; channel++)
                    pixels[i + channel] = (byte)Math.Clamp((int)MathF.Round(
                        (top[i + channel] - bottom[i + channel] * (1 - alpha)) / alpha), 0, 255);
                pixels[i + 3] = alphaByte;
            }
        }
        return FromPixels(pixels, SKAlphaType.Unpremul);
    }

    private static SKBitmap FromPixels(byte[] pixels, SKAlphaType alpha)
    {
        var bitmap = new SKBitmap(Width, Height, SKColorType.Rgba8888, alpha);
        Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
        return bitmap;
    }

    private static byte ToByte(float value) => (byte)Math.Clamp((int)MathF.Round(value * 255), 0, 255);

    private static void Save(SKBitmap bitmap, string destination, string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = new FileStream(Path.Combine(destination, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        data.SaveTo(stream);
    }
}

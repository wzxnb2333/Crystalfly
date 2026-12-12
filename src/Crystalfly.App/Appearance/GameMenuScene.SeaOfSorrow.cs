using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Models;
using SkiaSharp;

namespace Crystalfly.App.Appearance;

public sealed partial class GameMenuScene
{
    private const string Needle = "main_menu_bay_style_0003_needle";
    private const string Reef = "main_menu_bay_style_0000_mid";
    private const string DistantReef = "main_menu_bay_style_0001_bg";
    private static readonly string[] Fronds = ["Kelp_main_menu1", "Kelp_main_menu2", "Kelp_main_menu3", "Kelp_main_menu4"];
    private static readonly string[] BaySprites = [Needle, Reef, DistantReef, .. Fronds];

    internal bool IsSeaOfSorrow { get; private init; }
    internal IReadOnlyList<Bitmap> Kelp { get; private set; } = [];

    internal static GameMenuScene LoadSeaOfSorrow(string[] roots, CancellationToken token)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                // An instance path, a Steam library and a managed parent are all valid roots.
                foreach (var game in CandidateFolders(root))
                {
                    token.ThrowIfCancellationRequested();
                    if (!visited.Add(game)) continue;
                    var atlas = Path.Combine(game, GameDefinition.Silksong.DataDirectoryName, "StreamingAssets",
                        "aa", "StandaloneWindows64", "atlases_assets_assets", "sprites", "_atlases",
                        "menupatch.spriteatlas.bundle");
                    if (!File.Exists(atlas)) continue;
                    try
                    {
                        if (new FileInfo(atlas).Length is <= 0 or > 16 * 1024 * 1024) continue;
                        var art = UnityArtworkReader.Read(atlas, BaySprites, token, includeTextures: false);
                        try
                        {
                            if (BaySprites.All(art.ContainsKey)) return ComposeBay(atlas, art, token);
                        }
                        finally { foreach (var sprite in art.Values) sprite.Dispose(); }
                    }
                    catch (Exception ex) when (GameMenuArtwork.IsArtworkFailure(ex))
                    {
                        // A damaged or older copy must not hide the next compatible instance.
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return ComposeBay(string.Empty, null, token);
    }

    private static IEnumerable<string> CandidateFolders(string root)
    {
        if (!Directory.Exists(root)) yield break;
        InstanceDirectory.RejectReparseAncestors(root);
        yield return root;
        yield return Path.Combine(root, Path.GetFileNameWithoutExtension(GameDefinition.Silksong.ExecutableName));
        if (File.Exists(Path.Combine(root, GameDefinition.Silksong.ExecutableName))) yield break;
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden
            | FileAttributes.System, IgnoreInaccessible = true };
        foreach (var child in Directory.EnumerateDirectories(root, "*", options))
            if (File.Exists(Path.Combine(child, GameDefinition.Silksong.ExecutableName))) yield return child;
    }

    private static GameMenuScene ComposeBay(string atlas, IReadOnlyDictionary<string, SKBitmap>? art, CancellationToken token)
    {
        var scene = new GameMenuScene(GameId.Silksong, atlas) { IsSeaOfSorrow = true };
        try
        {
            token.ThrowIfCancellationRequested();
            scene.layers.Add("background.png", PaintBayWater(art?[DistantReef]));
            // Bay_Style uses the same default_mote sprite as the Hollow Knight menu.
            using var stream = AssetLoader.Open(new Uri(GameMenuArtwork.HollowKnightBundledAssetDirectory + "particle.png"));
            scene.layers.Add("particle.png", new Bitmap(stream));
            if (art is null) return scene;
            token.ThrowIfCancellationRequested();
            scene.layers.Add("foreground.png", PaintBayReef(art[Needle], art[Reef]));
            var kelp = new List<Bitmap>(Fronds.Length);
            using var blue = SKColorFilter.CreateColorMatrix([
                .32f, 0, 0, 0, 0, 0, .48f, 0, 0, .01f, 0, 0, .64f, 0, .028f, 0, 0, 0, 1, 0]);
            using var shadow = SKColorFilter.CreateBlendMode(new SKColor(0xFF020910), SKBlendMode.SrcIn);
            using var paint = new SKPaint();
            foreach (var name in Fronds)
            {
                using var sprite = new SKBitmap(art[name].Width, art[name].Height, SKColorType.Bgra8888, SKAlphaType.Premul);
                using var canvas = new SKCanvas(sprite);
                canvas.Clear(SKColors.Transparent);
                paint.ColorFilter = name == "Kelp_main_menu3" ? shadow : blue;
                canvas.DrawBitmap(art[name], 0, 0, paint);
                var bitmap = ToBitmap(sprite);
                scene.layers.Add(name, bitmap);
                kelp.Add(bitmap);
            }
            scene.Kelp = kelp;
            return scene;
        }
        catch
        {
            scene.Dispose();
            throw;
        }
    }

    private static Bitmap ToBitmap(SKBitmap bitmap) =>
        new(PixelFormat.Bgra8888, AlphaFormat.Premul, bitmap.GetPixels(),
            new PixelSize(bitmap.Width, bitmap.Height), new Vector(96, 96), bitmap.RowBytes);

    private static Bitmap PaintBayWater(SKBitmap? distant)
    {
        // The low-frequency water, distant shells and suspended silt only need painting once.
        using var water = new SKBitmap(960, 540, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(water);
        using var gradient = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, 540),
            [new(0xFF02050A), new(0xFF010509), new(0xFF071422), new(0xFF102D3A), new(0xFF1D4244)],
            [0, .36f, .66f, .91f, 1], SKShaderTileMode.Clamp);
        using var paint = new SKPaint { Shader = gradient, IsDither = true, IsAntialias = true };
        canvas.DrawPaint(paint);
        paint.Shader = null;
        if (distant is not null)
        {
            canvas.Save();
            canvas.Translate(455, 121);
            canvas.RotateDegrees(26);
            using var blur = SKImageFilter.CreateBlur(3, 3);
            paint.ImageFilter = blur;
            paint.Color = new SKColor(255, 255, 255, 78);
            canvas.DrawBitmap(distant, SKRect.Create(-420, -451, 840, 902), paint);
            paint.ImageFilter = null;
            canvas.Restore();
        }
        Haze(30, 240, 420, 82, new(0x440F213A));
        Haze(120, 277, 480, 409, new(0xBD000306));
        Haze(481, 532, 292, 126, new(0xB626504F));
        Haze(660, 500, 225, 154, new(0x9E486E59));
        Haze(915, 300, 260, 390, new(0x60000711));
        var random = new Random(1030300);
        for (var i = 0; i < 4100; i++)
        {
            var x = random.NextSingle() * 960;
            var y = 540 - random.NextSingle() * (80 + 86 * MathF.Sin(x / 285));
            var depth = random.NextSingle();
            var alpha = (byte)(Math.Clamp((y - 396) / 140, 0, 1) * (18 + 53 * depth));
            paint.Color = i % 3 == 0 ? new SKColor(158, 157, 125, alpha) : new SKColor(0, 7, 11, alpha);
            canvas.DrawCircle(x, y, .32f + 1.12f * depth * depth, paint);
        }
        return ToBitmap(water);

        void Haze(float x, float y, float rx, float ry, SKColor color)
        {
            canvas.Save();
            canvas.Translate(x, y);
            canvas.Scale(rx, ry);
            using var halo = SKShader.CreateRadialGradient(SKPoint.Empty, 1, [color, color.WithAlpha(0)], SKShaderTileMode.Clamp);
            paint.Shader = halo;
            canvas.DrawCircle(0, 0, 1, paint);
            paint.Shader = null;
            canvas.Restore();
        }
    }

    private static Bitmap PaintBayReef(SKBitmap needle, SKBitmap reef)
    {
        // Coordinates refer to the title camera at 1920 x 1080. Keep the transparent plate
        // cropped to the lower right so it can stay attached to the seabed on wide windows.
        using var plate = new SKBitmap(1000, 920, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(plate);
        canvas.Clear(SKColors.Transparent);
        canvas.Translate(-920, -160);
        using var grade = SKColorFilter.CreateColorMatrix([
            1.11f, 0, 0, 0, -.03f, 0, 1.01f, 0, 0, -.013f,
            0, 0, .88f, 0, .034f, 0, 0, 0, 1, 0]);
        using var paint = new SKPaint { ColorFilter = grade, IsAntialias = true };
        using var rock = SKImage.FromBitmap(reef);
        using var blade = SKImage.FromBitmap(needle);
        var sampling = new SKSamplingOptions(SKFilterMode.Linear);
        DrawRock(1562, 1046, 37, .86f, 188);
        canvas.DrawImage(blade, SKRect.Create(1385, 222, 171.5f, 778.75f), sampling, paint);
        DrawRock(1369, 983, 7, .97f, 255);
        DrawRock(1167, 1107, -14, .98f, 255);
        return ToBitmap(plate);

        void DrawRock(float x, float y, float angle, float scale, byte alpha)
        {
            canvas.Save();
            canvas.Translate(x, y);
            canvas.RotateDegrees(angle);
            canvas.Scale(scale);
            paint.Color = SKColors.White.WithAlpha(alpha);
            canvas.DrawImage(rock, -292, -139, sampling, paint);
            paint.Color = SKColors.White;
            canvas.Restore();
        }
    }
}

using Avalonia.Media.Imaging;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;
using SkiaSharp;

namespace Crystalfly.App.Appearance;

public sealed partial class GameMenuScene
{
    private const string HkHalo = "light_effect_v02", HkWhite = "white_light", HkVignette = "vignette_large_v01";
    private const string HkBeam = "Main_Menu_Beam", HkRay = "Main_Menu_GG_beam", HkFade = "Main_Menu_White_Fader";
    private const string HkMote = "default_mote", HkDream = "dream_particle_01", HkShade = "particle_01";
    private const string HkSmoke = "wispy_smoke_particle_effect", HkMist = "wispy_smoke_particle_abyss";
    private const string HkTendril = "infected_menu_pieces_0000_Layer-1";

    internal IReadOnlyList<Bitmap> HkDetails { get; private set; } = [];

    private readonly record struct HkSprite(string Name, uint Tint, float X, float Y, float Width, float Height,
        float Angle = 0, SKBlendMode Blend = SKBlendMode.Screen);
    private sealed record HkMenu(uint Glow, uint ParticleTint, HkSprite[] Sprites, string Particle = HkMote,
        string[]? Details = null);

    // Menu_Styles in level1, back to front. Positions are projected through the title
    // camera (24° vertical field of view) onto a 1920 x 1080 frame. Negative sizes mirror.
    private static HkMenu HkLayout(UiTheme theme) => theme switch
    {
        UiTheme.HollowKnightClassic => new(0xFF354966, 0xFFADD0FF, [
            new(HkHalo, 0xF03B4D6B, 1039, 358, 34933, 4328, -74.53f),
            new(HkVignette, 0xFFFFFFFF, 901, 737, 11185, 7992, -39.57f)]),
        UiTheme.HiddenDreams => new(0xFF794C89, 0xFFEE75EA, [
            new(HkHalo, 0xF08C5E96, 1143, 118, 27109, 3033, -74.53f),
            new(HkVignette, 0xFFFFFFFF, 901, 742, 13613, 7070, 3)], Details: [HkDream]),
        UiTheme.GrimmTroupe => new(0xFF92222A, 0xFFFF6969, [
            new(HkHalo, 0x72CC2929, 1008, 1570, 4382, 9850, -50.22f, SKBlendMode.SrcOver),
            new(HkHalo, 0x42D94141, 1005, 482, 13691, 1385, -50.22f),
            new(HkVignette, 0xFFFFFFFF, 901, 807, 13613, 8977),
            new(HkHalo, 0xB8F54646, 813, 1528, 1981, 9339, -85.46f)], "ember_particle"),
        UiTheme.Lifeblood => new(0xFF1A668E, 0xFF5FA9FF, [
            new(HkBeam, 0x7B81A0EA, 775, 1740, -765, -2333, .55f),
            new(HkBeam, 0x7B81A0EA, 1087, 1916, 1003, -2525, .55f),
            new(HkHalo, 0xF0206689, 1143, 118, 25073, 3033, -74.53f),
            new(HkVignette, 0xFFFFFFFF, 901, 737, 11185, 6001, -90.64f),
            new(HkHalo, 0xF0408FB6, 920, 1384, 2891, 3362, -83.68f)]),
        UiTheme.Godmaster => new(0xFFBE8041, 0xFFFFCA8B, [
            new(HkRay, 0xBBFFECCA, 1190, -805, -178, 4093, -7.4f),
            new(HkRay, 0xBBFFECCA, 1196, -842, -183, 4205, -7.4f),
            new(HkRay, 0xBBFFECCA, 971, -296, -171, 5962, -.3f),
            new(HkRay, 0xBBFFECCA, 1100, -640, -188, 4599, -3.5f),
            new(HkRay, 0xBBFFECCA, 1050, -772, -188, 4599, -3.5f),
            new(HkRay, 0xBBFFECCA, 869, -288, -120, 4551, 1.6f),
            new(HkRay, 0xBBFFECCA, 594, -279, -181, 4808, 5.2f),
            new(HkRay, 0x91FFECCA, 655, -821, 203, 3394, 9.7f),
            new(HkRay, 0x91FFECCA, 645, -864, 210, 3503, 9.7f),
            new(HkRay, 0xBBFFECCA, 758, -181, -152, 4767, 2.8f),
            new(HkRay, 0x91FFECCA, 761, -739, 226, 3853, 4.1f),
            new(HkRay, 0x91FFECCA, 820, -850, 226, 3853, 4.1f),
            new(HkRay, 0x91FFECCA, 1386, -474, 218, 4073, -8.7f),
            new(HkRay, 0x91FFECCA, 1189, -447, 190, 4121, -5.1f),
            new(HkRay, 0x91FFECCA, 648, -1018, 173, 7546, 8.3f),
            new(HkWhite, 0x80905A15, 1012, 672, 3254, 3258, -74.53f, SKBlendMode.SrcOver),
            new(HkVignette, 0xFFFFFFFF, 1003, 299, 14298, 9998, -84.48f),
            new(HkWhite, 0x9BFFAE47, 984, -107, 1948, 2156, -83.92f),
            new(HkWhite, 0x58FFAE47, 985, -138, 4059, 7502, -83.92f)], Details: ["GG_title_BG2"]),
        UiTheme.Infected => new(0xFFB34B0E, 0xFFFF881F, [
            new("infected_menu_pieces_0001_Layer-0", 0xADFFFFFF, 979, 561, 1611, 1170),
            new(HkTendril, 0xFFFFFFFF, 1376, 784, 200, 1133, -162.27f, SKBlendMode.SrcOver),
            new(HkTendril, 0xFFFFFFFF, 602, 650, 267, 1517, 14.08f, SKBlendMode.SrcOver),
            new(HkVignette, 0xFFFFFFFF, 929, 644, 7189, 6622, -82)], Details: [HkSmoke]),
        UiTheme.Void => new(0xFF5E5E62, 0xFF000000, [
            new(HkFade, 0xF07A7A7A, 1060, 317, 8029, 2682, -74.53f),
            new(HkVignette, 0xFFFFFFFF, 925, 454, 6353, 5137, -84.94f)], HkShade, [HkMist]),
        UiTheme.SteelSoul => new(0xFF6E7176, 0xFFBFBFBF, [
            new("steel_symbol", 0xFF636363, 941, 582, 908, 904),
            new(HkFade, 0xA59C9C9C, 1055, 322, 4105, 5934, -74.53f),
            new(HkVignette, 0xFFFFFFFF, 956, 590, 5857, 4273, -55.54f),
            new("steel_symbol_glow", 0x47BBBBBB, 941, 589, 897, 894),
            new(HkBeam, 0x87B4B4B4, 1703, -244, 889, 2980, 31.3f),
            new(HkBeam, 0x48B4B4B4, 2344, -917, -1323, 3831, 33)]),
        UiTheme.EternalOrdeal => new(0xFF845325, 0xFFFFCD74, [
            new(HkHalo, 0xF07A4B21, 1003, 714, 9262, 4688, -74.53f),
            new(HkHalo, 0xF05A3514, 1004, 717, 9431, 5588, -74.53f),
            new(HkBeam, 0xAEFFBC80, 565, -355, 667, 2774, -20.4f),
            new(HkBeam, 0xAEFFBC80, 813, -539, -770, 2113, -20.4f),
            new(HkBeam, 0xAEFFBC80, 816, -500, -778, 2136, -20.4f),
            new("Zote_BG_statue", 0xFFFFFFFF, 997, 743, 750, 1318, 0, SKBlendMode.SrcOver),
            new(HkBeam, 0xAEFFBC80, 804, -585, -841, 2310, -20.4f),
            new(HkHalo, 0x9D633A15, 1172, 193, 28833, 3488, -74.53f, SKBlendMode.SrcOver),
            new(HkHalo, 0xF09B5A1E, 784, 341, 4418, 3623, -106),
            new(HkVignette, 0xFFFFFFFF, 892, 927, 15616, 9675, -107.6f),
            new("caustic_small_000", 0xAAD9BC70, 1379, 2280, 4294, 3912, -26.2f)],
            Details: ["Waterfall_base0000", "Waterfall_base0004", "Waterfall_base0008",
                "Waterfall_base0012", "Waterfall_base0016", "Waterfall_base0018"]),
        _ => throw new ArgumentOutOfRangeException(nameof(theme))
    };

    internal static GameMenuScene LoadHollowKnightStyle(UiTheme theme, string[] roots, CancellationToken token)
    {
        var menu = HkLayout(theme);
        var sources = menu.Sprites.Select(s => s.Name).Append(menu.Particle).Concat(menu.Details ?? [])
            .Distinct(StringComparer.Ordinal).GroupBy(name => name switch
            {
                HkHalo or HkVignette or HkWhite or HkMote or HkDream or HkMist or HkShade or HkSmoke => "resources.assets",
                _ => "sharedassets1.assets"
            }).OrderByDescending(group => group.Key == "sharedassets1.assets").ToArray();
        foreach (var root in CandidateGameFolders(roots, GameId.HollowKnight, token))
        {
            var art = new Dictionary<string, SKBitmap>(StringComparer.Ordinal);
            var folder = Path.Combine(root, GameDefinition.HollowKnight.DataDirectoryName);
            try
            {
                foreach (var source in sources)
                {
                    token.ThrowIfCancellationRequested();
                    var path = Path.Combine(folder, source.Key);
                    if (!File.Exists(path) || new FileInfo(path).Length is <= 0 or > 128 * 1024 * 1024) break;
                    foreach (var pair in UnityArtworkReader.Read(path, source, token)) art.Add(pair.Key, pair.Value);
                    if (!source.All(art.ContainsKey)) break;
                }
                if (sources.All(group => group.All(art.ContainsKey)))
                    return HkCompose(theme, menu, Path.Combine(folder, sources[0].Key), art, token);
            }
            catch (Exception ex) when (GameMenuArtwork.IsArtworkFailure(ex))
            {
                // A damaged or incompatible installation must not hide a working one.
            }
            finally { foreach (var bitmap in art.Values) bitmap.Dispose(); }
        }
        return HkCompose(theme, menu, string.Empty, null, token);
    }

    private static GameMenuScene HkCompose(UiTheme theme, HkMenu menu, string path,
        IReadOnlyDictionary<string, SKBitmap>? art, CancellationToken token)
    {
        var scene = new GameMenuScene(GameId.HollowKnight, path) { Style = theme };
        try
        {
            token.ThrowIfCancellationRequested();
            scene.layers.Add("background.png", HkBackground(theme, menu, art, token));
            scene.layers.Add("particle.png", HkFrame(art?[menu.Particle], menu.ParticleTint));
            if (art is null || menu.Details is null) return scene;
            var details = new List<Bitmap>();
            foreach (var name in menu.Details)
            {
                var count = name switch { HkDream => 3, HkSmoke or HkMist => 5, _ => 1 };
                var color = name switch { HkDream => menu.ParticleTint, HkSmoke => 0xFFA95824, _ => 0xFFFFFFFF };
                for (var i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var frame = HkFrame(art[name], color, i, count);
                    scene.layers.Add($"hk-{details.Count}", frame);
                    details.Add(frame);
                }
            }
            scene.HkDetails = details;
            return scene;
        }
        catch
        {
            scene.Dispose();
            throw;
        }
    }

    private static Bitmap HkBackground(UiTheme theme, HkMenu menu, IReadOnlyDictionary<string, SKBitmap>? art,
        CancellationToken token)
    {
        using var background = new SKBitmap(1280, 720, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(background);
        using var paint = new SKPaint { IsAntialias = true, IsDither = true };
        canvas.Clear(SKColors.Black);
        canvas.Scale(1280f / 1920);
        if (art is null)
        {
            var y = theme switch
            {
                UiTheme.GrimmTroupe or UiTheme.Lifeblood => 1000,
                UiTheme.Godmaster or UiTheme.HiddenDreams => 80,
                _ => 500
            };
            using var glow = SKShader.CreateRadialGradient(new SKPoint(960, y), 1200,
                [new SKColor(menu.Glow), new SKColor(0xFF050508)], SKShaderTileMode.Clamp);
            paint.Shader = glow;
            canvas.DrawPaint(paint);
            return ToBitmap(background);
        }
        var sampling = new SKSamplingOptions(SKFilterMode.Linear);
        foreach (var sprite in menu.Sprites)
        {
            token.ThrowIfCancellationRequested();
            using var image = SKImage.FromBitmap(art[sprite.Name]);
            using var tint = SKColorFilter.CreateBlendMode(new SKColor(sprite.Tint), SKBlendMode.Modulate);
            paint.ColorFilter = tint;
            paint.BlendMode = sprite.Name switch
            {
                HkVignette or HkRay => SKBlendMode.SrcOver,
                _ => sprite.Blend
            };
            canvas.Save();
            canvas.Translate(sprite.X, sprite.Y);
            canvas.RotateDegrees(sprite.Angle);
            canvas.Scale(sprite.Width, sprite.Height);
            // Apply the sprite pivot and the transparent margins trimmed by Unity.
            var rect = sprite.Name switch
            {
                HkBeam => new SKRect(-.5f, 0, .5f, 1),
                HkHalo => SKRect.Create(-62f / 128, -54.5f / 121, 120f / 128, 106f / 121),
                HkFade => SKRect.Create(-103f / 250, -91f / 222, 200f / 250, 169f / 222),
                "steel_symbol_glow" => SKRect.Create(-106.5f / 269, -.5f, 240f / 269, 246f / 268),
                _ => new SKRect(-.5f, -.5f, .5f, .5f)
            };
            canvas.DrawImage(image, rect, sampling, paint);
            canvas.Restore();
        }
        return ToBitmap(background);
    }

    private static Bitmap HkFrame(SKBitmap? strip, uint color, int index = 0, int count = 1)
    {
        var height = (strip?.Height ?? 32) / count;
        using var frame = new SKBitmap(strip?.Width ?? 32, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(frame);
        using var paint = new SKPaint();
        canvas.Clear(SKColors.Transparent);
        if (strip is null)
        {
            var tint = new SKColor(color);
            using var dot = SKShader.CreateRadialGradient(new SKPoint(16, 16), 16,
                [tint, tint.WithAlpha(0)], SKShaderTileMode.Clamp);
            paint.Shader = dot;
            canvas.DrawPaint(paint);
        }
        else
        {
            using var tint = SKColorFilter.CreateBlendMode(new SKColor(color), SKBlendMode.Modulate);
            paint.ColorFilter = tint;
            canvas.DrawBitmap(strip, 0, -(index * strip.Height / count), paint);
        }
        return ToBitmap(frame);
    }
}

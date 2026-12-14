using Avalonia.Media.Imaging;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;
using SkiaSharp;

namespace Crystalfly.App.Appearance;

public sealed partial class GameMenuScene
{
    // The Menu_Styles sprite centres and sizes are projected through the 24° title camera
    // at 1920 x 1080. Signed dimensions preserve the reflections used by the original scene.
    private readonly record struct SsSprite(string Name, float X, float Y, float Width, float Height,
        float Rotation = 0, float Tint = 1, byte Alpha = 255);

    private sealed record SsStage(uint Night, uint Haze, uint Mote, SsSprite[] Back, SsSprite[] Front);

    private const string SsNeedle = "Curse_dark_needle";
    private const string SsSurface = "Hornet_title_screen_surface";
    private static readonly string[] SsGrassNames =
        Enumerable.Range(0, 35).Select(i => FormattableString.Invariant($"Main_Menu_Surface_Grass{i:0000}")).ToArray();
    internal IReadOnlyList<Bitmap> SsGrass { get; private set; } = [];

    private static SsStage SsLayout(UiTheme theme) => theme switch
    {
        UiTheme.SilksongSong => new(0xFF070609, 0xFF977140, 0xFFFFEDB3,
        [
            new("city_bg_tiny_menu", 1220, 759, 1120, 822, Tint: .52f),
            new("Song_bg_windows", 949, 780, 633, 1577, Tint: .34f),
            new("Song_bg_windows", 1487, 780, 622, 1580, Tint: .34f)
        ],
        [
            new("Song_mid", 1887, 1137, -699, 167, 23, .51f),
            new("Song_mid", 1585, 1093, -702, 168, 19, .51f),
            new(SsNeedle, 1516, 666, 183, 857),
            new("Song_mid", 1420, 1048, 760, 182),
            new("Song_FG", 1610, 992, 114, 351, 10.4f, .59f)
        ]),
        UiTheme.SilksongCradle => new(0xFF06070E, 0xFF596788, 0xFFDEEBFF,
        [
            new("cradle_MID_BG", 1750, 914, -988, 712, -107, .2f),
            new("cradle_MID_BG", 1396, 1118, -692, 418, -52, .48f),
            new("cradle_MID_BG", 1773, 903, 650, 419, -5, .73f),
            new("cradle_MID_BG", 1485, 1174, 654, 422, 11, .56f),
            new("cradle_MID_BG", 2171, 668, -569, 410, -91, .65f),
            new("cradle_MID_BG", 2032, 962, -763, 434, -63, .73f)
        ],
        [
            new("cradle_needle", 1473, 667, 297, 874),
            new("cradle_MID", 1517, 1033, 1168, 217, -3.7f),
            new("cradle_MID_BG", 2102, 916, -649, 468, -80),
            new("cradle_MID", 1856, 1139, -1104, 235, -8)
        ]),
        UiTheme.SilksongAbyss => new(0xFF030409, 0xFF414658, 0xFF000104,
        [
            new("Abyss_FOG", 1160, 705, 2577, -1105, -23, .24f, 104),
            new("Abyss_FOG", 1046, 861, 1197, -1085, -40, .23f, 140),
            new("Abyss_BG_Far", 1952, 957, 1093, 444, -3, .31f),
            new("Abyss_BG_Far", 1296, 1138, 1094, 444, 1, .2f),
            new("Abyss_BG_Far", 2211, 883, 1197, 486, -41, .24f)
        ],
        [
            new("Abyss_MID_BG", 1905, 1102, 574, 153, 2.4f),
            new(SsNeedle, 1516, 660, 183, 857),
            new("Abyss_Needle_Vine", 1482, 679, 188, 755, -.4f),
            new("Abyss_MID", 1414, 1055, 644, 173),
            new("Abyss_FOG", 1407, 1153, 1999, -1072, -30, .37f, 135),
            new("Abyss_MID", 1548, 1169, -671, 180, 16, .58f)
        ]),
        UiTheme.SilksongCursed => new(0xFF030707, 0xFF526453, 0xFFD3EBBB,
        [
            new("Curse_BG_far", 1489, 929, 348, 294, Tint: .46f),
            new("Curse_BG", 2083, 192, 633, 800, -22),
            new("Curse_BG", 1909, 912, 736, 930, 3.2f, .17f),
            new("Curse_BG", 1870, 814, 739, 933),
            new("Curse_BEAM", 1694, 324, -510, 1836, 9.7f, Alpha: 116),
            new("Curse_MID", 1572, 1118, -839, 461, -70.6f, .6f)
        ],
        [
            new(SsNeedle, 1516, 673, 183, 857),
            new("Curse_MID_left", 972, 1158, 307, 148),
            new("Curse_MID", 1676, 898, 834, 491),
            new("Curse_FG3", 1930, 987, 463, 660, -18),
            new("Curse_BEAM", 1446, 554, 493, 1515, 5.1f, Alpha: 169),
            new("Curse_FG2", 1890, 814, 673, 744),
            new("Curse_FG3", 2028, 821, 480, 685)
        ]),
        UiTheme.SilksongSurface => new(0xFF03070F, 0xFF57799D, 0xFFD5EDFF,
        [
            new("Surface_Far_BG1", 2106, 583, 638, 641, 13.5f, .29f),
            new("Surface_Far_BG1", 1569, 932, 643, 646, 19, .29f),
            new("Surface_Far_BG2", 1901, 982, 583, 622, -1.5f, .29f),
            new("Surface_Far_BG1", 2088, 980, -745, 720, -113, .67f),
            new(SsGrassNames[21], 1758, 833, -84, 193, 23.5f, .75f),
            new(SsGrassNames[28], 1695, 843, -38, 130, 23.5f, .75f),
            new(SsSurface, 1983, 1072, -604, 243, 9, .41f),
            new("Surface_Mid_BG3", 1682, 991, 522, 330, 13.5f, .43f),
            new("Surface_Mid_BG4", 1967, 1078, 185, 189, 4.6f, .43f),
            new(SsSurface, 1390, 1160, -687, 280, -37.5f, .41f),
            new("Surface_Mid_BG5", 1834, 1132, 486, 220, 19, .62f)
        ],
        [
            new(SsSurface, 1658, 1109, -513, 181, 17, .57f),
            new(SsNeedle, 1516, 660, 183, 857),
            new(SsSurface, 1370, 1057, 562, 189),
            new("Surface_Mid_BG3", 1584, 1213, 412, 261, 10, .69f)
        ]),
        UiTheme.SilksongSteel => new(0xFF060608, 0xFF69666B, 0xFFEDEBF4,
        [
            new("SS_BG", 1329, 615, 1692, 1183, -6.7f, .44f, 135),
            new("SS_MID", 2045, 981, -938, 294, -1, .13f)
        ],
        [
            new("SS_MID_BG", 1376, 1072, 1067, 133),
            new("Hornet_title_screen_boneforest_0003_hornet_needle", 1516, 660, 183, 848, Tint: 1.6f),
            new("SS_MID", 1394, 1043, 706, 194)
        ]),
        _ => throw new ArgumentOutOfRangeException(nameof(theme))
    };

    internal static GameMenuScene LoadSilksongStyle(UiTheme theme, string[] roots, CancellationToken token)
    {
        var stage = SsLayout(theme);
        var names = stage.Back.Concat(stage.Front).Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        if (theme == UiTheme.SilksongSurface) names.UnionWith(SsGrassNames);
        foreach (var root in CandidateGameFolders(roots, GameId.Silksong, token))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var atlas = Path.Combine(root, GameDefinition.Silksong.DataDirectoryName, "StreamingAssets",
                    "aa", "StandaloneWindows64", "atlases_assets_assets", "sprites", "_atlases", "menu.spriteatlas.bundle");
                if (!File.Exists(atlas) || new FileInfo(atlas).Length is <= 0 or > 16 * 1024 * 1024) continue;
                var art = UnityArtworkReader.Read(atlas, names, token, includeTextures: false);
                try
                {
                    if (names.All(art.ContainsKey)) return SsCompose(theme, stage, atlas, art, token);
                }
                finally { foreach (var sprite in art.Values) sprite.Dispose(); }
            }
            catch (Exception ex) when (GameMenuArtwork.IsArtworkFailure(ex))
            {
                // Other registered installations may have a compatible copy.
            }
        }
        return SsCompose(theme, stage, string.Empty, null, token);
    }

    private static GameMenuScene SsCompose(UiTheme theme, SsStage stage, string path,
        IReadOnlyDictionary<string, SKBitmap>? art, CancellationToken token)
    {
        var scene = new GameMenuScene(GameId.Silksong, path) { Style = theme };
        try
        {
            token.ThrowIfCancellationRequested();
            scene.layers.Add("background.png", SsBackground(theme, stage, art, token));
            scene.layers.Add("particle.png", SsMote(new SKColor(stage.Mote)));
            if (art is null) return scene;
            // The clear portion to the left of the needle does not need a full-size texture.
            using var plate = new SKBitmap(1200, 1080, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var canvas = new SKCanvas(plate);
            canvas.Clear(SKColors.Transparent);
            canvas.Translate(-720, 0);
            SsPaintSprites(canvas, stage.Front, art, token);
            scene.layers.Add("foreground.png", ToBitmap(plate));
            if (theme == UiTheme.SilksongSurface)
            {
                var frames = new List<Bitmap>(SsGrassNames.Length);
                foreach (var name in SsGrassNames)
                {
                    token.ThrowIfCancellationRequested();
                    var source = art[name];
                    using var image = new SKBitmap(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
                    using var frame = new SKCanvas(image);
                    frame.Clear(SKColors.Transparent);
                    frame.DrawBitmap(source, 0, 0);
                    var bitmap = ToBitmap(image);
                    scene.layers.Add(name, bitmap);
                    frames.Add(bitmap);
                }
                scene.SsGrass = frames;
            }
            return scene;
        }
        catch
        {
            scene.Dispose();
            throw;
        }
    }

    private static void SsPaintSprites(SKCanvas canvas, SsSprite[] sprites,
        IReadOnlyDictionary<string, SKBitmap> art, CancellationToken token)
    {
        using var paint = new SKPaint { IsAntialias = true };
        var sampling = new SKSamplingOptions(SKFilterMode.Linear);
        foreach (var sprite in sprites)
        {
            token.ThrowIfCancellationRequested();
            var t = sprite.Tint;
            using var filter = t == 1 ? null : SKColorFilter.CreateColorMatrix([
                t, 0, 0, 0, 0, 0, t, 0, 0, 0, 0, 0, t, 0, 0, 0, 0, 0, 1, 0]);
            paint.ColorFilter = filter;
            paint.Color = SKColors.White.WithAlpha(sprite.Alpha);
            canvas.Save();
            canvas.Translate(sprite.X, sprite.Y);
            canvas.RotateDegrees(sprite.Rotation);
            canvas.Scale(sprite.Width, sprite.Height);
            using var image = SKImage.FromBitmap(art[sprite.Name]);
            canvas.DrawImage(image, new SKRect(-.5f, -.5f, .5f, .5f), sampling, paint);
            canvas.Restore();
        }
    }

    private static Bitmap SsBackground(UiTheme theme, SsStage stage, IReadOnlyDictionary<string, SKBitmap>? art,
        CancellationToken token)
    {
        using var background = new SKBitmap(960, 540, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(background);
        canvas.Clear(new SKColor(stage.Night));
        canvas.Scale(.5f);
        using var paint = new SKPaint { IsAntialias = true, IsDither = true };
        var haze = new SKColor(stage.Haze);
        // The Song windows use black mattes in the title scene.
        if (theme == UiTheme.SilksongSong && art is not null) canvas.Clear(SKColors.Black);
        else Glow(1420, 845, 1390, 820, 0, haze.WithAlpha(126));
        if (art is not null) SsPaintSprites(canvas, stage.Back, art, token);
        switch (theme)
        {
            case UiTheme.SilksongSong:
                Glow(1558, 37, 310, 1640, 20, haze.WithAlpha(139));
                Glow(1640, -180, 104, 1350, 20, new SKColor(0x67FFE8AD));
                Glow(1420, 535, 152, 850, 20, new SKColor(0x38FFD998));
                break;
            case UiTheme.SilksongCradle:
                Glow(808, -340, 1120, 1010, -15, haze.WithAlpha(107));
                Glow(1620, 994, 1080, 235, -15, haze.WithAlpha(124));
                break;
            case UiTheme.SilksongAbyss:
                Glow(1160, 1250, 1730, 520, -11, new SKColor(0x99606776));
                Glow(1370, 1060, 910, 210, -12, haze.WithAlpha(138));
                break;
            case UiTheme.SilksongCursed:
                Glow(1350, 1020, 1230, 330, -23, haze.WithAlpha(150));
                Glow(1500, 380, 240, 1120, 9, new SKColor(0x34BAD391));
                break;
            case UiTheme.SilksongSurface:
                Glow(1510, 1080, 1570, 420, -4, haze.WithAlpha(143));
                Glow(1220, 970, 1310, 125, -6, new SKColor(0x527DA2C2));
                Glow(1250, 1120, 1140, 186, -13, new SKColor(0x698DB1D5));
                break;
            case UiTheme.SilksongSteel:
                Glow(1470, 630, 279, 1270, 27, haze.WithAlpha(120));
                Glow(1550, 460, 95, 1030, 27, new SKColor(0x3CC7C4CB));
                Glow(1560, 1230, 1450, 470, -14, haze.WithAlpha(156));
                break;
        }
        Glow(230, 585, 1050, 1200, 0, new SKColor(0xB8000000));
        return ToBitmap(background);

        void Glow(float x, float y, float width, float height, float angle, SKColor color)
        {
            canvas.Save();
            canvas.Translate(x, y);
            canvas.RotateDegrees(angle);
            canvas.Scale(width, height);
            using var gradient = SKShader.CreateRadialGradient(SKPoint.Empty, 1,
                [color, color.WithAlpha((byte)(color.Alpha * .49)), color.WithAlpha(0)], [0, .35f, 1], SKShaderTileMode.Clamp);
            paint.Shader = gradient;
            canvas.DrawCircle(0, 0, 1, paint);
            canvas.Restore();
        }
    }

    private static Bitmap SsMote(SKColor color)
    {
        using var mote = new SKBitmap(48, 48, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(mote);
        using var gradient = SKShader.CreateRadialGradient(new SKPoint(24, 24), 24,
            [color, color.WithAlpha(193), color.WithAlpha(43), color.WithAlpha(0)], [0, .14f, .33f, 1], SKShaderTileMode.Clamp);
        using var paint = new SKPaint { Shader = gradient };
        canvas.Clear(SKColors.Transparent);
        canvas.DrawPaint(paint);
        return ToBitmap(mote);
    }
}

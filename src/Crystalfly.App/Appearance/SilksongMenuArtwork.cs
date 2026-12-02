using System.Numerics;
using System.Runtime.InteropServices;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using SkiaSharp;

namespace Crystalfly.App.Appearance;

internal static class SilksongMenuArtwork
{
    private const int Width = 1920;
    private const int Height = 1080;
    private const string BundleDirectory = "StreamingAssets/aa/StandaloneWindows64";
    private static readonly string[] RelativeSources =
    [
        "scenes_scenes_scenes/menu_title.bundle",
        "atlases_assets_assets/sprites/_atlases/menu.spriteatlas.bundle",
        "atlases_assets_assets/sprites/_atlases/vignette.spriteatlas.bundle",
        "textures_assets_areadocks.bundle",
        "textures_assets_areabone.bundle"
    ];
    private static readonly string[][] SpriteNames =
    [
        [],
        ["Hornet_title_screen_boneforest_0000_bone_cliff_01", "Hornet_title_screen_boneforest_0000_bone_cliff_01_second",
            "Hornet_title_screen_boneforest_0001_bone_cliff_02", "Hornet_title_screen_boneforest_0003_hornet_needle"],
        ["controller_dialogue_vignette"],
        ["Lava_glow"],
        ["ember_particle"]
    ];

    private sealed record Sprite(string Name, SKBitmap Bitmap, float Width, float Height, float PixelsPerUnit,
        Vector2 Pivot, Vector2 CropOffset, Vector2 CropSize);
    private sealed record SceneObject(string Name, bool Active, long[] Components);
    private sealed record Transform(long Parent, Matrix4x4 Local);
    private sealed record Artwork(Sprite Sprite, Matrix4x4 World, SKColorF Color, bool FlipX, bool FlipY, int Layer);
    private sealed record CurvePoint(float Time, float Value, float InSlope, float OutSlope);
    private sealed record Grade(float Saturation, CurvePoint[] Red, CurvePoint[] Green, CurvePoint[] Blue);

    public static IReadOnlyList<string> SourceFiles(string dataDirectory) =>
        RelativeSources.Select(relative => Path.GetFullPath(Path.Combine(dataDirectory, BundleDirectory, relative))).ToArray();

    public static bool Render(string dataDirectory, string destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var sources = SourceFiles(dataDirectory);
        if (sources.Any(source => !File.Exists(source))) return false;

        var manager = new AssetsManager();
        var bitmaps = new List<SKBitmap>();
        try
        {
            using var schema = typeof(SilksongMenuArtwork).Assembly.GetManifestResourceStream("Crystalfly.SaveArt.ClassDatabase")!;
            manager.LoadClassPackage(schema);
            var sceneBundle = manager.LoadBundleFile(sources[0], true);
            // A scene bundle also has a preload table and shared assets; index 2 is the actual scene.
            var scene = manager.LoadAssetsFileFromBundle(sceneBundle, 2, false);
            UnityArtworkReader.LoadSchema(manager, scene);
            var objects = new Dictionary<long, SceneObject>();
            var transforms = new Dictionary<long, Transform>();
            var objectTransforms = new Dictionary<long, long>();
            foreach (var info in scene.file.GetAssetsOfType(AssetClassID.GameObject))
            {
                token.ThrowIfCancellationRequested();
                var field = manager.GetBaseField(scene, info);
                objects.Add(info.PathId, new(field["m_Name"].AsString, field["m_IsActive"].AsBool,
                    field["m_Component"]["Array"].Children.Select(component => LocalId(component["component"])).ToArray()));
            }
            foreach (var info in scene.file.GetAssetsOfType(AssetClassID.Transform))
            {
                token.ThrowIfCancellationRequested();
                var field = manager.GetBaseField(scene, info);
                var rotation = field["m_LocalRotation"];
                var matrix = Matrix4x4.CreateScale(Vector(field["m_LocalScale"]))
                    * Matrix4x4.CreateFromQuaternion(new(rotation["x"].AsFloat, rotation["y"].AsFloat,
                        rotation["z"].AsFloat, rotation["w"].AsFloat))
                    * Matrix4x4.CreateTranslation(Vector(field["m_LocalPosition"]));
                transforms.Add(info.PathId, new(LocalId(field["m_Father"]), matrix));
                objectTransforms.Add(LocalId(field["m_GameObject"]), info.PathId);
            }

            var stylesObject = objects.Single(pair => pair.Value.Name == "Menu_Styles").Value;
            var styles = stylesObject.Components.Select(id => manager.GetBaseField(scene, id))
                .Single(field => !field["Styles"].IsDummy);
            var defaultIndex = styles["StyleDefault"]["StyleIndex"].AsInt;
            var entries = styles["Styles"]["Array"].Children;
            if (defaultIndex < 0 || defaultIndex >= entries.Count) return false;
            var style = entries[defaultIndex];
            if (style["DisplayName"].AsString != "UI_MENU_STYLE_HORNET") return false;
            var rootObject = LocalId(style["StyleObject"]);
            if (objects[rootObject].Name != "Hornet_Style") return false;
            var rootTransform = objectTransforms[rootObject];
            // These objects use Sprites-Default, so the menu's ambient light does not tint them.
            var correction = style["CameraColorCorrection"];
            var grade = new Grade(correction["Saturation"].AsFloat, ReadCurve(correction["RedChannel"]),
                ReadCurve(correction["GreenChannel"]), ReadCurve(correction["BlueChannel"]));

            var sprites = new Dictionary<(string Source, long Id), Sprite>();
            for (var index = 1; index < sources.Count - 1; index++)
            {
                token.ThrowIfCancellationRequested();
                var images = UnityArtworkReader.Read(sources[index], SpriteNames[index], token);
                bitmaps.AddRange(images.Values);
                if (images.Count != SpriteNames[index].Length) return false;
                var bundle = manager.LoadBundleFile(sources[index], true);
                var asset = manager.LoadAssetsFileFromBundle(bundle, 0, false);
                UnityArtworkReader.LoadSchema(manager, asset);
                var sourceName = bundle.file.BlockAndDirInfo.DirectoryInfos[0].Name;
                var atlases = new Dictionary<long, AssetTypeValueField>();
                foreach (var info in asset.file.GetAssetsOfType(AssetClassID.Sprite))
                {
                    var name = AssetHelper.GetAssetNameFast(asset.file, manager.ClassDatabase, info);
                    if (!images.TryGetValue(name, out var bitmap)) continue;
                    var field = manager.GetBaseField(asset, info);
                    var render = UnityArtworkReader.SpriteRender(manager, asset, field, atlases);
                    if (render is null) return false;
                    var rect = field["m_Rect"];
                    var crop = render["textureRect"];
                    sprites.Add((sourceName, info.PathId), new(name, bitmap, rect["width"].AsFloat, rect["height"].AsFloat,
                        field["m_PixelsToUnits"].AsFloat, Vector2(field["m_Pivot"]), Vector2(render["textureRectOffset"]),
                        new(crop["width"].AsFloat, crop["height"].AsFloat)));
                }
            }

            var worldTransforms = new Dictionary<long, Matrix4x4>();
            var transformObjects = objectTransforms.ToDictionary(pair => pair.Value, pair => objects[pair.Key]);
            Matrix4x4 World(long id, int depth = 0)
            {
                if (depth > 128) throw new InvalidDataException("Menu transform hierarchy is cyclic or too deep.");
                if (worldTransforms.TryGetValue(id, out var value)) return value;
                var transform = transforms[id];
                value = transform.Parent == 0 ? transform.Local : transform.Local * World(transform.Parent, depth + 1);
                worldTransforms.Add(id, value);
                return value;
            }

            bool InStyle(long id)
            {
                var depth = 0;
                for (var current = id; current != 0 && depth++ <= 128;)
                {
                    // Menu_Styles activates its selected root, which is inactive in the serialized scene.
                    if (current == rootTransform) return true;
                    if (!transforms.TryGetValue(current, out var transform)) return false;
                    if (!transformObjects[current].Active) return false;
                    current = transform.Parent;
                }
                return false;
            }

            var camera = objects.Single(pair => pair.Value.Name == "tk2dCamera");
            var cameraField = camera.Value.Components.Select(id => (Info: scene.file.GetAssetInfo(id), Id: id))
                .Single(component => component.Info.TypeId == (int)AssetClassID.Camera);
            var fieldOfView = manager.GetBaseField(scene, cameraField.Id)["field of view"].AsFloat;
            var cameraPosition = World(objectTransforms[camera.Key]).Translation;
            if (fieldOfView is <= 0 or >= 180) return false;
            var focalLength = Height / (2 * MathF.Tan(fieldOfView * MathF.PI / 360));
            var artwork = new List<Artwork>();
            foreach (var pair in objects)
            {
                if (!objectTransforms.TryGetValue(pair.Key, out var transformId) || !InStyle(transformId)) continue;
                foreach (var component in pair.Value.Components)
                {
                    var info = scene.file.GetAssetInfo(component);
                    if (info.TypeId != (int)AssetClassID.SpriteRenderer) continue;
                    var field = manager.GetBaseField(scene, info);
                    if (!field["m_Enabled"].AsBool) continue;
                    var color = field["m_Color"];
                    if (color["a"].AsFloat <= 0) continue;
                    var reference = field["m_Sprite"];
                    var fileId = reference["m_FileID"].AsInt;
                    if (fileId <= 0 || fileId > scene.file.Metadata.Externals.Count) return false;
                    var sourceName = scene.file.Metadata.Externals[fileId - 1].PathName.Split('/')[^1];
                    if (!sprites.TryGetValue((sourceName, reference["m_PathID"].AsLong), out var sprite)) return false;
                    var layer = pair.Value.Name is "Lava_glow (2)" or "Lava_glow (3)" ? 2
                        : sprite.Name.StartsWith("Hornet_title_screen_", StringComparison.Ordinal) || pair.Value.Name == "Lava_glow (1)" ? 1 : 0;
                    artwork.Add(new(sprite, World(transformId), new(color["r"].AsFloat, color["g"].AsFloat,
                        color["b"].AsFloat, color["a"].AsFloat), field["m_FlipX"].AsBool, field["m_FlipY"].AsBool, layer));
                }
            }
            if (!artwork.Any(item => item.Layer == 0 && item.Sprite.Name == "Lava_glow")
                || !artwork.Any(item => item.Sprite.Name.EndsWith("_hornet_needle", StringComparison.Ordinal))) return false;

            using var background = NewBitmap();
            using var foreground = NewBitmap();
            using var light = NewBitmap();
            SKBitmap[] layers = [background, foreground, light];
            for (var layer = 0; layer < layers.Length; layer++)
            {
                using var canvas = new SKCanvas(layers[layer]);
                canvas.Clear(layer == 0 ? SKColors.Black : SKColors.Transparent);
                foreach (var item in artwork.Where(item => item.Layer == layer).OrderByDescending(item => item.World.Translation.Z))
                {
                    token.ThrowIfCancellationRequested();
                    Draw(canvas, item, cameraPosition, focalLength);
                }
            }

            using var composite = background.Copy();
            using var correctedBackground = Correct(composite, grade, token);
            Write(correctedBackground, Path.Combine(destination, "background.png"), token);
            for (var index = 1; index < layers.Length; index++)
            {
                using var previous = composite.Copy();
                using (var canvas = new SKCanvas(composite)) canvas.DrawBitmap(layers[index], 0, 0);
                using var separated = Separate(layers[index], previous, composite, grade, token);
                Write(separated, Path.Combine(destination, index == 1 ? "foreground.png" : "light.png"), token);
            }
            var particle = UnityArtworkReader.Read(sources[^1], SpriteNames[^1], token);
            bitmaps.AddRange(particle.Values);
            if (!particle.TryGetValue("ember_particle", out var ember)) return false;
            Write(ember, Path.Combine(destination, "particle.png"), token);
            return true;
        }
        finally
        {
            foreach (var bitmap in bitmaps) bitmap.Dispose();
            manager.UnloadAll(true);
        }
    }

    private static void Draw(SKCanvas canvas, Artwork artwork, Vector3 camera, float focalLength)
    {
        var sprite = artwork.Sprite;
        var left = (sprite.CropOffset.X - sprite.Pivot.X * sprite.Width) / sprite.PixelsPerUnit;
        var top = (sprite.CropOffset.Y + sprite.CropSize.Y - sprite.Pivot.Y * sprite.Height) / sprite.PixelsPerUnit;
        var right = left + sprite.CropSize.X / sprite.PixelsPerUnit;
        var bottom = top - sprite.CropSize.Y / sprite.PixelsPerUnit;
        SKPoint Project(float x, float y)
        {
            var point = Vector3.Transform(new(artwork.FlipX ? -x : x, artwork.FlipY ? -y : y, 0), artwork.World) - camera;
            if (point.Z <= 0) throw new InvalidDataException("Menu artwork is behind its camera.");
            return new(Width / 2f + focalLength * point.X / point.Z, Height / 2f - focalLength * point.Y / point.Z);
        }
        var origin = Project(left, top);
        var xAxis = Project(right, top);
        var yAxis = Project(left, bottom);
        var matrix = new SKMatrix
        {
            ScaleX = (xAxis.X - origin.X) / sprite.Bitmap.Width,
            SkewY = (xAxis.Y - origin.Y) / sprite.Bitmap.Width,
            SkewX = (yAxis.X - origin.X) / sprite.Bitmap.Height,
            ScaleY = (yAxis.Y - origin.Y) / sprite.Bitmap.Height,
            TransX = origin.X, TransY = origin.Y, Persp2 = 1
        };
        var tint = artwork.Color;
        using var filter = SKColorFilter.CreateColorMatrix
        ([
            tint.Red, 0, 0, 0, 0,
            0, tint.Green, 0, 0, 0,
            0, 0, tint.Blue, 0, 0,
            0, 0, 0, tint.Alpha, 0
        ]);
        using var paint = new SKPaint { IsAntialias = true, ColorFilter = filter };
        using var image = SKImage.FromBitmap(sprite.Bitmap);
        canvas.Save();
        canvas.Concat(in matrix);
        canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Linear), paint);
        canvas.Restore();
    }

    private static SKBitmap Correct(SKBitmap source, Grade grade, CancellationToken token)
    {
        var input = MemoryMarshal.Cast<byte, Half>(source.GetPixelSpan());
        var pixels = new SKColor[Width * Height];
        for (var index = 0; index < pixels.Length; index++)
        {
            if (index % Width == 0) token.ThrowIfCancellationRequested();
            var color = CorrectColor(input, index, grade);
            pixels[index] = new(Byte(color.X), Byte(color.Y), Byte(color.Z), 255);
        }
        return new(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Unpremul)) { Pixels = pixels };
    }

    // Color correction is a post-process in Unity. Recover each corrected alpha layer from
    // consecutive full composites so moving the effect into PNGs preserves the static picture.
    private static SKBitmap Separate(SKBitmap layer, SKBitmap before, SKBitmap after, Grade grade, CancellationToken token)
    {
        var alpha = MemoryMarshal.Cast<byte, Half>(layer.GetPixelSpan());
        var first = MemoryMarshal.Cast<byte, Half>(before.GetPixelSpan());
        var last = MemoryMarshal.Cast<byte, Half>(after.GetPixelSpan());
        var pixels = new SKColor[Width * Height];
        for (var index = 0; index < pixels.Length; index++)
        {
            if (index % Width == 0) token.ThrowIfCancellationRequested();
            var amount = (float)alpha[index * 4 + 3];
            if (Byte(amount) == 0) continue;
            var color = (CorrectColor(last, index, grade) - CorrectColor(first, index, grade) * (1 - amount)) / amount;
            pixels[index] = new(Byte(color.X), Byte(color.Y), Byte(color.Z), Byte(amount));
        }
        return new(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Unpremul)) { Pixels = pixels };
    }

    private static Vector3 CorrectColor(Span<Half> pixels, int index, Grade grade)
    {
        var red = Evaluate(grade.Red, (float)pixels[index * 4]);
        var green = Evaluate(grade.Green, (float)pixels[index * 4 + 1]);
        var blue = Evaluate(grade.Blue, (float)pixels[index * 4 + 2]);
        var luminance = red * .22f + green * .707f + blue * .071f;
        return new(luminance + (red - luminance) * grade.Saturation,
            luminance + (green - luminance) * grade.Saturation, luminance + (blue - luminance) * grade.Saturation);
    }

    private static float Evaluate(CurvePoint[] points, float time)
    {
        if (time <= points[0].Time) return points[0].Value;
        for (var index = 1; index < points.Length; index++)
        {
            if (time > points[index].Time) continue;
            var first = points[index - 1];
            var second = points[index];
            var duration = second.Time - first.Time;
            var value = (time - first.Time) / duration;
            var square = value * value;
            var cube = square * value;
            return (2 * cube - 3 * square + 1) * first.Value + (cube - 2 * square + value) * duration * first.OutSlope
                + (-2 * cube + 3 * square) * second.Value + (cube - square) * duration * second.InSlope;
        }
        return points[^1].Value;
    }

    private static CurvePoint[] ReadCurve(AssetTypeValueField field) => field["m_Curve"]["Array"].Children
        .Select(point => new CurvePoint(point["time"].AsFloat, point["value"].AsFloat,
            point["inSlope"].AsFloat, point["outSlope"].AsFloat)).ToArray();

    private static SKBitmap NewBitmap() => new(new SKImageInfo(Width, Height, SKColorType.RgbaF16, SKAlphaType.Premul));
    private static byte Byte(float value) => (byte)Math.Clamp((int)MathF.Round(value * 255), 0, 255);
    private static Vector3 Vector(AssetTypeValueField field) => new(field["x"].AsFloat, field["y"].AsFloat, field["z"].AsFloat);
    private static Vector2 Vector2(AssetTypeValueField field) => new(field["x"].AsFloat, field["y"].AsFloat);
    private static long LocalId(AssetTypeValueField field) => field["m_FileID"].AsInt == 0 ? field["m_PathID"].AsLong : 0;

    private static void Write(SKBitmap bitmap, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = File.Create(path);
        encoded.SaveTo(stream);
        token.ThrowIfCancellationRequested();
    }
}

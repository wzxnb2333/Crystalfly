using Avalonia.Media;
using Avalonia.Media.Imaging;
using Crystalfly.Core.Models;

namespace Crystalfly.App.Services.SaveArt;

public sealed class SaveSlotIcons(GameId game, Bitmap? mask = null, Bitmap? soul = null, Bitmap? currency = null, Bitmap? shards = null)
{
    public Bitmap? Mask { get; } = mask;
    public IImage? Soul => (IImage?)soul ?? (game == GameId.HollowKnight ? Symbols.Soul : null);
    public IImage? Currency => (IImage?)currency ?? (game == GameId.Silksong ? Symbols.Rosary : null);
    public IImage? ShellShards => (IImage?)shards ?? (game == GameId.Silksong ? Symbols.Shards : null);

    internal IImage? ForField(string path) => path switch
    {
        "playerData.health" or "playerData.maxHealth" => Mask,
        "playerData.MPCharge" => Soul,
        "playerData.geo" => Currency,
        "playerData.ShellShards" => ShellShards,
        _ => null
    };

    // Keep the counters recognizable while the selected installation's artwork is unavailable.
    private static class Symbols
    {
        internal static readonly DrawingImage Soul = Draw("#ECE6E2",
            "M1,12 C1,6 5,2 12,2 Q19,1 23,2 Q19,5 15,5 Q24,9 31,6 Q27,12 17,9 C20,21 5,24 2,16 Z " +
            "M5,13 a2,2 0 1 0 4,0 a2,2 0 1 0 -4,0 Z M11,13 a2,2 0 1 0 4,0 a2,2 0 1 0 -4,0 Z");
        internal static readonly DrawingImage Rosary = Draw("#C16D64",
            "M12,2 A10,10 0 1 1 12,22 A10,10 0 1 1 12,2 Z M5,12 a1.6,2 0 1 0 3.2,0 a1.6,2 0 1 0 -3.2,0 Z " +
            "M10,13 a1.8,2.2 0 1 0 3.6,0 a1.8,2.2 0 1 0 -3.6,0 Z M16,12 a1.6,2 0 1 0 3.2,0 a1.6,2 0 1 0 -3.2,0 Z");
        internal static readonly DrawingImage Shards = Draw("#CAC9C4",
            "M2,20 L5,9 L13,3 L10,14 Z M10,20 L14,11 L22,7 L18,16 Z M16,7 L19,2 L23,1 L21,5 Z");

        private static DrawingImage Draw(string color, string outline) => new(new GeometryDrawing
        {
            Geometry = StreamGeometry.Parse(outline), Brush = Brush.Parse(color), Pen = new Pen(Brushes.Black, 1.1)
        });
    }
}

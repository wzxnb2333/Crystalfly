using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Crystalfly.App.ViewModels;

namespace Crystalfly.App.Views.Controls;

public sealed class SaveSlotFace : TemplatedControl
{
    public static readonly StyledProperty<SaveSlotCard?> CardProperty = AvaloniaProperty.Register<SaveSlotFace, SaveSlotCard?>(nameof(Card));
    public static readonly StyledProperty<SaveGalleryViewModel?> GalleryProperty = AvaloniaProperty.Register<SaveSlotFace, SaveGalleryViewModel?>(nameof(Gallery));
    public static readonly StyledProperty<double> LightProperty = AvaloniaProperty.Register<SaveSlotFace, double>(nameof(Light));
    public static readonly StyledProperty<Bitmap?> ArtworkProperty = AvaloniaProperty.Register<SaveSlotFace, Bitmap?>(nameof(Artwork));
    public SaveSlotCard? Card { get => GetValue(CardProperty); set => SetValue(CardProperty, value); }
    public SaveGalleryViewModel? Gallery { get => GetValue(GalleryProperty); set => SetValue(GalleryProperty, value); }
    public double Light { get => GetValue(LightProperty); set => SetValue(LightProperty, value); }
    public Bitmap? Artwork { get => GetValue(ArtworkProperty); set => SetValue(ArtworkProperty, value); }

    private const double SlotInset = 4;
    private static readonly Size PortraitArtSize = new(353, 640);
    private static readonly Typeface MenuFont = new(new FontFamily("Georgia, SimSun, Microsoft YaHei UI"));
    private static readonly IBrush ArtBase = Brush.Parse("#10141B");
    private static readonly IBrush ArtText = Brush.Parse("#F7F1E4");
    private static readonly IBrush ArtCaption = Brush.Parse("#E0D8CA");
    private IBrush Ink => Artwork is null ? Foreground ?? Brushes.DimGray : ArtText;
    private IBrush Muted => Artwork is null ? Foreground ?? Brushes.DimGray : ArtCaption;
    private static readonly IBrush Shade = new LinearGradientBrush
    {
        StartPoint = RelativePoint.TopLeft, EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops = [new(Color.FromArgb(175, 8, 9, 16), 0), new(Color.FromArgb(0, 8, 9, 16), .32),
                         new(Color.FromArgb(15, 8, 9, 16), .55), new(Color.FromArgb(233, 8, 9, 16), 1)]
    };
    private static readonly IBrush StripShade = new LinearGradientBrush
    {
        StartPoint = RelativePoint.TopLeft, EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
        GradientStops = [new(Color.FromArgb(178, 6, 10, 20), 0), new(Color.FromArgb(70, 6, 10, 20), .42),
                         new(Color.FromArgb(92, 6, 10, 20), .7), new(Color.FromArgb(212, 6, 10, 20), 1)]
    };
    static SaveSlotFace()
    {
        AffectsMeasure<SaveSlotFace>(CardProperty);
        AffectsRender<SaveSlotFace>(CardProperty, GalleryProperty, LightProperty, ArtworkProperty,
            BackgroundProperty, ForegroundProperty, BorderBrushProperty);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // Reserve the same proportions for empty slots and while local artwork loads.
        var contentWidth = Math.Clamp(availableSize.Width - 2 * SlotInset, 0, PortraitArtSize.Width);
        var contentHeight = Card?.IsSilksong == true ? contentWidth * PortraitArtSize.Height / PortraitArtSize.Width : 80;
        return new Size(0, Math.Min(availableSize.Height, contentHeight + 2 * SlotInset));
    }

    private bool attached;
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        attached = true;
        Listen(Card, true);
        Listen(Gallery, true);
    }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        attached = false;
        Listen(Card, false);
        Listen(Gallery, false);
        base.OnDetachedFromVisualTree(e);
    }
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (attached && (change.Property == CardProperty || change.Property == GalleryProperty))
        {
            Listen(change.OldValue as INotifyPropertyChanged, false);
            Listen(change.NewValue as INotifyPropertyChanged, true);
        }
    }
    private void Listen(INotifyPropertyChanged? source, bool connect)
    {
        if (source is null) return;
        if (connect) source.PropertyChanged += DataChanged;
        else source.PropertyChanged -= DataChanged;
    }
    private void DataChanged(object? sender, PropertyChangedEventArgs args) => InvalidateVisual();

    internal void Highlight(bool active, TimeSpan duration)
    {
        if (duration == TimeSpan.Zero) Transitions = null;
        else if (Transitions is not { Count: 1 } || ((DoubleTransition)Transitions[0]).Duration != duration)
            Transitions = [new DoubleTransition { Property = LightProperty, Duration = duration, Easing = new CubicEaseOut() }];
        Light = active ? 1 : 0;
    }

    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        if (Card is not {} card || Bounds.Width < 40 || Bounds.Height < 35) return;
        var rect = new Rect(Bounds.Size).Deflate(SlotInset);
        dc.DrawRectangle(Artwork is null ? Background : ArtBase, null, rect);
        if (Artwork is {} art)
        {
            Cover(dc, art, rect);
            dc.DrawRectangle(card.IsSilksong ? Shade : StripShade, null, rect);
        }
        if (card.IsSilksong) DrawPortrait(dc, rect, card);
        else DrawBand(dc, rect, card);
        if (Light > .01)
        {
            using var opacity = dc.PushOpacity(Light);
            dc.DrawRectangle(null, new Pen(BorderBrush, 2), rect.Inflate(2));
        }
    }

    private void DrawBand(DrawingContext dc, Rect r, SaveSlotCard card)
    {
        var mid = r.Y + r.Height / 2;
        Text(dc, $"{card.Number}.", r.X + 28, mid - 16, 42, 24, Ink);
        if (!card.HasStats)
        {
            Text(dc, card.Title, r.X + 77, mid - 13, r.Width - 112, 18, Muted);
        }
        else
        {
            var start = r.X + 77;
            if (Gallery?.Icons.Soul is {} soul)
            {
                DrawIcon(dc, soul, new Rect(start, mid - 23, 74, 46));
                start += 80;
            }
            DrawMasks(dc, start, mid - 13, card.Health, Math.Min(150, r.Width * .25));
            if (card.Money.Length > 0)
            {
                if (Gallery?.Icons.Currency is {} geo) DrawIcon(dc, geo, new Rect(start, mid + 4, 15, 15));
                else Text(dc, "◇", start, mid + 3, 15, 14, Ink);
                Text(dc, card.Money, start + 19, mid + 3, 120, 14, Ink);
            }
            var endWidth = Math.Max(95, r.Width * .43);
            Text(dc, card.Title, r.Right - endWidth - 19, mid - 21, endWidth, 19, Ink, TextAlignment.Right);
            Text(dc, card.Time, r.Right - endWidth - 19, mid + 5, endWidth, 14, Muted, TextAlignment.Right);
        }
    }

    private void DrawPortrait(DrawingContext dc, Rect r, SaveSlotCard card)
    {
        if (card.HasStats)
        {
            var left = r.X + 19;
            var right = r.Right - 12;
            DrawMasks(dc, left, r.Y + 17, card.Health, right - left);
            var x = left;
            var y = r.Y + 39;
            DrawCounter(card.Money, Gallery?.Icons.Currency);
            DrawCounter(card.ShellShards, Gallery?.Icons.ShellShards);
            if (card.Crest is {} crest)
                dc.DrawImage(crest, new Rect(left, x == left ? y : y + 23, 32, 32 * crest.Size.Height / crest.Size.Width));
            Text(dc, card.Title, r.X + 36, r.Bottom - 59, r.Width - 46, r.Width < 152 ? 16 : 18, Ink);
            Text(dc, card.Time, r.X + 37, r.Bottom - 33, r.Width - 52, 13, Muted);

            void DrawCounter(string value, IImage? icon)
            {
                if (value.Length == 0 || icon is null) return;
                const double labelOffset = 21;
                var text = new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, MenuFont, 14, Ink);
                if (x > left && x + labelOffset + text.Width > right)
                {
                    x = left;
                    y += 21;
                }
                DrawIcon(dc, icon, new Rect(x, y, 17, 17));
                text.MaxTextWidth = Math.Max(1, right - x - labelOffset);
                text.MaxLineCount = 1;
                text.Trimming = TextTrimming.CharacterEllipsis;
                dc.DrawText(text, new Point(x + labelOffset, y));
                x += labelOffset + text.Width + 12;
            }
        }
        else Text(dc, card.Title, r.X + 5, r.Center.Y - 12, r.Width - 10, 17, Muted, TextAlignment.Center);
        Text(dc, $"{card.Number}.", r.X + 11, r.Bottom - 59, 25, 19, Ink);
    }

    private void DrawMasks(DrawingContext dc, double x, double y, int? count, double space)
    {
        if (count is null) return;
        if (Gallery?.Icons.Mask is not {} mask) { Text(dc, "♥ " + count, x, y, space, 15, Ink); return; }
        var max = Math.Max(1, Math.Min(11, (int)(space / 14)));
        if (count > max) { DrawIcon(dc, mask, new Rect(x, y, 13, 17)); Text(dc, "× " + count, x + 19, y, space - 19, 14, Ink); return; }
        for (var i = 0; i < count; i++) DrawIcon(dc, mask, new Rect(x + i * 14, y, 12, 16));
    }

    private static void DrawIcon(DrawingContext dc, IImage icon, Rect bounds)
    {
        var size = icon.Size;
        var scale = Math.Min(bounds.Width / size.Width, bounds.Height / size.Height);
        dc.DrawImage(icon, bounds.CenterRect(new Rect(size * scale)));
    }

    private static void Cover(DrawingContext dc, Bitmap image, Rect target)
    {
        var size = image.Size;
        var scale = Math.Max(target.Width / size.Width, target.Height / size.Height);
        var source = new Size(target.Width / scale, target.Height / scale);
        dc.DrawImage(image, new Rect((size.Width - source.Width)/2, (size.Height - source.Height)/2, source.Width, source.Height), target);
    }

    private static void Text(DrawingContext dc, string value, double x, double y, double width, double size, IBrush brush,
        TextAlignment align = TextAlignment.Left)
    {
        if (value.Length == 0 || width <= 1) return;
        var text = new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, MenuFont, size, brush)
            { MaxTextWidth = width, MaxLineCount = 1, TextAlignment = align, Trimming = TextTrimming.CharacterEllipsis };
        dc.DrawText(text, new Point(x, y));
    }
}

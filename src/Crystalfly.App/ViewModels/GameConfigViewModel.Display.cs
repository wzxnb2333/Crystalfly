using CommunityToolkit.Mvvm.ComponentModel;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;

namespace Crystalfly.App.ViewModels;

public sealed partial class GameConfigViewModel
{
    private readonly GameId gameId;
    public string DisplaySettingsPath { get; }
    public bool IsSilksong => gameId == GameId.Silksong;
    public bool IsCustomFrameRate => !IsSilksong;
    public bool IsLimitedFrameRate => FrameRateModeIndex == (int)GameFrameRateMode.Limited;
    public IReadOnlyList<int> SilksongFrameRates { get; } = [30, 60, 120];

    [ObservableProperty] public partial bool UseDisplaySettings { get; set; }
    [ObservableProperty] public partial int DisplayWidth { get; set; } = 1920;
    [ObservableProperty] public partial int DisplayHeight { get; set; } = 1080;
    [ObservableProperty] public partial int WindowModeIndex { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLimitedFrameRate))]
    public partial int FrameRateModeIndex { get; set; } = (int)GameFrameRateMode.VSync;
    [ObservableProperty] public partial int FrameRateLimit { get; set; } = 60;

    partial void OnUseDisplaySettingsChanged(bool value) => MarkDirty();
    partial void OnDisplayWidthChanged(int value) => MarkDirty();
    partial void OnDisplayHeightChanged(int value) => MarkDirty();
    partial void OnWindowModeIndexChanged(int value) => MarkDirty();
    partial void OnFrameRateModeIndexChanged(int value) => MarkDirty();
    partial void OnFrameRateLimitChanged(int value) => MarkDirty();

    private GameDisplaySettings CreateDisplaySettings() => new()
    {
        Enabled = UseDisplaySettings,
        Width = DisplayWidth,
        Height = DisplayHeight,
        WindowMode = (GameWindowMode)WindowModeIndex,
        FrameRateMode = (GameFrameRateMode)FrameRateModeIndex,
        FrameRateLimit = FrameRateLimit
    };
}

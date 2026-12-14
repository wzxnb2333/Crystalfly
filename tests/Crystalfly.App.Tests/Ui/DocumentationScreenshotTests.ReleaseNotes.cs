using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Crystalfly.App.Views.Controls;
using Crystalfly.Core.Configuration;

namespace Crystalfly.App.Tests.Ui;

public sealed partial class DocumentationScreenshotTests
{
    [AvaloniaFact]
    public async Task Release_notes_in_game_theme_have_visible_heading_and_paragraph_text()
    {
        await using var fixture = CreateFixtureWithSystemAnimations();
        await fixture.PrepareAsync(ScreenshotState.Settings);
        var model = fixture.ViewModel;
        var window = fixture.Window;
        SetPrivateField(model, "settings", new CrystalflySettings
        {
            OnboardingCompleted = true, GameDirectoryDiscoveryCompleted = true, OfflineMode = true
        });
        window.Width = 1100;
        window.Height = 720;
        window.Show();
        window.DataContext = model;
        model.Settings.SelectedTheme = model.Settings.ThemeOptions.Single(o => o.Value == UiTheme.SeaOfSorrow);
        await model.WaitForBackgroundAppearanceRefreshAsync();
        model.Settings.SelectSettingsSectionCommand.Execute("Updates");
        await UiInteraction.UntilAsync(() => !string.IsNullOrEmpty(model.VisibleCurrentApplicationReleaseNotesMarkdown));
        UiInteraction.Layout(window);
        await Task.Delay(450);
        UiInteraction.Capture(window, "ReleaseNotes-after");
        var notes = window.GetVisualDescendants().OfType<ReleaseNotesViewer>().Single(v => v.IsEffectivelyVisible);
        Assert.Equal(model.CurrentApplicationReleaseNotesMarkdown, notes.Markdown);
        Assert.DoesNotContain(notes.GetVisualAncestors().OfType<ScrollViewer>(), s => s.MaxHeight == 260);
        notes.Markdown = "# 版本说明\n\n- 速通环境可以启动\n- 存档保持隔离\n\n[安装版](https://github.com/)";
        UiInteraction.Layout(window);
        var blocks = notes.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && t.Bounds is { Width: > 0, Height: > 0 }).ToList();
        Assert.Contains(blocks, b => b.Text == "版本说明");
        Assert.Contains(blocks, b => b.Text == "速通环境可以启动");
        Assert.Contains(blocks, b => b.Text == "存档保持隔离");
        Assert.Contains(blocks, b => b.Inlines?.Count > 0);
        notes.SelectAll();
        Assert.Contains("安装版", notes.GetSelectedText());
        Assert.Contains("存档保持隔离", notes.GetSelectedText());
    }
}

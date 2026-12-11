using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Crystalfly.App.Services.SaveArt;
using Crystalfly.App.ViewModels;
using Crystalfly.App.Views.Controls;
using Crystalfly.Core.Models;

namespace Crystalfly.App.Views;

public partial class SaveWorkspaceView : UserControl
{
    public static readonly FuncMultiValueConverter<object?, IImage?> FieldIcon = new(static values =>
    {
        using var enumerator = values.GetEnumerator();
        if (!enumerator.MoveNext() || enumerator.Current is not string path) return null;
        if (!enumerator.MoveNext() || enumerator.Current is not SaveSlotIcons icons) return null;
        return enumerator.MoveNext() ? null : icons.ForField(path);
    });

    private MainViewModel? model;
    private SaveGalleryViewModel? observedGallery;
    private bool restoreFocus;
    private MainWindow? Owner => TopLevel.GetTopLevel(this) as MainWindow;
    public SaveWorkspaceView() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        DataContextChanged += ContextChanged;
        ContextChanged(this, EventArgs.Empty);
    }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DataContextChanged -= ContextChanged;
        Observe(null);
        base.OnDetachedFromVisualTree(e);
    }
    private void ContextChanged(object? sender, EventArgs e) => Observe(DataContext as MainViewModel);
    private void Observe(MainViewModel? next)
    {
        if (model is not null) model.PropertyChanged -= ModelChanged;
        model = next;
        if (model is not null) model.PropertyChanged += ModelChanged;
        ObserveGallery();
    }
    private void ObserveGallery()
    {
        if (observedGallery is not null) observedGallery.PropertyChanged -= GalleryChanged;
        observedGallery = model?.SaveGallery;
        if (observedGallery is not null) observedGallery.PropertyChanged += GalleryChanged;
    }
    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SaveGallery)) ObserveGallery();
        if (e.PropertyName == nameof(MainViewModel.IsEditingSave) && model?.IsEditingSave == false)
        {
            restoreFocus = true;
            QueueFocus();
        }
    }
    private void GalleryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (restoreFocus && e.PropertyName == nameof(SaveGalleryViewModel.Cards)) QueueFocus();
    }
    private void QueueFocus() => Dispatcher.UIThread.Post(() =>
    {
        if (!restoreFocus || model?.IsEditingSave != false || !IsEffectivelyVisible) return;
        var buttons = SlotButtons();
        var target = buttons.FirstOrDefault(b => ((SaveSlotCard)b.Tag!).Path == model.SaveGallery?.LastSlot)
            ?? buttons.FirstOrDefault();
        if (target is null) return;
        target.Focus(NavigationMethod.Directional);
        restoreFocus = false;
    }, DispatcherPriority.Loaded);

    private Button[] SlotButtons() => SlotMenu.GetVisualDescendants().OfType<Button>()
        .Where(b => b.Tag is SaveSlotCard && b.IsEffectivelyVisible).ToArray();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || model is null) return;
        if (e.Key == Key.Escape && model.IsEditingSave)
        {
            model.ExitSaveEditorCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (e.Source is not Button { Tag: SaveSlotCard } current || model.IsEditingSave) return;
        var direction = e.Key switch
        {
            Key.Left when model.IsSilksong => -1, Key.Right when model.IsSilksong => 1,
            Key.Up when model.IsHollowKnight => -1, Key.Down when model.IsHollowKnight => 1, _ => 0
        };
        if (direction == 0) return;
        var buttons = SlotButtons();
        if (buttons.Length == 0) return;
        var index = Array.IndexOf(buttons, current);
        for (var next = index + direction; next >= 0 && next < buttons.Length; next += direction)
            if (buttons[next].Focus(NavigationMethod.Directional)) break;
        e.Handled = true;
    }

    private async void OpenSlot(object? sender, RoutedEventArgs e)
    {
        if (model is null || sender is not Button { Tag: SaveSlotCard card } || Owner is not {} owner) return;
        var editor = await model.OpenGallerySlotAsync(card);
        if (editor is null || card.Exists) return;
        await owner.ImportSaveFileAsync();
        if (ReferenceEquals(model?.SaveEditor, editor)) model!.ExitSaveEditorCommand.Execute(null);
    }

    private void SlotPointer(object? sender, PointerEventArgs e) => UpdateHighlight(sender);
    private void SlotFocus(object? sender, RoutedEventArgs e) => UpdateHighlight(sender);
    private void UpdateHighlight(object? sender)
    {
        if (sender is Button button && button.Content is SaveSlotFace face)
            face.Highlight(button.IsPointerOver || button.IsKeyboardFocusWithin, Owner?.SaveMenuTransition ?? TimeSpan.Zero);
    }
    private void ChooseCurrent(object? sender, RoutedEventArgs e) => Choose(null);
    private void ChooseSnapshot(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: NamedSnapshot s }) Choose(s);
    }
    private void Choose(NamedSnapshot? snapshot)
    {
        if (model?.ChooseSaveSource(snapshot) == true) { SourceButton.Flyout?.Hide(); restoreFocus = true; QueueFocus(); }
    }
    private void RestoreSnapshot(object? sender, RoutedEventArgs e) => Owner?.ConfirmRestoreSnapshot(sender, e);
    private void DeleteSnapshot(object? sender, RoutedEventArgs e) => Owner?.ConfirmDeleteSnapshot(sender, e);
    private void BackToGallery(object? sender, RoutedEventArgs e) => model?.ExitSaveEditorCommand.Execute(null);
    private void ShowCommon(object? sender, RoutedEventArgs e) { if (model?.SaveEditor is {} editor) editor.ShowAllFields = false; }
    private void ShowAll(object? sender, RoutedEventArgs e) { if (model?.SaveEditor is {} editor) editor.ShowAllFields = true; }
    private async void ImportClick(object? sender, RoutedEventArgs e) { if (Owner is {} owner) await owner.ImportSaveFileAsync(); }
    private async void ExportClick(object? sender, RoutedEventArgs e) { if (Owner is {} owner) await owner.ExportSaveFileAsync(); }
}

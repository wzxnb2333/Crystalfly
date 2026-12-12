using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Crystalfly.App.ViewModels;

namespace Crystalfly.App.Views;

public partial class MainWindow
{
    internal async Task ImportSaveFileAsync(Func<Task<string?>>? selectFile = null)
    {
        if (DataContext is not MainViewModel model || model.SaveEditor is not { CanImport: true } editor) return;
        try
        {
            var slot = editor.ImportSlot;
            var path = await (selectFile?.Invoke() ?? PickSaveImportAsync(model));
            if (path is null) return;
            bool SameTarget() => DataContext == model && !closeRequested && !model.IsGameRunning
                && ReferenceEquals(model.SaveEditor, editor) && editor.ImportSlot == slot && editor.CanImport;
            if (!SameTarget()) return;
            var preview = await editor.PreviewImportAsync(path, slot);
            if (!SameTarget()) return;
            var message = model.Loc["SaveImportConfirm"] + " " + slot
                + (preview.NeedsVersionWarning ? Environment.NewLine + model.Loc["SaveNewerVersionWarning"] : "");
            if (await ShowConfirmationAsync(model.Loc["SaveImport"], message, path, model, confirmText: model.Loc["SaveImport"])
                && SameTarget())
            {
                await editor.ImportFileAsync(path, slot, preview);
                if (ReferenceEquals(model.SaveEditor, editor) && model.ErrorMessage is null) model.RefreshSaveGallery(force: true);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
        { model.ErrorMessage = model.Loc.ErrorMessageFor(error); }
    }

    private async Task<string?> PickSaveImportAsync(MainViewModel model)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        { Title = model.Loc["SaveImport"], AllowMultiple = false, FileTypeFilter = [new("DAT") { Patterns = ["*.dat"] }] });
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    internal async Task ExportSaveFileAsync()
    {
        if (DataContext is not MainViewModel model || model.SaveEditor is not { IsLoaded: true, SelectedSlot: not null } editor) return;
        var slot = editor.SelectedSlot;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        { Title = editor.ExportLabel, SuggestedFileName = editor.IsDirty ? $"{Path.GetFileNameWithoutExtension(slot)}-edited.dat" : Path.GetFileName(slot),
          FileTypeChoices = [new("DAT") { Patterns = ["*.dat"] }] });
        if (file?.TryGetLocalPath() is { } path && ReferenceEquals(model.SaveEditor, editor) && editor.SelectedSlot == slot)
            await editor.ExportFileAsync(path);
    }
}

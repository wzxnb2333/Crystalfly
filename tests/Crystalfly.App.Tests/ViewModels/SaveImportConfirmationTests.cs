using Crystalfly.App.ViewModels;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;
using Crystalfly.Core.Runtime;
using Crystalfly.Core.Saves;
using Crystalfly.Core.Snapshots;

namespace Crystalfly.App.Tests.ViewModels;

public sealed class SaveImportConfirmationTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("Crystalfly.SaveConfirm.").FullName;
    private const string Slot = "123456789/user1.dat";
    private const string Source = """{"playerData":{"version":"1.0.30000","silk":3,"geo":7}}""";
    private const string Newer = """{"playerData":{"version":"1.0.40000","silk":3,"geo":9}}""";
    private const string Current = """{"playerData":{"version":"1.0.30000","silk":3,"geo":12}}""";

    [Theory]
    [InlineData("source", UiLanguage.SimplifiedChinese)]
    [InlineData("source-same-version", UiLanguage.English)]
    [InlineData("slot", UiLanguage.English)]
    [InlineData("created", UiLanguage.SimplifiedChinese)]
    [InlineData("deleted", UiLanguage.English)]
    public async Task Confirmation_does_not_cover_a_changed_source_or_destination(string change, UiLanguage language)
    {
        var file = Path.Combine(root, "import.dat");
        var target = Path.Combine(root, "instances/test/local-low", Slot);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await SaveFileCodec.EncryptAsync(file, Source);
        if (change != "created") await SaveFileCodec.EncryptAsync(target, Current);
        var loc = new LocalizationViewModel();
        loc.Apply(language);
        var service = new NamedSnapshotService(root, $"Crystalfly.SaveConfirm.{Guid.NewGuid():N}", new Idle(), GameId.Silksong);
        var editor = new SaveEditorViewModel(service, "test", null, "Live", loc, GameId.Silksong, "silksong-1.0.30000");
        await editor.InitializeAsync(targetSlot: Slot);
        Exception? failure = null;
        editor.OperationErrorChanged += error => failure = error;
        var preview = await editor.PreviewImportAsync(file, Slot);
        Assert.False(preview.NeedsVersionWarning);
        switch (change)
        {
            case "source": await SaveFileCodec.EncryptAsync(file, Newer); break;
            case "source-same-version": await SaveFileCodec.EncryptAsync(file, Current); break;
            case "deleted": File.Delete(target); break;
            default: await SaveFileCodec.EncryptAsync(target, Newer); break;
        }

        await editor.ImportFileAsync(file, Slot, preview);

        Assert.Equal(loc["SaveImportChanged"], Assert.IsType<InvalidOperationException>(failure).Message);
        Assert.False(Directory.Exists(Path.Combine(root, "instances/test/save-edit-backups")));
        if (change == "deleted") Assert.False(File.Exists(target));
        else Assert.Equal(change is "slot" or "created" ? Newer : Current, await SaveFileCodec.DecryptAsync(target));

        var renewed = await editor.PreviewImportAsync(file, Slot);
        Assert.Equal(change == "source", renewed.NeedsVersionWarning);
        await editor.ImportFileAsync(file, Slot, renewed);
        Assert.Null(failure);
        Assert.Equal(await File.ReadAllBytesAsync(file), await File.ReadAllBytesAsync(target));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
    private sealed class Idle : IHollowKnightProcessProbe { public bool IsRunning() => false; }
}

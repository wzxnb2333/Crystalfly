using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Models;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Transactions;

namespace Crystalfly.Core.Configuration;

public sealed class GameConfigurationChangedException() : IOException("The game configuration changed on disk.");

/// <summary>One editor's baseline. Only modified domains and their backups participate in a commit.</summary>
public sealed class GameConfigurationEdit
{
    // A second editor must not recover a transaction still being written by the first.
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly string root;
    private readonly string stateRoot;
    private readonly GameId game;
    private FileState ini;
    private FileState display;
    private string savedText;
    private bool preserveDisplayBackup;

    public IniDocument Document { get; }
    public bool HasIniFile => ini.Bytes is not null;
    public GameDisplaySettings Display { get; private set; }

    private GameConfigurationEdit(string root, GameId game, FileState ini, FileState display)
    {
        this.root = root;
        stateRoot = Path.GetDirectoryName(display.FilePath)!;
        this.game = game;
        this.ini = ini;
        this.display = display;
        Document = IniDocument.Parse(ReadText(ini.Bytes));
        savedText = Document.ToString();
        if (display.Bytes is null && display.Backup is null)
        {
            Display = new GameDisplaySettings();
            return;
        }
        try
        {
            Display = GameDisplaySettingsStore.DeserializeValidated(ReadText(display.Bytes), game);
        }
        catch (InvalidDataException) when (display.Backup is not null)
        {
            // Don't rotate a broken primary over the last readable backup on the next save.
            Display = GameDisplaySettingsStore.DeserializeValidated(ReadText(display.Backup), game);
            preserveDisplayBackup = true;
        }
    }

    private static string ReadText(byte[]? bytes)
    {
        if (bytes is null) return string.Empty;
        using var reader = new StreamReader(new MemoryStream(bytes));
        return reader.ReadToEnd();
    }

    public static async Task<GameConfigurationEdit> LoadAsync(string iniPath, string displayPath, GameId game,
        CancellationToken token = default)
    {
        iniPath = Path.GetFullPath(iniPath);
        displayPath = Path.GetFullPath(displayPath);
        var stateRoot = Path.GetDirectoryName(displayPath)!;
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var root = await ResolveTransactionRootAsync(iniPath, displayPath, game, token).ConfigureAwait(false);
            await RecoverAsync(stateRoot, token).ConfigureAwait(false);
            return new GameConfigurationEdit(root, game,
                await FileState.ReadAsync(iniPath, token).ConfigureAwait(false),
                await FileState.ReadAsync(displayPath, token).ConfigureAwait(false));
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Invalid instance configuration.", ex);
        }
        finally { Gate.Release(); }
    }

    private static async Task<string> ResolveTransactionRootAsync(
        string iniPath, string displayPath, GameId game, CancellationToken token)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var state = Path.GetDirectoryName(displayPath)!;
        var relative = Path.GetRelativePath(state, iniPath);
        if (!Path.IsPathRooted(relative) && !relative.Split(Path.DirectorySeparatorChar).Contains("..")
            && !string.Equals(iniPath, displayPath, comparison))
            return state;

        // HK stores its writable Config.ini in the game directory. Only permit this
        // exact game/metadata pairing in the same library, never an arbitrary common root.
        var gameRoot = Directory.GetParent(iniPath)?.Parent;
        if (game == GameId.HollowKnight && gameRoot?.Parent is { } library
            && !string.Equals(gameRoot.Name, ".crystalfly", comparison)
            && string.Equals(iniPath, Path.Combine(gameRoot.FullName, GameDefinition.HollowKnight.DataDirectoryName, "Config.ini"), comparison)
            && string.Equals(displayPath, GameDisplaySettingsStore.GetPath(state), comparison)
            && string.Equals(state, Path.GetDirectoryName(InstanceSidecar.GetMetadataPath(gameRoot.FullName, Path.GetFileName(state))), comparison))
        {
            var marker = await InstanceSidecar.ReadMarkerInstanceIdAsync(gameRoot.FullName, token).ConfigureAwait(false);
            if (marker is null || string.Equals(marker, Path.GetFileName(state), comparison)) return library.FullName;
        }
        throw new InvalidDataException("Configuration files must be distinct and belong to one instance.");
    }

    public static async Task<GameDisplaySettings> LoadDisplayForLaunchAsync(
        string stateRoot, GameId game, CancellationToken token = default)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await RecoverAsync(stateRoot, token).ConfigureAwait(false);
            return await GameDisplaySettingsStore.LoadAsync(GameDisplaySettingsStore.GetPath(stateRoot), game, token)
                .ConfigureAwait(false);
        }
        finally { Gate.Release(); }
    }

    public async Task SaveAsync(IniDocument document, GameDisplaySettings settings, CancellationToken token = default)
    {
        var text = document.ToString();
        settings.Validate(game);
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var writeIni = text != savedText;
            var writeDisplay = settings != Display;
            if (!writeIni && !writeDisplay) return;
            if (root != stateRoot)
                await ResolveTransactionRootAsync(ini.FilePath, display.FilePath, game, token).ConfigureAwait(false);
            await RecoverAsync(stateRoot, token).ConfigureAwait(false);
            var originals = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var staging = Directory.CreateTempSubdirectory("Crystalfly-config-").FullName;
            try
            {
                var nextIni = writeIni ? await ini.StageAsync(root, staging, originals, Encoding.UTF8.GetBytes(text), false, token)
                    .ConfigureAwait(false) : ini;
                var nextDisplay = writeDisplay ? await display.StageAsync(root, staging, originals,
                    JsonSerializer.SerializeToUtf8Bytes(settings, CrystalflyJson.Options), preserveDisplayBackup, token)
                    .ConfigureAwait(false) : display;
                if (writeIni) await ini.CheckUnchangedAsync(token).ConfigureAwait(false);
                if (writeDisplay) await display.CheckUnchangedAsync(token).ConfigureAwait(false);
                await FileTransaction.ApplyConfigurationAsync(staging, root, JournalPath(stateRoot), originals, token)
                    .ConfigureAwait(false);
                ini = nextIni;
                display = nextDisplay;
                savedText = text;
                Display = settings;
                if (writeDisplay) preserveDisplayBackup = false;
            }
            finally
            {
                try { Directory.Delete(staging, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Invalid instance configuration journal.", ex);
        }
        finally { Gate.Release(); }
    }

    private static string JournalPath(string root) => Path.Combine(root, ".configuration-transactions");

    private static async Task RecoverAsync(string root, CancellationToken token)
    {
        var recovered = await FileTransaction.RecoverPendingAsync(JournalPath(root), token).ConfigureAwait(false);
        if (recovered.Any(item => item.State == TransactionState.NeedsAttention))
            throw new IOException("An earlier configuration edit needs attention.");
    }

    private sealed record FileState(string FilePath, byte[]? Bytes, byte[]? Backup)
    {
        internal static async Task<FileState> ReadAsync(string path, CancellationToken token) =>
            new(path, await ReadFileAsync(path, token).ConfigureAwait(false),
                await ReadFileAsync(path + ".bak", token).ConfigureAwait(false));

        private static async Task<byte[]?> ReadFileAsync(string path, CancellationToken token)
        {
            InstanceDirectory.RejectReparseAncestors(path);
            try { return await File.ReadAllBytesAsync(path, token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        }

        public async Task CheckUnchangedAsync(CancellationToken token)
        {
            var current = await ReadAsync(FilePath, token).ConfigureAwait(false);
            if (!Same(current.Bytes, Bytes) || !Same(current.Backup, Backup))
                throw new GameConfigurationChangedException();

            static bool Same(byte[]? a, byte[]? b) => a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);
        }

        public async Task<FileState> StageAsync(string root, string staging, Dictionary<string, string?> originals,
            byte[] bytes, bool retainBackup, CancellationToken token)
        {
            static string? Hash(byte[]? value) => value is null ? null : Convert.ToHexString(SHA256.HashData(value));
            var relative = Path.GetRelativePath(root, FilePath);
            originals.Add(relative, Hash(Bytes));
            var path = Path.Combine(staging, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, bytes, token).ConfigureAwait(false);
            if (!retainBackup && Bytes is not null)
            {
                originals.Add(relative + ".bak", Hash(Backup));
                await File.WriteAllBytesAsync(path + ".bak", Bytes, token).ConfigureAwait(false);
            }
            return new FileState(FilePath, bytes, retainBackup ? Backup : Bytes ?? Backup);
        }
    }
}

using Crystalfly.Core.Instances;
using Crystalfly.Core.Models;
using Crystalfly.Core.Serialization;

namespace Crystalfly.Core.Tests.Instances;

public sealed class InstanceCloneServiceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"crystalfly-clone-{Guid.NewGuid():N}");

    [Fact]
    public async Task Clone_copies_game_files_and_writes_a_new_instance_marker()
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "hollow_knight_Data", "Managed"));
        await File.WriteAllTextAsync(Path.Combine(source, "hollow_knight.exe"), "game");
        await File.WriteAllTextAsync(
            Path.Combine(source, "hollow_knight_Data", "Managed", "Assembly-CSharp.dll"),
            "assembly");
        await InstanceSidecar.SaveAsync(new InstanceRecord
        {
            Id = "old-id",
            Name = "Source",
            RootPath = source,
            BuildId = "1.5.78.11833",
            CreatedAt = DateTimeOffset.UtcNow
        });

        var progress = new CloneProgress();
        var clone = await InstanceCloneService.CloneAsync(source, "Practice Copy", "new-id", progress: progress);
        var files = progress.Reports.Where(report => report.Stage == InstanceCloneStage.GameFiles).ToArray();
        Assert.Equal([0, 1, 2], files.Select(report => report.Completed));
        Assert.Equal(["Assembly-CSharp.dll", "hollow_knight.exe"], files.Select(report => report.FileName)
            .OfType<string>().Order(StringComparer.Ordinal));
        Assert.Equal(InstanceCloneStage.Registering, progress.Reports.Last().Stage);

        Assert.Equal(Path.Combine(root, "Practice Copy"), clone.RootPath);
        Assert.Equal("new-id", clone.Id);
        Assert.Equal("Practice Copy", clone.Name);
        Assert.Equal("1.5.78.11833", clone.BuildId);
        Assert.Equal("game", await File.ReadAllTextAsync(Path.Combine(clone.RootPath, "hollow_knight.exe")));
        Assert.Equal("assembly", await File.ReadAllTextAsync(Path.Combine(
            clone.RootPath,
            "hollow_knight_Data",
            "Managed",
            "Assembly-CSharp.dll")));
        Assert.Equal(clone, await InstanceSidecar.LoadAsync(clone.RootPath));
    }

    private sealed class CloneProgress : IProgress<InstanceCloneProgress>
    {
        public List<InstanceCloneProgress> Reports { get; } = [];
        public void Report(InstanceCloneProgress value) => Reports.Add(value);
    }

    [Fact]
    public async Task Clone_does_not_read_the_source_backup_and_recovers_its_own_identity()
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        var record = new InstanceRecord
        {
            Id = "source", Name = "Source", RootPath = source, BuildId = "test",
            SpeedrunLiveSplitPath = Path.Combine(source, "splits", "run.lss")
        };
        await InstanceSidecar.SaveAsync(record);
        using var locked = new FileStream(InstanceSidecar.GetMarkerPath(source) + ".bak", FileMode.Open, FileAccess.Read, FileShare.None);
        var clone = await InstanceCloneService.CloneAsync(source, "copy", "clone", shareContent: false);
        Assert.Equal(Path.Combine(clone.RootPath, "splits", "run.lss"), clone.SpeedrunLiveSplitPath);
        File.Delete(InstanceSidecar.GetMarkerPath(clone.RootPath));
        Assert.Equal(clone, await InstanceSidecar.LoadStoredAsync(clone.RootPath));
        Assert.Equal(record, await InstanceSidecar.LoadStoredAsync(source));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Clone_never_claims_existing_metadata_or_orphan_saves(bool metadata)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        var record = new InstanceRecord
        {
            Id = "source", Name = "Source", RootPath = source, BuildId = "test", GameId = GameId.Silksong
        };
        await InstanceSidecar.SaveAsync(record);
        var existing = metadata ? Path.GetDirectoryName(InstanceSidecar.GetMetadataPath(source, "clone"))!
            : Path.Combine(root, ".crystalfly", "games", "silksong", "instances", "clone", "local-low");
        Directory.CreateDirectory(existing);
        var file = Path.Combine(existing, metadata ? "instance.json" : "user1.dat");
        await File.WriteAllTextAsync(file, "keep");
        await Assert.ThrowsAsync<IOException>(() => InstanceCloneService.CloneAsync(source, "copy", "clone", shareContent: false));
        Assert.Equal("keep", await File.ReadAllTextAsync(file));
        Assert.False(Directory.Exists(Path.Combine(root, "copy")));
        Assert.Equal(record, await InstanceSidecar.LoadStoredAsync(source));
    }

    [Fact]
    public async Task Silksong_clone_rejects_a_copied_marker_or_an_unfinished_save_takeover()
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        var duplicate = Directory.CreateDirectory(Path.Combine(root, "duplicate")).FullName;
        var record = new InstanceRecord
        {
            Id = "source", Name = "Source", RootPath = source, BuildId = "test", GameId = GameId.Silksong
        };
        await InstanceSidecar.SaveAsync(record);
        File.Copy(InstanceSidecar.GetMarkerPath(source), InstanceSidecar.GetMarkerPath(duplicate));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            InstanceCloneService.CloneAsync(duplicate, "copy", "clone", shareContent: false));
        var storage = Path.Combine(root, ".crystalfly", "games", "silksong");
        await AtomicJsonStore.WriteAsync(Path.Combine(storage, "local-low", "takeover.json"), new LocalLowTakeoverRecord
        {
            State = TransactionState.Applying, SharedPath = Path.Combine(root, "shared"), BackupPath = Path.Combine(root, "backup"),
            StagingPath = Path.Combine(root, "staging"), SharedSha256 = new string('0', 64)
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            InstanceCloneService.CloneAsync(source, "copy", "clone", shareContent: false));
        Assert.False(Directory.Exists(Path.Combine(root, "copy")));
        Assert.Equal(record, await InstanceSidecar.LoadStoredAsync(source));
    }

    [Fact]
    public async Task Concurrent_clones_to_the_same_name_keep_the_winning_destination()
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(source, "hollow_knight.exe"), new byte[4 * 1024 * 1024]);
        await InstanceSidecar.SaveAsync(new InstanceRecord
        {
            Id = "source",
            Name = "Source",
            RootPath = source,
            BuildId = "1.5.78.11833",
            CreatedAt = DateTimeOffset.UtcNow
        });

        using var start = new Barrier(3);
        var first = Task.Run(async () =>
        {
            start.SignalAndWait();
            return await InstanceCloneService.CloneAsync(source, "Shared Copy", "first");
        });
        var second = Task.Run(async () =>
        {
            start.SignalAndWait();
            return await InstanceCloneService.CloneAsync(source, "Shared Copy", "second");
        });
        start.SignalAndWait();

        await Assert.ThrowsAsync<IOException>(() => Task.WhenAll(first, second));

        var destination = Path.Combine(root, "Shared Copy");
        var clones = new[] { first, second };
        Assert.Equal(1, clones.Count(task => task.IsCompletedSuccessfully));
        Assert.IsType<IOException>(clones.Single(task => task.IsFaulted).Exception!.GetBaseException());
        Assert.True(Directory.Exists(destination));
        Assert.True(File.Exists(Path.Combine(destination, "hollow_knight.exe")));
        var winner = (await InstanceSidecar.LoadAsync(destination))!.Id;
        Assert.Contains(winner, new[] { "first", "second" });
        var loser = winner == "first" ? "second" : "first";
        Assert.False(Directory.Exists(Path.GetDirectoryName(InstanceSidecar.GetMetadataPath(destination, loser))!));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("nested/copy")]
    [InlineData("nested\\copy")]
    public async Task Clone_rejects_names_that_escape_the_version_root(string name)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        await InstanceSidecar.SaveAsync(new InstanceRecord
        {
            Id = "source",
            Name = "Source",
            RootPath = source,
            BuildId = "1.2.2.1",
            CreatedAt = DateTimeOffset.UtcNow
        });

        await Assert.ThrowsAsync<ArgumentException>(() =>
            InstanceCloneService.CloneAsync(source, name, "new-id"));
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(GameId.HollowKnight, InstancePurpose.General)]
    [InlineData(GameId.Silksong, InstancePurpose.CustomSpeedrun)]
    public async Task Custom_speedrun_rejects_ineligible_sources(GameId game, InstancePurpose purpose)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        await InstanceSidecar.SaveAsync(new InstanceRecord
        {
            Id = "source", Name = "Source", RootPath = source, BuildId = "test", GameId = game, Purpose = purpose
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            InstanceCloneService.CloneAsync(source, "speedrun", "new", customSpeedrun: true));
        Assert.False(Directory.Exists(Path.Combine(root, "speedrun")));
        Assert.Equal(purpose, (await InstanceSidecar.LoadAsync(source))!.Purpose);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Custom_speedrun_copy_failure_or_cancellation_leaves_no_partial_instance(bool cancel)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        var config = Path.Combine(source, "settings.cfg");
        await File.WriteAllTextAsync(config, "original");
        await InstanceSidecar.SaveAsync(new InstanceRecord
        {
            Id = "source", Name = "Source", RootPath = source, BuildId = "test", GameId = GameId.Silksong
        });
        using var cancellation = new CancellationTokenSource();
        using (var locked = new FileStream(config, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            if (cancel) cancellation.Cancel();
            var error = await Record.ExceptionAsync(() => InstanceCloneService.CloneAsync(source, "speedrun", "new",
                cancellation.Token, shareContent: false, customSpeedrun: true));
            if (cancel) Assert.IsAssignableFrom<OperationCanceledException>(error);
            else Assert.IsAssignableFrom<IOException>(error);
        }
        Assert.False(Directory.Exists(Path.Combine(root, "speedrun")));
        var staging = Path.Combine(root, ".crystalfly", "staging");
        if (Directory.Exists(staging)) Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
        Assert.Equal("original", await File.ReadAllTextAsync(config));
        Assert.Equal(InstancePurpose.General, (await InstanceSidecar.LoadAsync(source))!.Purpose);
    }
}

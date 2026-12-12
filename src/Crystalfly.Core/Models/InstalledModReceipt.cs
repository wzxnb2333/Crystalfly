namespace Crystalfly.Core.Models;

public enum ModOwnership
{
    Managed,
    External,
    LocalTakenOver
}

public sealed record InstalledModReceipt
{
    public GameId GameId { get; init; } = GameId.HollowKnight;

    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string Version { get; init; }

    public required string LoaderId { get; init; }

    public required string InstallRoot { get; init; }

    public bool Enabled { get; init; } = true;

    public bool IsLocal { get; init; }

    public ModOwnership Ownership { get; init; }

    public bool Pinned { get; init; }

    public IReadOnlyList<string> EntryFiles { get; init; } = [];

    public IReadOnlyList<string> Dependencies { get; init; } = [];

    // Thunderstore's version constraints are projected in memory, not part of the Hollow Knight receipt schema.
    internal IReadOnlyDictionary<string, Version>? MinimumDependencyVersions { get; init; }

    public Version? UnmetMinimumFor(InstalledModReceipt dependency)
    {
        if (MinimumDependencyVersions is null || !MinimumDependencyVersions.TryGetValue(dependency.Id, out var minimum))
            return null;
        return System.Version.TryParse(dependency.Version, out var actual) && actual >= minimum ? null : minimum;
    }

    public IReadOnlyList<InstalledFileReceipt> Files { get; init; } = [];
}

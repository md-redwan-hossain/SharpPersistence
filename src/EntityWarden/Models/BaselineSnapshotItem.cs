namespace EntityWarden.Models;

public sealed record BaselineSnapshotItem(
    string RegistryName,
    string SnapshotPath,
    int TableCount,
    int GlobalObjectCount,
    bool Overwritten);

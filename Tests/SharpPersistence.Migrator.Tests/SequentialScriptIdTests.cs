using System.Globalization;
using SharpPersistence.Migrator.Cli.Translators;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class SequentialScriptIdTests
{
    [Fact]
    public void NextScriptId_BurstCalls_AreStrictlyAscendingLexicographically()
    {
        var ids = new string[100];
        for (var i = 0; i < ids.Length; i++)
        {
            ids[i] = MigrationScriptHeader.NextScriptId().ToString("N");
        }

        for (var i = 1; i < ids.Length; i++)
        {
            Assert.True(
                string.CompareOrdinal(ids[i - 1], ids[i]) < 0,
                $"Expected '{ids[i - 1]}' < '{ids[i]}' at index {i}.");
        }
    }

    [Fact]
    public void CreateTranslatedScriptIds_HistoricalChain_PreservesChronologicalOrderAndTimestamps()
    {
        var nowUtc = new DateTimeOffset(2026, 12, 16, 3, 25, 0, TimeSpan.Zero);
        TranslatedEfCoreMigration[] migrations =
        [
            new("20260112183926_InitialMigration", "-- sql", "AppDbContext"),
            new("20260121042803_AddedBeingProcessedCol", "-- sql", "AppDbContext"),
            new("20260609125317_AddedBiometricDevice", "-- sql", "AppDbContext"),
            new("20260709020831_AddedChkConstraintActivitySession", "-- sql", "AppDbContext"),
            new("20260722165024_AddedDeviveFlag", "-- sql", "AppDbContext"),
            new("20260927173855_ChangedTblName", "-- sql", "AppDbContext")
        ];

        var ids = EfCoreMigrationManagerExtensions.CreateTranslatedScriptIds(migrations, nowUtc);
        Assert.Equal(migrations.Length, ids.Count);

        var formatted = ids.Select(static id => id.ToString("N")).ToArray();
        for (var i = 1; i < formatted.Length; i++)
        {
            Assert.True(
                string.CompareOrdinal(formatted[i - 1], formatted[i]) < 0,
                $"Expected '{formatted[i - 1]}' < '{formatted[i]}' at index {i}.");
        }

        Assert.Equal(
            new DateTimeOffset(2026, 1, 12, 18, 39, 26, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            ExtractUuidV7UnixMs(ids[0]));
        Assert.Equal(
            new DateTimeOffset(2026, 9, 27, 17, 38, 55, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            ExtractUuidV7UnixMs(ids[^1]));

        var nativeId = Guid.CreateVersion7(nowUtc).ToString("N");
        Assert.True(string.CompareOrdinal(formatted[^1], nativeId) < 0);
    }

    [Fact]
    public void CreateTranslatedScriptIds_TiedTimestamps_IncrementMonotonically()
    {
        var nowUtc = new DateTimeOffset(2026, 12, 16, 3, 25, 0, TimeSpan.Zero);
        TranslatedEfCoreMigration[] migrations =
        [
            new("20260609125317_AddAlpha", "-- sql"),
            new("20260609125317_AddBeta", "-- sql"),
            new("20260609125317_AddGamma", "-- sql"),
            new("20260609125318_NextSecond", "-- sql")
        ];

        var ids = EfCoreMigrationManagerExtensions.CreateTranslatedScriptIds(migrations, nowUtc);
        var baseMs = new DateTimeOffset(2026, 6, 9, 12, 53, 17, TimeSpan.Zero).ToUnixTimeMilliseconds();

        Assert.Equal(baseMs, ExtractUuidV7UnixMs(ids[0]));
        Assert.Equal(baseMs + 1, ExtractUuidV7UnixMs(ids[1]));
        Assert.Equal(baseMs + 2, ExtractUuidV7UnixMs(ids[2]));
        Assert.Equal(baseMs + 1000, ExtractUuidV7UnixMs(ids[3]));
    }

    [Fact]
    public void CreateTranslatedScriptIds_MixedUntimestampedCustomIds_PreserveExecutionOrder()
    {
        var nowUtc = new DateTimeOffset(2026, 12, 16, 3, 25, 0, TimeSpan.Zero);
        TranslatedEfCoreMigration[] migrations =
        [
            new("0001_BaseSetup", "-- sql"),
            new("0002_SeedData", "-- sql"),
            new("20260112183926_InitialMigration", "-- sql"),
            new("CustomHotfix", "-- sql"),
            new("20260609125317_NextMigration", "-- sql"),
            new("Z_FinalManualStep", "-- sql")
        ];

        var ids = EfCoreMigrationManagerExtensions.CreateTranslatedScriptIds(migrations, nowUtc);
        var formatted = ids.Select(static id => id.ToString("N")).ToArray();

        for (var i = 1; i < formatted.Length; i++)
        {
            Assert.True(
                string.CompareOrdinal(formatted[i - 1], formatted[i]) < 0,
                $"Expected '{formatted[i - 1]}' < '{formatted[i]}' at index {i}.");
        }
    }

    [Fact]
    public void CreateTranslatedScriptIds_FutureAndPreEpochTimestamps_AreClampedSafely()
    {
        var nowUtc = new DateTimeOffset(2026, 12, 16, 3, 25, 0, TimeSpan.Zero);
        TranslatedEfCoreMigration[] migrations =
        [
            new("19600101000000_PreEpoch", "-- sql"),
            new("20260112183926_NormalMigration", "-- sql"),
            new("20990101000000_FutureOne", "-- sql"),
            new("20990101000000_FutureTwo", "-- sql")
        ];

        var ids = EfCoreMigrationManagerExtensions.CreateTranslatedScriptIds(migrations, nowUtc);
        var nowMs = nowUtc.ToUnixTimeMilliseconds();
        var formatted = ids.Select(static id => id.ToString("N")).ToArray();

        for (var i = 1; i < formatted.Length; i++)
        {
            Assert.True(
                string.CompareOrdinal(formatted[i - 1], formatted[i]) < 0,
                $"Expected '{formatted[i - 1]}' < '{formatted[i]}' at index {i}.");
        }

        Assert.True(ExtractUuidV7UnixMs(ids[^1]) <= nowMs);
    }

    private static long ExtractUuidV7UnixMs(Guid id) =>
        long.Parse(id.ToString("N").AsSpan(0, 12), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
}

using SharpPersistence.Migrator.Configuration;

namespace SharpPersistence.Migrator.Abstractions;

public interface IDesignTimeDbMigratorFactory
{
    ValueTask ConfigureAsync(
        DbMigratorOptionsBuilder options,
        string[] args,
        CancellationToken cancellationToken = default);
}

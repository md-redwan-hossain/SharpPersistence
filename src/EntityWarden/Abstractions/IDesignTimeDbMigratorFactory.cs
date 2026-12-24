using EntityWarden.Configuration;

namespace EntityWarden.Abstractions;

public interface IDesignTimeDbMigratorFactory
{
    ValueTask ConfigureAsync(
        DbMigratorOptionsBuilder options,
        string[] args,
        CancellationToken cancellationToken = default);
}

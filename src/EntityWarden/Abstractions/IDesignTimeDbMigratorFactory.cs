
namespace EntityWarden;

public interface IDesignTimeDbMigratorFactory
{
    ValueTask ConfigureAsync(
        DbMigratorOptionsBuilder options,
        string[] args,
        CancellationToken cancellationToken = default);
}

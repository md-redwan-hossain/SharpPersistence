
namespace EntityWarden;

public interface IDesignTimeEntityWardenFactory
{
    ValueTask ConfigureAsync(
        EntityWardenOptionsBuilder options,
        string[] args,
        CancellationToken cancellationToken = default);
}

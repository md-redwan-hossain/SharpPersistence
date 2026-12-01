namespace SharpPersistence.Migrator.Configuration;

internal sealed class MigrationExecutionOptions
{
    public TimeSpan? LockWaitTimeout { get; internal set; }
    public TimeSpan? StatementTimeout { get; internal set; }
    public int MaxLockRetries { get; internal set; }
    public TimeSpan InitialRetryDelay { get; internal set; } = TimeSpan.FromSeconds(2);
}

public sealed class MigrationExecutionOptionsBuilder
{
    private readonly MigrationExecutionOptions _options;

    internal MigrationExecutionOptionsBuilder(MigrationExecutionOptions options)
    {
        _options = options;
    }

    public MigrationExecutionOptionsBuilder WithLockWaitTimeout(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Lock wait timeout must be greater than zero.");
        }

        _options.LockWaitTimeout = timeout;
        return this;
    }

    public MigrationExecutionOptionsBuilder WithStatementTimeout(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Statement timeout must be greater than zero.");
        }

        _options.StatementTimeout = timeout;
        return this;
    }

    public MigrationExecutionOptionsBuilder WithMaxLockRetries(int maxRetries)
    {
        if (maxRetries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRetries), maxRetries, "Max lock retries cannot be negative.");
        }

        _options.MaxLockRetries = maxRetries;
        return this;
    }

    public MigrationExecutionOptionsBuilder WithInitialRetryDelay(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(delay), delay, "Initial retry delay must be greater than zero.");
        }

        _options.InitialRetryDelay = delay;
        return this;
    }
}

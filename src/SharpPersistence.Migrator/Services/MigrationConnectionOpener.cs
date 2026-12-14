using System.Data;
using System.Data.Common;
using SharpPersistence.Migrator.Configuration;

namespace SharpPersistence.Migrator.Services;

internal sealed class MigrationConnectionOpener(
    DbMigratorOptions options,
    IServiceProvider serviceProvider)
{
    public async Task<DbConnection> OpenAsync(CancellationToken ct)
    {
        if (options.ConnectionFactory is null)
        {
            throw new InvalidOperationException(
                "No database connection factory configured. Pass a connection factory to UsePostgreSql(...) or UseOracle(...) inside AddDbMigrator.");
        }

        var conn = options.ConnectionFactory(serviceProvider)
                   ?? throw new InvalidOperationException("ConnectionFactory returned null.");

        if (conn.State != ConnectionState.Open)
        {
            try
            {
                await conn.OpenAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await conn.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        return conn;
    }

    internal const int CatalogCommandTimeoutSeconds = 120;

    internal static void ApplyCatalogCommandTimeout(DbCommand cmd, bool overrideZero = false)
    {
        if (overrideZero
                ? (cmd.CommandTimeout <= 0 || cmd.CommandTimeout < CatalogCommandTimeoutSeconds)
                : (cmd.CommandTimeout > 0 && cmd.CommandTimeout < CatalogCommandTimeoutSeconds))
        {
            cmd.CommandTimeout = CatalogCommandTimeoutSeconds;
        }
    }
}

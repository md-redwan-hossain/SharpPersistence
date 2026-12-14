using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using static SharpPersistence.Migrator.Dialects.SqlFormatHelper;

namespace SharpPersistence.Migrator.Dialects;

internal sealed partial class OracleMigrationDialect
{
    public async Task<IReadOnlyList<DoctorCheckItem>> CheckServerFeatureCompatibilityAsync(
        DbConnection conn,
        IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)> models,
        CancellationToken ct)
    {
        var items = new List<DoctorCheckItem>();
        string? compatibleParam = null;
        string? maxStringSize = null;

        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT NAME, VALUE FROM V$PARAMETER WHERE NAME IN ('compatible', 'max_string_size')";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var name = reader.IsDBNull(0) ? null : reader.GetString(0);
                var val = reader.IsDBNull(1) ? null : reader.GetString(1);
                if (string.Equals(name, "compatible", StringComparison.OrdinalIgnoreCase))
                {
                    compatibleParam = val;
                }
                else if (string.Equals(name, "max_string_size", StringComparison.OrdinalIgnoreCase))
                {
                    maxStringSize = val;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (OraclePermissionChecker.IsPrivilegeOrMissingViewError(ex))
            {
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Warning,
                    $"Unable to read Oracle V$PARAMETER ('compatible', 'max_string_size'): {ex.Message}",
                    Hint: """Grant SELECT ON SYS.V_$PARAMETER to the migration user: GRANT SELECT ON SYS.V_$PARAMETER TO "<user>";"""));
            }
            else
            {
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Failed to query Oracle V$PARAMETER ('compatible', 'max_string_size'): {ex.Message}"));
            }
        }

        items.AddRange(EvaluateServerFeatureCompatibility(
            compatibility,
            conn.ServerVersion,
            compatibleParam,
            maxStringSize,
            models));

        return items;
    }

    internal static IReadOnlyList<DoctorCheckItem> EvaluateServerFeatureCompatibility(
        OracleDbCompatibility configuredCompatibility,
        string? serverVersion,
        string? compatibleParameter,
        string? maxStringSize,
        IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)> models)
    {
        var items = new List<DoctorCheckItem>();

        var hasServer = TryParseMajorMinor(serverVersion, out var serverMajor, out var serverMinor);
        var hasCompat = TryParseMajorMinor(compatibleParameter, out var compatMajor, out var compatMinor);

        int effectiveMajor;
        int effectiveMinor;
        if (hasServer && hasCompat)
        {
            if (compatMajor < serverMajor || (compatMajor == serverMajor && compatMinor < serverMinor))
            {
                effectiveMajor = compatMajor;
                effectiveMinor = compatMinor;
            }
            else
            {
                effectiveMajor = serverMajor;
                effectiveMinor = serverMinor;
            }
        }
        else if (hasCompat)
        {
            effectiveMajor = compatMajor;
            effectiveMinor = compatMinor;
        }
        else if (hasServer)
        {
            effectiveMajor = serverMajor;
            effectiveMinor = serverMinor;
        }
        else
        {
            effectiveMajor = 0;
            effectiveMinor = 0;
        }

        var versionSummary = BuildVersionSummary(serverVersion, compatibleParameter);

        if (effectiveMajor > 0)
        {
            var requiredMajor = configuredCompatibility switch
            {
                OracleDbCompatibility.Oracle19 => 19,
                OracleDbCompatibility.Oracle21 => 21,
                OracleDbCompatibility.Oracle23 => 23,
                _ => 19
            };

            if (effectiveMajor < requiredMajor)
            {
                var suggestedCompat = effectiveMajor >= 21
                    ? nameof(OracleDbCompatibility.Oracle21)
                    : nameof(OracleDbCompatibility.Oracle19);
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Configured Oracle compatibility is {configuredCompatibility} (requires Oracle {requiredMajor}+), but the connected database effective version is {effectiveMajor}.{effectiveMinor} ({versionSummary}).",
                    Hint: $"Use .WithCompatibility(OracleDbCompatibility.{suggestedCompat}) or upgrade the Oracle database and its COMPATIBLE parameter to {requiredMajor}.0.0+."));
            }
        }

        var isStandardStringSize = string.Equals(maxStringSize?.Trim(), "STANDARD", StringComparison.OrdinalIgnoreCase);
        var maxIdentifierBytes = effectiveMajor > 0 && (effectiveMajor < 12 || (effectiveMajor == 12 && effectiveMinor < 2))
            ? 30
            : 128;

        foreach (var (registry, model) in models)
        {
            var regName = registry.GetType().Name;
            if (model.Sequences is not null)
            {
                foreach (var seq in model.Sequences)
                {
                    CheckIdentifierLength(regName, "Sequence", seq.Name, seq.Name, maxIdentifierBytes, versionSummary, items);
                }
            }

            foreach (var table in model.Tables)
            {
                CheckIdentifierLength(regName, "Table", table.TableName, table.QualifiedName, maxIdentifierBytes, versionSummary, items);

                if (table.PrimaryKey is not null)
                {
                    CheckIdentifierLength(regName, "Primary key", table.PrimaryKey.Name, $"{table.QualifiedName}.{table.PrimaryKey.Name}", maxIdentifierBytes, versionSummary, items);
                }

                foreach (var col in table.Columns)
                {
                    CheckIdentifierLength(regName, "Column", col.ColumnName, $"{table.QualifiedName}.{col.ColumnName}", maxIdentifierBytes, versionSummary, items);

                    var sqlType = col.SqlType?.Trim() ?? string.Empty;
                    if (effectiveMajor > 0)
                    {
                        if (effectiveMajor < 21 && string.Equals(sqlType, "JSON", StringComparison.OrdinalIgnoreCase))
                        {
                            items.Add(new DoctorCheckItem(
                                DoctorSeverity.Error,
                                $"[{regName}] Column '{table.QualifiedName}.{col.ColumnName}' uses native Oracle JSON type, which requires Oracle 21c+ ({versionSummary}).",
                                Hint: "Use CLOB/BLOB/VARCHAR2 with an IS JSON check constraint on Oracle 19c, or upgrade to Oracle 21c+."));
                        }

                        if (effectiveMajor < 23 && string.Equals(sqlType, "BOOLEAN", StringComparison.OrdinalIgnoreCase))
                        {
                            items.Add(new DoctorCheckItem(
                                DoctorSeverity.Error,
                                $"[{regName}] Column '{table.QualifiedName}.{col.ColumnName}' uses native Oracle BOOLEAN type, which requires Oracle 23ai+ ({versionSummary}).",
                                Hint: "Use NUMBER(1) on Oracle 19c/21c, or upgrade to Oracle 23ai+."));
                        }
                    }

                    if (isStandardStringSize && TryParseOracleTypeLength(sqlType, out var baseType, out var declaredLength))
                    {
                        if (string.Equals(baseType, "VARCHAR2", StringComparison.OrdinalIgnoreCase) && declaredLength > 4000)
                        {
                            items.Add(new DoctorCheckItem(
                                DoctorSeverity.Error,
                                $"[{regName}] Column '{table.QualifiedName}.{col.ColumnName}' declares {sqlType}, which exceeds the 4000-byte limit when MAX_STRING_SIZE = STANDARD (will fail with ORA-00910).",
                                Hint: "Use CLOB, reduce length to <= 4000, or enable MAX_STRING_SIZE = EXTENDED on the Oracle database."));
                        }
                        else if (string.Equals(baseType, "NVARCHAR2", StringComparison.OrdinalIgnoreCase) && declaredLength > 2000)
                        {
                            items.Add(new DoctorCheckItem(
                                DoctorSeverity.Error,
                                $"[{regName}] Column '{table.QualifiedName}.{col.ColumnName}' declares {sqlType}, which exceeds the 2000-character (4000-byte AL16UTF16) limit when MAX_STRING_SIZE = STANDARD (will fail with ORA-00910).",
                                Hint: "Use NCLOB, reduce length to <= 2000, or enable MAX_STRING_SIZE = EXTENDED on the Oracle database."));
                        }
                        else if (string.Equals(baseType, "RAW", StringComparison.OrdinalIgnoreCase) && declaredLength > 2000)
                        {
                            items.Add(new DoctorCheckItem(
                                DoctorSeverity.Error,
                                $"[{regName}] Column '{table.QualifiedName}.{col.ColumnName}' declares {sqlType}, which exceeds the 2000-byte limit when MAX_STRING_SIZE = STANDARD (will fail with ORA-00910).",
                                Hint: "Use BLOB, reduce length to <= 2000, or enable MAX_STRING_SIZE = EXTENDED on the Oracle database."));
                        }
                    }
                }

                foreach (var ix in table.Indexes)
                {
                    CheckIdentifierLength(regName, "Index", ix.Name, $"{table.QualifiedName}.{ix.Name}", maxIdentifierBytes, versionSummary, items);
                }

                foreach (var fk in table.ForeignKeys)
                {
                    CheckIdentifierLength(regName, "Foreign key", fk.Name, $"{table.QualifiedName}.{fk.Name}", maxIdentifierBytes, versionSummary, items);
                }

                foreach (var ck in table.CheckConstraints)
                {
                    CheckIdentifierLength(regName, "Check constraint", ck.Name, $"{table.QualifiedName}.{ck.Name}", maxIdentifierBytes, versionSummary, items);
                }
            }
        }

        return items;
    }

    private static void CheckIdentifierLength(
        string regName,
        string objectKind,
        string identifier,
        string displayLocation,
        int maxBytes,
        string versionSummary,
        List<DoctorCheckItem> items)
    {
        if (string.IsNullOrEmpty(identifier))
        {
            return;
        }

        var byteCount = Encoding.UTF8.GetByteCount(identifier);
        if (byteCount > maxBytes)
        {
            items.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                $"[{regName}] {objectKind} '{displayLocation}' is {byteCount} bytes, exceeding Oracle's {maxBytes}-byte identifier limit ({versionSummary}).",
                Hint: maxBytes == 30
                    ? "Shorten the identifier to <= 30 bytes or raise Oracle COMPATIBLE to 12.2.0+."
                    : "Shorten the identifier to <= 128 bytes."));
        }
    }

    private static string BuildVersionSummary(string? serverVersion, string? compatibleParameter)
    {
        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(serverVersion))
        {
            parts.Add($"server: {serverVersion.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(compatibleParameter))
        {
            parts.Add($"COMPATIBLE: {compatibleParameter.Trim()}");
        }

        return parts.Count > 0 ? string.Join(", ", parts) : "version unknown";
    }

    private static bool TryParseMajorMinor(string? versionText, out int major, out int minor)
    {
        major = 0;
        minor = 0;
        if (string.IsNullOrWhiteSpace(versionText))
        {
            return false;
        }

        var span = versionText.AsSpan().Trim();
        var i = 0;
        while (i < span.Length && !char.IsDigit(span[i]))
        {
            i++;
        }

        var startMajor = i;
        while (i < span.Length && char.IsDigit(span[i]))
        {
            i++;
        }

        if (i == startMajor || !int.TryParse(span[startMajor..i], NumberStyles.None, CultureInfo.InvariantCulture, out major))
        {
            return false;
        }

        if (i < span.Length && span[i] == '.')
        {
            i++;
            var startMinor = i;
            while (i < span.Length && char.IsDigit(span[i]))
            {
                i++;
            }

            if (i > startMinor)
            {
                int.TryParse(span[startMinor..i], NumberStyles.None, CultureInfo.InvariantCulture, out minor);
            }
        }

        return true;
    }

    private static bool TryParseOracleTypeLength(string sqlType, out string baseType, out int length)
    {
        baseType = string.Empty;
        length = 0;
        var openParen = sqlType.IndexOf('(');
        var closeParen = sqlType.IndexOf(')', openParen + 1);
        if (openParen <= 0 || closeParen <= openParen + 1)
        {
            return false;
        }

        baseType = sqlType[..openParen].Trim();
        var inner = sqlType[(openParen + 1)..closeParen].Trim();
        var spaceIdx = inner.IndexOf(' ');
        var numSpan = spaceIdx > 0 ? inner.AsSpan(0, spaceIdx) : inner.AsSpan();
        return int.TryParse(numSpan, NumberStyles.None, CultureInfo.InvariantCulture, out length);
    }

}

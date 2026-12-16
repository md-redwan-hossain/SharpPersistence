using System.Data.Common;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal static class DataPreflightHelper
{
    internal const int QueryTimeoutSeconds = 5;

    internal static DoctorCheckItem BuildViolationItem(DataPreflightCheck check, bool isOracle)
    {
        var severity = check.HasPriorDataModificationOnTable
            ? DoctorSeverity.Warning
            : DoctorSeverity.Error;
        var prefix = $"{check.ScriptName} (stmt #{check.StatementNumber}) | {check.FormatTarget()}";
        var priorNote = check.HasPriorDataModificationOnTable
            ? " (downgraded to warning because an earlier UPDATE/DELETE in pending scripts modifies this table)"
            : string.Empty;

        return check.Kind switch
        {
            DataPreflightCheckKind.AddNotNullColumnWithoutDefault => new DoctorCheckItem(
                severity,
                $"{prefix}: adding NOT NULL column without DEFAULT on a non-empty table{priorNote}.",
                Hint: isOracle
                    ? "Add a DEFAULT value in the migration or add the column nullable, backfill existing rows, then MODIFY NOT NULL."
                    : "Add a DEFAULT value in the migration or add the column nullable, backfill existing rows, then SET NOT NULL."),

            DataPreflightCheckKind.SetColumnNotNull => new DoctorCheckItem(
                severity,
                $"{prefix}: existing rows contain NULL values{priorNote}.",
                Hint: "Backfill NULL rows with an UPDATE statement before setting NOT NULL."),

            DataPreflightCheckKind.ShrinkColumnLength => new DoctorCheckItem(
                severity,
                $"{prefix}: existing rows exceed new max length {check.TargetTypeLabel}{priorNote}.",
                Hint: $"Truncate or update values longer than {check.TargetMaxLength} {(check.TargetLengthIsBytes ? "byte(s)" : "character(s)")} before shrinking the column."),

            DataPreflightCheckKind.NarrowNumericType => new DoctorCheckItem(
                severity,
                $"{prefix}: existing rows contain values outside target type {check.TargetTypeLabel}{priorNote}.",
                Hint: $"Update out-of-range values before narrowing the column to {check.TargetTypeLabel}."),

            DataPreflightCheckKind.AddUniqueConstraint => new DoctorCheckItem(
                severity,
                $"{prefix}: existing rows contain duplicate values{priorNote}.",
                Hint: "Deduplicate existing rows before adding the UNIQUE constraint or unique index."),

            _ => new DoctorCheckItem(severity, $"{prefix}: data preflight violation{priorNote}.")
        };
    }

    internal static DoctorCheckItem BuildTimeoutWarning(DataPreflightCheck check) =>
        new(
            DoctorSeverity.Warning,
            $"{check.ScriptName} (stmt #{check.StatementNumber}) | {check.FormatTarget()}: data preflight scan timed out after {QueryTimeoutSeconds}s.",
            Hint: "Verify data manually or pass --skip-data-check if you already checked this table.");

    internal static bool TryComputePowerOfTen(int intDigits, out decimal limit)
    {
        limit = 0m;
        if (intDigits < 0 || intDigits > 28)
        {
            return false;
        }

        decimal value = 1m;
        for (var i = 0; i < intDigits; i++)
        {
            value *= 10m;
        }

        limit = value;
        return true;
    }

    internal static string FormatTableRef(string? schema, string tableName) =>
        string.IsNullOrWhiteSpace(schema)
            ? QuoteIdent(tableName)
            : $"{QuoteIdent(schema)}.{QuoteIdent(tableName)}";

    internal static string QuoteIdent(string ident) =>
        $"\"{ident.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    internal static void AddParam(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}

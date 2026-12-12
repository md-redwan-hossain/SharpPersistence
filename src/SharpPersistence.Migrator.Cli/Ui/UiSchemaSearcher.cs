using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Cli.Ui;

internal static class UiSchemaSearcher
{
    public static UiSearchResponseDto Search(
        IReadOnlyList<(string RegistryName, DbMigratorModel Model)> scannedRegistries,
        string? query,
        int limit = 40)
    {
        var q = (query ?? string.Empty).Trim();
        var clampedLimit = Math.Clamp(limit, 1, 100);
        if (q.Length < 2)
        {
            return new UiSearchResponseDto(q, []);
        }

        var entities = new List<UiSearchHitDto>(clampedLimit);
        var cols = new List<UiSearchHitDto>(clampedLimit);
        var indexes = new List<UiSearchHitDto>(clampedLimit);
        var fks = new List<UiSearchHitDto>(clampedLimit);
        var checks = new List<UiSearchHitDto>(clampedLimit);
        var exclusions = new List<UiSearchHitDto>(clampedLimit);

        var allCoreBucketsFull = false;
        foreach (var (registryName, model) in scannedRegistries)
        {
            if (allCoreBucketsFull)
            {
                break;
            }

            foreach (var t in model.Tables)
            {
                var shortEntity = UiDataService.GetShortName(t.EntityName);

                if (entities.Count < clampedLimit &&
                    (shortEntity.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                     t.EntityName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                     t.TableName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                     t.QualifiedName.Contains(q, StringComparison.OrdinalIgnoreCase)))
                {
                    entities.Add(new UiSearchHitDto(
                        Kind: "Entity",
                        Name: shortEntity,
                        Detail: t.QualifiedName,
                        RegistryName: registryName,
                        EntityName: t.EntityName,
                        ShortEntityName: shortEntity,
                        QualifiedName: t.QualifiedName));
                }

                if (cols.Count < clampedLimit)
                {
                    foreach (var c in t.Columns)
                    {
                        if (cols.Count >= clampedLimit) break;
                        if (c.ColumnName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            c.PropertyName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            c.SqlType.Contains(q, StringComparison.OrdinalIgnoreCase))
                        {
                            cols.Add(new UiSearchHitDto(
                                Kind: "Column",
                                Name: c.ColumnName,
                                Detail: $"{c.PropertyName} ({c.SqlType})",
                                RegistryName: registryName,
                                EntityName: t.EntityName,
                                ShortEntityName: shortEntity,
                                QualifiedName: t.QualifiedName));
                        }
                    }
                }

                if (indexes.Count < clampedLimit)
                {
                    foreach (var ix in t.Indexes)
                    {
                        if (indexes.Count >= clampedLimit) break;
                        if (ix.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            ix.Keys.Any(k => k.DisplayText.Contains(q, StringComparison.OrdinalIgnoreCase)))
                        {
                            indexes.Add(new UiSearchHitDto(
                                Kind: "Index",
                                Name: ix.Name,
                                Detail: $"{(ix.IsUnique ? "UNIQUE " : string.Empty)}({string.Join(", ", ix.Keys.Select(static k => k.DisplayText))})",
                                RegistryName: registryName,
                                EntityName: t.EntityName,
                                ShortEntityName: shortEntity,
                                QualifiedName: t.QualifiedName));
                        }
                    }
                }

                if (fks.Count < clampedLimit)
                {
                    foreach (var fk in t.ForeignKeys)
                    {
                        if (fks.Count >= clampedLimit) break;
                        if (fk.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            fk.PrincipalTable.Contains(q, StringComparison.OrdinalIgnoreCase))
                        {
                            fks.Add(new UiSearchHitDto(
                                Kind: "ForeignKey",
                                Name: fk.Name,
                                Detail: $"({string.Join(", ", fk.DependentColumns)}) -> {fk.PrincipalTable}({string.Join(", ", fk.PrincipalColumns)})",
                                RegistryName: registryName,
                                EntityName: t.EntityName,
                                ShortEntityName: shortEntity,
                                QualifiedName: t.QualifiedName));
                        }
                    }
                }

                if (checks.Count < clampedLimit)
                {
                    foreach (var ck in t.CheckConstraints)
                    {
                        if (checks.Count >= clampedLimit) break;
                        if (ck.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            ck.Sql.Contains(q, StringComparison.OrdinalIgnoreCase))
                        {
                            checks.Add(new UiSearchHitDto(
                                Kind: "CheckConstraint",
                                Name: ck.Name,
                                Detail: ck.Sql,
                                RegistryName: registryName,
                                EntityName: t.EntityName,
                                ShortEntityName: shortEntity,
                                QualifiedName: t.QualifiedName));
                        }
                    }
                }

                if (exclusions.Count < clampedLimit && t.ExclusionConstraints is { Count: > 0 })
                {
                    foreach (var ex in t.ExclusionConstraints)
                    {
                        if (exclusions.Count >= clampedLimit) break;
                        if (ex.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            ex.Method.Contains(q, StringComparison.OrdinalIgnoreCase))
                        {
                            exclusions.Add(new UiSearchHitDto(
                                Kind: "ExclusionConstraint",
                                Name: ex.Name,
                                Detail: $"EXCLUDE USING {ex.Method}",
                                RegistryName: registryName,
                                EntityName: t.EntityName,
                                ShortEntityName: shortEntity,
                                QualifiedName: t.QualifiedName));
                        }
                    }
                }

                var totalHits = entities.Count + cols.Count + indexes.Count + fks.Count + checks.Count + exclusions.Count;
                if ((entities.Count >= clampedLimit && totalHits >= clampedLimit * 2) ||
                    totalHits >= clampedLimit * 3)
                {
                    allCoreBucketsFull = true;
                    break;
                }
            }
        }

        // Round-robin pick across categories so abundant column matches never starve entities/indexes/FKs/constraints.
        var hits = new List<UiSearchHitDto>(clampedLimit);
        List<UiSearchHitDto>[] buckets = [entities, cols, indexes, fks, checks, exclusions];
        var indices = new int[buckets.Length];
        while (hits.Count < clampedLimit)
        {
            var addedAny = false;
            for (var b = 0; b < buckets.Length && hits.Count < clampedLimit; b++)
            {
                if (indices[b] < buckets[b].Count)
                {
                    hits.Add(buckets[b][indices[b]++]);
                    addedAny = true;
                }
            }

            if (!addedAny)
            {
                break;
            }
        }

        return new UiSearchResponseDto(q, hits);
    }
}

; Unshipped analyzer releases
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
SPM017 | SharpPersistence.Migrator | Error | DbContext decorated with BindEntityRegistry requires SharpPersistence.Migrator.EfCore.PostgreSql or SharpPersistence.Migrator.EfCore.Oracle to auto-generate OnModelCreating

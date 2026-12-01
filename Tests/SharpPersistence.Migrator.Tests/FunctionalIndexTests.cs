using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Diffing;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.PostgreSql;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class FunctionalIndexTests
{
    private sealed class FuncUser
    {
        public Guid Id { get; set; }
        public Guid TenantId { get; set; }
        public string Email { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string Code { get; set; } = string.Empty;
        public decimal UnitPrice { get; set; }
        public int Quantity { get; set; }
        public string Status { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
    }

    private sealed class PgFuncUserConfig : IEntityConfiguration<FuncUser>
    {
        public void Configure(EntityBuilder<FuncUser> builder)
        {
            builder.ToTable("users", "sales");
            builder.HasKey(x => x.Id);

            builder.HasFunctionalIndex("ix_users_lower_email",
                    expr => expr.Column(x => x.Email).Lower())
                .IsUnique()
                .IsCreatedConcurrently();

            builder.HasFunctionalIndex("ix_users_tenant_code_total", ix =>
            {
                ix.Column(x => x.TenantId);
                ix.Expression(expr => expr.Column(x => x.Code).Trim().Upper()).Descending();
                ix.Expression(expr => expr.Column(x => x.UnitPrice).Math().MultiplyBy(x => x.Quantity));
            })
            .IncludeProperties(x => x.Status)
            .HasFilter(expr => expr.Column(x => x.IsDeleted).EqualTo(false));

            builder.HasFunctionalIndex("ix_users_lower_name_trgm", ix =>
            {
                ix.Expression(expr => expr.Column(x => x.FullName).Lower())
                  .HasOperator("gin_trgm_ops");
            })
            .HasMethod(PostgresIndexMethod.Gin);
        }
    }

    private sealed class PgFuncUserRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder) => builder.Map<FuncUser, PgFuncUserConfig>();
    }

    private sealed class OracleFuncUserConfig : IEntityConfiguration<FuncUser>
    {
        public void Configure(EntityBuilder<FuncUser> builder)
        {
            builder.ToTable("USERS", "SALES");
            builder.HasKey(x => x.Id);

            builder.HasFunctionalIndex("IX_USERS_LOWER_EMAIL",
                    expr => expr.Column(x => x.Email).Lower())
                .IsUnique();

            builder.HasFunctionalIndex("IX_USERS_TENANT_UPPER_CODE", ix =>
            {
                ix.Column(x => x.TenantId);
                ix.Expression(expr => expr.Column(x => x.Code).Trim().Upper()).Descending();
            });
        }
    }

    private sealed class OracleFuncUserRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder) => builder.Map<FuncUser, OracleFuncUserConfig>();
    }

    private sealed class PgFuncUserConfigV2 : IEntityConfiguration<FuncUser>
    {
        public void Configure(EntityBuilder<FuncUser> builder)
        {
            builder.ToTable("users", "sales");
            builder.HasKey(x => x.Id);

            // Changed Lower() -> Trim().Lower()
            builder.HasFunctionalIndex("ix_users_lower_email",
                    expr => expr.Column(x => x.Email).Trim().Lower())
                .IsUnique();
        }
    }

    private sealed class PgFuncUserRegistryV1 : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder) => builder.Map<FuncUser, PgFuncUserConfigV1>();
    }

    private sealed class PgFuncUserConfigV1 : IEntityConfiguration<FuncUser>
    {
        public void Configure(EntityBuilder<FuncUser> builder)
        {
            builder.ToTable("users", "sales");
            builder.HasKey(x => x.Id);

            builder.HasFunctionalIndex("ix_users_lower_email",
                    expr => expr.Column(x => x.Email).Lower())
                .IsUnique();
        }
    }

    private sealed class PgFuncUserRegistryV2 : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder) => builder.Map<FuncUser, PgFuncUserConfigV2>();
    }

    [Fact]
    public void Postgres_FunctionalIndexes_EmitValidExpressionIncludeFilterOperatorAndConcurrentDdl()
    {
        var model = SchemaScanner.ScanRegistry(
            new PgFuncUserRegistry(),
            SqlDialect.PostgreSql,
            SqlIdentifierCase.LowerSnakeCase);

        var diff = StandaloneSchemaDiffer.GenerateDiff(model, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false);

        Assert.Contains(
            """CREATE UNIQUE INDEX CONCURRENTLY IF NOT EXISTS "ix_users_lower_email" ON "sales"."users" ((LOWER("email")));""",
            diff.SqlScript);
        Assert.Contains(
            """CREATE INDEX IF NOT EXISTS "ix_users_tenant_code_total" ON "sales"."users" ("tenant_id", (UPPER(TRIM("code"))) DESC, ("unit_price" * "quantity")) INCLUDE ("status") WHERE "is_deleted" = FALSE;""",
            diff.SqlScript);
        Assert.Contains(
            """CREATE INDEX IF NOT EXISTS "ix_users_lower_name_trgm" ON "sales"."users" USING gin ((LOWER("full_name")) gin_trgm_ops);""",
            diff.SqlScript);
    }

    [Fact]
    public void Oracle_FunctionalIndexes_EmitValidFunctionBasedIndexDdl()
    {
        var model = SchemaScanner.ScanRegistry(
            new OracleFuncUserRegistry(),
            SqlDialect.Oracle,
            SqlIdentifierCase.UpperSnakeCase);

        var diff = StandaloneSchemaDiffer.GenerateDiff(
            model,
            null,
            SqlDialect.Oracle,
            interactiveRenamePrompt: false,
            oracleCompatibility: OracleDbCompatibility.Oracle23);

        Assert.Contains(
            """CREATE UNIQUE INDEX IF NOT EXISTS "SALES"."IX_USERS_LOWER_EMAIL" ON "SALES"."USERS" (LOWER("EMAIL"));""",
            diff.SqlScript);
        Assert.Contains(
            """CREATE INDEX IF NOT EXISTS "SALES"."IX_USERS_TENANT_UPPER_CODE" ON "SALES"."USERS" ("TENANT_ID", UPPER(TRIM("CODE")) DESC);""",
            diff.SqlScript);
    }

    [Fact]
    public void Differ_ChangingFunctionalIndexExpression_DropsAndRecreatesIndex()
    {
        var v1 = SchemaScanner.ScanRegistry(new PgFuncUserRegistryV1(), SqlDialect.PostgreSql, SqlIdentifierCase.LowerSnakeCase);
        var init = StandaloneSchemaDiffer.GenerateDiff(v1, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false);

        var noChange = StandaloneSchemaDiffer.GenerateDiff(v1, init.UpdatedSnapshotJson, SqlDialect.PostgreSql, interactiveRenamePrompt: false);
        Assert.False(noChange.HasChanges);

        var v2 = SchemaScanner.ScanRegistry(new PgFuncUserRegistryV2(), SqlDialect.PostgreSql, SqlIdentifierCase.LowerSnakeCase);
        var update = StandaloneSchemaDiffer.GenerateDiff(v2, init.UpdatedSnapshotJson, SqlDialect.PostgreSql, interactiveRenamePrompt: false);

        Assert.True(update.HasChanges);
        Assert.Contains("""DROP INDEX IF EXISTS "sales"."ix_users_lower_email";""", update.SqlScript);
        Assert.Contains("""CREATE UNIQUE INDEX IF NOT EXISTS "ix_users_lower_email" ON "sales"."users" ((LOWER(TRIM("email"))));""", update.SqlScript);
    }

    [Fact]
    public void HasFunctionalIndex_EmptyNameOrEmptyKeys_ThrowsArgumentException()
    {
        var td = new TableDefinition(typeof(FuncUser), "users", null, SqlDialect.PostgreSql, SqlIdentifierCase.LowerSnakeCase);
        var eb = new EntityBuilder<FuncUser>(td);

        Assert.Throws<ArgumentException>(() => eb.HasFunctionalIndex("  ", expr => expr.Column(x => x.Email).Lower()));
        Assert.Throws<ArgumentException>(() => eb.HasFunctionalIndex("ix_empty", _ => { }));
    }
}

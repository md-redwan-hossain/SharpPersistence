# Check Constraints & Sequences

## Check Constraints

You can define check constraints using either raw SQL or the type-safe `ISqlPredicateBuilder<TEntity>` lambda overload (which inherits your configured `SqlDialect` and `SqlIdentifierCase`):

```csharp
// Type-safe check constraint
builder.HasCheckConstraint("ck_orders_amount",
    cc => cc.Column(x => x.Amount).GreaterThan(0m));

// Conditional check constraint
builder.HasCheckConstraint("ck_orders_shipped_at",
    cc => cc.If(cc.Column(x => x.Status).EqualTo(OrderStatus.Shipped))
            .Then(cc.Column(x => x.ShippedAt).IsNotNull()));

// Raw SQL check constraint
builder.HasCheckConstraint("ck_orders_currency", "char_length(\"currency\") = 3");
```

### Per-Constraint Builder Overrides

The typed `HasCheckConstraint` overload returns `CheckConstraintBuilder<TEntity>` for per-constraint overrides:

```csharp
builder.HasCheckConstraint("ck_orders_country",
        cc => cc.NestedColumn(x => x.ShippingAddress.Country).Length().In(2, 3))
    .UseDelimitedIdentifiers(false)
    .UseNestedColumnSeparator("__");
```

You can also set defaults globally in `AddEntityWarden`:

```csharp
opt.ConfigureSqlExpressionBuilder(expr => expr
    .UseDelimitedIdentifiers(true)
    .UseNestedColumnSeparator("_"));
```

## Sequences

A sequence generates unique, auto-incrementing numbers (for example, human-readable invoice or order numbers) independently of any single table's identity column. You can define database sequences inside the `Configure` method of your entity registry class:

```csharp
public void Configure(IEntityRegistryBuilder registry)
{
    registry.HasSequence<long>("order_number_seq", schema: "sales")
        .StartsAt(1000)
        .IncrementsBy(1)
        .HasMin(1000)
        .HasMax(999_999_999)
        .IsCyclic(false);
}
```

Then reference the sequence in a column default:

```csharp
builder.Property(x => x.OrderNumber)
    .HasDefaultValueSql("nextval('sales.order_number_seq')");
```

## Zero-Downtime Constraint Validation (`ValidateExistingRows(false)`)

To add a foreign key, check constraint, or `NOT NULL` constraint without scanning existing rows under a heavy lock, chain `.ValidateExistingRows(false)`:

```csharp
// Foreign Key: PG -> NOT VALID | Oracle -> ENABLE NOVALIDATE
builder.HasForeignKey(x => x.CustomerId)
    .References<Customer>(c => c.Id)
    .ValidateExistingRows(false);

// Check Constraint: PG -> NOT VALID | Oracle -> ENABLE NOVALIDATE
builder.HasCheckConstraint("ck_orders_amount", expr => expr.Column(x => x.Amount).GreaterThan(0))
    .ValidateExistingRows(false);

// NOT NULL Column (PostgreSQL 18+ & Oracle):
builder.Property(x => x.Region)
    .IsRequired()
    .ValidateExistingRows(false);
```

When you later remove `.ValidateExistingRows(false)` (or set `.ValidateExistingRows(true)`), `entity-warden generate` emits a non-destructive validation statement instead of dropping and recreating the constraint (`ALTER TABLE ... VALIDATE CONSTRAINT ...` on PostgreSQL; `ALTER TABLE ... MODIFY CONSTRAINT ... ENABLE VALIDATE` on Oracle).

`entity-warden doctor --check-db` automatically verifies that the connected server supports configured features:
- **PostgreSQL:** PG 18+ for `NOT NULL ... NOT VALID` and `VIRTUAL` generated columns; PG 15+ for `AreNullsDistinct(false)`.
- **Oracle:** `OracleDbCompatibility` (`Oracle19` / `Oracle21` / `Oracle23`) vs `min(serverVersion, COMPATIBLE)`, native `JSON` (21c+), native `BOOLEAN` (23ai+), `MAX_STRING_SIZE` byte/character limits, identifier byte limits (`30` vs `128`), and `SELECT ON SYS.V_$PARAMETER` access (see [Oracle Dialect](/migrator/oracle)).
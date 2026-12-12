import { AlertTriangle, Database, KeyRound, Link2, ListTree, Loader2, ShieldCheck, Table2 } from "lucide-react";
import type { UiAdaptOtherTableInspection } from "../../schemas/apiSchemas";

export function OtherTableInspector({
  inspection,
  loading,
  error,
}: {
  inspection: UiAdaptOtherTableInspection | null;
  loading: boolean;
  error: string | null;
}) {
  if (loading) {
    return (
      <div className="p-6 flex items-center gap-2 text-xs text-muted-foreground">
        <Loader2 className="w-4 h-4 animate-spin" />
        Loading live table structure...
      </div>
    );
  }

  if (error) {
    return (
      <div className="p-4 text-xs text-destructive flex items-center gap-2">
        <AlertTriangle className="w-4 h-4 shrink-0" />
        {error}
      </div>
    );
  }

  if (!inspection) {
    return (
      <div className="p-6 text-xs text-muted-foreground">
        Select an unmapped table on the left to inspect its live database columns, keys, indexes, and check constraints.
      </div>
    );
  }

  if (!inspection.found) {
    return (
      <div className="p-4 text-xs text-muted-foreground">
        Table <code className="font-mono">{inspection.tableName}</code> was not found in the live database.
      </div>
    );
  }

  const qualified = inspection.schema ? `${inspection.schema}.${inspection.tableName}` : inspection.tableName;

  return (
    <div className="p-4 space-y-4 text-xs">
      <div className="flex flex-wrap items-center justify-between gap-2 border-b border-border pb-2.5">
        <div className="flex items-center gap-2">
          <Table2 className="w-4 h-4 text-muted-foreground" />
          <span className="font-mono font-semibold text-sm text-foreground">{qualified}</span>
        </div>
        <div className="flex items-center gap-1.5">
          <span className="px-2 py-0.5 rounded bg-muted/60 border border-border/80 text-[11px] text-muted-foreground">
            {inspection.columns.length} cols
          </span>
          <span className="px-2 py-0.5 rounded bg-muted/60 border border-border/80 text-[11px] text-muted-foreground">
            {inspection.foreignKeys.length} FKs
          </span>
          <span className="px-2 py-0.5 rounded bg-muted/60 border border-border/80 text-[11px] text-muted-foreground">
            {inspection.indexes.length} indexes
          </span>
        </div>
      </div>

      {/* Columns */}
      <div>
        <div className="font-medium text-foreground mb-1.5 flex items-center gap-1.5">
          <Database className="w-3.5 h-3.5 text-muted-foreground" />
          Columns ({inspection.columns.length})
        </div>
        <div className="border border-border rounded-md overflow-hidden">
          <table className="w-full text-left border-collapse">
            <thead className="bg-muted/40 text-[11px] text-muted-foreground border-b border-border">
              <tr>
                <th className="px-2.5 py-1.5 font-medium">Column</th>
                <th className="px-2.5 py-1.5 font-medium">SQL Type</th>
                <th className="px-2.5 py-1.5 font-medium">Nullability</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-border/60 font-mono text-[11px]">
              {inspection.columns.map((col) => (
                <tr key={col.name} className="hover:bg-muted/20">
                  <td className="px-2.5 py-1.5 flex items-center gap-1.5">
                    <span>{col.name}</span>
                    {col.isPrimaryKey && (
                      <span className="inline-flex items-center gap-0.5 px-1.5 py-0 rounded bg-muted/60 border border-border/80 text-[10px] font-sans text-foreground">
                        <KeyRound className="w-2.5 h-2.5" /> PK
                      </span>
                    )}
                  </td>
                  <td className="px-2.5 py-1.5 text-muted-foreground">{col.sqlType}</td>
                  <td className="px-2.5 py-1.5 text-muted-foreground">{col.isNullable ? "NULL" : "NOT NULL"}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </div>

      {/* Foreign Keys */}
      {inspection.foreignKeys.length > 0 && (
        <div>
          <div className="font-medium text-foreground mb-1.5 flex items-center gap-1.5">
            <Link2 className="w-3.5 h-3.5 text-muted-foreground" />
            Foreign Keys ({inspection.foreignKeys.length})
          </div>
          <div className="space-y-1.5">
            {inspection.foreignKeys.map((fk) => {
              const target = fk.principalSchema ? `${fk.principalSchema}.${fk.principalTable}` : fk.principalTable;
              return (
                <div key={fk.name} className="px-2.5 py-1.5 rounded border border-border bg-muted/20 font-mono text-[11px] flex flex-wrap items-center justify-between gap-2">
                  <div>
                    <span className="font-semibold text-foreground">{fk.name}</span>
                    <span className="text-muted-foreground ml-2">
                      ({fk.columns.join(", ")}) -&gt; {target}({fk.principalColumns.join(", ")})
                    </span>
                  </div>
                  <div className="flex items-center gap-1.5 font-sans">
                    <span className="px-1.5 py-0.5 rounded bg-muted/60 border border-border/80 text-[10px]">
                      ON DELETE {fk.onDelete}
                    </span>
                    {!fk.isValidated && (
                      <span className="px-1.5 py-0.5 rounded bg-muted/60 border border-border/80 text-[10px]">
                        NOT VALIDATED
                      </span>
                    )}
                  </div>
                </div>
              );
            })}
          </div>
        </div>
      )}

      {/* Indexes */}
      {inspection.indexes.length > 0 && (
        <div>
          <div className="font-medium text-foreground mb-1.5 flex items-center gap-1.5">
            <ListTree className="w-3.5 h-3.5 text-muted-foreground" />
            Indexes ({inspection.indexes.length})
          </div>
          <div className="space-y-1.5">
            {inspection.indexes.map((idx) => (
              <div key={idx.name} className="px-2.5 py-1.5 rounded border border-border bg-muted/20 font-mono text-[11px] flex flex-wrap items-center justify-between gap-2">
                <div>
                  <span className="font-semibold text-foreground">{idx.name}</span>
                  <span className="text-muted-foreground ml-2">
                    ({idx.hasExpressionKey ? "expression" : idx.columns.join(", ")})
                  </span>
                </div>
                {idx.isUnique && (
                  <span className="px-1.5 py-0.5 rounded bg-muted/60 border border-border/80 text-[10px] font-sans">
                    UNIQUE
                  </span>
                )}
              </div>
            ))}
          </div>
        </div>
      )}

      {/* Check Constraints */}
      {inspection.checkConstraints.length > 0 && (
        <div>
          <div className="font-medium text-foreground mb-1.5 flex items-center gap-1.5">
            <ShieldCheck className="w-3.5 h-3.5 text-muted-foreground" />
            Check Constraints ({inspection.checkConstraints.length})
          </div>
          <div className="flex flex-wrap gap-1.5">
            {inspection.checkConstraints.map((ck) => (
              <span key={ck.name} className="px-2 py-0.5 rounded bg-muted/60 border border-border/80 font-mono text-[11px]">
                {ck.name}{!ck.isValidated ? " (NOT VALIDATED)" : ""}
              </span>
            ))}
          </div>
        </div>
      )}
    </div>
  );
}

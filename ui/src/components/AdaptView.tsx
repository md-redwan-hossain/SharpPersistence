import { useEffect, useMemo, useRef, useState } from "react";
import {
  AlertTriangle,
  Check,
  CheckCircle2,
  ChevronDown,
  ChevronRight,
  Copy,
  Database,
  KeyRound,
  Link2,
  ListTree,
  Loader2,
  RefreshCw,
  Search,
  ShieldCheck,
  Sparkles,
  Table2,
} from "lucide-react";
import { API_ROUTES } from "../lib/apiRoutes";
import {
  fetchValidatedJson,
  UiAdaptOtherTableInspectionSchema,
  UiAdaptReportSchema,
  type UiAdaptOtherTableInspection,
  type UiAdaptReport,
  type UiAdaptTable,
} from "../schemas/apiSchemas";
import { Badge } from "./ui/badge";
import { Button } from "./ui/button";

type FilterMode = "needs-alignment" | "all-owned" | "aligned" | "other-tables";

interface Props {
  report: UiAdaptReport | null;
  onReportLoaded: (data: UiAdaptReport) => void;
}

function buildTablePromptSection(t: UiAdaptTable): string {
  const lines: string[] = [];
  lines.push(`## ${t.entityName} (${t.qualifiedName}, Registry: ${t.registryName})`);

  if (t.columnMismatches.length > 0) {
    lines.push("### Type / Nullability Updates (Config Class)");
    for (const m of t.columnMismatches) {
      const csNull = m.cSharpIsNullable ? "NULL" : "NOT NULL";
      const dbNull = m.liveIsNullable ? "NULL" : "NOT NULL";
      lines.push(`- Column \`${m.columnName}\` (Property \`${m.propertyName}\`): C# \`${m.cSharpSqlType} ${csNull}\` -> DB \`${m.liveSqlType} ${dbNull}\``);
      if (m.configSnippet) {
        lines.push("```csharp");
        lines.push(m.configSnippet);
        lines.push("```");
      }
    }
  }

  if (t.unmappedColumns.length > 0) {
    lines.push("### Unmapped DB Columns (Entity Class + Config Class)");
    lines.push("Entity properties:");
    lines.push("```csharp");
    for (const u of t.unmappedColumns) {
      lines.push(u.propertySnippet);
    }
    lines.push("```");
    const configs = t.unmappedColumns.filter((u) => u.configSnippet).map((u) => u.configSnippet!);
    if (configs.length > 0) {
      lines.push("Config lines:");
      lines.push("```csharp");
      for (const cfg of configs) {
        lines.push(cfg);
      }
      lines.push("```");
    }
  }

  if (t.constraintSuggestions.length > 0) {
    lines.push("### Constraints & Indexes (Config Class)");
    for (const c of t.constraintSuggestions) {
      lines.push(`- [${c.kind}] \`${c.name}\`: ${c.summary}`);
      if (c.configSnippet) {
        lines.push("```csharp");
        lines.push(c.configSnippet);
        lines.push("```");
      } else if (c.note) {
        lines.push(`  - Note: ${c.note}`);
      }
    }
  }

  return lines.join("\n");
}

function buildAllAiPrompt(dialect: string, tables: UiAdaptTable[]): string {
  const targets = tables.filter((t) => !t.isAligned);
  const header = [
    `Align the following C# entity and SharpPersistence.Migrator configuration classes to match the live ${dialect} database schema.`,
    "Rules:",
    "- Treat the live database as the source of truth; apply ONLY the explicit changes listed below.",
    "- Do NOT remove or rename existing C# properties/constraints that are not mentioned below.",
    "- Include the `required` keyword on all added auto-properties (both nullable and non-nullable).",
    "- Use the exact SharpPersistence.Migrator fluent API snippets provided.",
    "",
  ];
  return [...header, ...targets.map(buildTablePromptSection)].join("\n");
}

function CopyInlineButton({ text, label }: { text: string; label?: string }) {
  const [copied, setCopied] = useState(false);

  const handleCopy = () => {
    void navigator.clipboard.writeText(text);
    setCopied(true);
    setTimeout(() => setCopied(false), 1500);
  };

  return (
    <button
      type="button"
      onClick={handleCopy}
      className="inline-flex items-center gap-1 px-2 py-0.5 rounded text-[11px] font-medium bg-muted/60 hover:bg-muted border border-border/80 text-muted-foreground hover:text-foreground transition cursor-pointer shrink-0"
      title={label ?? "Copy snippet"}
    >
      {copied ? <Check className="w-3 h-3 text-emerald-500" /> : <Copy className="w-3 h-3" />}
      {label && <span>{copied ? "Copied" : label}</span>}
    </button>
  );
}

function OtherTableInspector({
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

export function AdaptView({ report, onReportLoaded }: Props) {
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [selectedRegistry, setSelectedRegistry] = useState<string>("ALL");
  const [filterMode, setFilterMode] = useState<FilterMode>("needs-alignment");
  const [search, setSearch] = useState("");
  const [expanded, setExpanded] = useState<Record<string, boolean>>({});
  const [copiedAllAi, setCopiedAllAi] = useState(false);

  const [selectedOther, setSelectedOther] = useState<{ schema: string; table: string } | null>(null);
  const [otherInspection, setOtherInspection] = useState<UiAdaptOtherTableInspection | null>(null);
  const [otherLoading, setOtherLoading] = useState(false);
  const [otherError, setOtherError] = useState<string | null>(null);
  const otherAbortRef = useRef<AbortController | null>(null);

  useEffect(() => {
    return () => {
      otherAbortRef.current?.abort();
    };
  }, []);

  const runScan = async () => {
    setLoading(true);
    setError(null);
    try {
      const data = await fetchValidatedJson(
        API_ROUTES.adaptReport(),
        UiAdaptReportSchema
      );
      onReportLoaded(data);
      if (selectedRegistry !== "ALL" && !data.tables.some((t) => t.registryName === selectedRegistry)) {
        setSelectedRegistry("ALL");
      }
      if (!data.connected && data.error) {
        setError(data.error);
      }
    } catch (e) {
      setError(e instanceof Error ? e.message : "Failed to run adaptation scan.");
    } finally {
      setLoading(false);
    }
  };

  const inspectOtherTable = async (schema: string, table: string) => {
    otherAbortRef.current?.abort();
    const controller = new AbortController();
    otherAbortRef.current = controller;

    setSelectedOther({ schema, table });
    setOtherLoading(true);
    setOtherError(null);
    try {
      const data = await fetchValidatedJson(
        API_ROUTES.adaptOtherTable(schema, table),
        UiAdaptOtherTableInspectionSchema,
        controller.signal
      );
      if (controller.signal.aborted) return;
      setOtherInspection(data);
      if (!data.connected && data.error) {
        setOtherError(data.error);
      }
    } catch (e) {
      if (e instanceof DOMException && e.name === "AbortError") return;
      if (controller.signal.aborted) return;
      setOtherError(e instanceof Error ? e.message : "Failed to inspect table.");
    } finally {
      if (otherAbortRef.current === controller) {
        setOtherLoading(false);
      }
    }
  };

  const registries = useMemo(() => {
    if (!report) return [];
    return Array.from(new Set(report.tables.map((t) => t.registryName))).sort();
  }, [report]);

  const query = search.trim().toLowerCase();

  const registryScopedTables = useMemo(() => {
    if (!report) return [];
    return report.tables.filter(
      (t) => selectedRegistry === "ALL" || t.registryName === selectedRegistry
    );
  }, [report, selectedRegistry]);

  const filteredTables = useMemo(() => {
    return registryScopedTables.filter((t) => {
      if (filterMode === "needs-alignment" && t.isAligned) return false;
      if (filterMode === "aligned" && !t.isAligned) return false;
      if (!query) return true;
      return (
        t.entityName.toLowerCase().includes(query) ||
        t.tableName.toLowerCase().includes(query) ||
        t.qualifiedName.toLowerCase().includes(query) ||
        t.columnMismatches.some(
          (m) => m.columnName.toLowerCase().includes(query) || m.propertyName.toLowerCase().includes(query)
        ) ||
        t.unmappedColumns.some((u) => u.columnName.toLowerCase().includes(query))
      );
    });
  }, [registryScopedTables, filterMode, query]);

  const filteredOtherSchemas = useMemo(() => {
    if (!report) return [];
    return report.otherTablesBySchema
      .map((group) => ({
        schema: group.schema,
        tableNames: query
          ? group.tableNames.filter(
              (name) =>
                name.toLowerCase().includes(query) ||
                group.schema.toLowerCase().includes(query)
            )
          : group.tableNames,
      }))
      .filter((g) => g.tableNames.length > 0);
  }, [report, query]);

  const stats = useMemo(() => {
    const owned = registryScopedTables.length;
    const aligned = registryScopedTables.filter((t) => t.isAligned).length;
    const needsAlignment = owned - aligned;
    const mismatches = registryScopedTables.reduce((a, t) => a + t.columnMismatches.length, 0);
    const unmappedCols = registryScopedTables.reduce((a, t) => a + t.unmappedColumns.length, 0);
    const constraints = registryScopedTables.reduce((a, t) => a + t.constraintSuggestions.length, 0);
    const otherTables = report
      ? report.otherTablesBySchema.reduce((a, s) => a + s.tableNames.length, 0)
      : 0;
    return { owned, aligned, needsAlignment, mismatches, unmappedCols, constraints, otherTables };
  }, [registryScopedTables, report]);

  const aiTargetTables = useMemo(
    () => (filterMode === "other-tables" ? registryScopedTables : filteredTables).filter((t) => !t.isAligned),
    [filterMode, filteredTables, registryScopedTables]
  );

  const handleCopyAllForAi = () => {
    if (!report || aiTargetTables.length === 0) return;
    const prompt = buildAllAiPrompt(report.dialect, aiTargetTables);
    void navigator.clipboard.writeText(prompt);
    setCopiedAllAi(true);
    setTimeout(() => setCopiedAllAi(false), 1800);
  };

  const toggleExpanded = (key: string) => {
    setExpanded((prev) => ({ ...prev, [key]: !(prev[key] ?? true) }));
  };

  return (
    <div className="p-3 sm:p-4 space-y-4">
      {/* Top Action Bar */}
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap items-center gap-2">
          <Button
            size="sm"
            onClick={() => void runScan()}
            disabled={loading}
            className="gap-1.5 cursor-pointer"
          >
            {loading ? <Loader2 className="w-3.5 h-3.5 animate-spin" /> : <RefreshCw className="w-3.5 h-3.5" />}
            {report ? "Re-scan Live DB" : "Scan Live DB"}
          </Button>

          {report && registries.length > 1 && (
            <select
              value={selectedRegistry}
              onChange={(e) => setSelectedRegistry(e.target.value)}
              className="h-8 rounded-md border border-border bg-background px-2.5 text-xs text-foreground focus:outline-none focus:ring-1 focus:ring-ring"
            >
              <option value="ALL">All Registries ({registries.length})</option>
              {registries.map((r) => (
                <option key={r} value={r}>
                  {r}
                </option>
              ))}
            </select>
          )}

          {report && (
            <div className="relative">
              <Search className="w-3.5 h-3.5 text-muted-foreground absolute left-2.5 top-1/2 -translate-y-1/2 pointer-events-none" />
              <input
                type="text"
                value={search}
                onChange={(e) => setSearch(e.target.value)}
                placeholder="Filter tables or columns..."
                className="h-8 pl-8 pr-2.5 rounded-md border border-border bg-background text-xs text-foreground placeholder:text-muted-foreground focus:outline-none focus:ring-1 focus:ring-ring w-52"
              />
            </div>
          )}
        </div>

        {report && aiTargetTables.length > 0 && (
          <Button
            size="sm"
            variant="outline"
            onClick={handleCopyAllForAi}
            className="gap-1.5 cursor-pointer"
          >
            {copiedAllAi ? <Check className="w-3.5 h-3.5 text-emerald-500" /> : <Sparkles className="w-3.5 h-3.5" />}
            {copiedAllAi ? "Copied AI Prompt" : `Copy All for AI (${aiTargetTables.length})`}
          </Button>
        )}
      </div>

      {error && (
        <div className="rounded-lg border border-destructive/40 bg-destructive/10 p-3 text-xs text-destructive flex items-center gap-2">
          <AlertTriangle className="w-4 h-4 shrink-0" />
          <span>{error}</span>
        </div>
      )}

      {!report && !loading && !error && (
        <div className="rounded-lg border border-border bg-card p-8 text-center space-y-2">
          <Database className="w-7 h-7 text-muted-foreground mx-auto" />
          <div className="text-sm font-medium text-foreground">Brownfield Schema Adaptation Report</div>
          <p className="text-xs text-muted-foreground max-w-lg mx-auto">
            Compares your compiled entity registries against the live database (DB as source of truth) to surface
            type/nullability mismatches, unmapped DB columns, unmapped indexes/FKs, and other tables in your schemas.
          </p>
        </div>
      )}

      {report && report.connected && (
        <>
          {/* Summary Bar */}
          <div className="grid grid-cols-2 sm:grid-cols-3 lg:grid-cols-6 gap-2">
            <div className="rounded-lg border border-border bg-card px-3 py-2">
              <div className="text-[11px] text-muted-foreground">Owned in DB</div>
              <div className="text-lg font-semibold text-foreground">{stats.owned}</div>
            </div>
            <div className="rounded-lg border border-border bg-card px-3 py-2">
              <div className="text-[11px] text-muted-foreground">Aligned</div>
              <div className="text-lg font-semibold text-emerald-600 dark:text-emerald-400">{stats.aligned}</div>
            </div>
            <div className="rounded-lg border border-border bg-card px-3 py-2">
              <div className="text-[11px] text-muted-foreground">Type / Null Drift</div>
              <div className="text-lg font-semibold text-foreground">{stats.mismatches}</div>
            </div>
            <div className="rounded-lg border border-border bg-card px-3 py-2">
              <div className="text-[11px] text-muted-foreground">Unmapped Columns</div>
              <div className="text-lg font-semibold text-foreground">{stats.unmappedCols}</div>
            </div>
            <div className="rounded-lg border border-border bg-card px-3 py-2">
              <div className="text-[11px] text-muted-foreground">Indexes / FKs / PKs</div>
              <div className="text-lg font-semibold text-foreground">{stats.constraints}</div>
            </div>
            <div className="rounded-lg border border-border bg-card px-3 py-2">
              <div className="text-[11px] text-muted-foreground">Other Tables</div>
              <div className="text-lg font-semibold text-foreground">{stats.otherTables}</div>
            </div>
          </div>

          {/* Filter Pills */}
          <div className="flex flex-wrap items-center justify-between gap-2">
            <div className="inline-flex items-center rounded-lg bg-muted p-0.5 border border-border">
              {(
                [
                  { id: "needs-alignment", label: "Needs Alignment", count: stats.needsAlignment },
                  { id: "all-owned", label: "All Owned", count: stats.owned },
                  { id: "aligned", label: "Aligned", count: stats.aligned },
                  { id: "other-tables", label: "Other Tables in Schema", count: stats.otherTables },
                ] as const
              ).map((tab) => (
                <button
                  key={tab.id}
                  type="button"
                  onClick={() => setFilterMode(tab.id)}
                  className={`inline-flex items-center gap-1.5 px-2.5 py-1 rounded-md text-xs font-medium transition cursor-pointer ${
                    filterMode === tab.id
                      ? "bg-background text-foreground shadow-xs"
                      : "text-muted-foreground hover:text-foreground"
                  }`}
                >
                  {tab.label}
                  <Badge variant="secondary" className="px-1.5 py-0 text-[10px]">
                    {tab.count}
                  </Badge>
                </button>
              ))}
            </div>
            <span className="text-[11px] text-muted-foreground">
              {report.dialect} · scanned in {report.elapsedMs} ms
            </span>
          </div>

          {/* Other Tables in Schema View */}
          {filterMode === "other-tables" ? (
            filteredOtherSchemas.length === 0 ? (
              <div className="rounded-lg border border-border bg-card p-6 text-center text-xs text-muted-foreground">
                No unmapped tables found in the active schemas.
              </div>
            ) : (
              <div className="grid grid-cols-1 lg:grid-cols-12 gap-3">
                <div className="lg:col-span-4 rounded-lg border border-border bg-card divide-y divide-border overflow-hidden self-start">
                  {filteredOtherSchemas.map((group) => (
                    <div key={group.schema || "(default)"} className="p-3 space-y-2">
                      <div className="flex items-center justify-between">
                        <span className="font-mono text-xs font-semibold text-foreground">
                          {group.schema || "(default)"}
                        </span>
                        <span className="text-[11px] text-muted-foreground">{group.tableNames.length}</span>
                      </div>
                      <div className="flex flex-wrap gap-1.5">
                        {group.tableNames.map((tbl) => {
                          const isSelected =
                            selectedOther?.schema === group.schema && selectedOther?.table === tbl;
                          return (
                            <button
                              key={tbl}
                              type="button"
                              onClick={() => void inspectOtherTable(group.schema, tbl)}
                              className={`px-2 py-1 rounded font-mono text-[11px] border transition cursor-pointer ${
                                isSelected
                                  ? "bg-accent text-accent-foreground border-foreground/40 font-semibold"
                                  : "bg-muted/60 border-border/80 text-foreground hover:bg-muted"
                              }`}
                            >
                              {tbl}
                            </button>
                          );
                        })}
                      </div>
                    </div>
                  ))}
                </div>
                <div className="lg:col-span-8 rounded-lg border border-border bg-card min-h-[260px]">
                  <OtherTableInspector
                    inspection={otherInspection}
                    loading={otherLoading}
                    error={otherError}
                  />
                </div>
              </div>
            )
          ) : filteredTables.length === 0 ? (
            <div className="rounded-lg border border-border bg-card p-6 text-center text-xs text-muted-foreground flex flex-col items-center gap-1.5">
              <CheckCircle2 className="w-5 h-5 text-emerald-500" />
              <span>No tables match the current filter.</span>
            </div>
          ) : (
            <div className="space-y-3">
              {filteredTables.map((t) => {
                const key = `${t.registryName}:${t.qualifiedName}`;
                const isOpen = expanded[key] ?? !t.isAligned;
                const allUnmappedProps = t.unmappedColumns.map((u) => u.propertySnippet).join("\n");

                return (
                  <div key={key} className="rounded-lg border border-border bg-card overflow-hidden">
                    <div
                      onClick={() => toggleExpanded(key)}
                      className="px-3.5 py-2.5 flex flex-wrap items-center justify-between gap-2 bg-muted/20 hover:bg-muted/40 transition cursor-pointer"
                    >
                      <div className="flex flex-wrap items-center gap-2">
                        {isOpen ? (
                          <ChevronDown className="w-4 h-4 text-muted-foreground" />
                        ) : (
                          <ChevronRight className="w-4 h-4 text-muted-foreground" />
                        )}
                        <span className="font-semibold text-sm text-foreground">{t.entityName}</span>
                        <span className="px-2 py-0.5 rounded bg-muted/60 border border-border/80 font-mono text-[11px] text-muted-foreground">
                          {t.qualifiedName}
                        </span>
                        <span className="px-2 py-0.5 rounded bg-muted/60 border border-border/80 text-[11px] text-muted-foreground">
                          {t.registryName}
                        </span>
                      </div>

                      <div className="flex items-center gap-2" onClick={(e) => e.stopPropagation()}>
                        {t.isAligned ? (
                          <Badge variant="secondary" className="text-[11px] gap-1 text-emerald-600 dark:text-emerald-400">
                            <CheckCircle2 className="w-3 h-3" /> Aligned
                          </Badge>
                        ) : (
                          <>
                            {t.columnMismatches.length > 0 && (
                              <span className="px-2 py-0.5 rounded bg-muted/60 border border-border/80 text-[11px] text-foreground">
                                {t.columnMismatches.length} mismatch
                              </span>
                            )}
                            {t.unmappedColumns.length > 0 && (
                              <span className="px-2 py-0.5 rounded bg-muted/60 border border-border/80 text-[11px] text-foreground">
                                {t.unmappedColumns.length} unmapped col
                              </span>
                            )}
                            {t.constraintSuggestions.length > 0 && (
                              <span className="px-2 py-0.5 rounded bg-muted/60 border border-border/80 text-[11px] text-foreground">
                                {t.constraintSuggestions.length} constraint
                              </span>
                            )}
                            <CopyInlineButton
                              text={buildAllAiPrompt(report.dialect, [t])}
                              label="Copy for AI"
                            />
                          </>
                        )}
                      </div>
                    </div>

                    {isOpen && !t.isAligned && (
                      <div className="p-3.5 space-y-4 border-t border-border text-xs">
                        {/* Column Mismatches */}
                        {t.columnMismatches.length > 0 && (
                          <div className="space-y-2">
                            <div className="font-medium text-foreground">
                              Type / Nullability Mismatches ({t.columnMismatches.length})
                            </div>
                            <div className="space-y-2">
                              {t.columnMismatches.map((m) => (
                                <div key={m.columnName} className="rounded-md border border-border bg-muted/20 p-2.5 space-y-1.5">
                                  <div className="flex flex-wrap items-center justify-between gap-2">
                                    <div className="flex flex-wrap items-center gap-2 font-mono text-[11px]">
                                      <span className="font-semibold text-foreground">{m.columnName}</span>
                                      <span className="text-muted-foreground">({m.propertyName})</span>
                                      <span className="px-1.5 py-0.5 rounded bg-muted/60 border border-border/80 text-muted-foreground">
                                        C#: {m.cSharpSqlType} {m.cSharpIsNullable ? "NULL" : "NOT NULL"}
                                      </span>
                                      <span className="text-muted-foreground">-&gt;</span>
                                      <span className="px-1.5 py-0.5 rounded bg-muted/60 border border-border/80 text-foreground font-medium">
                                        DB: {m.liveSqlType} {m.liveIsNullable ? "NULL" : "NOT NULL"}
                                      </span>
                                    </div>
                                    {m.configSnippet && <CopyInlineButton text={m.configSnippet} label="Copy config" />}
                                  </div>
                                  {m.configSnippet && (
                                    <pre className="p-2 rounded bg-background border border-border/70 font-mono text-[11px] overflow-x-auto text-foreground">
                                      {m.configSnippet}
                                    </pre>
                                  )}
                                </div>
                              ))}
                            </div>
                          </div>
                        )}

                        {/* Unmapped Columns in DB */}
                        {t.unmappedColumns.length > 0 && (
                          <div className="space-y-2">
                            <div className="flex items-center justify-between gap-2">
                              <div className="font-medium text-foreground">
                                Unmapped Columns in DB ({t.unmappedColumns.length})
                              </div>
                              <CopyInlineButton text={allUnmappedProps} label="Copy all properties" />
                            </div>
                            <div className="space-y-2">
                              {t.unmappedColumns.map((u) => (
                                <div key={u.columnName} className="rounded-md border border-border bg-muted/20 p-2.5 space-y-1.5">
                                  <div className="flex flex-wrap items-center justify-between gap-2">
                                    <div className="flex flex-wrap items-center gap-2 font-mono text-[11px]">
                                      <span className="font-semibold text-foreground">{u.columnName}</span>
                                      <span className="px-1.5 py-0.5 rounded bg-muted/60 border border-border/80 text-muted-foreground">
                                        {u.liveSqlType} {u.liveIsNullable ? "NULL" : "NOT NULL"}
                                      </span>
                                    </div>
                                    <div className="flex items-center gap-1.5">
                                      <CopyInlineButton text={u.propertySnippet} label="Copy property" />
                                      {u.configSnippet && <CopyInlineButton text={u.configSnippet} label="Copy config" />}
                                    </div>
                                  </div>
                                  <pre className="p-2 rounded bg-background border border-border/70 font-mono text-[11px] overflow-x-auto text-foreground">
                                    {u.propertySnippet}
                                  </pre>
                                  {u.configSnippet && (
                                    <pre className="p-2 rounded bg-background border border-border/70 font-mono text-[11px] overflow-x-auto text-muted-foreground">
                                      {u.configSnippet}
                                    </pre>
                                  )}
                                </div>
                              ))}
                            </div>
                          </div>
                        )}

                        {/* Constraints & Indexes */}
                        {t.constraintSuggestions.length > 0 && (
                          <div className="space-y-2">
                            <div className="font-medium text-foreground">
                              Unmapped / Differing Constraints &amp; Indexes ({t.constraintSuggestions.length})
                            </div>
                            <div className="space-y-2">
                              {t.constraintSuggestions.map((c) => (
                                <div key={`${c.kind}:${c.name}`} className="rounded-md border border-border bg-muted/20 p-2.5 space-y-1.5">
                                  <div className="flex flex-wrap items-center justify-between gap-2">
                                    <div className="flex flex-wrap items-center gap-2">
                                      <span className="px-1.5 py-0.5 rounded bg-muted/60 border border-border/80 text-[10px] font-medium text-foreground">
                                        {c.kind}
                                      </span>
                                      <span className="font-mono text-[11px] font-semibold text-foreground">{c.name}</span>
                                      <span className="text-[11px] text-muted-foreground">{c.summary}</span>
                                    </div>
                                    {c.configSnippet && <CopyInlineButton text={c.configSnippet} label="Copy config" />}
                                  </div>
                                  {c.configSnippet ? (
                                    <pre className="p-2 rounded bg-background border border-border/70 font-mono text-[11px] overflow-x-auto text-foreground">
                                      {c.configSnippet}
                                    </pre>
                                  ) : (
                                    c.note && <div className="text-[11px] text-muted-foreground">{c.note}</div>
                                  )}
                                </div>
                              ))}
                            </div>
                          </div>
                        )}
                      </div>
                    )}
                  </div>
                );
              })}
            </div>
          )}
        </>
      )}
    </div>
  );
}

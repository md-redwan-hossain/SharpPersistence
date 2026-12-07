import { useEffect, useMemo, useRef, useState } from "react";
import {
  AlertTriangle,
  Check,
  CheckCircle2,
  ChevronDown,
  ChevronRight,
  ChevronsDown,
  ChevronsUp,
  Copy,
  Database,
  KeyRound,
  Link2,
  ListTree,
  Loader2,
  RefreshCw,
  Search,
  ShieldCheck,
  Table2,
  Timer,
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
import { Combobox } from "./ui/combobox";

type FilterMode = "needs-alignment" | "aligned" | "other-tables";
type IssueTypeFilter = "mismatch" | "unmapped-col" | "foreign-key" | "index" | "primary-key" | "other";

function getConstraintFilterKey(kind: string): IssueTypeFilter {
  if (kind === "ForeignKey") return "foreign-key";
  if (kind === "Index") return "index";
  if (kind === "PrimaryKey") return "primary-key";
  return "other";
}

interface Props {
  registries: string[];
  report: UiAdaptReport | null;
  scannedRegistry: string | null;
  onReportLoaded: (data: UiAdaptReport | null, registry: string | null) => void;
}

function formatTableExport(t: UiAdaptTable, markdown: boolean): string {
  const lines: string[] = [];
  const sub = markdown ? "### " : "  ";
  const fence = markdown ? "```csharp" : null;
  const closeFence = markdown ? "```" : null;
  const code = (s: string) => (markdown ? `\`${s}\`` : s);
  const indentSnippet = (s: string) => (markdown ? s : `    ${s}`);

  lines.push(markdown
    ? `## ${t.entityName} (${t.qualifiedName}, Registry: ${t.registryName})`
    : `${t.entityName} (${t.qualifiedName}, Registry: ${t.registryName})`);

  if (t.columnMismatches.length > 0) {
    lines.push(`${sub}Type / Nullability Updates (Config Class)`);
    for (const m of t.columnMismatches) {
      const csNull = m.cSharpIsNullable ? "NULL" : "NOT NULL";
      const dbNull = m.liveIsNullable ? "NULL" : "NOT NULL";
      lines.push(
        `${markdown ? "" : "  "}- Column ${code(m.columnName)} (Property ${code(m.propertyName)}): C# ${code(`${m.cSharpSqlType} ${csNull}`)} -> DB ${code(`${m.liveSqlType} ${dbNull}`)}`,
      );
      if (m.configSnippet) {
        if (fence) lines.push(fence);
        lines.push(indentSnippet(m.configSnippet));
        if (closeFence) lines.push(closeFence);
      }
    }
  }

  if (t.unmappedColumns.length > 0) {
    lines.push(`${sub}Unmapped DB Columns${markdown ? " (Entity Class + Config Class)" : ""}`);
    lines.push(`${markdown ? "" : "  "}Entity properties:`);
    if (fence) lines.push(fence);
    for (const u of t.unmappedColumns) {
      lines.push(indentSnippet(u.propertySnippet));
    }
    if (closeFence) lines.push(closeFence);

    const configs = t.unmappedColumns.filter((u) => u.configSnippet).map((u) => u.configSnippet!);
    if (configs.length > 0) {
      lines.push(`${markdown ? "" : "  "}Config lines:`);
      if (fence) lines.push(fence);
      for (const cfg of configs) {
        lines.push(indentSnippet(cfg));
      }
      if (closeFence) lines.push(closeFence);
    }
  }

  if (t.constraintSuggestions.length > 0) {
    lines.push(`${sub}Constraints & Indexes (Config Class)`);
    for (const c of t.constraintSuggestions) {
      lines.push(`${markdown ? "" : "  "}- [${c.kind}] ${code(c.name)}: ${c.summary}`);
      if (c.configSnippet) {
        if (fence) lines.push(fence);
        for (const line of c.configSnippet.split("\n")) {
          lines.push(indentSnippet(line));
        }
        if (closeFence) lines.push(closeFence);
      } else if (c.note) {
        lines.push(`${markdown ? "  - " : "    "}Note: ${c.note}`);
      }
    }
  }

  return lines.join("\n");
}

function formatAdaptExport(dialect: string, tables: UiAdaptTable[], markdown: boolean): string {
  const targets = tables.filter((t) => !t.isAligned);
  const header = [
    `DB to C# Model Adaptation Report (${dialect})`,
    "Rules:",
    "- Treat the live database as the source of truth; apply ONLY the explicit changes listed below.",
    "- Do NOT remove or rename existing C# properties/constraints that are not mentioned below.",
    `- Include the ${markdown ? "`required`" : "required"} keyword on all added auto-properties (both nullable and non-nullable).`,
    "",
  ];
  return [...header, ...targets.map((t) => formatTableExport(t, markdown))].join(markdown ? "\n" : "\n\n");
}

const ADAPT_PAGE_SIZE = 100;

function CopyInlineButton({ text, label }: { text: string | (() => string); label?: string }) {
  const [copied, setCopied] = useState(false);

  const handleCopy = () => {
    if (!navigator.clipboard?.writeText) return;
    const value = typeof text === "function" ? text() : text;
    void navigator.clipboard.writeText(value).then(
      () => {
        setCopied(true);
        setTimeout(() => setCopied(false), 1500);
      },
      () => {},
    );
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

export function AdaptView({ registries: availableRegistries, report, scannedRegistry, onReportLoaded }: Props) {
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [selectedRegistry, setSelectedRegistry] = useState<string>(() =>
    scannedRegistry ??
    report?.tables[0]?.registryName ??
    (availableRegistries.length > 0 ? [...availableRegistries].sort()[0] : "")
  );
  const [filterMode, setFilterMode] = useState<FilterMode>("needs-alignment");
  const [selectedIssueType, setSelectedIssueType] = useState<IssueTypeFilter | "all">("all");
  const [search, setSearch] = useState("");
  const [expanded, setExpanded] = useState<Record<string, boolean>>({});
  const [visibleCount, setVisibleCount] = useState(ADAPT_PAGE_SIZE);
  const [otherVisibleCounts, setOtherVisibleCounts] = useState<Record<string, number>>({});
  const [copiedAllMode, setCopiedAllMode] = useState<"markdown" | "text" | null>(null);

  useEffect(() => {
    setVisibleCount(ADAPT_PAGE_SIZE);
    setOtherVisibleCounts({});
  }, [filterMode, selectedIssueType, search, report]);

  const [selectedOther, setSelectedOther] = useState<{ schema: string; table: string } | null>(null);
  const [otherInspection, setOtherInspection] = useState<UiAdaptOtherTableInspection | null>(null);
  const [otherLoading, setOtherLoading] = useState(false);
  const [otherError, setOtherError] = useState<string | null>(null);
  const scanAbortRef = useRef<AbortController | null>(null);
  const otherAbortRef = useRef<AbortController | null>(null);

  useEffect(() => {
    return () => {
      scanAbortRef.current?.abort();
      otherAbortRef.current?.abort();
    };
  }, []);

  const registries = useMemo(() => {
    const set = new Set<string>(availableRegistries);
    if (report) {
      for (const t of report.tables) {
        set.add(t.registryName);
      }
    }
    return Array.from(set).sort();
  }, [availableRegistries, report]);

  const activeRegistry =
    selectedRegistry && registries.includes(selectedRegistry)
      ? selectedRegistry
      : registries[0] ?? "";

  const runScan = async (registryOverride?: string) => {
    const targetRegistry = registryOverride ?? activeRegistry;
    if (!targetRegistry) return;
    scanAbortRef.current?.abort();
    const controller = new AbortController();
    scanAbortRef.current = controller;

    setLoading(true);
    setError(null);
    try {
      const data = await fetchValidatedJson(
        API_ROUTES.adaptReport(targetRegistry),
        UiAdaptReportSchema,
        controller.signal
      );
      if (controller.signal.aborted) return;
      onReportLoaded(data, data.connected ? targetRegistry : null);
      if (!data.connected && data.error) {
        setError(data.error);
      }
    } catch (e) {
      if (e instanceof DOMException && e.name === "AbortError") return;
      if (controller.signal.aborted) return;
      onReportLoaded(null, targetRegistry);
      setError(e instanceof Error ? e.message : "Failed to run adaptation scan.");
    } finally {
      if (scanAbortRef.current === controller) {
        setLoading(false);
      }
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

  const handleRegistryChange = (nextRegistry: string) => {
    setSelectedRegistry(nextRegistry);
    otherAbortRef.current?.abort();
    setSelectedOther(null);
    setOtherInspection(null);
    setOtherError(null);
    if (report && nextRegistry !== scannedRegistry) {
      void runScan(nextRegistry);
    }
  };

  const query = search.trim().toLowerCase();

  const registryScopedTables = useMemo(() => {
    if (!report) return [];
    return report.tables.filter(
      (t) => !activeRegistry || t.registryName === activeRegistry
    );
  }, [report, activeRegistry]);

  const issueTypeCounts = useMemo(() => {
    const counts: Record<IssueTypeFilter, number> = {
      mismatch: 0,
      "unmapped-col": 0,
      "foreign-key": 0,
      index: 0,
      "primary-key": 0,
      other: 0,
    };
    for (const t of registryScopedTables) {
      if (t.isAligned) continue;
      counts.mismatch += t.columnMismatches.length;
      counts["unmapped-col"] += t.unmappedColumns.length;
      for (const c of t.constraintSuggestions) {
        counts[getConstraintFilterKey(c.kind)] += 1;
      }
    }
    return counts;
  }, [registryScopedTables]);

  const filteredTables = useMemo(() => {
    const hasTypeFilter = filterMode === "needs-alignment" && selectedIssueType !== "all";

    return registryScopedTables
      .filter((t) => {
        if (filterMode === "needs-alignment" && t.isAligned) return false;
        if (filterMode === "aligned" && !t.isAligned) return false;
        return true;
      })
      .map((t) => {
        if (!hasTypeFilter) return t;
        return {
          ...t,
          columnMismatches: selectedIssueType === "mismatch" ? t.columnMismatches : [],
          unmappedColumns: selectedIssueType === "unmapped-col" ? t.unmappedColumns : [],
          constraintSuggestions: t.constraintSuggestions.filter(
            (c) => getConstraintFilterKey(c.kind) === selectedIssueType
          ),
        };
      })
      .filter((t) => {
        if (
          hasTypeFilter &&
          t.columnMismatches.length === 0 &&
          t.unmappedColumns.length === 0 &&
          t.constraintSuggestions.length === 0
        ) {
          return false;
        }
        if (!query) return true;
        return (
          t.entityName.toLowerCase().includes(query) ||
          t.tableName.toLowerCase().includes(query) ||
          t.qualifiedName.toLowerCase().includes(query) ||
          t.columnMismatches.some(
            (m) => m.columnName.toLowerCase().includes(query) || m.propertyName.toLowerCase().includes(query)
          ) ||
          t.unmappedColumns.some((u) => u.columnName.toLowerCase().includes(query)) ||
          t.constraintSuggestions.some((c) => c.name.toLowerCase().includes(query))
        );
      });
  }, [registryScopedTables, filterMode, selectedIssueType, query]);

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
    const otherTables = report
      ? report.otherTablesBySchema.reduce((a, s) => a + s.tableNames.length, 0)
      : 0;
    return { aligned, needsAlignment, otherTables };
  }, [registryScopedTables, report]);

  const exportTargetTables = useMemo(
    () => (filterMode === "other-tables" ? registryScopedTables : filteredTables).filter((t) => !t.isAligned),
    [filterMode, filteredTables, registryScopedTables]
  );

  const handleCopyAll = (mode: "markdown" | "text") => {
    if (!report || exportTargetTables.length === 0 || !navigator.clipboard?.writeText) return;
    const content = formatAdaptExport(report.dialect, exportTargetTables, mode === "markdown");
    void navigator.clipboard.writeText(content).then(
      () => {
        setCopiedAllMode(mode);
        setTimeout(() => setCopiedAllMode(null), 1800);
      },
      () => {},
    );
  };

  const toggleExpanded = (key: string) => {
    setExpanded((prev) => ({ ...prev, [key]: !(prev[key] ?? true) }));
  };

  const hasAnyExpanded = useMemo(
    () =>
      filterMode === "needs-alignment" &&
      filteredTables.some((t) => !t.isAligned && (expanded[`${t.registryName}:${t.qualifiedName}`] ?? true)),
    [filterMode, filteredTables, expanded]
  );

  const collapseAll = () => {
    setExpanded((prev) => {
      const next = { ...prev };
      for (const t of filteredTables) {
        next[`${t.registryName}:${t.qualifiedName}`] = false;
      }
      return next;
    });
  };

  const expandAll = () => {
    setExpanded((prev) => {
      const next = { ...prev };
      for (const t of filteredTables) {
        next[`${t.registryName}:${t.qualifiedName}`] = true;
      }
      return next;
    });
  };

  return (
    <div className="p-3 sm:p-4 space-y-4">
      {/* Top Action Bar */}
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap items-center gap-2">
          {registries.length > 0 && (
            <Combobox
              value={activeRegistry}
              onValueChange={handleRegistryChange}
              options={registries.map((r) => ({ value: r, label: r }))}
              searchPlaceholder="Search registries..."
              emptyText="No matching registry."
              disabled={loading}
              ariaLabel="Select registry"
              className="min-w-56"
            />
          )}

          <Button
            size="sm"
            onClick={() => void runScan()}
            disabled={loading || !activeRegistry}
            className="gap-1.5 cursor-pointer"
          >
            {loading ? <Loader2 className="w-3.5 h-3.5 animate-spin" /> : <RefreshCw className="w-3.5 h-3.5" />}
            {report ? "Re-scan Live DB" : "Scan Live DB"}
          </Button>
        </div>

        <div className="flex flex-wrap items-center gap-2 ml-auto">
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

          {report && exportTargetTables.length > 0 && (
            <>
              <Button
                size="sm"
                variant="outline"
                onClick={() => handleCopyAll("markdown")}
                className="gap-1.5 cursor-pointer"
              >
                {copiedAllMode === "markdown" ? <Check className="w-3.5 h-3.5 text-emerald-500" /> : <Copy className="w-3.5 h-3.5" />}
                {copiedAllMode === "markdown" ? "Copied Markdown" : "Copy All (Markdown)"}
              </Button>
              <Button
                size="sm"
                variant="outline"
                onClick={() => handleCopyAll("text")}
                className="gap-1.5 cursor-pointer"
              >
                {copiedAllMode === "text" ? <Check className="w-3.5 h-3.5 text-emerald-500" /> : <Copy className="w-3.5 h-3.5" />}
                {copiedAllMode === "text" ? "Copied Text" : "Copy All (Text)"}
              </Button>
            </>
          )}
        </div>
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
          <div className="text-sm font-medium text-foreground">DB to C# Model Adaptation Report</div>
          <p className="text-xs text-muted-foreground max-w-lg mx-auto">
            Compares your compiled entity registries against the live database (DB as source of truth) to surface
            type/nullability mismatches, unmapped DB columns, unmapped indexes/FKs, and unmapped tables in your schemas.
          </p>
        </div>
      )}

      {report && report.connected && (
        <>
          {/* Filter Pills */}
          <div className="flex flex-wrap items-center justify-between gap-2">
            <div className="inline-flex items-center rounded-lg bg-muted p-0.5 border border-border">
              {(
                [
                  { id: "needs-alignment", label: "Needs Alignment", count: stats.needsAlignment },
                  { id: "aligned", label: "Aligned", count: stats.aligned },
                  { id: "other-tables", label: "Unmapped Tables", count: stats.otherTables },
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
            <div className="flex flex-wrap items-center gap-2">
              <span className="inline-flex items-center gap-1.5 px-2.5 py-1 rounded-full bg-muted/60 border border-border/80 text-[11px] font-medium text-foreground">
                <Database className="w-3 h-3 text-muted-foreground" />
                {report.dialect}
              </span>
              <span className="inline-flex items-center gap-1.5 px-2.5 py-1 rounded-full bg-muted/60 border border-border/80 text-[11px] font-mono text-muted-foreground">
                <Timer className="w-3 h-3" />
                {report.elapsedMs} ms
              </span>
              {filterMode === "needs-alignment" && filteredTables.length > 0 && (
                <Button
                  variant="outline"
                  size="sm"
                  onClick={hasAnyExpanded ? collapseAll : expandAll}
                  className="h-7 px-2.5 text-xs gap-1.5 cursor-pointer"
                >
                  {hasAnyExpanded ? (
                    <>
                      <ChevronsUp className="w-3.5 h-3.5" />
                      Collapse All
                    </>
                  ) : (
                    <>
                      <ChevronsDown className="w-3.5 h-3.5" />
                      Expand All
                    </>
                  )}
                </Button>
              )}
            </div>
          </div>

          {filterMode === "needs-alignment" && (
            <div className="flex flex-wrap items-center gap-1.5">
              <span className="text-[11px] text-muted-foreground mr-1">Issue types:</span>
              <button
                type="button"
                onClick={() => setSelectedIssueType("all")}
                className={`inline-flex items-center gap-1.5 px-2.5 py-1 rounded-full text-[11px] font-medium border transition cursor-pointer ${
                  selectedIssueType === "all"
                    ? "bg-foreground text-background border-foreground"
                    : "bg-muted/50 text-muted-foreground border-border hover:text-foreground hover:bg-muted"
                }`}
              >
                All
              </button>
              {(
                [
                  { id: "mismatch", label: "Type / Null Mismatch", count: issueTypeCounts.mismatch },
                  { id: "unmapped-col", label: "Unmapped Columns", count: issueTypeCounts["unmapped-col"] },
                  { id: "foreign-key", label: "Foreign Keys", count: issueTypeCounts["foreign-key"] },
                  { id: "index", label: "Indexes", count: issueTypeCounts.index },
                  { id: "primary-key", label: "Primary Keys", count: issueTypeCounts["primary-key"] },
                  ...(issueTypeCounts.other > 0
                    ? [{ id: "other" as const, label: "Other Constraints", count: issueTypeCounts.other }]
                    : []),
                ] as const
              ).map((pill) => {
                const active = selectedIssueType === pill.id;
                return (
                  <button
                    key={pill.id}
                    type="button"
                    onClick={() => setSelectedIssueType(pill.id)}
                    className={`inline-flex items-center gap-1.5 px-2.5 py-1 rounded-full text-[11px] font-medium border transition cursor-pointer ${
                      active
                        ? "bg-foreground text-background border-foreground"
                        : "bg-muted/50 text-muted-foreground border-border hover:text-foreground hover:bg-muted"
                    }`}
                  >
                    <span>{pill.label}</span>
                    <span className={`text-[10px] ${active ? "opacity-80" : "text-muted-foreground"}`}>
                      {pill.count}
                    </span>
                  </button>
                );
              })}
            </div>
          )}

          {/* Unmapped Tables View */}
          {filterMode === "other-tables" ? (
            filteredOtherSchemas.length === 0 ? (
              <div className="rounded-lg border border-border bg-card p-6 text-center text-xs text-muted-foreground">
                No unmapped tables found in the active schemas.
              </div>
            ) : (
              <div className="grid grid-cols-1 lg:grid-cols-12 gap-3">
                <div className="lg:col-span-4 rounded-lg border border-border bg-card divide-y divide-border overflow-hidden self-start">
                  {filteredOtherSchemas.map((group) => {
                    const schemaKey = group.schema || "(default)";
                    const cap = otherVisibleCounts[schemaKey] ?? ADAPT_PAGE_SIZE;
                    const visibleTableNames = group.tableNames.slice(0, cap);
                    const remaining = group.tableNames.length - visibleTableNames.length;
                    return (
                      <div key={schemaKey} className="p-3 space-y-2">
                        <div className="flex items-center justify-between">
                          <span className="font-mono text-xs font-semibold text-foreground">
                            {schemaKey}
                          </span>
                          <span className="text-[11px] text-muted-foreground">{group.tableNames.length}</span>
                        </div>
                        <div className="flex flex-wrap gap-1.5">
                          {visibleTableNames.map((tbl) => {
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
                        {remaining > 0 && (
                          <div className="pt-1">
                            <Button
                              size="sm"
                              variant="outline"
                              className="h-7 text-[11px] w-full"
                              onClick={() =>
                                setOtherVisibleCounts((prev) => ({
                                  ...prev,
                                  [schemaKey]: (prev[schemaKey] ?? ADAPT_PAGE_SIZE) + ADAPT_PAGE_SIZE,
                                }))
                              }
                            >
                              Show {Math.min(ADAPT_PAGE_SIZE, remaining)} more ({remaining} remaining)
                            </Button>
                          </div>
                        )}
                      </div>
                    );
                  })}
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
          ) : filterMode === "aligned" ? (
            <div className="rounded-lg border border-border bg-card overflow-hidden">
              <table className="w-full text-left border-collapse">
                <thead className="bg-muted/40 text-[11px] text-muted-foreground border-b border-border">
                  <tr>
                    <th className="px-3.5 py-2 font-medium">Entity</th>
                    <th className="px-3.5 py-2 font-medium">Table</th>
                    <th className="px-3.5 py-2 font-medium">Registry</th>
                    <th className="px-3.5 py-2 font-medium text-right">Status</th>
                  </tr>
                </thead>
                <tbody className="divide-y divide-border/60 text-xs">
                  {filteredTables.slice(0, visibleCount).map((t) => (
                    <tr key={`${t.registryName}:${t.qualifiedName}`} className="hover:bg-muted/20">
                      <td className="px-3.5 py-2 font-semibold text-foreground">{t.entityName}</td>
                      <td className="px-3.5 py-2 font-mono text-[11px] text-muted-foreground">{t.qualifiedName}</td>
                      <td className="px-3.5 py-2 text-[11px] text-muted-foreground">{t.registryName}</td>
                      <td className="px-3.5 py-2 text-right">
                        <Badge variant="secondary" className="text-[11px] gap-1 text-emerald-600 dark:text-emerald-400">
                          <CheckCircle2 className="w-3 h-3" /> Aligned
                        </Badge>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
              {filteredTables.length > visibleCount && (
                <div className="p-2.5 border-t border-border bg-muted/20 flex items-center justify-center">
                  <Button
                    size="sm"
                    variant="outline"
                    onClick={() => setVisibleCount((c) => c + ADAPT_PAGE_SIZE)}
                  >
                    Show more ({filteredTables.length - visibleCount} remaining)
                  </Button>
                </div>
              )}
            </div>
          ) : (
            <div className="space-y-3">
              {filteredTables.slice(0, visibleCount).map((t) => {
                const key = `${t.registryName}:${t.qualifiedName}`;
                const isOpen = !t.isAligned && (expanded[key] ?? filteredTables.length <= 25);
                const allUnmappedProps = isOpen ? t.unmappedColumns.map((u) => u.propertySnippet).join("\n") : "";

                return (
                  <div key={key} className="rounded-lg border border-border bg-card overflow-hidden">
                    <div
                      onClick={t.isAligned ? undefined : () => toggleExpanded(key)}
                      className={`px-3.5 py-2.5 flex flex-wrap items-center justify-between gap-2 bg-muted/20 ${
                        t.isAligned ? "" : "hover:bg-muted/40 transition cursor-pointer"
                      }`}
                    >
                      <div className="flex flex-wrap items-center gap-2">
                        {!t.isAligned &&
                          (isOpen ? (
                            <ChevronDown className="w-4 h-4 text-muted-foreground" />
                          ) : (
                            <ChevronRight className="w-4 h-4 text-muted-foreground" />
                          ))}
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
                              text={() => formatAdaptExport(report.dialect, [t], false)}
                              label="Copy Text"
                            />
                            <CopyInlineButton
                              text={() => formatAdaptExport(report.dialect, [t], true)}
                              label="Copy Markdown"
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
                                <div key={m.columnName} className="rounded-md border border-border bg-muted/20 p-2.5 space-y-2">
                                  <div className="flex flex-wrap items-center justify-between gap-2">
                                    <div className="flex flex-wrap items-center gap-2 min-w-0">
                                      <span className="px-1.5 py-0.5 rounded bg-muted/60 border border-border/80 text-[10px] font-medium text-foreground shrink-0">
                                        Type / Null Mismatch
                                      </span>
                                      <span className="font-mono text-[11px] font-semibold text-foreground break-all">
                                        {m.columnName}
                                      </span>
                                      <span className="font-mono text-[11px] text-muted-foreground">
                                        ({m.propertyName})
                                      </span>
                                    </div>
                                    {m.configSnippet && <CopyInlineButton text={m.configSnippet} label="Copy config" />}
                                  </div>
                                  <ul className="list-disc pl-5 space-y-1 text-[11px] text-muted-foreground">
                                    <li className="font-mono">
                                      <span>C#: {m.cSharpSqlType} {m.cSharpIsNullable ? "NULL" : "NOT NULL"}</span>
                                      <span className="mx-1.5">-&gt;</span>
                                      <span className="text-foreground font-medium">
                                        DB: {m.liveSqlType} {m.liveIsNullable ? "NULL" : "NOT NULL"}
                                      </span>
                                    </li>
                                  </ul>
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
                                <div key={u.columnName} className="rounded-md border border-border bg-muted/20 p-2.5 space-y-2">
                                  <div className="flex flex-wrap items-center justify-between gap-2">
                                    <div className="flex flex-wrap items-center gap-2 min-w-0">
                                      <span className="px-1.5 py-0.5 rounded bg-muted/60 border border-border/80 text-[10px] font-medium text-foreground shrink-0">
                                        Unmapped Column
                                      </span>
                                      <span className="font-mono text-[11px] font-semibold text-foreground break-all">
                                        {u.columnName}
                                      </span>
                                    </div>
                                    <div className="flex items-center gap-1.5 shrink-0">
                                      <CopyInlineButton text={u.propertySnippet} label="Copy property" />
                                      {u.configSnippet && <CopyInlineButton text={u.configSnippet} label="Copy config" />}
                                    </div>
                                  </div>
                                  <ul className="list-disc pl-5 space-y-1 text-[11px] text-muted-foreground">
                                    <li>
                                      <span className="font-mono text-foreground font-medium">
                                        {u.liveSqlType} {u.liveIsNullable ? "NULL" : "NOT NULL"}
                                      </span>{" "}
                                      — exists in DB, not mapped on C# entity
                                    </li>
                                  </ul>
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
                                <div key={`${c.kind}:${c.name}`} className="rounded-md border border-border bg-muted/20 p-2.5 space-y-2">
                                  <div className="flex flex-wrap items-center justify-between gap-2">
                                    <div className="flex flex-wrap items-center gap-2 min-w-0">
                                      <span className="px-1.5 py-0.5 rounded bg-muted/60 border border-border/80 text-[10px] font-medium text-foreground shrink-0">
                                        {c.kind.replace(/([a-z])([A-Z])/g, "$1 $2")}
                                      </span>
                                      <span className="font-mono text-[11px] font-semibold text-foreground break-all">
                                        {c.name}
                                      </span>
                                    </div>
                                    {c.configSnippet && <CopyInlineButton text={c.configSnippet} label="Copy config" />}
                                  </div>
                                  <ul className="list-disc pl-5 space-y-1 text-[11px] text-muted-foreground">
                                    <li>{c.summary}</li>
                                    {c.note && <li>{c.note}</li>}
                                  </ul>
                                  {c.configSnippet && (
                                    <pre className="p-2 rounded bg-background border border-border/70 font-mono text-[11px] overflow-x-auto text-foreground">
                                      {c.configSnippet}
                                    </pre>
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
              {filteredTables.length > visibleCount && (
                <div className="flex items-center justify-center pt-1">
                  <Button
                    size="sm"
                    variant="outline"
                    onClick={() => setVisibleCount((c) => c + ADAPT_PAGE_SIZE)}
                  >
                    Show more ({filteredTables.length - visibleCount} remaining)
                  </Button>
                </div>
              )}
            </div>
          )}
        </>
      )}
    </div>
  );
}

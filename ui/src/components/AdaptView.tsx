import { useEffect, useMemo, useRef, useState } from "react";
import { useCopyToClipboard } from "../hooks/useCopyToClipboard";
import {
  AlertTriangle,
  Check,
  CheckCircle2,
  ChevronsDown,
  ChevronsUp,
  Copy,
  Database,
  Loader2,
  RefreshCw,
  Search,
  Timer,
} from "lucide-react";
import { API_ROUTES } from "../lib/apiRoutes";
import {
  fetchValidatedJson,
  UiAdaptOtherTableInspectionSchema,
  UiAdaptReportSchema,
  type UiAdaptOtherTableInspection,
  type UiAdaptReport,
} from "../schemas/apiSchemas";
import { Badge } from "./ui/badge";
import { Button } from "./ui/button";
import { Combobox } from "./ui/combobox";
import { PaginationBar } from "./ui/pagination-bar";
import { formatAdaptExport } from "../lib/adaptExport";
import { OtherTableInspector } from "./adapt/OtherTableInspector";
import { AdaptTableCard } from "./adapt/AdaptTableCard";

type FilterMode = "needs-alignment" | "aligned" | "other-tables";
type IssueTypeFilter = "mismatch" | "unmapped-col" | "foreign-key" | "index" | "primary-key" | "other";

interface Props {
  registries: string[];
  report: UiAdaptReport | null;
  scannedRegistry: string | null;
  onReportLoaded: (data: UiAdaptReport | null, registry: string | null) => void;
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
  const [debouncedSearch, setDebouncedSearch] = useState("");
  const [offset, setOffset] = useState(0);
  const [limit, setLimit] = useState(50);
  const [expanded, setExpanded] = useState<Record<string, boolean>>({});
  const { copiedValue: copiedAllMode, copy: copyAllMode } = useCopyToClipboard<"markdown" | "text">(1800);

  useEffect(() => {
    const id = setTimeout(() => setDebouncedSearch(search.trim()), 250);
    return () => clearTimeout(id);
  }, [search]);

  const [selectedOther, setSelectedOther] = useState<{ schema: string; table: string } | null>(null);
  const [otherInspection, setOtherInspection] = useState<UiAdaptOtherTableInspection | null>(null);
  const [otherLoading, setOtherLoading] = useState(false);
  const [otherError, setOtherError] = useState<string | null>(null);
  const scanAbortRef = useRef<AbortController | null>(null);
  const otherAbortRef = useRef<AbortController | null>(null);
  const hasScannedRef = useRef(Boolean(report && report.connected));
  const filterEffectMountedRef = useRef(false);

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

  const runScan = async (opts?: {
    registry?: string;
    mode?: FilterMode;
    issueType?: IssueTypeFilter | "all";
    search?: string;
    offset?: number;
    limit?: number;
    refresh?: boolean;
  }) => {
    const targetRegistry = opts?.registry ?? activeRegistry;
    if (!targetRegistry) return;
    scanAbortRef.current?.abort();
    const controller = new AbortController();
    scanAbortRef.current = controller;

    const nextMode = opts?.mode ?? filterMode;
    const nextIssueType = opts?.issueType ?? selectedIssueType;
    const nextSearch = opts?.search ?? debouncedSearch;
    const nextOffset = opts?.offset ?? offset;
    const nextLimit = opts?.limit ?? limit;

    setLoading(true);
    setError(null);
    try {
      const data = await fetchValidatedJson(
        API_ROUTES.adaptReport({
          registry: targetRegistry,
          mode: nextMode,
          issueType: nextMode === "needs-alignment" && nextIssueType !== "all" ? nextIssueType : undefined,
          search: nextSearch || undefined,
          offset: nextOffset,
          limit: nextLimit,
          refresh: opts?.refresh,
        }),
        UiAdaptReportSchema,
        controller.signal
      );
      if (controller.signal.aborted) return;
      hasScannedRef.current = data.connected;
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

  useEffect(() => {
    if (!filterEffectMountedRef.current) {
      filterEffectMountedRef.current = true;
      return;
    }
    if (!hasScannedRef.current || !activeRegistry) return;
    setOffset(0);
    void runScan({
      registry: activeRegistry,
      mode: filterMode,
      issueType: selectedIssueType,
      search: debouncedSearch,
      offset: 0,
      limit,
      refresh: false,
    });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [filterMode, selectedIssueType, debouncedSearch]);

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
    hasScannedRef.current = false;
    setSelectedRegistry(nextRegistry);
    setFilterMode("needs-alignment");
    setSelectedIssueType("all");
    setSearch("");
    setDebouncedSearch("");
    setOffset(0);
    setExpanded({});
    otherAbortRef.current?.abort();
    setSelectedOther(null);
    setOtherInspection(null);
    setOtherError(null);
    if (report && nextRegistry !== scannedRegistry) {
      onReportLoaded(null, nextRegistry);
      void runScan({
        registry: nextRegistry,
        mode: "needs-alignment",
        issueType: "all",
        search: "",
        offset: 0,
        refresh: false,
      });
    }
  };

  const handleOffsetChange = (nextOffset: number) => {
    setOffset(nextOffset);
    void runScan({ offset: nextOffset, refresh: false });
  };

  const handleLimitChange = (nextLimit: number) => {
    setLimit(nextLimit);
    setOffset(0);
    void runScan({ offset: 0, limit: nextLimit, refresh: false });
  };

  const issueTypeCounts: Record<IssueTypeFilter, number> = {
    mismatch: report?.issueTypeCounts?.["mismatch"] ?? 0,
    "unmapped-col": report?.issueTypeCounts?.["unmapped-col"] ?? 0,
    "foreign-key": report?.issueTypeCounts?.["foreign-key"] ?? 0,
    index: report?.issueTypeCounts?.["index"] ?? 0,
    "primary-key": report?.issueTypeCounts?.["primary-key"] ?? 0,
    other: report?.issueTypeCounts?.["other"] ?? 0,
  };

  const filteredTables = report?.tables ?? [];
  const filteredOtherSchemas = report?.otherTablesBySchema ?? [];

  const stats = {
    aligned: report?.alignedCount ?? 0,
    needsAlignment: report?.needsAlignmentCount ?? 0,
    otherTables: report?.totalOtherTables ?? 0,
  };

  const filteredTablesTotal = report?.filteredTables ?? filteredTables.length;
  const filteredOtherTotal =
    report?.filteredOtherTables ??
    filteredOtherSchemas.reduce((a, s) => a + s.tableNames.length, 0);

  const exportTargetTables = useMemo(
    () => filteredTables.filter((t) => !t.isAligned),
    [filteredTables]
  );

  const handleCopyAll = (mode: "markdown" | "text") => {
    if (!report || exportTargetTables.length === 0) return;
    const content = formatAdaptExport(report.dialect, exportTargetTables, mode === "markdown");
    copyAllMode(content, mode);
  };

  const defaultExpanded = filteredTables.length <= 25;

  const toggleExpanded = (key: string) => {
    setExpanded((prev) => ({ ...prev, [key]: !(prev[key] ?? defaultExpanded) }));
  };

  const hasAnyExpanded = useMemo(
    () =>
      filterMode === "needs-alignment" &&
      filteredTables.some((t) => !t.isAligned && (expanded[`${t.registryName}:${t.qualifiedName}`] ?? defaultExpanded)),
    [filterMode, filteredTables, expanded, defaultExpanded]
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
            onClick={() => {
              setOffset(0);
              void runScan({ offset: 0, refresh: Boolean(report) });
            }}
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
                {copiedAllMode === "markdown" ? "Copied Markdown" : "Copy Page (Markdown)"}
              </Button>
              <Button
                size="sm"
                variant="outline"
                onClick={() => handleCopyAll("text")}
                className="gap-1.5 cursor-pointer"
              >
                {copiedAllMode === "text" ? <Check className="w-3.5 h-3.5 text-emerald-500" /> : <Copy className="w-3.5 h-3.5" />}
                {copiedAllMode === "text" ? "Copied Text" : "Copy Page (Text)"}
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

      {!report && loading && (
        <div className="rounded-lg border border-border bg-card p-8 text-center space-y-2">
          <Loader2 className="w-6 h-6 text-muted-foreground mx-auto animate-spin" />
          <div className="text-sm font-medium text-foreground">Scanning live database...</div>
          <p className="text-xs text-muted-foreground">
            Comparing <span className="font-mono">{activeRegistry}</span> against the live database.
          </p>
        </div>
      )}

      {report && loading && (
        <div className="rounded-lg border border-border bg-muted/40 px-3 py-2 text-xs text-muted-foreground flex items-center gap-2">
          <Loader2 className="w-3.5 h-3.5 animate-spin shrink-0" />
          <span>Updating results...</span>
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
                    return (
                      <div key={schemaKey} className="p-3 space-y-2">
                        <div className="flex items-center justify-between">
                          <span className="font-mono text-xs font-semibold text-foreground">
                            {schemaKey}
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
                    );
                  })}
                  <PaginationBar
                    offset={offset}
                    limit={limit}
                    filteredCount={filteredOtherTotal}
                    returnedCount={filteredOtherSchemas.reduce((a, s) => a + s.tableNames.length, 0)}
                    itemLabel="tables"
                    loading={loading}
                    onOffsetChange={handleOffsetChange}
                    onLimitChange={handleLimitChange}
                    className="px-3 py-2 bg-muted/20"
                  />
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
                  {filteredTables.map((t) => (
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
              <PaginationBar
                offset={offset}
                limit={limit}
                filteredCount={filteredTablesTotal}
                returnedCount={filteredTables.length}
                itemLabel="tables"
                loading={loading}
                onOffsetChange={handleOffsetChange}
                onLimitChange={handleLimitChange}
                className="px-3.5 py-2 border-t border-border bg-muted/20"
              />
            </div>
          ) : (
            <div className="space-y-3">
              {filteredTables.map((t) => {
                const key = `${t.registryName}:${t.qualifiedName}`;
                const isOpen = !t.isAligned && (expanded[key] ?? defaultExpanded);
                return (
                  <AdaptTableCard
                    key={key}
                    table={t}
                    dialect={report.dialect}
                    isOpen={isOpen}
                    onToggle={() => toggleExpanded(key)}
                  />
                );
              })}
              <PaginationBar
                offset={offset}
                limit={limit}
                filteredCount={filteredTablesTotal}
                returnedCount={filteredTables.length}
                itemLabel="tables"
                loading={loading}
                onOffsetChange={handleOffsetChange}
                onLimitChange={handleLimitChange}
                className="pt-1"
              />
            </div>
          )}
        </>
      )}
    </div>
  );
}

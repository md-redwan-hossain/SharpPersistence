import { useEffect, useMemo, useRef, useState } from "react";
import { Check, CheckCircle2, Copy, Database, Loader2, RefreshCw, Search } from "lucide-react";
import { API_ROUTES } from "../lib/apiRoutes";
import { type DoctorObjectKind } from "../lib/objectTarget";
import {
  fetchValidatedJson,
  UiDoctorIssuesPageSchema,
  UiDoctorSchema,
  type UiDoctor,
  type UiDoctorIssuesPage,
  type UiDoctorItem,
} from "../schemas/apiSchemas";
import { Badge } from "./ui/badge";
import { Button } from "./ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "./ui/card";
import { Combobox } from "./ui/combobox";
import { PaginationBar } from "./ui/pagination-bar";
import { InvalidRoutinesPanel } from "./InvalidRoutinesPanel";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "./ui/table";
import {
  CheckSection,
  DiagnosticDetailRow,
  DiWiringStrip,
  formatLiveDatabaseExport,
  formatRegistryDiagnosticsExport,
  SummaryCard,
  ValidInvalidCell,
  type RegistryTabData,
} from "./DoctorCheckSections";

interface Props {
  doctor: UiDoctor | null;
  onDoctorLoaded: (doctor: UiDoctor) => void;
}

type DoctorIssueType = DoctorObjectKind;
type DoctorIssueLocation = "db" | "model" | "mismatch";
type DoctorSeverityFilter = "all" | "Error" | "Warning" | "Info";

export function DoctorView({ doctor, onDoctorLoaded }: Props) {
  const [loadingMode, setLoadingMode] = useState<"offline" | "live" | null>(doctor === null ? "offline" : null);
  const loading = loadingMode !== null;
  const [error, setError] = useState<string | null>(null);
  const [activeRegistryTab, setActiveRegistryTab] = useState<string>("");
  const [selectedIssueType, setSelectedIssueType] = useState<DoctorIssueType | "all">("all");
  const [missingSourceFilter, setMissingSourceFilter] = useState<DoctorIssueLocation | "all">("all");
  const [severityFilter, setSeverityFilter] = useState<DoctorSeverityFilter>("all");
  const [search, setSearch] = useState("");
  const [copiedTarget, setCopiedTarget] = useState<"live-md" | "live-text" | "reg-md" | "reg-text" | null>(null);
  const manualAbortRef = useRef<AbortController | null>(null);

  useEffect(() => {
    return () => {
      manualAbortRef.current?.abort();
    };
  }, []);

  const runCheck = async (checkDb: boolean) => {
    manualAbortRef.current?.abort();
    const controller = new AbortController();
    manualAbortRef.current = controller;
    const { signal } = controller;

    setLoadingMode(checkDb ? "live" : "offline");
    setError(null);
    try {
      const data = await fetchValidatedJson(
        API_ROUTES.doctor(checkDb),
        UiDoctorSchema,
        signal
      );
      if (signal.aborted) return;
      setActiveRegistryTab("");
      setSelectedIssueType("all");
      setMissingSourceFilter("all");
      setSeverityFilter("all");
      setSearch("");
      setDebouncedSearch("");
      setOffset(0);
      onDoctorLoaded(data);
    } catch (err: unknown) {
      if (signal.aborted) return;
      setError(err instanceof Error ? err.message : String(err));
    } finally {
      if (manualAbortRef.current === controller) setLoadingMode(null);
    }
  };

  useEffect(() => {
    if (doctor !== null) return;
    void runCheck(false);
    return () => {
      manualAbortRef.current?.abort();
    };
  }, [doctor]);

  const { generalDbChecks, registryTabs, totalRegistryIssues } = useMemo(() => {
    if (!doctor) {
      return { generalDbChecks: [] as UiDoctorItem[], registryTabs: [] as RegistryTabData[], totalRegistryIssues: 0 };
    }

    const generalDb = doctor.databaseChecks.filter((i) => !i.registryName);
    const tabs: RegistryTabData[] = doctor.registryReports.map((reg) => ({
      registryName: reg.registryName,
      errorCount: reg.errorCount,
      warningCount: reg.warningCount,
      totalCount: reg.totalIssueCount,
      entityGroups: [],
      ungroupedItems: [],
    }));

    tabs.sort(
      (a, b) =>
        b.errorCount - a.errorCount ||
        b.warningCount - a.warningCount ||
        a.registryName.localeCompare(b.registryName)
    );

    const total = tabs.reduce((sum, t) => sum + t.totalCount, 0);
    return { generalDbChecks: generalDb, registryTabs: tabs, totalRegistryIssues: total };
  }, [doctor]);

  useEffect(() => {
    if (registryTabs.length === 0) return;
    const stillExists = registryTabs.some((t) => t.registryName === activeRegistryTab);
    if (!stillExists) {
      const firstWithIssues = registryTabs.find((t) => t.totalCount > 0) ?? registryTabs[0];
      setActiveRegistryTab(firstWithIssues.registryName);
      setOffset(0);
    }
  }, [registryTabs, activeRegistryTab]);

  const activeTab = registryTabs.find((t) => t.registryName === activeRegistryTab) ?? registryTabs[0] ?? null;
  const [debouncedSearch, setDebouncedSearch] = useState("");
  const [offset, setOffset] = useState(0);
  const [limit, setLimit] = useState(50);
  const [issuesPage, setIssuesPage] = useState<UiDoctorIssuesPage | null>(null);
  const [issuesLoading, setIssuesLoading] = useState(false);
  const [issuesError, setIssuesError] = useState<string | null>(null);
  const issuesAbortRef = useRef<AbortController | null>(null);

  const selectRegistry = (next: string) => {
    setActiveRegistryTab(next);
    setOffset(0);
  };
  const selectSeverity = (next: DoctorSeverityFilter) => {
    setSeverityFilter(next);
    setOffset(0);
  };
  const selectIssueType = (next: DoctorIssueType | "all") => {
    setSelectedIssueType(next);
    setOffset(0);
  };
  const selectLocation = (next: DoctorIssueLocation | "all") => {
    setMissingSourceFilter(next);
    setOffset(0);
  };

  useEffect(() => {
    const id = setTimeout(() => {
      setDebouncedSearch(search.trim());
      setOffset(0);
    }, 250);
    return () => clearTimeout(id);
  }, [search]);

  useEffect(() => {
    if (!doctor || !activeTab) {
      setIssuesPage(null);
      return;
    }

    issuesAbortRef.current?.abort();
    const controller = new AbortController();
    issuesAbortRef.current = controller;

    setIssuesLoading(true);
    setIssuesError(null);
    fetchValidatedJson(
      API_ROUTES.doctorIssues({
        registry: activeTab.registryName,
        severity: severityFilter !== "all" ? severityFilter : undefined,
        type: selectedIssueType !== "all" ? selectedIssueType : undefined,
        location: missingSourceFilter !== "all" ? missingSourceFilter : undefined,
        search: debouncedSearch || undefined,
        offset,
        limit,
      }),
      UiDoctorIssuesPageSchema,
      controller.signal
    )
      .then((page) => {
        if (controller.signal.aborted) return;
        setIssuesPage(page);
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted) return;
        setIssuesError(err instanceof Error ? err.message : String(err));
      })
      .finally(() => {
        if (issuesAbortRef.current === controller) {
          setIssuesLoading(false);
        }
      });

    return () => {
      controller.abort();
    };
  }, [doctor, activeTab?.registryName, severityFilter, selectedIssueType, missingSourceFilter, debouncedSearch, offset, limit]);

  const activeSeverityCounts = {
    total: issuesPage?.totalIssueCount ?? activeTab?.totalCount ?? 0,
    Error: issuesPage?.severityCounts["Error"] ?? activeTab?.errorCount ?? 0,
    Warning: issuesPage?.severityCounts["Warning"] ?? activeTab?.warningCount ?? 0,
    Info: issuesPage?.severityCounts["Info"] ?? 0,
  };

  const issueTypeCounts: Record<DoctorIssueType, number> = {
    table: issuesPage?.issueTypeCounts["table"] ?? 0,
    column: issuesPage?.issueTypeCounts["column"] ?? 0,
    "foreign-key": issuesPage?.issueTypeCounts["foreign-key"] ?? 0,
    index: issuesPage?.issueTypeCounts["index"] ?? 0,
    check: issuesPage?.issueTypeCounts["check"] ?? 0,
    "primary-key": issuesPage?.issueTypeCounts["primary-key"] ?? 0,
    other: issuesPage?.issueTypeCounts["other"] ?? 0,
  };

  const missingSourceCounts: Record<DoctorIssueLocation, number> = {
    db: issuesPage?.locationCounts["db"] ?? 0,
    model: issuesPage?.locationCounts["model"] ?? 0,
    mismatch: issuesPage?.locationCounts["mismatch"] ?? 0,
  };

  const filteredActiveTab: RegistryTabData | null = activeTab
    ? {
        ...activeTab,
        ungroupedItems: issuesPage?.ungroupedItems ?? [],
        entityGroups: (issuesPage?.entityGroups ?? []).map((g) => ({
          entityKey: g.entityKey,
          tableName: g.tableName ?? null,
          tableItems: g.tableItems,
          columns: g.columns.map((c) => ({
            columnName: c.columnName,
            propertyName: c.propertyName ?? null,
            items: c.items,
          })),
          totalCount: g.totalCount,
          hasError: g.hasError,
          hasWarning: g.hasWarning,
        })),
      }
    : null;

  if (loading && !doctor) {
    return (
      <div className="h-64 flex items-center justify-center gap-2 text-xs text-muted-foreground">
        <Loader2 className="w-4 h-4 animate-spin" />
        Running doctor checks...
      </div>
    );
  }

  if (error && !doctor) {
    return (
      <div className="p-4 sm:p-6 max-w-3xl mx-auto">
        <Card className="border-rose-500/40">
          <CardContent className="text-xs text-rose-600 dark:text-rose-400">{error}</CardContent>
        </Card>
      </div>
    );
  }

  if (!doctor) return null;

  const diWiringItems: UiDoctorItem[] = [
    ...(doctor.registryReports.length > 0
      ? doctor.wiringChecks.filter(
          (i) => !(i.severity === "Pass" && /^\d+\s+registr(?:y|ies)\s+wired:/i.test(i.message))
        )
      : doctor.wiringChecks),
    ...doctor.migrationCoverageChecks,
  ];

  const copyTextWithFeedback = (
    target: "live-md" | "live-text" | "reg-md" | "reg-text",
    content: string,
  ) => {
    if (!navigator.clipboard?.writeText) return;
    void navigator.clipboard.writeText(content).then(
      () => {
        setCopiedTarget(target);
        setTimeout(() => setCopiedTarget(null), 1800);
      },
      () => {},
    );
  };

  const handleCopyLiveDb = (items: UiDoctorItem[], mode: "markdown" | "text") => {
    const content = formatLiveDatabaseExport(items, mode === "markdown");
    copyTextWithFeedback(mode === "markdown" ? "live-md" : "live-text", content);
  };

  const handleCopyRegistryDiagnostics = (mode: "markdown" | "text") => {
    if (!filteredActiveTab) return;
    const content = formatRegistryDiagnosticsExport(filteredActiveTab, mode === "markdown");
    copyTextWithFeedback(mode === "markdown" ? "reg-md" : "reg-text", content);
  };

  return (
    <div className="lg:h-[calc(100vh-3.5rem)] overflow-y-auto p-3 sm:p-6">
      <div className="max-w-5xl mx-auto space-y-5">
        <div className="flex flex-wrap items-center justify-between gap-4">
          <div className={`grid ${doctor.infoCount > 0 ? "grid-cols-2 sm:grid-cols-4" : "grid-cols-3"} gap-2 sm:gap-3 w-full sm:w-auto`}>
            <SummaryCard label="Passed" value={doctor.passedCount} tone="emerald" />
            {doctor.infoCount > 0 && (
              <SummaryCard label="Info" value={doctor.infoCount} tone="sky" />
            )}
            <SummaryCard label="Warnings" value={doctor.warningCount} tone="amber" />
            <SummaryCard label="Errors" value={doctor.errorCount} tone="rose" />
          </div>

          <div className="flex items-center gap-2">
            <Button variant="outline" disabled={loading} onClick={() => void runCheck(false)}>
              <RefreshCw className={`w-3.5 h-3.5 ${loadingMode === "offline" ? "animate-spin" : ""}`} />
              {loadingMode === "offline" ? "Checking..." : "Run Offline Check"}
            </Button>
            <Button disabled={loading} onClick={() => void runCheck(true)}>
              {loadingMode === "live" ? (
                <Loader2 className="w-3.5 h-3.5 animate-spin" />
              ) : (
                <Database className="w-3.5 h-3.5" />
              )}
              {loadingMode === "live" ? "Checking..." : "Run Live DB Check"}
            </Button>
          </div>
        </div>

        {error && (
          <Card className="border-rose-500/40">
            <CardContent className="text-xs text-rose-600 dark:text-rose-400">{error}</CardContent>
          </Card>
        )}

        <DiWiringStrip items={diWiringItems} />

        {/* Registries Summary Table */}
        <Card className="overflow-hidden">
          <CardHeader>
            <CardTitle>Registries ({doctor.registryReports.length})</CardTitle>
          </CardHeader>
          <Table>
            <TableHeader>
              <TableRow>
                <TableHead>Registry</TableHead>
                <TableHead>Status</TableHead>
                <TableHead>Entities</TableHead>
                <TableHead>Columns</TableHead>
                <TableHead>Foreign Keys</TableHead>
                <TableHead>Constraints</TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {doctor.registryReports.map((reg) => {
                const tab = registryTabs.find((t) => t.registryName === reg.registryName);
                const dbErrorsForReg = doctor.databaseChecks.filter(
                  (i) => i.severity === "Error" && i.registryName === reg.registryName
                );
                const combinedErrors = [
                  ...reg.items.filter((i) => i.severity === "Error"),
                  ...dbErrorsForReg,
                ];
                const totalErrors = tab?.errorCount ?? combinedErrors.length;
                const totalWarnings = tab?.warningCount ?? reg.items.filter((i) => i.severity === "Warning").length;

                const invalidEntities = new Set(
                  combinedErrors
                    .map((i) => i.entityName ?? i.tableName)
                    .filter((n): n is string => Boolean(n))
                ).size;
                const invalidFks = combinedErrors.filter((i) => /\b(fk|foreign key|principal)\b/i.test(i.message)).length;
                const invalidConstraints = combinedErrors.filter((i) => /\b(constraint|check|exclusion)\b/i.test(i.message)).length;
                const invalidColKeys = new Set<string>();
                let unstructuredColErrors = 0;
                for (const i of combinedErrors) {
                  if (i.columnName) {
                    invalidColKeys.add(`${i.entityName ?? i.tableName ?? ""}::${i.columnName}`);
                  } else if (
                    /\b(column|computed|property|type)\b/i.test(i.message) &&
                    !/\b(fk|foreign key|principal|constraint|check|exclusion)\b/i.test(i.message)
                  ) {
                    unstructuredColErrors++;
                  }
                }
                const invalidCols = invalidColKeys.size + unstructuredColErrors;

                return (
                  <TableRow
                    key={reg.registryName}
                    className={totalRegistryIssues > 0 ? "cursor-pointer hover:bg-muted/40" : undefined}
                    onClick={totalRegistryIssues > 0 ? () => setActiveRegistryTab(reg.registryName) : undefined}
                  >
                    <TableCell className="font-mono font-semibold whitespace-nowrap">
                      <div className="flex items-center gap-1.5">
                        <span>{reg.registryName}</span>
                        {reg.excludedEntityCount > 0 && (
                          <Badge variant="warning">{reg.excludedEntityCount} excluded</Badge>
                        )}
                      </div>
                    </TableCell>
                    <TableCell className="whitespace-nowrap">
                      {totalErrors > 0 ? (
                        <Badge variant="destructive">{totalErrors} Error{totalErrors === 1 ? "" : "s"}</Badge>
                      ) : totalWarnings > 0 ? (
                        <Badge variant="warning">{totalWarnings} Warning{totalWarnings === 1 ? "" : "s"}</Badge>
                      ) : (
                        <Badge variant="success">Valid</Badge>
                      )}
                    </TableCell>
                    <TableCell className="whitespace-nowrap">
                      <ValidInvalidCell total={reg.entityCount} invalid={invalidEntities} />
                    </TableCell>
                    <TableCell className="whitespace-nowrap">
                      <ValidInvalidCell total={reg.columnCount} invalid={invalidCols} />
                    </TableCell>
                    <TableCell className="whitespace-nowrap">
                      <ValidInvalidCell total={reg.foreignKeyCount} invalid={invalidFks} />
                    </TableCell>
                    <TableCell className="whitespace-nowrap">
                      <ValidInvalidCell total={reg.constraintCount} invalid={invalidConstraints} />
                    </TableCell>
                  </TableRow>
                );
              })}
            </TableBody>
          </Table>
        </Card>

        {generalDbChecks.length > 0 && (
          <CheckSection
            title="Live Database"
            items={generalDbChecks}
            filterable
            renderHeaderActions={(visibleItems) => (
              <div className="flex items-center gap-2">
                <Button
                  size="sm"
                  variant="outline"
                  onClick={() => handleCopyLiveDb(visibleItems, "markdown")}
                >
                  {copiedTarget === "live-md" ? <Check className="w-3.5 h-3.5 text-emerald-500" /> : <Copy className="w-3.5 h-3.5" />}
                  {copiedTarget === "live-md" ? "Copied Markdown" : "Copy Markdown"}
                </Button>
                <Button
                  size="sm"
                  variant="outline"
                  onClick={() => handleCopyLiveDb(visibleItems, "text")}
                >
                  {copiedTarget === "live-text" ? <Check className="w-3.5 h-3.5 text-emerald-500" /> : <Copy className="w-3.5 h-3.5" />}
                  {copiedTarget === "live-text" ? "Copied Text" : "Copy Text"}
                </Button>
              </div>
            )}
          />
        )}

        {doctor.checkedDatabase && doctor.invalidRoutines && doctor.invalidRoutines.totalCount > 0 && (
          <InvalidRoutinesPanel summary={doctor.invalidRoutines} />
        )}

        {doctor.crossRegistryChecks.length > 0 && (
          <CheckSection title="Cross-Registry Checks" items={doctor.crossRegistryChecks} />
        )}

        {/* Per-Registry Diagnostics */}
        {registryTabs.length > 0 && totalRegistryIssues > 0 && (
          <Card className="overflow-hidden">
            <CardHeader className="flex-col items-stretch gap-3 pb-3 border-b border-border/70">
              <div className="w-full flex flex-wrap items-center justify-between gap-2">
                <CardTitle>Diagnostics by Registry ({totalRegistryIssues})</CardTitle>
                {filteredActiveTab && (
                  <div className="flex items-center gap-2">
                    <Button
                      size="sm"
                      variant="outline"
                      onClick={() => handleCopyRegistryDiagnostics("markdown")}
                    >
                      {copiedTarget === "reg-md" ? <Check className="w-3.5 h-3.5 text-emerald-500" /> : <Copy className="w-3.5 h-3.5" />}
                      {copiedTarget === "reg-md" ? "Copied Markdown" : "Copy Page (Markdown)"}
                    </Button>
                    <Button
                      size="sm"
                      variant="outline"
                      onClick={() => handleCopyRegistryDiagnostics("text")}
                    >
                      {copiedTarget === "reg-text" ? <Check className="w-3.5 h-3.5 text-emerald-500" /> : <Copy className="w-3.5 h-3.5" />}
                      {copiedTarget === "reg-text" ? "Copied Text" : "Copy Page (Text)"}
                    </Button>
                  </div>
                )}
              </div>
              <div className="w-full flex flex-wrap items-center justify-between gap-2">
                <div className="flex flex-wrap items-center gap-2">
                  <Combobox
                    value={activeTab?.registryName ?? ""}
                    onValueChange={selectRegistry}
                    options={registryTabs.map((tab) => ({
                      value: tab.registryName,
                      label: `${tab.registryName} (${tab.totalCount})`,
                    }))}
                    searchPlaceholder="Search registries..."
                    emptyText="No matching registry."
                    ariaLabel="Select registry"
                    className="font-mono min-w-56"
                  />

                  <Combobox
                    value={severityFilter}
                    onValueChange={(v) => selectSeverity(v as DoctorSeverityFilter)}
                    options={[
                      { value: "all", label: `All Severities (${activeSeverityCounts.total})` },
                      { value: "Error", label: `Error (${activeSeverityCounts.Error})` },
                      { value: "Warning", label: `Warning (${activeSeverityCounts.Warning})` },
                      { value: "Info", label: `Info (${activeSeverityCounts.Info})` },
                    ]}
                    searchPlaceholder="Search severity..."
                    emptyText="No matching severity."
                    ariaLabel="Filter by severity"
                    className="min-w-44"
                  />
                </div>

                <div className="relative">
                  <Search className="w-3.5 h-3.5 text-muted-foreground absolute left-2.5 top-1/2 -translate-y-1/2 pointer-events-none" />
                  <input
                    type="text"
                    value={search}
                    onChange={(e) => setSearch(e.target.value)}
                    placeholder="Filter entities, tables, or columns..."
                    className="h-8 w-56 sm:w-64 rounded-md border border-border bg-background pl-8 pr-3 text-xs text-foreground placeholder:text-muted-foreground focus:outline-none focus:ring-1 focus:ring-ring"
                  />
                </div>
              </div>
            </CardHeader>

            {activeTab && filteredActiveTab && (
              <div className="p-4 sm:p-5 space-y-3">
                {activeTab.totalCount === 0 ? (
                  <div className="flex items-center gap-2 text-xs text-emerald-600 dark:text-emerald-400 py-2">
                    <CheckCircle2 className="w-4 h-4 shrink-0" />
                    <span>All checks passed for {activeTab.registryName}.</span>
                  </div>
                ) : (
                  <>
                    <div className="flex flex-wrap items-center gap-1.5">
                      <span className="text-[11px] text-muted-foreground mr-1">Issue types:</span>
                      <button
                        type="button"
                        onClick={() => selectIssueType("all")}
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
                          { id: "table", label: "Tables", count: issueTypeCounts.table },
                          { id: "column", label: "Columns", count: issueTypeCounts.column },
                          { id: "foreign-key", label: "Foreign Keys", count: issueTypeCounts["foreign-key"] },
                          { id: "index", label: "Indexes", count: issueTypeCounts.index },
                          { id: "check", label: "Check Constraints", count: issueTypeCounts.check },
                          { id: "primary-key", label: "Primary Keys", count: issueTypeCounts["primary-key"] },
                          ...(issueTypeCounts.other > 0
                            ? [{ id: "other" as const, label: "Other", count: issueTypeCounts.other }]
                            : []),
                        ] as const
                      ).map((pill) => {
                        const active = selectedIssueType === pill.id;
                        return (
                          <button
                            key={pill.id}
                            type="button"
                            onClick={() => selectIssueType(pill.id)}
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

                    <div className="flex flex-wrap items-center gap-1.5">
                      <span className="text-[11px] text-muted-foreground mr-1">Issue Location:</span>
                      {(
                        [
                          { id: "all", label: "All", count: null },
                          { id: "db", label: "DB", count: missingSourceCounts.db },
                          { id: "model", label: "Model", count: missingSourceCounts.model },
                          ...(missingSourceCounts.mismatch > 0
                            ? [{ id: "mismatch" as const, label: "Mismatch", count: missingSourceCounts.mismatch }]
                            : []),
                        ] as const
                      ).map((pill) => {
                        const active = missingSourceFilter === pill.id;
                        return (
                          <button
                            key={pill.id}
                            type="button"
                            onClick={() => selectLocation(pill.id)}
                            className={`inline-flex items-center gap-1.5 px-2.5 py-1 rounded-full text-[11px] font-medium border transition cursor-pointer ${
                              active
                                ? "bg-foreground text-background border-foreground"
                                : "bg-muted/50 text-muted-foreground border-border hover:text-foreground hover:bg-muted"
                            }`}
                          >
                            <span>{pill.label}</span>
                            {pill.count !== null && (
                              <span className={`text-[10px] ${active ? "opacity-80" : "text-muted-foreground"}`}>
                                {pill.count}
                              </span>
                            )}
                          </button>
                        );
                      })}
                    </div>

                    {issuesError ? (
                      <div className="rounded-lg border border-rose-500/40 bg-rose-500/10 p-3 text-xs text-rose-600 dark:text-rose-400">
                        {issuesError}
                      </div>
                    ) : issuesLoading && !issuesPage ? (
                      <div className="rounded-lg border border-border/70 p-6 flex items-center justify-center gap-2 text-xs text-muted-foreground">
                        <Loader2 className="w-4 h-4 animate-spin" />
                        Loading issues...
                      </div>
                    ) : filteredActiveTab.ungroupedItems.length === 0 &&
                    filteredActiveTab.entityGroups.length === 0 ? (
                      <div className="rounded-lg border border-border/70 p-6 text-center text-xs text-muted-foreground">
                        No issues match the selected filters in {activeTab.registryName}.
                      </div>
                    ) : (
                      <>
                        {filteredActiveTab.ungroupedItems.map((item, idx) => (
                          <div key={`ungrouped-${idx}`} className="rounded-lg border border-border/70 p-3">
                            <DiagnosticDetailRow item={item} />
                          </div>
                        ))}

                        {filteredActiveTab.entityGroups.map((group) => (
                      <div
                        key={group.entityKey}
                        className="rounded-lg border border-border/80 bg-muted/20 overflow-hidden"
                      >
                        <div className="px-3.5 py-2.5 bg-muted/40 border-b border-border/60 flex flex-wrap items-center justify-between gap-2">
                          <div className="flex flex-wrap items-center gap-2 min-w-0">
                            <span className="font-mono text-xs font-semibold text-foreground">
                              {group.entityKey}
                            </span>
                            {group.tableName && group.tableName !== group.entityKey && (
                              <span className="font-mono text-[11px] text-muted-foreground">
                                ({group.tableName})
                              </span>
                            )}
                          </div>
                          <Badge variant={group.hasError ? "destructive" : group.hasWarning ? "warning" : "secondary"}>
                            {group.totalCount} {group.totalCount === 1 ? "issue" : "issues"}
                          </Badge>
                        </div>

                        <div className="px-4 py-3 space-y-3 font-mono text-xs">
                          {group.tableItems.map((item, idx) => (
                            <div key={`tbl-${idx}`} className="pl-2 border-l-2 border-border/80">
                              <DiagnosticDetailRow item={item} />
                            </div>
                          ))}

                          {group.columns.map((col) => (
                            <div key={col.columnName} className="pl-3 border-l-2 border-border space-y-1.5">
                              <div className="flex flex-wrap items-center gap-1.5">
                                <span className="font-semibold text-foreground">{col.columnName}</span>
                                {col.propertyName && col.propertyName !== col.columnName && (
                                  <span className="text-[11px] text-muted-foreground">
                                    ({col.propertyName})
                                  </span>
                                )}
                              </div>
                              <div className="pl-3 space-y-1.5">
                                {col.items.map((item, idx) => (
                                  <DiagnosticDetailRow key={`col-${idx}`} item={item} />
                                ))}
                              </div>
                            </div>
                          ))}
                        </div>
                      </div>
                    ))}
                        <PaginationBar
                          offset={offset}
                          limit={limit}
                          filteredCount={issuesPage?.filteredEntityGroups ?? 0}
                          returnedCount={filteredActiveTab.entityGroups.length}
                          itemLabel="entities"
                          loading={issuesLoading}
                          onOffsetChange={setOffset}
                          onLimitChange={(nextLimit) => {
                            setLimit(nextLimit);
                            setOffset(0);
                          }}
                          className="pt-1"
                        />
                      </>
                    )}
                  </>
                )}
              </div>
            )}
          </Card>
        )}
      </div>
    </div>
  );
}

import { type ReactNode, useEffect, useMemo, useRef, useState } from "react";
import { AlertTriangle, Check, CheckCircle2, Copy, Database, FileCode2, Info, Loader2, RefreshCw, Search, X, XCircle } from "lucide-react";
import { API_ROUTES } from "../lib/apiRoutes";
import { classifyDoctorObjectTarget, type DoctorObjectKind } from "../lib/objectTarget";
import {
  fetchValidatedJson,
  UiDoctorSchema,
  type UiDoctor,
  type UiDoctorItem,
} from "../schemas/apiSchemas";
import { Badge } from "./ui/badge";
import { Button } from "./ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "./ui/card";
import { Combobox } from "./ui/combobox";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "./ui/table";

interface Props {
  doctor: UiDoctor | null;
  onDoctorLoaded: (doctor: UiDoctor) => void;
}

interface EntityIssueGroup {
  entityKey: string;
  tableName: string | null;
  tableItems: UiDoctorItem[];
  columns: { columnName: string; propertyName: string | null; items: UiDoctorItem[] }[];
  totalCount: number;
  hasError: boolean;
  hasWarning: boolean;
}

interface RegistryTabData {
  registryName: string;
  errorCount: number;
  warningCount: number;
  totalCount: number;
  entityGroups: EntityIssueGroup[];
  ungroupedItems: UiDoctorItem[];
}

type DoctorIssueType = DoctorObjectKind;
type DoctorIssueLocation = "db" | "model" | "mismatch";
type DoctorSeverityFilter = "all" | "Error" | "Warning" | "Info";

function getDoctorIssueLocation(item: UiDoctorItem): DoctorIssueLocation | null {
  const actual = item.actual?.trim().toLowerCase() ?? "";
  const expected = item.expected?.trim().toLowerCase() ?? "";
  if (actual === "missing" || actual.includes("missing in db") || actual.includes("not found in db")) {
    return "db";
  }
  if (expected === "not mapped" || expected === "missing" || expected.includes("not mapped")) {
    return "model";
  }
  if (actual && expected) {
    return "mismatch";
  }
  const msg = item.message.toLowerCase();
  if (msg.includes("missing in db") || msg.includes("missing in database")) return "db";
  if (msg.includes("not mapped in c#") || msg.includes("missing in model")) return "model";
  return null;
}

function getDoctorIssueType(item: UiDoctorItem): DoctorIssueType {
  return classifyDoctorObjectTarget(item.columnName, Boolean(item.entityName || item.tableName));
}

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
    const dbByRegistry = new Map<string, UiDoctorItem[]>();
    for (const item of doctor.databaseChecks) {
      if (!item.registryName || item.severity === "Pass") continue;
      const list = dbByRegistry.get(item.registryName) ?? [];
      list.push(item);
      dbByRegistry.set(item.registryName, list);
    }

    const seenRegistries = new Set<string>();
    const tabs: RegistryTabData[] = [];

    for (const reg of doctor.registryReports) {
      seenRegistries.add(reg.registryName);
      const regItems = [
        ...reg.items.filter((i) => i.severity !== "Pass"),
        ...(dbByRegistry.get(reg.registryName) ?? []),
      ];
      tabs.push(buildRegistryTabData(reg.registryName, regItems));
    }

    for (const [regName, items] of dbByRegistry) {
      if (!seenRegistries.has(regName)) {
        tabs.push(buildRegistryTabData(regName, items));
      }
    }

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
    }
  }, [registryTabs, activeRegistryTab]);

  const activeTab = registryTabs.find((t) => t.registryName === activeRegistryTab) ?? registryTabs[0] ?? null;
  const DOCTOR_PAGE_SIZE = 100;
  const [visibleUngrouped, setVisibleUngrouped] = useState(DOCTOR_PAGE_SIZE);
  const [visibleGroups, setVisibleGroups] = useState(DOCTOR_PAGE_SIZE);

  useEffect(() => {
    setVisibleUngrouped(DOCTOR_PAGE_SIZE);
    setVisibleGroups(DOCTOR_PAGE_SIZE);
  }, [activeRegistryTab, severityFilter, selectedIssueType, missingSourceFilter, search, doctor]);

  const { activeSeverityCounts, issueTypeCounts, missingSourceCounts } = useMemo(() => {
    const sevCounts = { total: 0, Error: 0, Warning: 0, Info: 0 };
    const counts: Record<DoctorIssueType, number> = {
      table: 0,
      column: 0,
      "foreign-key": 0,
      index: 0,
      check: 0,
      "primary-key": 0,
      other: 0,
    };
    const missingCounts: Record<DoctorIssueLocation, number> = {
      db: 0,
      model: 0,
      mismatch: 0,
    };
    if (!activeTab) {
      return { activeSeverityCounts: sevCounts, issueTypeCounts: counts, missingSourceCounts: missingCounts };
    }
    const record = (item: UiDoctorItem) => {
      sevCounts.total += 1;
      if (item.severity === "Error" || item.severity === "Warning" || item.severity === "Info") {
        sevCounts[item.severity] += 1;
      }
      if (severityFilter !== "all" && item.severity !== severityFilter) {
        return;
      }
      counts[getDoctorIssueType(item)] += 1;
      const missing = getDoctorIssueLocation(item);
      if (missing) missingCounts[missing] += 1;
    };
    for (const item of activeTab.ungroupedItems) {
      record(item);
    }
    for (const group of activeTab.entityGroups) {
      for (const item of group.tableItems) {
        record(item);
      }
      for (const col of group.columns) {
        for (const item of col.items) {
          record(item);
        }
      }
    }
    return { activeSeverityCounts: sevCounts, issueTypeCounts: counts, missingSourceCounts: missingCounts };
  }, [activeTab, severityFilter]);

  const searchQuery = search.trim().toLowerCase();

  const filteredActiveTab = useMemo(() => {
    if (!activeTab) return activeTab;
    if (severityFilter === "all" && selectedIssueType === "all" && missingSourceFilter === "all" && !searchQuery) return activeTab;

    const matchesItem = (item: UiDoctorItem) =>
      (severityFilter === "all" || item.severity === severityFilter) &&
      (selectedIssueType === "all" || getDoctorIssueType(item) === selectedIssueType) &&
      (missingSourceFilter === "all" || getDoctorIssueLocation(item) === missingSourceFilter);

    const itemMatchesQuery = (item: UiDoctorItem) =>
      !searchQuery ||
      item.message.toLowerCase().includes(searchQuery) ||
      (item.columnName?.toLowerCase().includes(searchQuery) ?? false) ||
      (item.propertyName?.toLowerCase().includes(searchQuery) ?? false);

    const ungroupedItems = activeTab.ungroupedItems.filter(
      (item) => matchesItem(item) && itemMatchesQuery(item)
    );
    const entityGroups = activeTab.entityGroups
      .map((group) => {
        const groupHeaderMatches =
          !searchQuery ||
          group.entityKey.toLowerCase().includes(searchQuery) ||
          (group.tableName?.toLowerCase().includes(searchQuery) ?? false);

        const tableItems = group.tableItems.filter(
          (item) => matchesItem(item) && (groupHeaderMatches || itemMatchesQuery(item))
        );
        const columns = group.columns
          .map((col) => {
            const colMatches =
              groupHeaderMatches ||
              col.columnName.toLowerCase().includes(searchQuery) ||
              (col.propertyName?.toLowerCase().includes(searchQuery) ?? false);
            return {
              ...col,
              items: col.items.filter(
                (item) => matchesItem(item) && (colMatches || itemMatchesQuery(item))
              ),
            };
          })
          .filter((col) => col.items.length > 0);
        const totalCount =
          tableItems.length + columns.reduce((sum, col) => sum + col.items.length, 0);
        const hasError =
          tableItems.some((item) => item.severity === "Error") ||
          columns.some((col) => col.items.some((item) => item.severity === "Error"));
        const hasWarning =
          tableItems.some((item) => item.severity === "Warning") ||
          columns.some((col) => col.items.some((item) => item.severity === "Warning"));
        return {
          ...group,
          tableItems,
          columns,
          totalCount,
          hasError,
          hasWarning,
        };
      })
      .filter((group) => group.totalCount > 0);

    return {
      ...activeTab,
      ungroupedItems,
      entityGroups,
    };
  }, [activeTab, severityFilter, selectedIssueType, missingSourceFilter, searchQuery]);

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
                      {copiedTarget === "reg-md" ? "Copied Markdown" : "Copy Markdown"}
                    </Button>
                    <Button
                      size="sm"
                      variant="outline"
                      onClick={() => handleCopyRegistryDiagnostics("text")}
                    >
                      {copiedTarget === "reg-text" ? <Check className="w-3.5 h-3.5 text-emerald-500" /> : <Copy className="w-3.5 h-3.5" />}
                      {copiedTarget === "reg-text" ? "Copied Text" : "Copy Text"}
                    </Button>
                  </div>
                )}
              </div>
              <div className="w-full flex flex-wrap items-center justify-between gap-2">
                <div className="flex flex-wrap items-center gap-2">
                  <Combobox
                    value={activeTab?.registryName ?? ""}
                    onValueChange={setActiveRegistryTab}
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
                    onValueChange={(v) => setSeverityFilter(v as DoctorSeverityFilter)}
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
                            onClick={() => setMissingSourceFilter(pill.id)}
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

                    {filteredActiveTab.ungroupedItems.length === 0 &&
                    filteredActiveTab.entityGroups.length === 0 ? (
                      <div className="rounded-lg border border-border/70 p-6 text-center text-xs text-muted-foreground">
                        No issues match the selected filters in {activeTab.registryName}.
                      </div>
                    ) : (
                      <>
                        {filteredActiveTab.ungroupedItems.slice(0, visibleUngrouped).map((item, idx) => (
                          <div key={`ungrouped-${idx}`} className="rounded-lg border border-border/70 p-3">
                            <DiagnosticDetailRow item={item} />
                          </div>
                        ))}
                        {filteredActiveTab.ungroupedItems.length > visibleUngrouped && (
                          <div className="flex items-center justify-center">
                            <Button
                              size="sm"
                              variant="outline"
                              onClick={() => setVisibleUngrouped((c) => c + DOCTOR_PAGE_SIZE)}
                            >
                              Show more general issues ({filteredActiveTab.ungroupedItems.length - visibleUngrouped} remaining)
                            </Button>
                          </div>
                        )}

                        {filteredActiveTab.entityGroups.slice(0, visibleGroups).map((group) => (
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
                        {filteredActiveTab.entityGroups.length > visibleGroups && (
                          <div className="flex items-center justify-center pt-1">
                            <Button
                              size="sm"
                              variant="outline"
                              onClick={() => setVisibleGroups((c) => c + DOCTOR_PAGE_SIZE)}
                            >
                              Show more entities ({filteredActiveTab.entityGroups.length - visibleGroups} remaining)
                            </Button>
                          </div>
                        )}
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

function buildRegistryTabData(registryName: string, items: UiDoctorItem[]): RegistryTabData {
  const ungroupedItems: UiDoctorItem[] = [];
  const entityMap = new Map<
    string,
    {
      tableName: string | null;
      tableItems: UiDoctorItem[];
      columnMap: Map<string, UiDoctorItem[]>;
      hasError: boolean;
      hasWarning: boolean;
    }
  >();

  let errorCount = 0;
  let warningCount = 0;

  for (const item of items) {
    if (item.severity === "Error") errorCount++;
    else if (item.severity === "Warning") warningCount++;

    const entityKey = item.entityName || item.tableName;
    if (!entityKey) {
      ungroupedItems.push(item);
      continue;
    }

    let entry = entityMap.get(entityKey);
    if (!entry) {
      entry = {
        tableName: item.tableName ?? null,
        tableItems: [],
        columnMap: new Map(),
        hasError: false,
        hasWarning: false,
      };
      entityMap.set(entityKey, entry);
    }

    if (!entry.tableName && item.tableName) {
      entry.tableName = item.tableName;
    }

    if (item.severity === "Error") {
      entry.hasError = true;
    } else if (item.severity === "Warning") {
      entry.hasWarning = true;
    }

    if (item.columnName) {
      const colList = entry.columnMap.get(item.columnName) ?? [];
      colList.push(item);
      entry.columnMap.set(item.columnName, colList);
    } else {
      entry.tableItems.push(item);
    }
  }

  const entityGroups: EntityIssueGroup[] = Array.from(entityMap.entries())
    .sort(([a], [b]) => a.localeCompare(b))
    .map(([entityKey, data]) => {
      const columns = Array.from(data.columnMap.entries())
        .sort(([a], [b]) => a.localeCompare(b))
        .map(([columnName, colItems]) => ({
          columnName,
          propertyName: colItems.find((i) => i.propertyName)?.propertyName ?? null,
          items: colItems,
        }));
      const colCount = columns.reduce((sum, c) => sum + c.items.length, 0);
      return {
        entityKey,
        tableName: data.tableName,
        tableItems: data.tableItems,
        columns,
        totalCount: data.tableItems.length + colCount,
        hasError: data.hasError,
        hasWarning: data.hasWarning,
      };
    });

  return {
    registryName,
    errorCount,
    warningCount,
    totalCount: items.length,
    entityGroups,
    ungroupedItems,
  };
}

function DiagnosticDetailRow({ item }: { item: UiDoctorItem }) {
  const hasDiff = Boolean(item.expected && item.actual);

  return (
    <div className="flex items-start gap-2 text-xs">
      <span
        className={`mt-1.5 w-1.5 h-1.5 rounded-full shrink-0 ${
          item.severity === "Error"
            ? "bg-rose-500"
            : item.severity === "Warning"
              ? "bg-amber-500"
              : "bg-sky-500"
        }`}
      />
      <div className="min-w-0 flex-1 space-y-1">
        {hasDiff ? (
          <div className="flex flex-wrap items-center gap-1.5 font-sans">
            <span className="text-muted-foreground">Model:</span>
            <code className="px-1.5 py-0.5 rounded bg-emerald-500/10 text-emerald-700 dark:text-emerald-400 border border-emerald-500/20 font-mono text-[11px]">
              {item.expected}
            </code>
            <span className="text-muted-foreground">vs Database:</span>
            <code className="px-1.5 py-0.5 rounded bg-rose-500/10 text-rose-700 dark:text-rose-400 border border-rose-500/20 font-mono text-[11px]">
              {item.actual}
            </code>
          </div>
        ) : (
          <div className="font-sans text-foreground break-words">{item.message}</div>
        )}
        {item.hint && (
          <div className="font-sans text-muted-foreground break-words">
            {"\u2192"} {item.hint}
          </div>
        )}
      </div>
    </div>
  );
}

function ValidInvalidCell({ total, invalid }: { total: number; invalid: number }) {
  const valid = Math.max(0, total - invalid);
  return (
    <span className="inline-flex items-center gap-1.5 font-mono text-xs tabular-nums">
      <span className="inline-flex items-center gap-0.5 text-emerald-600 dark:text-emerald-400 font-semibold">
        <Check className="w-3.5 h-3.5" />
        {valid}
      </span>
      <span className="text-muted-foreground/50">/</span>
      <span
        className={`inline-flex items-center gap-0.5 ${
          invalid > 0 ? "text-rose-600 dark:text-rose-400 font-semibold" : "text-muted-foreground"
        }`}
      >
        <X className="w-3.5 h-3.5" />
        {invalid}
      </span>
    </span>
  );
}

function SummaryCard({
  label,
  value,
  tone,
}: {
  label: string;
  value: number;
  tone: "emerald" | "sky" | "amber" | "rose";
}) {
  const colors = {
    emerald: "border-emerald-500/30 bg-emerald-500/10 text-emerald-700 dark:text-emerald-400",
    sky: "border-sky-500/30 bg-sky-500/10 text-sky-700 dark:text-sky-400",
    amber: "border-amber-500/30 bg-amber-500/10 text-amber-700 dark:text-amber-400",
    rose: "border-rose-500/30 bg-rose-500/10 text-rose-700 dark:text-rose-400",
  }[tone];

  return (
    <div className={`px-4 py-2.5 rounded-xl border ${colors} min-w-24`}>
      <div className="text-xl font-bold font-mono tabular-nums">{value}</div>
      <div className="text-[10px] uppercase tracking-wider font-semibold opacity-80">{label}</div>
    </div>
  );
}

const SCRIPT_MSG_RE = /^Script\s+'([^']+)'\s+\(([0-9a-fA-F-]+)\)\s+(.+)$/;

interface ScriptIssueGroup {
  key: string;
  scriptName: string;
  scriptId: string | null;
  hasError: boolean;
  problems: {
    severity: UiDoctorItem["severity"];
    text: string;
    tableName: string | null;
    entityName: string | null;
  }[];
  hints: string[];
}

function formatScriptProblemText(item: UiDoctorItem, scriptName: string, scriptId: string | null): string {
  const match = SCRIPT_MSG_RE.exec(item.message);
  const raw = match ? match[3] : item.message.replace(`Script '${scriptName}'`, "").replace(scriptId ? `(${scriptId})` : "", "").trim();
  return raw.length > 0 ? raw[0].toUpperCase() + raw.slice(1) : item.message;
}

function ScriptProblemLine({
  problem,
}: {
  problem: ScriptIssueGroup["problems"][number];
}) {
  const { text, tableName, entityName } = problem;
  const quotedTable = tableName ? `'${tableName}'` : null;
  const parts = quotedTable && text.includes(quotedTable) ? text.split(quotedTable) : null;

  return (
    <li className="flex items-start gap-2 text-xs leading-relaxed">
      {problem.severity === "Error" ? (
        <XCircle className="w-3.5 h-3.5 text-rose-500 shrink-0 mt-0.5" />
      ) : (
        <AlertTriangle className="w-3.5 h-3.5 text-amber-500 shrink-0 mt-0.5" />
      )}
      <span className="min-w-0 flex-1 text-foreground break-words">
        {parts && tableName ? (
          <>
            {parts[0]}
            <code className="mx-0.5 px-1.5 py-0.5 rounded bg-sky-500/10 text-sky-700 dark:text-sky-400 border border-sky-500/20 font-mono text-[11px] font-medium">
              {tableName}
            </code>
            {entityName && entityName !== tableName && (
              <span className="mx-0.5 px-1.5 py-0.5 rounded bg-muted text-muted-foreground border border-border font-mono text-[11px]">
                {entityName}
              </span>
            )}
            {parts.slice(1).join(quotedTable ?? "")}
          </>
        ) : (
          <>
            {text}
            {tableName && (
              <code className="ml-1.5 px-1.5 py-0.5 rounded bg-sky-500/10 text-sky-700 dark:text-sky-400 border border-sky-500/20 font-mono text-[11px] font-medium">
                {tableName}
              </code>
            )}
            {entityName && entityName !== tableName && (
              <span className="ml-1 px-1.5 py-0.5 rounded bg-muted text-muted-foreground border border-border font-mono text-[11px]">
                {entityName}
              </span>
            )}
          </>
        )}
      </span>
    </li>
  );
}

function ScriptIssueCard({ group }: { group: ScriptIssueGroup }) {
  const [copied, setCopied] = useState(false);

  const handleCopyId = () => {
    if (!group.scriptId) return;
    void navigator.clipboard?.writeText(group.scriptId);
    setCopied(true);
    setTimeout(() => setCopied(false), 1500);
  };

  return (
    <div className="rounded-lg border border-border/80 bg-muted/15 overflow-hidden">
      <div className="px-4 py-3 bg-muted/40 border-b border-border/70 space-y-2">
        <div className="flex items-start justify-between gap-3">
          <div className="flex items-start gap-2 min-w-0">
            <FileCode2 className={`w-4 h-4 shrink-0 mt-0.5 ${group.hasError ? "text-rose-500" : "text-amber-500"}`} />
            <div className="min-w-0 space-y-1 text-xs">
              <div className="flex flex-wrap items-baseline gap-x-2 gap-y-0.5">
                <span className="text-[11px] uppercase tracking-wider font-semibold text-muted-foreground shrink-0">
                  Name:
                </span>
                <span className="font-mono font-semibold text-foreground break-all whitespace-normal">
                  {group.scriptName}
                </span>
              </div>
              {group.scriptId && (
                <div className="flex flex-wrap items-center gap-x-2 gap-y-1">
                  <span className="text-[11px] uppercase tracking-wider font-semibold text-muted-foreground shrink-0">
                    ID:
                  </span>
                  <code className="font-mono text-[11px] text-muted-foreground break-all">
                    {group.scriptId}
                  </code>
                  <button
                    type="button"
                    onClick={handleCopyId}
                    className="inline-flex items-center gap-1 px-1.5 py-0.5 rounded text-[10px] font-medium border border-border bg-background hover:bg-accent text-muted-foreground hover:text-foreground transition cursor-pointer"
                    title="Copy script UUID"
                  >
                    {copied ? <Check className="w-3 h-3 text-emerald-500" /> : <Copy className="w-3 h-3" />}
                    {copied ? "Copied" : "Copy"}
                  </button>
                </div>
              )}
            </div>
          </div>

          <Badge variant={group.hasError ? "destructive" : "warning"} className="shrink-0">
            {group.problems.length} {group.problems.length === 1 ? "problem" : "problems"}
          </Badge>
        </div>
      </div>

      <div className="px-4 py-3 space-y-2">
        <div className="text-[11px] uppercase tracking-wider font-semibold text-muted-foreground">
          Problem{group.problems.length === 1 ? "" : "s"}
        </div>
        <ul className="space-y-1.5">
          {group.problems.map((p, idx) => (
            <ScriptProblemLine key={idx} problem={p} />
          ))}
        </ul>
      </div>

      {group.hints.length > 0 && (
        <div className="px-4 py-2.5 bg-muted/20 border-t border-border/60">
          <ul className="list-disc pl-4 space-y-0.5 text-[11px] text-muted-foreground">
            {group.hints.map((h, i) => (
              <li key={i} className="break-words">{h}</li>
            ))}
          </ul>
        </div>
      )}
    </div>
  );
}

const DUPLICATE_OBJ_RE =
  /^Duplicate\s+(constraint|index|table|sequence)\s+name\s+'([^']+)'\s+in\s+schema\s+'([^']+)'\s+on\s+both\s+([^\s]+)\s+and\s+([^\s]+?)\.?$/i;

interface DuplicateTableRef {
  registry: string | null;
  table: string;
}

interface DuplicateIssueGroup {
  key: string;
  kind: string;
  name: string;
  schema: string;
  severity: UiDoctorItem["severity"];
  tables: DuplicateTableRef[];
  registries: string[];
  hint: string | null;
}

function parseTableRef(raw: string): DuplicateTableRef {
  const dotIdx = raw.indexOf(".");
  if (dotIdx > 0 && dotIdx < raw.length - 1) {
    return { registry: raw.slice(0, dotIdx), table: raw.slice(dotIdx + 1) };
  }
  return { registry: null, table: raw };
}

function renderMessageWithCode(message: string) {
  const parts = message.split(/('[^']+')/g);
  return parts.map((part, idx) => {
    if (part.length >= 2 && part.startsWith("'") && part.endsWith("'")) {
      return (
        <code
          key={idx}
          className="px-1.5 py-0.5 mx-0.5 rounded bg-muted font-mono text-[11px] text-foreground"
        >
          {part.slice(1, -1)}
        </code>
      );
    }
    return <span key={idx}>{part}</span>;
  });
}

function DuplicateIssueCard({ group }: { group: DuplicateIssueGroup }) {
  const isError = group.severity === "Error";
  const multiRegistry = group.registries.length > 1;
  return (
    <div className="rounded-lg border border-border bg-card p-3.5 space-y-2.5">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap items-center gap-2 min-w-0">
          {isError ? (
            <XCircle className="w-4 h-4 text-rose-500 shrink-0" />
          ) : (
            <AlertTriangle className="w-4 h-4 text-amber-500 shrink-0" />
          )}
          <span className="text-xs text-muted-foreground">Duplicate {group.kind}</span>
          <code className="px-2 py-0.5 rounded bg-muted font-mono text-xs font-semibold text-foreground">
            {group.name}
          </code>
          <Badge variant="secondary" className="font-mono">
            {group.schema}
          </Badge>
          {!multiRegistry && group.registries.length === 1 && (
            <span className="text-[11px] text-muted-foreground font-mono">
              {group.registries[0]}
            </span>
          )}
        </div>
        <span className="text-[11px] font-mono text-muted-foreground shrink-0">
          {group.tables.length} {group.tables.length === 1 ? "table" : "tables"}
        </span>
      </div>

      <div className="flex flex-wrap gap-1.5 pl-6">
        {group.tables.map((t) => (
          <span
            key={`${t.registry ?? ""}.${t.table}`}
            title={t.registry ? `${t.registry}.${t.table}` : t.table}
            className="inline-flex items-center gap-1 px-2.5 py-0.5 rounded-full border border-border/80 bg-muted/60 text-[11px] font-mono text-foreground"
          >
            {multiRegistry && t.registry && (
              <span className="text-muted-foreground">{t.registry}.</span>
            )}
            <span>{t.table}</span>
          </span>
        ))}
      </div>

      {group.hint && (
        <ul className="list-disc pl-10 text-[11px] text-muted-foreground">
          <li>{group.hint}</li>
        </ul>
      )}
    </div>
  );
}

function CheckSection({
  title,
  items,
  filterable = false,
  headerActions,
  renderHeaderActions,
}: {
  title: string;
  items: UiDoctorItem[];
  filterable?: boolean;
  headerActions?: ReactNode;
  renderHeaderActions?: (visibleItems: UiDoctorItem[]) => ReactNode;
}) {
  const [schemaFilter, setSchemaFilter] = useState<string>("ALL");
  const [severityFilter, setSeverityFilter] = useState<"all" | "Pass" | "Warning" | "Error">("all");
  const [search, setSearch] = useState("");

  const { passCount, errorCount, warningCount } = useMemo(() => {
    let pass = 0;
    let errs = 0;
    let warns = 0;
    for (const item of items) {
      if (item.severity === "Pass" || item.severity === "Info") pass++;
      else if (item.severity === "Warning") warns++;
      else if (item.severity === "Error") errs++;
    }
    return { passCount: pass, errorCount: errs, warningCount: warns };
  }, [items]);

  const filteredItems = useMemo(() => {
    if (!filterable) return items;
    const q = search.trim().toLowerCase();
    return items.filter((item) => {
      if (severityFilter === "Pass") {
        if (item.severity !== "Pass" && item.severity !== "Info") return false;
      } else if (severityFilter !== "all" && item.severity !== severityFilter) {
        return false;
      }
      if (!q) return true;
      return (
        item.message.toLowerCase().includes(q) ||
        (item.hint?.toLowerCase().includes(q) ?? false) ||
        (item.entityName?.toLowerCase().includes(q) ?? false) ||
        (item.tableName?.toLowerCase().includes(q) ?? false) ||
        (item.columnName?.toLowerCase().includes(q) ?? false) ||
        (item.expected?.toLowerCase().includes(q) ?? false) ||
        (item.actual?.toLowerCase().includes(q) ?? false)
      );
    });
  }, [items, filterable, severityFilter, search]);

  const { plainItems, scriptGroups, duplicateGroups, duplicateSchemas } = useMemo(() => {
    const plain: UiDoctorItem[] = [];
    const groupsMap = new Map<string, ScriptIssueGroup>();
    const dupMap = new Map<string, { group: DuplicateIssueGroup; tableKeys: Set<string>; regSet: Set<string> }>();

    for (const item of filteredItems) {

      const dupMatch = DUPLICATE_OBJ_RE.exec(item.message);
      if (dupMatch) {
        const kind = dupMatch[1].toLowerCase();
        const name = dupMatch[2];
        const schema = dupMatch[3];
        const left = parseTableRef(dupMatch[4]);
        const right = parseTableRef(dupMatch[5]);
        const key = `${kind}|${schema}|${name}`;

        let entry = dupMap.get(key);
        if (!entry) {
          entry = {
            group: {
              key,
              kind,
              name,
              schema,
              severity: item.severity,
              tables: [],
              registries: [],
              hint: item.hint ?? null,
            },
            tableKeys: new Set<string>(),
            regSet: new Set<string>(),
          };
          dupMap.set(key, entry);
        }

        if (item.severity === "Error") entry.group.severity = "Error";
        if (!entry.group.hint && item.hint) entry.group.hint = item.hint;

        for (const ref of [left, right]) {
          const tk = `${ref.registry ?? ""}.${ref.table}`;
          if (!entry.tableKeys.has(tk)) {
            entry.tableKeys.add(tk);
            entry.group.tables.push(ref);
          }
          if (ref.registry && !entry.regSet.has(ref.registry)) {
            entry.regSet.add(ref.registry);
            entry.group.registries.push(ref.registry);
          }
        }
        continue;
      }

      const parsed = SCRIPT_MSG_RE.exec(item.message);
      const scriptName = item.scriptName ?? parsed?.[1] ?? null;
      const scriptId = item.scriptId ?? parsed?.[2] ?? null;

      if (!scriptName) {
        plain.push(item);
        continue;
      }

      const key = scriptId ?? scriptName;
      let group = groupsMap.get(key);
      if (!group) {
        group = {
          key,
          scriptName,
          scriptId,
          hasError: false,
          problems: [],
          hints: [],
        };
        groupsMap.set(key, group);
      }

      if (item.severity === "Error") group.hasError = true;
      group.problems.push({
        severity: item.severity,
        text: formatScriptProblemText(item, scriptName, scriptId),
        tableName: item.tableName ?? null,
        entityName: item.entityName ?? null,
      });

      if (item.hint && !group.hints.includes(item.hint)) {
        group.hints.push(item.hint);
      }
    }

    const dups = Array.from(dupMap.values())
      .map((e) => {
        e.group.tables.sort((a, b) => a.table.localeCompare(b.table));
        return e.group;
      })
      .sort((a, b) => a.schema.localeCompare(b.schema) || b.tables.length - a.tables.length || a.name.localeCompare(b.name));

    const schemas = Array.from(new Set(dups.map((d) => d.schema))).sort((a, b) => a.localeCompare(b));

    return {
      plainItems: plain,
      scriptGroups: Array.from(groupsMap.values()),
      duplicateGroups: dups,
      duplicateSchemas: schemas,
    };
  }, [filteredItems]);

  const visibleDuplicateGroups = useMemo(
    () => (schemaFilter === "ALL" ? duplicateGroups : duplicateGroups.filter((g) => g.schema === schemaFilter)),
    [duplicateGroups, schemaFilter]
  );

  const resolvedHeaderActions = renderHeaderActions ? renderHeaderActions(filteredItems) : headerActions;

  return (
    <Card className="overflow-hidden">
      <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap items-center gap-2">
          <CardTitle>{title}</CardTitle>
          {errorCount > 0 && (
            <Badge variant="destructive">
              {errorCount} {errorCount === 1 ? "error" : "errors"}
            </Badge>
          )}
          {warningCount > 0 && (
            <Badge variant="warning">
              {warningCount} {warningCount === 1 ? "warning" : "warnings"}
            </Badge>
          )}
        </div>
        {(duplicateSchemas.length > 1 || resolvedHeaderActions) && (
          <div className="flex flex-wrap items-center gap-2">
            {duplicateSchemas.length > 1 && (
              <div className="flex flex-wrap items-center gap-1">
                <button
                  type="button"
                  onClick={() => setSchemaFilter("ALL")}
                  className={`px-2 py-0.5 rounded-full text-[11px] font-mono transition cursor-pointer ${
                    schemaFilter === "ALL"
                      ? "bg-primary text-primary-foreground"
                      : "bg-muted text-muted-foreground hover:text-foreground"
                  }`}
                >
                  All ({duplicateGroups.length})
                </button>
                {duplicateSchemas.map((s) => {
                  const count = duplicateGroups.filter((g) => g.schema === s).length;
                  const active = schemaFilter === s;
                  return (
                    <button
                      key={s}
                      type="button"
                      onClick={() => setSchemaFilter(s)}
                      className={`px-2 py-0.5 rounded-full text-[11px] font-mono transition cursor-pointer ${
                        active
                          ? "bg-primary text-primary-foreground"
                          : "bg-muted text-muted-foreground hover:text-foreground"
                      }`}
                    >
                      {s} ({count})
                    </button>
                  );
                })}
              </div>
            )}
            {resolvedHeaderActions}
          </div>
        )}
      </CardHeader>
      {filterable && items.length > 0 && (
        <div className="px-4 sm:px-5 py-2.5 border-t border-b border-border/70 flex flex-wrap items-center justify-between gap-2 bg-muted/15">
          <div className="flex flex-wrap items-center gap-1.5">
            {(
              [
                { id: "all", label: "All", count: items.length },
                { id: "Pass", label: "Info", count: passCount },
                { id: "Warning", label: "Warning", count: warningCount },
                { id: "Error", label: "Error", count: errorCount },
              ] as const
            ).map((pill) => {
              const active = severityFilter === pill.id;
              return (
                <button
                  key={pill.id}
                  type="button"
                  onClick={() => setSeverityFilter(pill.id)}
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
          <div className="relative">
            <Search className="w-3.5 h-3.5 text-muted-foreground absolute left-2.5 top-1/2 -translate-y-1/2 pointer-events-none" />
            <input
              type="text"
              value={search}
              onChange={(e) => setSearch(e.target.value)}
              placeholder="Filter checks..."
              className="h-8 w-56 sm:w-64 rounded-md border border-border bg-background pl-8 pr-3 text-xs text-foreground placeholder:text-muted-foreground focus:outline-none focus:ring-1 focus:ring-ring"
            />
          </div>
        </div>
      )}
      {items.length === 0 ? (
        <div className="px-4 sm:px-5 py-3 text-xs text-muted-foreground">No issues reported.</div>
      ) : filteredItems.length === 0 ? (
        <div className="px-4 sm:px-5 py-6 text-center text-xs text-muted-foreground">
          No checks match the current filter.
        </div>
      ) : (
        <div className="divide-y divide-border/70">
          {visibleDuplicateGroups.length > 0 && (
            <div className="p-4 sm:p-5 space-y-3">
              {visibleDuplicateGroups.map((group) => (
                <DuplicateIssueCard key={group.key} group={group} />
              ))}
            </div>
          )}

          {plainItems.map((item, idx) => (
            <div key={`plain-${idx}`} className="px-4 sm:px-5 py-3 flex items-start gap-3 text-xs">
              {item.severity === "Pass" && <CheckCircle2 className="w-4 h-4 text-emerald-500 shrink-0 mt-0.5" />}
              {item.severity === "Info" && <Info className="w-4 h-4 text-sky-500 shrink-0 mt-0.5" />}
              {item.severity === "Warning" && <AlertTriangle className="w-4 h-4 text-amber-500 shrink-0 mt-0.5" />}
              {item.severity === "Error" && <XCircle className="w-4 h-4 text-rose-500 shrink-0 mt-0.5" />}
              <div className="min-w-0 flex-1">
                <div className="flex flex-wrap items-center gap-2">
                  {(item.entityName || item.tableName) && (
                    <Badge variant="secondary" className="font-mono">
                      {item.entityName && item.tableName && item.entityName !== item.tableName
                        ? `${item.entityName} (${item.tableName})`
                        : item.entityName ?? item.tableName}
                    </Badge>
                  )}
                  <span className="text-foreground break-words leading-relaxed">
                    {renderMessageWithCode(item.message)}
                  </span>
                </div>
                {item.hint && (
                  <ul className="mt-1.5 list-disc pl-4 text-[11px] text-muted-foreground break-words">
                    <li>{item.hint}</li>
                  </ul>
                )}
              </div>
            </div>
          ))}

          {scriptGroups.length > 0 && (
            <div className="p-4 sm:p-5 space-y-3">
              {scriptGroups.map((group) => (
                <ScriptIssueCard key={group.key} group={group} />
              ))}
            </div>
          )}
        </div>
      )}
    </Card>
  );
}

function summarizeConnectionMode(message: string): string | null {
  const m = message.match(/configured via\s+(.+)$/i);
  if (!m) return null;
  return m[1]
    .trim()
    .replace(/\b\w/g, (c) => c.toUpperCase());
}

function summarizeWiringGist(message: string): string {
  const coverageMatch = message.match(/All entity changes are covered by migration scripts/i);
  if (coverageMatch) return "Scripts Up to Date";

  const runlistMatch = message.match(/Migration runlist verified\s*\(([^)]+)\)/i);
  if (runlistMatch) return `Runlist · ${runlistMatch[1]}`;

  const regMatch = message.match(/^(\d+\s+registr(?:y|ies)\s+wired)/i);
  if (regMatch) return regMatch[1];

  return message;
}

function DiWiringStrip({ items }: { items: UiDoctorItem[] }) {
  const pills: { label: string; title: string }[] = [];
  const alerts: UiDoctorItem[] = [];

  let dbName: string | null = null;
  let naming: string | null = null;
  let dbConfigTitle: string | null = null;
  let connMode: string | null = null;
  let connTitle: string | null = null;

  for (const item of items) {
    if (item.severity !== "Pass") {
      alerts.push(item);
      continue;
    }

    const cfgMatch = item.message.match(/Migrator configured\s*\(Database:\s*([^,]+),\s*Naming:\s*([^)]+)\)/i);
    if (cfgMatch) {
      dbName = cfgMatch[1].trim();
      naming = cfgMatch[2].trim();
      dbConfigTitle = item.message;
      continue;
    }

    const mode = summarizeConnectionMode(item.message);
    if (mode) {
      connMode = mode;
      connTitle = item.message;
      continue;
    }

    pills.push({
      label: summarizeWiringGist(item.message),
      title: item.message,
    });
  }

  if (dbName) {
    const connPart = connMode ? ` (${connMode})` : "";
    const namingPart = naming ? ` · ${naming}` : "";
    pills.unshift({
      label: `${dbName}${connPart}${namingPart}`,
      title: [dbConfigTitle, connTitle].filter(Boolean).join(" | "),
    });
  } else if (connMode) {
    pills.unshift({
      label: connMode,
      title: connTitle ?? connMode,
    });
  }

  return (
    <Card className="overflow-hidden">
      <CardHeader className="py-3 flex flex-row flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap items-center gap-2">
          <CardTitle className="mr-1">DI &amp; Wiring</CardTitle>
          {pills.map((pill, idx) => (
            <span
              key={idx}
              title={pill.title}
              className="inline-flex items-center gap-1.5 rounded-full border border-emerald-500/30 bg-emerald-500/10 px-2.5 py-0.5 text-[11px] font-medium text-emerald-700 dark:text-emerald-300"
            >
              <CheckCircle2 className="w-3.5 h-3.5 text-emerald-500 shrink-0" />
              <span>{pill.label}</span>
            </span>
          ))}
        </div>
      </CardHeader>
      {alerts.length > 0 && (
        <div className="divide-y divide-border/70 border-t border-border/70">
          {alerts.map((item, idx) => (
            <div key={`wiring-alert-${idx}`} className="px-4 sm:px-5 py-3 flex items-start gap-3 text-xs">
              {item.severity === "Warning" && (
                <AlertTriangle className="w-4 h-4 text-amber-500 shrink-0 mt-0.5" />
              )}
              {item.severity === "Error" && (
                <XCircle className="w-4 h-4 text-rose-500 shrink-0 mt-0.5" />
              )}
              <div className="min-w-0 flex-1">
                <span className="text-foreground break-words leading-relaxed">
                  {renderMessageWithCode(item.message)}
                </span>
                {item.hint && (
                  <ul className="mt-1.5 list-disc pl-4 text-[11px] text-muted-foreground break-words">
                    <li>{item.hint}</li>
                  </ul>
                )}
              </div>
            </div>
          ))}
        </div>
      )}
    </Card>
  );
}

function pushExportItem(lines: string[], item: UiDoctorItem, markdown: boolean, indent = "") {
  const sev = item.severity.toUpperCase();
  const bullet = markdown ? `${indent}- ` : `${indent}  `;
  const subIndent = markdown ? `${indent}  ` : `${indent}    `;
  lines.push(`${bullet}[${sev}] ${item.message}`);
  if (item.expected || item.actual) {
    lines.push(`${subIndent}${markdown ? "- " : ""}Expected: ${item.expected ?? "-"} | Actual: ${item.actual ?? "-"}`);
  }
  if (item.hint) {
    lines.push(`${subIndent}${markdown ? "- " : ""}Hint: ${item.hint}`);
  }
}

function formatLiveDatabaseExport(items: UiDoctorItem[], markdown: boolean): string {
  const lines: string[] = [];
  lines.push(markdown ? `## Live Database (${items.length})` : `LIVE DATABASE (${items.length})`);
  lines.push("");

  for (const item of items) {
    const scope = [
      item.entityName,
      item.tableName && item.tableName !== item.entityName ? `(${item.tableName})` : null,
      item.columnName ? `[${item.columnName}]` : null,
    ]
      .filter(Boolean)
      .join(" ");
    const sev = item.severity.toUpperCase();
    const head = scope ? `[${sev}] ${scope}: ${item.message}` : `[${sev}] ${item.message}`;
    lines.push(markdown ? `- ${head}` : `  ${head}`);
    if (item.expected || item.actual) {
      lines.push(`${markdown ? "  - " : "    "}Expected: ${item.expected ?? "-"} | Actual: ${item.actual ?? "-"}`);
    }
    if (item.hint) {
      lines.push(`${markdown ? "  - " : "    "}Hint: ${item.hint}`);
    }
  }

  return lines.join("\n").trimEnd();
}

function formatRegistryDiagnosticsExport(tab: RegistryTabData, markdown: boolean): string {
  const count =
    tab.ungroupedItems.length +
    tab.entityGroups.reduce((sum, g) => sum + g.totalCount, 0);
  const lines: string[] = [];
  lines.push(
    markdown
      ? `## Diagnostics by Registry - ${tab.registryName} (${count})`
      : `DIAGNOSTICS BY REGISTRY - ${tab.registryName} (${count})`
  );
  lines.push("");

  if (count === 0) {
    lines.push("No issues match the current filter.");
    return lines.join("\n");
  }

  for (const item of tab.ungroupedItems) {
    pushExportItem(lines, item, markdown);
  }

  if (tab.ungroupedItems.length > 0 && tab.entityGroups.length > 0) {
    lines.push("");
  }

  for (const group of tab.entityGroups) {
    const tableSuffix =
      group.tableName && group.tableName !== group.entityKey ? ` (${group.tableName})` : "";
    lines.push(
      markdown
        ? `### ${group.entityKey}${tableSuffix} (${group.totalCount})`
        : `${group.entityKey}${tableSuffix} (${group.totalCount})`
    );

    for (const item of group.tableItems) {
      pushExportItem(lines, item, markdown);
    }

    for (const col of group.columns) {
      const propSuffix =
        col.propertyName && col.propertyName !== col.columnName ? ` (${col.propertyName})` : "";
      lines.push(markdown ? `- **${col.columnName}**${propSuffix}` : `  ${col.columnName}${propSuffix}`);
      for (const item of col.items) {
        pushExportItem(lines, item, markdown, "  ");
      }
    }

    lines.push("");
  }

  return lines.join("\n").trimEnd();
}

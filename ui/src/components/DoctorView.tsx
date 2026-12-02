import { useEffect, useMemo, useRef, useState } from "react";
import { AlertTriangle, Check, CheckCircle2, Copy, Database, FileCode2, Lightbulb, Loader2, RefreshCw, Search, X, XCircle } from "lucide-react";
import { API_ROUTES } from "../lib/apiRoutes";
import {
  fetchValidatedJson,
  UiDoctorSchema,
  type UiDoctor,
  type UiDoctorItem,
} from "../schemas/apiSchemas";
import { Badge } from "./ui/badge";
import { Button } from "./ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "./ui/card";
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
}

interface RegistryTabData {
  registryName: string;
  errorCount: number;
  warningCount: number;
  totalCount: number;
  entityGroups: EntityIssueGroup[];
  ungroupedItems: UiDoctorItem[];
}

type DoctorIssueType = "table" | "column" | "foreign-key" | "index" | "check" | "primary-key" | "other";
type DoctorMissingSource = "db" | "model";

function getDoctorMissingSource(item: UiDoctorItem): DoctorMissingSource | null {
  const actual = item.actual?.trim().toLowerCase() ?? "";
  const expected = item.expected?.trim().toLowerCase() ?? "";
  if (actual === "missing" || actual.includes("missing in db") || actual.includes("not found in db")) {
    return "db";
  }
  if (expected === "not mapped" || expected === "missing" || expected.includes("not mapped")) {
    return "model";
  }
  const msg = item.message.toLowerCase();
  if (msg.includes("missing in db") || msg.includes("missing in database")) return "db";
  if (msg.includes("not mapped in c#") || msg.includes("missing in model")) return "model";
  return null;
}

function getDoctorIssueType(item: UiDoctorItem): DoctorIssueType {
  if (item.columnName) {
    const col = item.columnName.toUpperCase();
    if (col.startsWith("FK:") || col.startsWith("FOREIGN KEY:") || col.startsWith("FOREIGNKEY:")) {
      return "foreign-key";
    }
    if (col.startsWith("INDEX:") || col.startsWith("IX:")) {
      return "index";
    }
    if (col.startsWith("CHECK:") || col.startsWith("CK:")) {
      return "check";
    }
    if (col.startsWith("PK:") || col.startsWith("PRIMARY KEY:") || col.startsWith("PRIMARYKEY:")) {
      return "primary-key";
    }
    if (
      col.startsWith("UNIQUE:") ||
      col.startsWith("UQ:") ||
      col.startsWith("SEQUENCE:") ||
      col.startsWith("TRIGGER:")
    ) {
      return "other";
    }
    return "column";
  }
  return item.entityName || item.tableName ? "table" : "other";
}

export function DoctorView({ doctor, onDoctorLoaded }: Props) {
  const [loading, setLoading] = useState(doctor === null);
  const [error, setError] = useState<string | null>(null);
  const [activeRegistryTab, setActiveRegistryTab] = useState<string>("");
  const [selectedIssueType, setSelectedIssueType] = useState<DoctorIssueType | "all">("all");
  const [missingSourceFilter, setMissingSourceFilter] = useState<DoctorMissingSource | "all">("all");
  const [search, setSearch] = useState("");
  const manualAbortRef = useRef<AbortController | null>(null);

  useEffect(() => {
    return () => {
      manualAbortRef.current?.abort();
    };
  }, []);

  const runCheck = async (checkDb: boolean, externalSignal?: AbortSignal) => {
    let signal = externalSignal;
    if (!signal) {
      manualAbortRef.current?.abort();
      const controller = new AbortController();
      manualAbortRef.current = controller;
      signal = controller.signal;
    }

    setLoading(true);
    setError(null);
    try {
      const data = await fetchValidatedJson(
        API_ROUTES.doctor(checkDb),
        UiDoctorSchema,
        signal
      );
      if (signal.aborted) return;
      setActiveRegistryTab("");
      onDoctorLoaded(data);
    } catch (err: unknown) {
      if (signal.aborted) return;
      setError(err instanceof Error ? err.message : String(err));
    } finally {
      if (!signal.aborted) setLoading(false);
    }
  };

  useEffect(() => {
    if (doctor !== null) return;
    const controller = new AbortController();
    void runCheck(false, controller.signal);
    return () => controller.abort();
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

  const { issueTypeCounts, missingSourceCounts } = useMemo(() => {
    const counts: Record<DoctorIssueType, number> = {
      table: 0,
      column: 0,
      "foreign-key": 0,
      index: 0,
      check: 0,
      "primary-key": 0,
      other: 0,
    };
    const missingCounts: Record<DoctorMissingSource, number> = {
      db: 0,
      model: 0,
    };
    if (!activeTab) return { issueTypeCounts: counts, missingSourceCounts: missingCounts };
    const record = (item: UiDoctorItem) => {
      counts[getDoctorIssueType(item)] += 1;
      const missing = getDoctorMissingSource(item);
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
    return { issueTypeCounts: counts, missingSourceCounts: missingCounts };
  }, [activeTab]);

  const searchQuery = search.trim().toLowerCase();

  const filteredActiveTab = useMemo(() => {
    if (!activeTab) return activeTab;
    if (selectedIssueType === "all" && missingSourceFilter === "all" && !searchQuery) return activeTab;

    const matchesItem = (item: UiDoctorItem) =>
      (selectedIssueType === "all" || getDoctorIssueType(item) === selectedIssueType) &&
      (missingSourceFilter === "all" || getDoctorMissingSource(item) === missingSourceFilter);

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
        return {
          ...group,
          tableItems,
          columns,
          totalCount,
          hasError,
        };
      })
      .filter((group) => group.totalCount > 0);

    return {
      ...activeTab,
      ungroupedItems,
      entityGroups,
    };
  }, [activeTab, selectedIssueType, missingSourceFilter, searchQuery]);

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

  return (
    <div className="lg:h-[calc(100vh-3.5rem)] overflow-y-auto p-3 sm:p-6">
      <div className="max-w-5xl mx-auto space-y-5">
        <div className="flex flex-wrap items-center justify-between gap-4">
          <div className="grid grid-cols-3 gap-2 sm:gap-3 w-full sm:w-auto">
            <SummaryCard label="Passed" value={doctor.passedCount} tone="emerald" />
            <SummaryCard label="Warnings" value={doctor.warningCount} tone="amber" />
            <SummaryCard label="Errors" value={doctor.errorCount} tone="rose" />
          </div>

          <div className="flex items-center gap-2">
            <Button variant="outline" disabled={loading} onClick={() => void runCheck(false)}>
              <RefreshCw className={`w-3.5 h-3.5 ${loading ? "animate-spin" : ""}`} />
              Run Offline Check
            </Button>
            <Button disabled={loading} onClick={() => void runCheck(true)}>
              <Database className="w-3.5 h-3.5" />
              {loading ? "Checking..." : "Run Live DB Check"}
            </Button>
          </div>
        </div>

        {error && (
          <Card className="border-rose-500/40">
            <CardContent className="text-xs text-rose-600 dark:text-rose-400">{error}</CardContent>
          </Card>
        )}

        <div
          className={
            generalDbChecks.length > 0
              ? "grid grid-cols-1 lg:grid-cols-2 gap-4 items-start"
              : ""
          }
        >
          <CheckSection
            title="DI & Wiring"
            items={[
              ...(doctor.registryReports.length > 0
                ? doctor.wiringChecks.filter(
                    (i) => !(i.severity === "Pass" && /^\d+\s+registr(?:y|ies)\s+wired:/i.test(i.message))
                  )
                : doctor.wiringChecks),
              ...doctor.migrationCoverageChecks,
            ]}
          />

          {generalDbChecks.length > 0 && (
            <CheckSection title="Live Database" items={generalDbChecks} />
          )}
        </div>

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

        {doctor.crossRegistryChecks.length > 0 && (
          <CheckSection title="Cross-Registry Checks" items={doctor.crossRegistryChecks} />
        )}

        {/* Per-Registry Diagnostics */}
        {registryTabs.length > 0 && totalRegistryIssues > 0 && (
          <Card className="overflow-hidden">
            <CardHeader className="flex-col items-stretch gap-3 pb-3 border-b border-border/70">
              <div className="w-full">
                <CardTitle>Diagnostics by Registry ({totalRegistryIssues})</CardTitle>
              </div>
              <div className="w-full flex flex-wrap items-center justify-between gap-2">
                <select
                  value={activeTab?.registryName ?? ""}
                  onChange={(e) => setActiveRegistryTab(e.target.value)}
                  className="h-8 rounded-md border border-border bg-background px-2.5 text-xs font-mono text-foreground focus:outline-none focus:ring-1 focus:ring-ring"
                >
                  {registryTabs.map((tab) => (
                    <option key={tab.registryName} value={tab.registryName}>
                      {tab.registryName} ({tab.totalCount})
                    </option>
                  ))}
                </select>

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
                        No issues match the selected type in {activeTab.registryName}.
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
                            {group.hasError ? (
                              <XCircle className="w-4 h-4 text-rose-500 shrink-0" />
                            ) : (
                              <AlertTriangle className="w-4 h-4 text-amber-500 shrink-0" />
                            )}
                            <span className="font-mono text-xs font-semibold text-foreground">
                              {group.entityKey}
                            </span>
                            {group.tableName && group.tableName !== group.entityKey && (
                              <span className="font-mono text-[11px] text-muted-foreground">
                                ({group.tableName})
                              </span>
                            )}
                          </div>
                          <Badge variant={group.hasError ? "destructive" : "warning"}>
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
      };
      entityMap.set(entityKey, entry);
    }

    if (!entry.tableName && item.tableName) {
      entry.tableName = item.tableName;
    }

    if (item.severity === "Error") {
      entry.hasError = true;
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
      {item.severity === "Error" ? (
        <XCircle className="w-3.5 h-3.5 text-rose-500 shrink-0 mt-0.5" />
      ) : (
        <AlertTriangle className="w-3.5 h-3.5 text-amber-500 shrink-0 mt-0.5" />
      )}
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
  tone: "emerald" | "amber" | "rose";
}) {
  const colors = {
    emerald: "border-emerald-500/30 bg-emerald-500/10 text-emerald-700 dark:text-emerald-400",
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
        <div className="px-4 py-2.5 bg-amber-500/5 border-t border-border/60 space-y-1">
          <div className="flex items-start gap-2 text-xs text-muted-foreground">
            <Lightbulb className="w-3.5 h-3.5 text-amber-500 shrink-0 mt-0.5" />
            <div className="space-y-0.5 min-w-0">
              <span className="text-[11px] uppercase tracking-wider font-semibold text-muted-foreground mr-1.5">
                Hints:
              </span>
              {group.hints.map((h, i) => (
                <span key={i} className="break-words">
                  {i > 0 ? " · " : ""}
                  {h}
                </span>
              ))}
            </div>
          </div>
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
  severity: "Error" | "Warning" | "Pass";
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
        <div className="flex items-center gap-1.5 pl-6 text-[11px] text-muted-foreground">
          <Lightbulb className="w-3.5 h-3.5 text-muted-foreground shrink-0" />
          <span>{group.hint}</span>
        </div>
      )}
    </div>
  );
}

function CheckSection({
  title,
  items,
}: {
  title: string;
  items: UiDoctorItem[];
}) {
  const [schemaFilter, setSchemaFilter] = useState<string>("ALL");

  const { plainItems, scriptGroups, duplicateGroups, duplicateSchemas, errorCount, warningCount } = useMemo(() => {
    const plain: UiDoctorItem[] = [];
    const groupsMap = new Map<string, ScriptIssueGroup>();
    const dupMap = new Map<string, { group: DuplicateIssueGroup; tableKeys: Set<string>; regSet: Set<string> }>();
    let errs = 0;
    let warns = 0;

    for (const item of items) {
      if (item.severity === "Error") errs++;
      else if (item.severity === "Warning") warns++;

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
      errorCount: errs,
      warningCount: warns,
    };
  }, [items]);

  const visibleDuplicateGroups = useMemo(
    () => (schemaFilter === "ALL" ? duplicateGroups : duplicateGroups.filter((g) => g.schema === schemaFilter)),
    [duplicateGroups, schemaFilter]
  );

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
      </CardHeader>
      {items.length === 0 ? (
        <div className="px-4 sm:px-5 py-3 text-xs text-muted-foreground">No issues reported.</div>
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
                  <div className="mt-1.5 flex items-center gap-1.5 text-[11px] text-muted-foreground break-words">
                    <Lightbulb className="w-3.5 h-3.5 text-amber-500 shrink-0" />
                    <span>{item.hint}</span>
                  </div>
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

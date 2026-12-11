import { useEffect, useRef, useState } from "react";
import {
  AlertTriangle,
  Check,
  CheckCircle2,
  Copy,
  Database,
  FileCode2,
  Loader2,
  PanelLeft,
  RefreshCw,
  Search,
  Terminal,
  Wrench,
} from "lucide-react";
import { API_ROUTES } from "../lib/apiRoutes";
import {
  fetchValidatedJson,
  UiRepairFilesSchema,
  UiRepairScanSchema,
  type UiRepairFileItem,
  type UiRepairScan,
} from "../schemas/apiSchemas";
import { RunlistDdlPanel } from "./RunlistDdlPanel";
import { Badge } from "./ui/badge";
import { Button } from "./ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "./ui/card";
import { PaginationBar } from "./ui/pagination-bar";
import { SqlCodeBlock } from "./ui/sql-code-block";

type Selection =
  | { kind: "all" }
  | { kind: "registry"; registryName: string }
  | { kind: "file"; fileName: string };

interface Props {
  scan: UiRepairScan | null;
  onScanLoaded: (data: UiRepairScan) => void;
}

export function RepairView({ scan, onScanLoaded }: Props) {
  const [scanning, setScanning] = useState(false);
  const [scanError, setScanError] = useState<string | null>(null);
  const [files, setFiles] = useState<UiRepairFileItem[]>([]);
  const [selection, setSelection] = useState<Selection>({ kind: "all" });
  const [fileSql, setFileSql] = useState<string>("");
  const [fileLoading, setFileLoading] = useState(false);
  const [fileError, setFileError] = useState<string | null>(null);
  const [copiedCmd, setCopiedCmd] = useState(false);
  const [mobileOpen, setMobileOpen] = useState(false);
  const [search, setSearch] = useState("");
  const [debouncedSearch, setDebouncedSearch] = useState("");
  const [offset, setOffset] = useState(0);
  const [limit, setLimit] = useState(50);

  useEffect(() => {
    const id = setTimeout(() => setDebouncedSearch(search.trim()), 250);
    return () => clearTimeout(id);
  }, [search]);

  const loadFiles = async (signal?: AbortSignal) => {
    try {
      const data = await fetchValidatedJson(API_ROUTES.repairFiles, UiRepairFilesSchema, signal);
      setFiles(data.files);
    } catch {
      // Ignore offline file listing failures
    }
  };

  const scanAbortRef = useRef<AbortController | null>(null);
  const hasScannedRef = useRef(Boolean(scan && scan.connected && !scan.error));

  useEffect(() => {
    const controller = new AbortController();
    void loadFiles(controller.signal);
    return () => {
      controller.abort();
      scanAbortRef.current?.abort();
    };
  }, []);

  useEffect(() => {
    if (selection.kind !== "file") {
      return;
    }

    const controller = new AbortController();
    setFileLoading(true);
    setFileError(null);
    fetch(API_ROUTES.repairFileSql(selection.fileName), { signal: controller.signal })
      .then((res) => {
        if (!res.ok) throw new Error(`HTTP ${res.status}`);
        return res.text();
      })
      .then((text) => {
        setFileSql(text);
        setFileLoading(false);
      })
      .catch((err) => {
        if (controller.signal.aborted) return;
        setFileError(err instanceof Error ? err.message : String(err));
        setFileLoading(false);
      });

    return () => controller.abort();
  }, [selection]);

  const activeRegistryFilter = selection.kind === "registry" ? selection.registryName : undefined;

  const runLiveScan = async (opts?: {
    registry?: string | null;
    search?: string;
    offset?: number;
    limit?: number;
    refresh?: boolean;
  }) => {
    scanAbortRef.current?.abort();
    const controller = new AbortController();
    scanAbortRef.current = controller;

    const nextRegistry = opts && "registry" in opts ? opts.registry ?? undefined : activeRegistryFilter;
    const nextSearch = opts?.search ?? debouncedSearch;
    const nextOffset = opts?.offset ?? offset;
    const nextLimit = opts?.limit ?? limit;

    setScanning(true);
    setScanError(null);
    try {
      const data = await fetchValidatedJson(
        API_ROUTES.repairScan({
          registry: nextRegistry,
          search: nextSearch || undefined,
          offset: nextOffset,
          limit: nextLimit,
          refresh: opts?.refresh,
        }),
        UiRepairScanSchema,
        controller.signal
      );
      if (controller.signal.aborted) return;
      hasScannedRef.current = Boolean(data.connected && !data.error);
      onScanLoaded(data);
      await loadFiles(controller.signal);
    } catch (err) {
      if (controller.signal.aborted) return;
      setScanError(err instanceof Error ? err.message : String(err));
    } finally {
      if (scanAbortRef.current === controller) {
        setScanning(false);
      }
    }
  };

  useEffect(() => {
    if (!hasScannedRef.current || selection.kind === "file") return;
    setOffset(0);
    void runLiveScan({
      registry: activeRegistryFilter ?? null,
      search: debouncedSearch,
      offset: 0,
      limit,
      refresh: false,
    });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [debouncedSearch]);

  const registryCounts: [string, number][] = scan?.missingCountsByRegistry
    ? Object.entries(scan.missingCountsByRegistry).sort(([a], [b]) => a.localeCompare(b))
    : (scan?.registriesWithMissing ?? []).map((r) => [r.registryName, r.missingObjects.length]);

  const totalMissing = scan
    ? scan.totalMissingCount || scan.registriesWithMissing.reduce((acc, r) => acc + r.missingObjects.length, 0)
    : 0;

  const filteredMissing = scan ? scan.filteredMissingCount : 0;

  const cliCommand =
    selection.kind === "registry"
      ? `db-migrator repair --registry ${selection.registryName}`
      : "db-migrator repair";

  const copyCliCommand = () => {
    if (!navigator.clipboard?.writeText) return;
    void navigator.clipboard.writeText(cliCommand).then(
      () => {
        setCopiedCmd(true);
        window.setTimeout(() => setCopiedCmd(false), 1800);
      },
      () => {},
    );
  };

  const sidebarContent = (
    <div className="flex flex-col h-full p-2 space-y-3 overflow-y-auto">
      <div className="px-2 pt-1 space-y-2">
        <div className="flex items-center justify-between">
          <span className="text-[11px] font-semibold uppercase tracking-wider text-muted-foreground">
            Live Repair Scan
          </span>
          {scan && (
            <Button
              variant="ghost"
              size="icon"
              disabled={scanning}
              onClick={() => {
                setOffset(0);
                void runLiveScan({ offset: 0, refresh: true });
              }}
              title="Re-scan live database"
            >
              <RefreshCw className={`w-3.5 h-3.5 ${scanning ? "animate-spin" : ""}`} />
            </Button>
          )}
        </div>
        <Button
          size="sm"
          variant={scan ? "outline" : "default"}
          className="w-full justify-center gap-1.5 text-xs"
          disabled={scanning}
          onClick={() => {
            setOffset(0);
            void runLiveScan({ offset: 0, refresh: Boolean(scan) });
          }}
        >
          {scanning ? <Loader2 className="w-3.5 h-3.5 animate-spin" /> : <Database className="w-3.5 h-3.5" />}
          {scanning ? "Scanning Live DB..." : scan ? "Re-scan Live DB" : "Scan Live DB"}
        </Button>
      </div>

      {scan && scan.connected && !scan.error && (
        <>
          {registryCounts.length > 0 && (
            <div className="space-y-0.5">
              <div className="px-2 text-xs font-semibold text-muted-foreground">
                Needs Repair ({registryCounts.length})
              </div>
              {registryCounts.length > 1 && (
                <button
                  onClick={() => {
                    setSelection({ kind: "all" });
                    setOffset(0);
                    setMobileOpen(false);
                    void runLiveScan({ registry: null, offset: 0, refresh: false });
                  }}
                  className={`w-full text-left px-2.5 py-2 rounded-md text-xs flex items-center justify-between gap-2 transition cursor-pointer ${
                    selection.kind === "all"
                      ? "bg-accent text-accent-foreground font-medium"
                      : "text-muted-foreground hover:bg-accent/50 hover:text-foreground"
                  }`}
                >
                  <span className="truncate">All Missing Objects</span>
                  <span className="font-mono text-[11px] tabular-nums shrink-0 opacity-80">{totalMissing}</span>
                </button>
              )}
              {registryCounts.map(([regName, count]) => {
                const isActive = selection.kind === "registry" && selection.registryName === regName;
                return (
                  <button
                    key={regName}
                    onClick={() => {
                      setSelection({ kind: "registry", registryName: regName });
                      setOffset(0);
                      setMobileOpen(false);
                      void runLiveScan({ registry: regName, offset: 0, refresh: false });
                    }}
                    className={`w-full text-left px-2.5 py-2 rounded-md text-xs flex items-center justify-between gap-2 transition cursor-pointer ${
                      isActive
                        ? "bg-accent text-accent-foreground font-medium"
                        : "text-muted-foreground hover:bg-accent/50 hover:text-foreground"
                    }`}
                  >
                    <span className="flex items-center gap-1.5 min-w-0">
                      <span className="w-2 h-2 rounded-full bg-amber-500 shrink-0" />
                      <span className="truncate">{regName}</span>
                    </span>
                    <span className="font-mono text-[11px] tabular-nums shrink-0 opacity-80">
                      {count}
                    </span>
                  </button>
                );
              })}
            </div>
          )}

          {scan.inSyncRegistries.length > 0 && (
            <div className="pt-2 border-t border-border space-y-1">
              <div className="px-2 text-xs font-semibold text-muted-foreground">
                In Sync ({scan.inSyncRegistries.length})
              </div>
              {scan.inSyncRegistries.map((regName) => (
                <div
                  key={regName}
                  className="px-2.5 py-1.5 text-xs text-muted-foreground/70 flex items-center justify-between"
                >
                  <span className="truncate">{regName}</span>
                  <CheckCircle2 className="w-3.5 h-3.5 text-emerald-500/70 shrink-0" />
                </div>
              ))}
            </div>
          )}
        </>
      )}

      <div className="pt-2 border-t border-border space-y-1">
        <div className="px-2 text-xs font-semibold text-muted-foreground">
          Saved in _repairs/ ({files.length})
        </div>
        {files.length === 0 ? (
          <div className="px-2.5 py-1.5 text-[11px] text-muted-foreground/70">
            No saved repair scripts yet.
          </div>
        ) : (
          files.map((f) => {
            const isActive = selection.kind === "file" && selection.fileName === f.fileName;
            return (
              <button
                key={f.fileName}
                onClick={() => {
                  setSelection({ kind: "file", fileName: f.fileName });
                  setMobileOpen(false);
                }}
                className={`w-full text-left px-2.5 py-1.5 rounded-md text-xs flex items-center gap-1.5 transition cursor-pointer ${
                  isActive
                    ? "bg-accent text-accent-foreground font-medium"
                    : "text-muted-foreground hover:bg-accent/50 hover:text-foreground"
                }`}
                title={`${f.fileName} (${f.modifiedUtc})`}
              >
                <FileCode2 className="w-3.5 h-3.5 shrink-0 opacity-70" />
                <span className="truncate font-mono text-[11px]">{f.fileName}</span>
              </button>
            );
          })
        )}
      </div>
    </div>
  );

  const displayedItems = scan?.registriesWithMissing.flatMap((r) => r.missingObjects) ?? [];

  const displayedSql =
    selection.kind === "registry"
      ? scan?.registriesWithMissing.find((r) => r.registryName === selection.registryName)?.repairSql ?? ""
      : scan?.combinedRepairSql ?? "";

  const headerTitle =
    selection.kind === "registry" ? selection.registryName : "All Missing Objects";

  return (
    <div className="flex min-h-[calc(100vh-115px)] relative">
      {/* Desktop sidebar */}
      <aside className="hidden lg:block w-72 shrink-0 border-r border-border bg-card/40">
        {sidebarContent}
      </aside>

      {/* Mobile drawer */}
      {mobileOpen && (
        <div className="fixed inset-0 z-40 lg:hidden flex">
          <div className="w-72 max-w-[85vw] bg-background border-r border-border shadow-xl">
            {sidebarContent}
          </div>
          <div className="flex-1 bg-black/40" onClick={() => setMobileOpen(false)} />
        </div>
      )}

      {/* Main content */}
      <div className="flex-1 min-w-0 p-4 sm:p-6 space-y-4">
        <div className="lg:hidden flex items-center justify-between gap-2">
          <Button variant="outline" size="sm" onClick={() => setMobileOpen(true)} className="gap-1.5 text-xs">
            <PanelLeft className="w-3.5 h-3.5" />
            Repair Sidebar
          </Button>
          <Button size="sm" disabled={scanning} onClick={() => void runLiveScan()} className="gap-1.5 text-xs">
            {scanning ? <Loader2 className="w-3.5 h-3.5 animate-spin" /> : <Database className="w-3.5 h-3.5" />}
            Scan Live DB
          </Button>
        </div>

        {selection.kind === "file" ? (
          <Card className="overflow-hidden">
            <CardHeader className="py-3 flex flex-row items-center justify-between gap-2">
              <div className="min-w-0">
                <CardTitle className="text-sm font-mono truncate">{selection.fileName}</CardTitle>
                <p className="text-[11px] text-muted-foreground mt-0.5">
                  Read-only view of <code className="font-mono">DbMigrator/Scripts/_repairs/{selection.fileName}</code>
                </p>
              </div>
              <Badge variant="secondary" className="text-[10px] shrink-0">
                Read-only
              </Badge>
            </CardHeader>
            <RunlistDdlPanel
              scriptId={selection.fileName}
              ddlsUrl={API_ROUTES.repairFileDdls(selection.fileName)}
              checkLiveUrl={API_ROUTES.repairFileCheckLive(selection.fileName)}
              showHistoryBadge={false}
            />
            <CardContent className="pt-4">
              {fileLoading ? (
                <div className="py-8 flex items-center justify-center gap-2 text-xs text-muted-foreground">
                  <Loader2 className="w-4 h-4 animate-spin" />
                  Loading repair script...
                </div>
              ) : fileError ? (
                <div className="text-xs text-rose-500">{fileError}</div>
              ) : (
                <SqlCodeBlock code={fileSql} />
              )}
            </CardContent>
          </Card>
        ) : scanError || (scan && (!scan.connected || scan.error)) ? (
          <Card className="max-w-3xl mx-auto">
            <CardContent className="py-8 flex flex-col items-center text-center gap-2">
              <AlertTriangle className="w-7 h-7 text-rose-500" />
              <div className="text-sm font-semibold">Live repair scan failed</div>
              <p className="text-xs text-muted-foreground max-w-lg font-mono break-all">
                {scanError ?? scan?.error ?? "Could not connect to database."}
              </p>
              <Button variant="outline" size="sm" className="mt-2" disabled={scanning} onClick={() => void runLiveScan()}>
                <RefreshCw className={`w-3.5 h-3.5 ${scanning ? "animate-spin" : ""}`} />
                Retry Scan
              </Button>
            </CardContent>
          </Card>
        ) : !scan ? (
          <Card className="max-w-3xl mx-auto">
            <CardContent className="py-10 flex flex-col items-center text-center gap-2">
              <Wrench className="w-8 h-8 text-muted-foreground" />
              <div className="text-sm font-semibold">Scan Live DB for Missing Objects</div>
              <p className="text-xs text-muted-foreground max-w-md">
                Checks every surviving object from applied migration scripts against the live database and previews
                idempotent repair SQL. Read-only — no files or database changes are made.
              </p>
            </CardContent>
          </Card>
        ) : totalMissing === 0 ? (
          <Card className="max-w-3xl mx-auto">
            <CardContent className="py-10 flex flex-col items-center text-center gap-2">
              <CheckCircle2 className="w-8 h-8 text-emerald-500" />
              <div className="text-sm font-semibold">No missing objects found</div>
              <p className="text-xs text-muted-foreground max-w-md">
                All {scan.survivingObjectsChecked} surviving object(s) across {scan.appliedScriptsScanned} applied
                script(s) exist in the live database ({scan.elapsedMs} ms).
              </p>
              {scan.pendingScriptsCount > 0 && (
                <p className="text-[11px] text-amber-600 dark:text-amber-400">
                  Note: {scan.pendingScriptsCount} pending script(s) have not been applied yet and were skipped.
                </p>
              )}
            </CardContent>
          </Card>
        ) : (
          <div className="space-y-4">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <div>
                <div className="flex items-center gap-2">
                  <h2 className="text-base font-semibold">{headerTitle}</h2>
                  <Badge variant="warning" className="text-[11px]">
                    {filteredMissing} missing
                  </Badge>
                </div>
                <p className="text-xs text-muted-foreground mt-0.5">
                  Checked {scan.survivingObjectsChecked} surviving object(s) across {scan.appliedScriptsScanned} applied
                  script(s) in {scan.elapsedMs} ms
                  {scan.pendingScriptsCount > 0 ? ` · ${scan.pendingScriptsCount} pending script(s) skipped` : ""}
                </p>
              </div>

              <div className="flex flex-wrap items-center gap-2">
                <div className="relative">
                  <Search className="w-3.5 h-3.5 text-muted-foreground absolute left-2.5 top-1/2 -translate-y-1/2 pointer-events-none" />
                  <input
                    type="text"
                    value={search}
                    onChange={(e) => setSearch(e.target.value)}
                    placeholder="Filter missing objects..."
                    className="h-8 pl-8 pr-2.5 rounded-md border border-border bg-background text-xs text-foreground placeholder:text-muted-foreground focus:outline-none focus:ring-1 focus:ring-ring w-48"
                  />
                </div>
                <div className="flex items-center gap-1.5 rounded-md border border-border bg-muted/40 px-2.5 py-1.5 text-xs">
                  <Terminal className="w-3.5 h-3.5 text-muted-foreground shrink-0" />
                  <code className="font-mono text-[11px]">{cliCommand}</code>
                  <Button
                    variant="ghost"
                    size="icon"
                    className="h-6 w-6 ml-1"
                    onClick={copyCliCommand}
                    title="Copy CLI command to save to _repairs/"
                  >
                    {copiedCmd ? <Check className="w-3 h-3 text-emerald-500" /> : <Copy className="w-3 h-3" />}
                  </Button>
                </div>
              </div>
            </div>

            <Card>
              <CardHeader className="py-3">
                <CardTitle className="text-xs font-semibold uppercase tracking-wider text-muted-foreground">
                  Missing Objects ({filteredMissing})
                </CardTitle>
              </CardHeader>
              <CardContent className="pt-0 divide-y divide-border">
                {displayedItems.length === 0 ? (
                  <div className="py-6 text-center text-xs text-muted-foreground">
                    No missing objects match the current search.
                  </div>
                ) : (
                  displayedItems.map((item, idx) => (
                    <div key={`${item.scriptId}-${item.objectType}-${item.target}-${idx}`} className="py-2.5 flex flex-col sm:flex-row sm:items-center justify-between gap-1.5">
                      <div className="flex items-center gap-2 min-w-0">
                        <Badge variant="outline" className="text-[10px] font-mono uppercase shrink-0">
                          {item.objectType}
                        </Badge>
                        <span className="font-mono text-xs font-medium truncate">{item.target}</span>
                      </div>
                      <div className="text-[11px] text-muted-foreground font-mono flex flex-wrap items-center gap-1.5">
                        <span>{item.scriptId}</span>
                        <span>·</span>
                        <span>{item.registryName}</span>
                        <span>[{item.displayMigrationName}]</span>
                        <span>[{item.timestampUtc}]</span>
                      </div>
                    </div>
                  ))
                )}
              </CardContent>
              <PaginationBar
                offset={offset}
                limit={limit}
                filteredCount={filteredMissing}
                returnedCount={displayedItems.length}
                itemLabel="missing objects"
                loading={scanning}
                onOffsetChange={(nextOffset) => {
                  setOffset(nextOffset);
                  void runLiveScan({ offset: nextOffset, refresh: false });
                }}
                onLimitChange={(nextLimit) => {
                  setLimit(nextLimit);
                  setOffset(0);
                  void runLiveScan({ offset: 0, limit: nextLimit, refresh: false });
                }}
                className="px-6 py-2.5 border-t border-border bg-muted/20"
              />
            </Card>

            <Card>
              <CardHeader className="py-3">
                <CardTitle className="text-xs font-semibold uppercase tracking-wider text-muted-foreground">
                  Repair SQL Preview (Idempotent · Read-only)
                </CardTitle>
              </CardHeader>
              <CardContent className="pt-0">
                <SqlCodeBlock code={displayedSql} />
              </CardContent>
            </Card>
          </div>
        )}
      </div>
    </div>
  );
}

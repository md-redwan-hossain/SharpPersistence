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
  Terminal,
  Wrench,
} from "lucide-react";
import { API_ROUTES } from "../lib/apiRoutes";
import {
  fetchValidatedJson,
  UiRepairFilesSchema,
  UiRepairScanSchema,
  type UiRepairFileItem,
  type UiRepairRegistry,
  type UiRepairScan,
} from "../schemas/apiSchemas";
import { RunlistDdlPanel } from "./RunlistDdlPanel";
import { Badge } from "./ui/badge";
import { Button } from "./ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "./ui/card";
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

  const loadFiles = async (signal?: AbortSignal) => {
    try {
      const data = await fetchValidatedJson(API_ROUTES.repairFiles, UiRepairFilesSchema, signal);
      setFiles(data.files);
    } catch {
      // Ignore offline file listing failures
    }
  };

  const scanAbortRef = useRef<AbortController | null>(null);
  const userPickedSelectionRef = useRef(false);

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

  const runLiveScan = async () => {
    scanAbortRef.current?.abort();
    const controller = new AbortController();
    scanAbortRef.current = controller;
    userPickedSelectionRef.current = false;

    setScanning(true);
    setScanError(null);
    try {
      const data = await fetchValidatedJson(API_ROUTES.repairScan(), UiRepairScanSchema, controller.signal);
      if (controller.signal.aborted) return;
      onScanLoaded(data);
      if (!userPickedSelectionRef.current) {
        if (data.registriesWithMissing.length > 0) {
          setSelection({ kind: "registry", registryName: data.registriesWithMissing[0].registryName });
        } else {
          setSelection({ kind: "all" });
        }
      }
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

  const totalMissing = scan
    ? scan.registriesWithMissing.reduce((acc, r) => acc + r.missingObjects.length, 0)
    : 0;

  const activeRegistry: UiRepairRegistry | null =
    selection.kind === "registry" && scan
      ? scan.registriesWithMissing.find((r) => r.registryName === selection.registryName) ?? null
      : null;

  const cliCommand =
    selection.kind === "registry" && activeRegistry
      ? `db-migrator repair --registry ${activeRegistry.registryName}`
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
              onClick={() => void runLiveScan()}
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
          onClick={() => void runLiveScan()}
        >
          {scanning ? <Loader2 className="w-3.5 h-3.5 animate-spin" /> : <Database className="w-3.5 h-3.5" />}
          {scanning ? "Scanning Live DB..." : scan ? "Re-scan Live DB" : "Scan Live DB"}
        </Button>
      </div>

      {scan && scan.connected && !scan.error && (
        <>
          {scan.registriesWithMissing.length > 0 && (
            <div className="space-y-0.5">
              <div className="px-2 text-xs font-semibold text-muted-foreground">
                Needs Repair ({scan.registriesWithMissing.length})
              </div>
              {scan.registriesWithMissing.length > 1 && (
                <button
                  onClick={() => {
                    setSelection({ kind: "all" });
                    setMobileOpen(false);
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
              {scan.registriesWithMissing.map((reg) => {
                const isActive = selection.kind === "registry" && selection.registryName === reg.registryName;
                return (
                  <button
                    key={reg.registryName}
                    onClick={() => {
                      userPickedSelectionRef.current = true;
                      setSelection({ kind: "registry", registryName: reg.registryName });
                      setMobileOpen(false);
                    }}
                    className={`w-full text-left px-2.5 py-2 rounded-md text-xs flex items-center justify-between gap-2 transition cursor-pointer ${
                      isActive
                        ? "bg-accent text-accent-foreground font-medium"
                        : "text-muted-foreground hover:bg-accent/50 hover:text-foreground"
                    }`}
                  >
                    <span className="flex items-center gap-1.5 min-w-0">
                      <span className="w-2 h-2 rounded-full bg-amber-500 shrink-0" />
                      <span className="truncate">{reg.registryName}</span>
                    </span>
                    <span className="font-mono text-[11px] tabular-nums shrink-0 opacity-80">
                      {reg.missingObjects.length}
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
                  userPickedSelectionRef.current = true;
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

  const displayedItems =
    selection.kind === "registry" && activeRegistry
      ? activeRegistry.missingObjects
      : scan?.registriesWithMissing.flatMap((r) => r.missingObjects) ?? [];

  const displayedSql =
    selection.kind === "registry" && activeRegistry
      ? activeRegistry.repairSql
      : scan?.combinedRepairSql ?? "";

  const headerTitle =
    selection.kind === "registry" && activeRegistry
      ? activeRegistry.registryName
      : "All Missing Objects";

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
                    {displayedItems.length} missing
                  </Badge>
                </div>
                <p className="text-xs text-muted-foreground mt-0.5">
                  Checked {scan.survivingObjectsChecked} surviving object(s) across {scan.appliedScriptsScanned} applied
                  script(s) in {scan.elapsedMs} ms
                  {scan.pendingScriptsCount > 0 ? ` · ${scan.pendingScriptsCount} pending script(s) skipped` : ""}
                </p>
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

            <Card>
              <CardHeader className="py-3">
                <CardTitle className="text-xs font-semibold uppercase tracking-wider text-muted-foreground">
                  Missing Objects ({displayedItems.length})
                </CardTitle>
              </CardHeader>
              <CardContent className="pt-0 divide-y divide-border">
                {displayedItems.map((item, idx) => (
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
                ))}
              </CardContent>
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

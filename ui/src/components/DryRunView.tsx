import { useEffect, useMemo, useRef, useState } from "react";
import {
  AlertTriangle,
  CheckCircle2,
  FileCode2,
  Loader2,
  PanelLeft,
  RefreshCw,
} from "lucide-react";
import { API_ROUTES } from "../lib/apiRoutes";
import {
  fetchValidatedJson,
  UiDryRunSchema,
  type UiDryRun,
  type UiDryRunRegistry,
} from "../schemas/apiSchemas";
import { Badge } from "./ui/badge";
import { Button } from "./ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "./ui/card";
import { Sheet, SheetContent } from "./ui/sheet";
import { ChunkedSqlViewer } from "./ChunkedSqlViewer";

interface Props {
  dryRun: UiDryRun | null;
  onLoaded: (data: UiDryRun) => void;
}

const OPS_PAGE_SIZE = 100;

export function DryRunView({ dryRun, onLoaded }: Props) {
  const [loading, setLoading] = useState(dryRun === null);
  const [error, setError] = useState<string | null>(null);
  const [selectedRegistry, setSelectedRegistry] = useState<string | null>(null);
  const [sqlTab, setSqlTab] = useState<"main" | "deferred">("main");
  const [mobileOpen, setMobileOpen] = useState(false);
  const [opSearch, setOpSearch] = useState("");
  const [debouncedOpSearch, setDebouncedOpSearch] = useState("");
  const [opOffset, setOpOffset] = useState(0);
  const [opsPage, setOpsPage] = useState<{
    registry: string;
    operations: UiDryRunRegistry["operations"];
    filteredCount: number;
    totalCount: number;
  } | null>(null);
  const [opsLoading, setOpsLoading] = useState(false);
  const [refreshVersion, setRefreshVersion] = useState(0);
  const mainRef = useRef<HTMLElement | null>(null);
  const manualAbortRef = useRef<AbortController | null>(null);
  const opsAbortRef = useRef<AbortController | null>(null);

  useEffect(() => {
    return () => {
      manualAbortRef.current?.abort();
      opsAbortRef.current?.abort();
    };
  }, []);

  const loadDryRun = (refresh = false) => {
    manualAbortRef.current?.abort();
    const controller = new AbortController();
    manualAbortRef.current = controller;
    const { signal } = controller;

    setLoading(true);
    setError(null);
    fetchValidatedJson(
      API_ROUTES.dryRun({ offset: 0, limit: OPS_PAGE_SIZE, refresh, includeSql: false }),
      UiDryRunSchema,
      signal
    )
      .then((data) => {
        if (signal.aborted) return;
        onLoaded(data);
        setRefreshVersion((v) => v + 1);
        setOpOffset(0);
        setOpsPage(null);
        setSelectedRegistry((prev) => {
          if (prev && data.registries.some((r) => r.registryName === prev)) return prev;
          return data.registries.find((r) => r.hasChanges)?.registryName ?? data.registries[0]?.registryName ?? null;
        });
      })
      .catch((err: unknown) => {
        if (signal.aborted) return;
        setError(err instanceof Error ? err.message : String(err));
      })
      .finally(() => {
        if (manualAbortRef.current === controller) setLoading(false);
      });
  };

  useEffect(() => {
    if (dryRun !== null) {
      setSelectedRegistry((prev) => {
        if (prev && dryRun.registries.some((r) => r.registryName === prev)) return prev;
        return dryRun.registries.find((r) => r.hasChanges)?.registryName ?? dryRun.registries[0]?.registryName ?? null;
      });
      return;
    }
    loadDryRun();
    return () => {
      manualAbortRef.current?.abort();
    };
  }, [dryRun]);

  const changedRegistries = useMemo(
    () => (dryRun?.registries ?? []).filter((r) => r.hasChanges),
    [dryRun]
  );
  const syncedRegistries = useMemo(
    () => (dryRun?.registries ?? []).filter((r) => !r.hasChanges),
    [dryRun]
  );

  const activeItem: UiDryRunRegistry | null = useMemo(() => {
    if (!dryRun || !selectedRegistry) return null;
    return dryRun.registries.find((r) => r.registryName === selectedRegistry) ?? null;
  }, [dryRun, selectedRegistry]);

  useEffect(() => {
    setSqlTab("main");
    setOpSearch("");
    setDebouncedOpSearch("");
    setOpOffset(0);
    setOpsPage(null);
    mainRef.current?.scrollTo({ top: 0 });
    window.scrollTo({ top: 0 });
  }, [selectedRegistry]);

  useEffect(() => {
    const id = window.setTimeout(() => {
      const next = opSearch.trim();
      setDebouncedOpSearch((prev) => {
        if (prev !== next) setOpOffset(0);
        return next;
      });
    }, 250);
    return () => window.clearTimeout(id);
  }, [opSearch]);

  useEffect(() => {
    if (!activeItem) return;
    if (opOffset === 0 && !debouncedOpSearch) {
      setOpsPage(null);
      return;
    }

    opsAbortRef.current?.abort();
    const controller = new AbortController();
    opsAbortRef.current = controller;
    setOpsLoading(true);
    fetchValidatedJson(
      API_ROUTES.dryRun({
        registry: activeItem.registryName,
        search: debouncedOpSearch || undefined,
        offset: opOffset,
        limit: OPS_PAGE_SIZE,
        includeSql: false,
      }),
      UiDryRunSchema,
      controller.signal
    )
      .then((data) => {
        if (controller.signal.aborted) return;
        const reg = data.registries[0];
        if (!reg) return;
        setOpsPage({
          registry: reg.registryName,
          operations: reg.operations,
          filteredCount: reg.filteredOperationCount || reg.operations.length,
          totalCount: reg.totalOperationCount || reg.operations.length,
        });
      })
      .catch(() => {
        // Keep current view on abort or transient failure
      })
      .finally(() => {
        if (opsAbortRef.current === controller) setOpsLoading(false);
      });
    return () => controller.abort();
  }, [activeItem, debouncedOpSearch, opOffset]);

  if (loading && !dryRun) {
    return (
      <div className="h-64 flex items-center justify-center gap-2 text-xs text-muted-foreground">
        <Loader2 className="w-4 h-4 animate-spin" />
        Comparing entities against latest snapshots...
      </div>
    );
  }

  if (error) {
    return (
      <div className="p-4 sm:p-6 max-w-3xl mx-auto">
        <Card className="border-rose-500/40">
          <CardContent className="text-xs text-rose-600 dark:text-rose-400">{error}</CardContent>
        </Card>
      </div>
    );
  }

  if (!dryRun) return null;

  if (dryRun.changedRegistryCount === 0) {
    return (
      <div className="p-4 sm:p-6 max-w-3xl mx-auto">
        <Card>
          <CardContent className="py-10 flex flex-col items-center text-center gap-2">
            <CheckCircle2 className="w-8 h-8 text-emerald-500" />
            <div className="text-sm font-semibold">No pending schema changes</div>
            <p className="text-xs text-muted-foreground max-w-md">
              All {dryRun.registries.length} registries match your latest snapshots in{" "}
              <code className="font-mono">EntityWarden/Snapshots/</code>.
            </p>
            <Button variant="outline" size="sm" className="mt-2" disabled={loading} onClick={() => loadDryRun(true)}>
              <RefreshCw className={`w-3.5 h-3.5 ${loading ? "animate-spin" : ""}`} />
              Re-check
            </Button>
          </CardContent>
        </Card>
      </div>
    );
  }

  const sidebarContent = (
    <div className="flex flex-col h-full p-2 space-y-3 overflow-y-auto">
      <div className="px-2 pt-1 flex items-center justify-between">
        <span className="text-xs font-semibold text-muted-foreground">
          Pending Changes ({changedRegistries.length})
        </span>
        <Button variant="ghost" size="icon" disabled={loading} onClick={() => loadDryRun(true)} title="Refresh dry run">
          <RefreshCw className={`w-3.5 h-3.5 ${loading ? "animate-spin" : ""}`} />
        </Button>
      </div>

      <div className="space-y-0.5">
        {changedRegistries.map((reg) => {
          const isActive = selectedRegistry === reg.registryName;
          return (
            <button
              key={reg.registryName}
              onClick={() => {
                setSelectedRegistry(reg.registryName);
                setMobileOpen(false);
              }}
              className={`w-full text-left px-2.5 py-2 rounded-md text-xs flex items-center justify-between gap-2 transition cursor-pointer ${
                isActive
                  ? "bg-accent text-accent-foreground font-medium"
                  : "text-muted-foreground hover:bg-accent/50 hover:text-foreground"
              }`}
            >
              <span className="flex items-center gap-1.5 min-w-0">
                {reg.hasDestructiveChanges && (
                  <span className="w-2 h-2 rounded-full bg-rose-500 shrink-0" title="Contains destructive drops" />
                )}
                <span className="truncate">{reg.registryName}</span>
              </span>
              <span className="font-mono text-[11px] tabular-nums shrink-0 opacity-80">
                {reg.totalOperationCount ?? reg.operations.length}
              </span>
            </button>
          );
        })}
      </div>

      {syncedRegistries.length > 0 && (
        <div className="pt-3 border-t border-border space-y-1">
          <div className="px-2 text-xs font-semibold text-muted-foreground">
            In Sync ({syncedRegistries.length})
          </div>
          {syncedRegistries.map((reg) => (
            <div
              key={reg.registryName}
              className="px-2.5 py-1.5 text-xs text-muted-foreground/70 flex items-center justify-between"
            >
              <span className="truncate">{reg.registryName}</span>
              <CheckCircle2 className="w-3.5 h-3.5 text-emerald-500/70 shrink-0" />
            </div>
          ))}
        </div>
      )}
    </div>
  );

  return (
    <div className="flex flex-col lg:flex-row lg:h-[calc(100vh-6.75rem)] lg:overflow-hidden">
      {/* Mobile trigger bar */}
      <div className="lg:hidden px-3 py-2 border-b border-border bg-muted/30 flex items-center justify-between gap-2">
        <Button variant="outline" size="sm" onClick={() => setMobileOpen(true)}>
          <PanelLeft className="w-3.5 h-3.5" />
          <span className="truncate max-w-56">{activeItem?.registryName ?? "Select Registry"}</span>
        </Button>
        <Badge variant="warning">{dryRun.changedRegistryCount} changed</Badge>
      </div>

      <Sheet open={mobileOpen} onOpenChange={setMobileOpen}>
        <SheetContent title="Pending Registries">{sidebarContent}</SheetContent>
      </Sheet>

      <aside className="hidden lg:flex w-72 shrink-0 border-r border-border bg-muted/20 flex-col">
        {sidebarContent}
      </aside>

      <main ref={mainRef} className="flex-1 min-w-0 overflow-y-auto p-3 sm:p-6">
        <div className="max-w-5xl mx-auto space-y-5">
          {/* Summary Counters */}
          <div className="flex flex-wrap items-center justify-between gap-3">
            <div className="grid grid-cols-2 sm:grid-cols-4 gap-2 w-full sm:w-auto">
              <CounterPill label="Sources" value={dryRun.changedRegistryCount} tone="neutral" />
              <CounterPill label="Additions" value={dryRun.addCount} tone="emerald" />
              <CounterPill label="Alterations" value={dryRun.alterCount} tone="amber" />
              <CounterPill label="Drops" value={dryRun.dropCount} tone={dryRun.dropCount > 0 ? "rose" : "neutral"} />
            </div>

            <div className="text-[11px] font-mono text-muted-foreground bg-muted/60 border border-border rounded-md px-2.5 py-1.5">
              entity-warden generate --name &lt;Name&gt;
            </div>
          </div>

          {activeItem && (
            <>
              {activeItem.hasDestructiveChanges && (
                <Card className="border-rose-500/40 bg-rose-500/5">
                  <CardContent className="py-3 flex items-center gap-2 text-xs text-rose-700 dark:text-rose-400">
                    <AlertTriangle className="w-4 h-4 shrink-0" />
                    <span>
                      <strong>{activeItem.registryName}</strong> includes {activeItem.dropCount} destructive drop
                      operation{activeItem.dropCount === 1 ? "" : "s"}. Review carefully before generating.
                    </span>
                  </CardContent>
                </Card>
              )}

              {/* Structured Pending Operations */}
              {(() => {
                const usePaged = opsPage !== null && opsPage.registry === activeItem.registryName;
                const displayedOps = usePaged ? opsPage.operations : activeItem.operations;
                const totalOps = usePaged
                  ? opsPage.totalCount
                  : (activeItem.totalOperationCount ?? activeItem.operations.length);
                const filteredOps = usePaged
                  ? opsPage.filteredCount
                  : (activeItem.filteredOperationCount ?? totalOps);
                const hasMore = opOffset + displayedOps.length < filteredOps;
                return (
                  <Card className="overflow-hidden">
                    <CardHeader className="flex flex-wrap items-center justify-between gap-2">
                      <CardTitle>
                        {activeItem.registryName} - Pending Operations ({filteredOps}
                        {filteredOps !== totalOps ? ` of ${totalOps}` : ""})
                      </CardTitle>
                      {totalOps > OPS_PAGE_SIZE && (
                        <input
                          type="search"
                          value={opSearch}
                          onChange={(e) => setOpSearch(e.target.value)}
                          placeholder="Filter operations..."
                          className="h-7 w-48 rounded-md border border-border bg-background px-2 text-xs text-foreground placeholder:text-muted-foreground"
                        />
                      )}
                    </CardHeader>
                    {opsLoading && (
                      <div className="px-4 py-1.5 text-[11px] text-muted-foreground border-b border-border/70 flex items-center gap-1.5">
                        <Loader2 className="w-3 h-3 animate-spin" />
                        Loading operations...
                      </div>
                    )}
                    <div className="divide-y divide-border/70">
                      {displayedOps.map((op, idx) => (
                        <div key={`${opOffset + idx}`} className="px-4 sm:px-5 py-2.5 flex flex-wrap items-baseline gap-2 text-xs">
                          <Badge
                            variant={op.kind === "Add" ? "success" : op.kind === "Drop" ? "destructive" : "warning"}
                            className="w-14 justify-center shrink-0"
                          >
                            {op.kind.toUpperCase()}
                          </Badge>
                          <Badge variant="outline" className="shrink-0">
                            {op.objectType}
                          </Badge>
                          <span className="font-mono font-semibold text-foreground break-words">{op.target}</span>
                          <span className="font-mono text-muted-foreground break-words">{op.summary}</span>
                        </div>
                      ))}
                      {displayedOps.length === 0 && !opsLoading && (
                        <div className="px-4 py-4 text-xs text-muted-foreground">No matching operations.</div>
                      )}
                    </div>
                    {filteredOps > OPS_PAGE_SIZE && (
                      <div className="px-4 py-2 border-t border-border/70 flex items-center justify-between text-xs text-muted-foreground">
                        <span>
                          Showing {filteredOps === 0 ? 0 : opOffset + 1}-{Math.min(opOffset + displayedOps.length, filteredOps)} of {filteredOps}
                        </span>
                        <div className="flex items-center gap-1.5">
                          <Button
                            size="sm"
                            variant="outline"
                            className="h-7 px-2 text-xs"
                            disabled={opOffset === 0 || opsLoading}
                            onClick={() => setOpOffset((prev) => Math.max(0, prev - OPS_PAGE_SIZE))}
                          >
                            Previous
                          </Button>
                          <Button
                            size="sm"
                            variant="outline"
                            className="h-7 px-2 text-xs"
                            disabled={!hasMore || opsLoading}
                            onClick={() => setOpOffset((prev) => prev + OPS_PAGE_SIZE)}
                          >
                            Next
                          </Button>
                        </div>
                      </div>
                    )}
                  </Card>
                );
              })()}

              {/* Incremental SQL */}
              {activeItem.hasChanges && (
                <Card className="overflow-hidden">
                  <CardHeader>
                    <CardTitle>
                      <FileCode2 className="w-4 h-4 text-muted-foreground" />
                      Incremental SQL Preview
                    </CardTitle>
                    <div className="inline-flex rounded-md border border-border bg-muted p-0.5 text-xs">
                      <button
                        onClick={() => setSqlTab("main")}
                        className={`px-2 py-1 rounded text-[11px] font-medium cursor-pointer ${
                          sqlTab === "main" ? "bg-background text-foreground shadow-xs" : "text-muted-foreground"
                        }`}
                      >
                        Main SQL
                      </button>
                      <button
                        onClick={() => setSqlTab("deferred")}
                        className={`px-2 py-1 rounded text-[11px] font-medium cursor-pointer ${
                          sqlTab === "deferred" ? "bg-background text-foreground shadow-xs" : "text-muted-foreground"
                        }`}
                      >
                        Deferred FKs
                      </button>
                    </div>
                  </CardHeader>
                  <ChunkedSqlViewer
                    cacheKey={`dry-run:${activeItem.registryName}:${sqlTab}:${refreshVersion}`}
                    chunkUrl={(offset, lines) =>
                      API_ROUTES.dryRunSqlChunk(activeItem.registryName, sqlTab === "deferred", offset, lines)
                    }
                    rawUrl={API_ROUTES.dryRunSqlRaw(activeItem.registryName, sqlTab === "deferred")}
                    searchUrl={(q, fromLine, maxMatches) =>
                      API_ROUTES.dryRunSqlSearch(activeItem.registryName, sqlTab === "deferred", q, fromLine, maxMatches)
                    }
                    emptyLabel={
                      sqlTab === "deferred"
                        ? "No deferred FK SQL for this registry."
                        : "No incremental SQL for this registry."
                    }
                  />
                </Card>
              )}
            </>
          )}
        </div>
      </main>
    </div>
  );
}

function CounterPill({
  label,
  value,
  tone,
}: {
  label: string;
  value: number;
  tone: "neutral" | "emerald" | "amber" | "rose";
}) {
  const styles = {
    neutral: "border-border bg-muted/50 text-foreground",
    emerald: "border-emerald-500/30 bg-emerald-500/10 text-emerald-700 dark:text-emerald-400",
    amber: "border-amber-500/30 bg-amber-500/10 text-amber-700 dark:text-amber-400",
    rose: "border-rose-500/30 bg-rose-500/10 text-rose-700 dark:text-rose-400",
  }[tone];

  return (
    <div className={`px-3 py-2 rounded-lg border ${styles} min-w-24`}>
      <div className="text-lg font-bold font-mono tabular-nums">{value}</div>
      <div className="text-[10px] uppercase tracking-wider font-semibold opacity-80">{label}</div>
    </div>
  );
}

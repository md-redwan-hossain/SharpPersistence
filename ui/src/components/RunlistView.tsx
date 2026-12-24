import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { AlertTriangle, CheckCircle2, Clock, Database, FileCode2, Filter, Loader2, RefreshCw, Search } from "lucide-react";
import { API_ROUTES } from "../lib/apiRoutes";
import {
  fetchValidatedJson,
  UiMigrationStatusSchema,
  UiRunlistSchema,
  UiSqlMetaSchema,
  type UiMigrationScriptStatus,
  type UiMigrationStatus,
  type UiRunlist,
  type UiRunlistScript,
} from "../schemas/apiSchemas";
import { Badge } from "./ui/badge";
import { Button } from "./ui/button";
import { Card, CardContent } from "./ui/card";
import { Combobox } from "./ui/combobox";
import { Input } from "./ui/input";
import { CopyInlineButton } from "./adapt/CopyInlineButton";
import { ChunkedSqlViewer } from "./ChunkedSqlViewer";
import { RunlistDdlPanel } from "./RunlistDdlPanel";

const REGISTRY_PILL_STYLES = [
  "bg-teal-500/12 text-teal-700 dark:text-teal-300 border-teal-500/25",
  "bg-violet-500/12 text-violet-700 dark:text-violet-300 border-violet-500/25",
  "bg-amber-500/12 text-amber-700 dark:text-amber-300 border-amber-500/25",
  "bg-sky-500/12 text-sky-700 dark:text-sky-300 border-sky-500/25",
  "bg-emerald-500/12 text-emerald-700 dark:text-emerald-300 border-emerald-500/25",
  "bg-rose-500/12 text-rose-700 dark:text-rose-300 border-rose-500/25",
  "bg-orange-500/12 text-orange-700 dark:text-orange-300 border-orange-500/25",
  "bg-cyan-500/12 text-cyan-700 dark:text-cyan-300 border-cyan-500/25",
] as const;

function registryPillClass(registryName: string): string {
  if (registryName === "_global") {
    return "bg-fuchsia-500/12 text-fuchsia-700 dark:text-fuchsia-300 border-fuchsia-500/25";
  }
  if (registryName === "_deferred") {
    return "bg-slate-500/15 text-slate-700 dark:text-slate-300 border-slate-500/30";
  }
  let hash = 0;
  for (let i = 0; i < registryName.length; i++) {
    hash = (hash * 31 + registryName.charCodeAt(i)) | 0;
  }
  return REGISTRY_PILL_STYLES[Math.abs(hash) % REGISTRY_PILL_STYLES.length];
}

type StatusFilter = "all" | "pending" | "applied" | "mismatch";

function formatLocalTimestamp(iso: string): string {
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return iso;
  return d.toLocaleString(undefined, {
    year: "numeric",
    month: "short",
    day: "numeric",
    hour: "numeric",
    minute: "2-digit",
    second: "2-digit",
    hour12: true,
  });
}

interface Props {
  migrationStatus: UiMigrationStatus | null;
  onMigrationStatusLoaded: (data: UiMigrationStatus) => void;
}

const RUNLIST_PAGE_SIZE = 100;

interface RunlistRow extends UiRunlistScript {
  live?: UiMigrationScriptStatus;
}

function appendUniqueById<T extends { id: string }>(prev: T[], next: T[]): T[] {
  if (prev.length === 0) return next;
  const seen = new Set(prev.map((item) => item.id));
  const merged = [...prev];
  for (const item of next) {
    if (!seen.has(item.id)) {
      seen.add(item.id);
      merged.push(item);
    }
  }
  return merged;
}

export function RunlistView({ migrationStatus, onMigrationStatusLoaded }: Props) {
  const [runlist, setRunlist] = useState<UiRunlist | null>(null);
  const [loadedRunlistScripts, setLoadedRunlistScripts] = useState<UiRunlistScript[]>([]);
  const [loadedStatusScripts, setLoadedStatusScripts] = useState<UiMigrationScriptStatus[]>([]);
  const [statusFilteredCount, setStatusFilteredCount] = useState(0);
  const [loading, setLoading] = useState(true);
  const [loadingMore, setLoadingMore] = useState(false);
  const [loadMoreExhausted, setLoadMoreExhausted] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [statusLoading, setStatusLoading] = useState(false);
  const [statusError, setStatusError] = useState<string | null>(null);
  const [statusFilter, setStatusFilter] = useState<StatusFilter>("all");
  const [search, setSearch] = useState("");
  const [debouncedSearch, setDebouncedSearch] = useState("");
  const [registryFilter, setRegistryFilter] = useState<string>("__all__");
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [detailTab, setDetailTab] = useState<"up" | "undo" | "ddl">("up");
  const statusAbortRef = useRef<AbortController | null>(null);
  const loadMoreAbortRef = useRef<AbortController | null>(null);
  const lastLoadedLiveQueryKeyRef = useRef<string | null>(null);
  const listContainerRef = useRef<HTMLDivElement | null>(null);
  const sentinelRef = useRef<HTMLDivElement | null>(null);

  const hasLiveStatus = migrationStatus !== null;
  const effectiveStatusFilter: StatusFilter =
    statusFilter === "mismatch" && (migrationStatus?.checksumMismatchCount ?? 0) === 0
      ? "all"
      : statusFilter;

  const liveQueryKey = `${debouncedSearch}|${registryFilter}|${effectiveStatusFilter}`;

  useEffect(
    () => () => {
      statusAbortRef.current?.abort();
      loadMoreAbortRef.current?.abort();
    },
    []
  );

  useEffect(() => {
    const id = window.setTimeout(() => {
      setDebouncedSearch(search.trim());
    }, 250);
    return () => window.clearTimeout(id);
  }, [search]);

  const checkLiveStatus = () => {
    statusAbortRef.current?.abort();
    loadMoreAbortRef.current?.abort();
    const controller = new AbortController();
    statusAbortRef.current = controller;
    setStatusLoading(true);
    setStatusError(null);
    fetchValidatedJson(
      API_ROUTES.migrationStatus({
        search: debouncedSearch || undefined,
        registry: registryFilter !== "__all__" ? registryFilter : undefined,
        status: effectiveStatusFilter !== "all" ? effectiveStatusFilter : undefined,
        offset: 0,
        limit: RUNLIST_PAGE_SIZE,
        refresh: true,
      }),
      UiMigrationStatusSchema,
      controller.signal
    )
      .then((data) => {
        lastLoadedLiveQueryKeyRef.current = liveQueryKey;
        setLoading(false);
        setLoadMoreExhausted(false);
        setLoadedStatusScripts(data.scripts);
        setStatusFilteredCount(data.filteredCount);
        setSelectedId((prev) =>
          prev && data.scripts.some((s) => s.id === prev) ? prev : data.scripts[0]?.id ?? null
        );
        onMigrationStatusLoaded(data);
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted) return;
        setStatusError(err instanceof Error ? err.message : String(err));
      })
      .finally(() => {
        if (!controller.signal.aborted) setStatusLoading(false);
      });
  };

  useEffect(() => {
    if (hasLiveStatus) return;
    loadMoreAbortRef.current?.abort();
    const controller = new AbortController();
    setLoading(true);
    setLoadingMore(false);
    setLoadMoreExhausted(false);
    setError(null);
    fetchValidatedJson(
      API_ROUTES.runlist({
        search: debouncedSearch || undefined,
        registry: registryFilter !== "__all__" ? registryFilter : undefined,
        offset: 0,
        limit: RUNLIST_PAGE_SIZE,
      }),
      UiRunlistSchema,
      controller.signal
    )
      .then((data) => {
        setRunlist(data);
        setLoadedRunlistScripts(data.scripts);
        setSelectedId((prev) =>
          prev && data.scripts.some((s) => s.id === prev) ? prev : data.scripts[0]?.id ?? null
        );
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted) return;
        setError(err instanceof Error ? err.message : String(err));
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });

    return () => controller.abort();
  }, [hasLiveStatus, debouncedSearch, registryFilter]);

  useEffect(() => {
    if (!hasLiveStatus) {
      lastLoadedLiveQueryKeyRef.current = null;
      return;
    }
    if (lastLoadedLiveQueryKeyRef.current === liveQueryKey) {
      setLoading(false);
      return;
    }

    loadMoreAbortRef.current?.abort();
    const controller = new AbortController();
    setLoading(true);
    setLoadingMore(false);
    setLoadMoreExhausted(false);
    setStatusError(null);
    fetchValidatedJson(
      API_ROUTES.migrationStatus({
        search: debouncedSearch || undefined,
        registry: registryFilter !== "__all__" ? registryFilter : undefined,
        status: effectiveStatusFilter !== "all" ? effectiveStatusFilter : undefined,
        offset: 0,
        limit: RUNLIST_PAGE_SIZE,
        refresh: false,
      }),
      UiMigrationStatusSchema,
      controller.signal
    )
      .then((data) => {
        lastLoadedLiveQueryKeyRef.current = liveQueryKey;
        setLoadedStatusScripts(data.scripts);
        setStatusFilteredCount(data.filteredCount);
        setSelectedId((prev) =>
          prev && data.scripts.some((s) => s.id === prev) ? prev : data.scripts[0]?.id ?? null
        );
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted) return;
        setStatusError(err instanceof Error ? err.message : String(err));
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });

    return () => controller.abort();
  }, [hasLiveStatus, liveQueryKey, debouncedSearch, registryFilter, effectiveStatusFilter]);

  const filteredTotalCount = hasLiveStatus
    ? statusFilteredCount
    : (runlist?.filteredCount ?? loadedRunlistScripts.length);
  const loadedCount = hasLiveStatus ? loadedStatusScripts.length : loadedRunlistScripts.length;
  const hasMore = loadedCount < filteredTotalCount && !loadMoreExhausted;
  const hasLoadError = hasLiveStatus ? statusError !== null : error !== null;

  const loadMore = useCallback(() => {
    if (loading || loadingMore || statusLoading || !hasMore) return;
    loadMoreAbortRef.current?.abort();
    const controller = new AbortController();
    loadMoreAbortRef.current = controller;
    setLoadingMore(true);

    if (hasLiveStatus) {
      setStatusError(null);
      const prevIds = new Set(loadedStatusScripts.map((s) => s.id));
      fetchValidatedJson(
        API_ROUTES.migrationStatus({
          search: debouncedSearch || undefined,
          registry: registryFilter !== "__all__" ? registryFilter : undefined,
          status: effectiveStatusFilter !== "all" ? effectiveStatusFilter : undefined,
          offset: loadedStatusScripts.length,
          limit: RUNLIST_PAGE_SIZE,
          refresh: false,
        }),
        UiMigrationStatusSchema,
        controller.signal
      )
        .then((data) => {
          if (data.scripts.length === 0 || data.scripts.every((s) => prevIds.has(s.id))) {
            setLoadMoreExhausted(true);
          }
          setLoadedStatusScripts((prev) => appendUniqueById(prev, data.scripts));
          setStatusFilteredCount(data.filteredCount);
        })
        .catch((err: unknown) => {
          if (controller.signal.aborted) return;
          setStatusError(err instanceof Error ? err.message : String(err));
        })
        .finally(() => {
          if (!controller.signal.aborted) setLoadingMore(false);
        });
    } else {
      setError(null);
      const prevIds = new Set(loadedRunlistScripts.map((s) => s.id));
      fetchValidatedJson(
        API_ROUTES.runlist({
          search: debouncedSearch || undefined,
          registry: registryFilter !== "__all__" ? registryFilter : undefined,
          offset: loadedRunlistScripts.length,
          limit: RUNLIST_PAGE_SIZE,
        }),
        UiRunlistSchema,
        controller.signal
      )
        .then((data) => {
          if (data.scripts.length === 0 || data.scripts.every((s) => prevIds.has(s.id))) {
            setLoadMoreExhausted(true);
          }
          setRunlist(data);
          setLoadedRunlistScripts((prev) => appendUniqueById(prev, data.scripts));
        })
        .catch((err: unknown) => {
          if (controller.signal.aborted) return;
          setError(err instanceof Error ? err.message : String(err));
        })
        .finally(() => {
          if (!controller.signal.aborted) setLoadingMore(false);
        });
    }
  }, [
    loading,
    loadingMore,
    statusLoading,
    hasMore,
    hasLiveStatus,
    debouncedSearch,
    registryFilter,
    effectiveStatusFilter,
    loadedStatusScripts,
    loadedRunlistScripts,
  ]);

  useEffect(() => {
    const sentinel = sentinelRef.current;
    if (!sentinel || !hasMore || hasLoadError) return;

    const observer = new IntersectionObserver(
      (entries) => {
        if (entries.some((entry) => entry.isIntersecting)) {
          loadMore();
        }
      },
      {
        root: listContainerRef.current,
        rootMargin: "160px",
      }
    );

    observer.observe(sentinel);
    return () => observer.disconnect();
  }, [hasMore, hasLoadError, loadMore]);

  const registryCounts = useMemo<[string, number][]>(() => {
    const countsRecord = migrationStatus?.registryCounts ?? runlist?.registryCounts;
    if (countsRecord) {
      return Object.entries(countsRecord).sort((a, b) => a[0].localeCompare(b[0]));
    }
    const source = hasLiveStatus ? loadedStatusScripts : loadedRunlistScripts;
    const counts = new Map<string, number>();
    for (const s of source) {
      counts.set(s.registryName, (counts.get(s.registryName) ?? 0) + 1);
    }
    return Array.from(counts.entries()).sort((a, b) => a[0].localeCompare(b[0]));
  }, [migrationStatus, runlist, hasLiveStatus, loadedStatusScripts, loadedRunlistScripts]);

  const rows: RunlistRow[] = useMemo(() => {
    if (hasLiveStatus) {
      return loadedStatusScripts.map((s) => ({
        order: s.order,
        id: s.id,
        registryName: s.registryName,
        scriptName: s.scriptName,
        isOverridden: s.isOverridden,
        hasUndoSql: s.hasUndoSql,
        live: s,
      }));
    }
    return loadedRunlistScripts;
  }, [hasLiveStatus, loadedStatusScripts, loadedRunlistScripts]);

  const activeScript: RunlistRow | null = useMemo(() => {
    if (selectedId) {
      const match = rows.find((s) => s.id === selectedId);
      if (match) return match;
    }
    return rows[0] ?? null;
  }, [rows, selectedId]);

  const [fetchedChecksum, setFetchedChecksum] = useState<{ id: string; sha256: string | null } | null>(null);
  const liveChecksum = activeScript?.live?.currentChecksumSha256 ?? null;

  useEffect(() => {
    if (!activeScript || liveChecksum) {
      return;
    }

    const controller = new AbortController();
    const targetId = activeScript.id;
    fetchValidatedJson(API_ROUTES.runlistSqlMeta(targetId), UiSqlMetaSchema, controller.signal)
      .then((meta) => {
        if (!controller.signal.aborted) {
          setFetchedChecksum({ id: targetId, sha256: meta.checksumSha256 ?? null });
        }
      })
      .catch(() => {
        if (!controller.signal.aborted) {
          setFetchedChecksum({ id: targetId, sha256: null });
        }
      });

    return () => controller.abort();
  }, [activeScript, liveChecksum]);

  const activeChecksum =
    liveChecksum ?? (activeScript && fetchedChecksum?.id === activeScript.id ? fetchedChecksum.sha256 : null);

  const effectiveDetailTab: "up" | "undo" | "ddl" =
    detailTab === "undo" && !activeScript?.hasUndoSql ? "up" : detailTab;

  if (loading && !runlist && !migrationStatus) {
    return (
      <div className="h-64 flex items-center justify-center gap-2 text-xs text-muted-foreground">
        <Loader2 className="w-4 h-4 animate-spin" />
        Loading runlist...
      </div>
    );
  }

  if (error || runlist?.error) {
    return (
      <div className="p-4 sm:p-6 max-w-3xl mx-auto">
        <Card className="border-amber-500/40 bg-amber-500/5">
          <CardContent className="flex items-start gap-3">
            <AlertTriangle className="w-5 h-5 text-amber-500 shrink-0 mt-0.5" />
            <div className="text-xs space-y-1">
              <div className="font-semibold text-amber-600 dark:text-amber-400">Runlist Error</div>
              <p className="text-muted-foreground">{error ?? runlist?.error}</p>
            </div>
          </CardContent>
        </Card>
      </div>
    );
  }

  const totalScriptCount = hasLiveStatus
    ? (migrationStatus.totalCount || migrationStatus.appliedCount + migrationStatus.pendingCount)
    : (runlist?.totalCount || loadedRunlistScripts.length);

  return (
    <div className="flex flex-col lg:flex-row lg:h-[calc(100vh-6.75rem)] lg:overflow-hidden">
      {/* Left Script List */}
      <aside className="w-full lg:w-96 shrink-0 border-b lg:border-b-0 lg:border-r border-border bg-muted/20 flex flex-col">
        <div className="p-3 border-b border-border space-y-2">
          <div className="flex items-center justify-between gap-2 text-xs">
            <span className="font-semibold">Execution Order</span>
            <div className="flex items-center gap-2">
              <span className="text-[11px] font-mono text-muted-foreground tabular-nums">
                {filteredTotalCount === totalScriptCount
                  ? `${totalScriptCount} scripts`
                  : `${filteredTotalCount} / ${totalScriptCount} scripts`}
              </span>
              <Button
                size="sm"
                variant={migrationStatus ? "outline" : "default"}
                disabled={statusLoading}
                onClick={checkLiveStatus}
                className="h-7 px-2 text-[11px]"
              >
                {statusLoading ? (
                  <Loader2 className="w-3 h-3 animate-spin" />
                ) : migrationStatus ? (
                  <RefreshCw className="w-3 h-3" />
                ) : (
                  <Database className="w-3 h-3" />
                )}
                {statusLoading ? "Checking..." : migrationStatus ? "Refresh Status" : "Check Live Status"}
              </Button>
            </div>
          </div>

          {statusError && (
            <div className="rounded-md border border-rose-500/30 bg-rose-500/10 px-2.5 py-1.5 text-[11px] text-rose-700 dark:text-rose-300">
              {statusError}
            </div>
          )}

          {migrationStatus && (
            <div className="flex flex-wrap items-center gap-1">
              {(
                [
                  { id: "all", label: `All (${totalScriptCount})` },
                  { id: "pending", label: `Pending (${migrationStatus.pendingCount})` },
                  { id: "applied", label: `Applied (${migrationStatus.appliedCount})` },
                  ...(migrationStatus.checksumMismatchCount > 0
                    ? [{ id: "mismatch" as const, label: `Mismatched (${migrationStatus.checksumMismatchCount})` }]
                    : []),
                ] as const
              ).map((pill) => (
                <button
                  key={pill.id}
                  onClick={() => setStatusFilter(pill.id)}
                  className={`px-2 py-0.5 rounded-full text-[11px] font-medium border transition cursor-pointer ${
                    effectiveStatusFilter === pill.id
                      ? "bg-primary text-primary-foreground border-primary"
                      : "bg-background text-muted-foreground border-border hover:text-foreground"
                  }`}
                >
                  {pill.label}
                </button>
              ))}
            </div>
          )}
          {(registryCounts.length > 1 || registryFilter !== "__all__") && (
            <Combobox
              value={registryFilter}
              onValueChange={setRegistryFilter}
              options={[
                { value: "__all__", label: `All registries (${totalScriptCount})` },
                ...registryCounts.map(([name, count]) => ({
                  value: name,
                  label: `${name} (${count})`,
                })),
              ]}
              icon={<Filter className="w-3.5 h-3.5" />}
              searchPlaceholder="Search registries..."
              emptyText="No matching registry."
              ariaLabel="Filter by registry"
              className="w-full"
            />
          )}
          <div className="relative">
            <Search className="w-3.5 h-3.5 text-muted-foreground absolute left-2.5 top-2.5" />
            <Input
              value={search}
              onChange={(e) => setSearch(e.target.value)}
              placeholder="Filter by script, registry, or UUID..."
              className="pl-8"
            />
          </div>
        </div>

        <div ref={listContainerRef} className="flex-1 max-h-64 lg:max-h-none overflow-y-auto divide-y divide-border/70">
          {loading && rows.length === 0 ? (
            <div className="p-6 flex items-center justify-center gap-2 text-xs text-muted-foreground">
              <Loader2 className="w-3.5 h-3.5 animate-spin" />
              Loading scripts...
            </div>
          ) : rows.length === 0 ? (
            <div className="p-6 text-center text-xs text-muted-foreground">No migration scripts found.</div>
          ) : (
            <>
              {rows.map((s) => {
                const isActive = activeScript?.id === s.id;
                const live = s.live;
              return (
                <button
                  key={s.id}
                  onClick={() => setSelectedId(s.id)}
                  className={`w-full text-left px-4 py-3 transition cursor-pointer ${
                    isActive
                      ? "bg-accent border-l-2 border-l-primary"
                      : "hover:bg-accent/50"
                  }`}
                >
                  <div className="flex items-center justify-between gap-2">
                    <span className="inline-flex items-center px-2 py-0.5 text-[11px] font-mono font-semibold tabular-nums rounded-full border bg-indigo-500/15 text-indigo-700 dark:text-indigo-300 border-indigo-500/30">
                      #{s.order}
                    </span>
                    <div className="flex items-center flex-wrap justify-end gap-1.5">
                      {live && (
                        live.hasChecksumMismatch ? (
                          <Badge variant="destructive" className="gap-1">
                            <AlertTriangle className="w-2.5 h-2.5" />
                            Checksum Mismatch
                          </Badge>
                        ) : live.isApplied ? (
                          <Badge variant="success" className="gap-1">
                            <CheckCircle2 className="w-2.5 h-2.5" />
                            Applied
                          </Badge>
                        ) : (
                          <Badge variant="warning" className="gap-1">
                            <Clock className="w-2.5 h-2.5" />
                            Pending
                          </Badge>
                        )
                      )}
                      <span
                        className={`inline-flex items-center px-2 py-0.5 text-[11px] font-medium rounded-full border ${registryPillClass(s.registryName)}`}
                      >
                        {s.registryName}
                      </span>
                      {s.isOverridden && <Badge variant="warning">override</Badge>}
                    </div>
                  </div>
                  <div className="mt-1 text-xs font-mono font-medium break-all whitespace-normal leading-snug text-foreground">
                    {s.scriptName}
                  </div>
                  <div className="mt-0.5 text-[11px] font-mono text-muted-foreground break-all whitespace-normal">{s.id}</div>
                </button>
              );
              })}
              <div ref={sentinelRef} className="px-4 py-2.5 text-center text-[11px] text-muted-foreground">
                {loadingMore ? (
                  <span className="inline-flex items-center gap-1.5">
                    <Loader2 className="w-3 h-3 animate-spin" />
                    Loading more scripts...
                  </span>
                ) : hasMore ? (
                  <button
                    type="button"
                    onClick={loadMore}
                    className="text-primary hover:underline cursor-pointer"
                  >
                    Showing {rows.length} of {filteredTotalCount} (load more)
                  </button>
                ) : filteredTotalCount > RUNLIST_PAGE_SIZE ? (
                  <span>All {filteredTotalCount} scripts loaded</span>
                ) : null}
              </div>
            </>
          )}
        </div>
      </aside>

      {/* Right SQL Viewer */}
      <main className="flex-1 min-w-0 flex flex-col overflow-hidden bg-background">
        {!activeScript ? (
          <div className="flex-1 flex items-center justify-center text-xs text-muted-foreground p-6">
            Select a migration script to inspect its SQL.
          </div>
        ) : (
          <>
            <div className="px-4 sm:px-5 py-3 border-b border-border bg-card flex flex-wrap items-center justify-between gap-3">
              <div className="min-w-0">
                <div className="flex items-center flex-wrap gap-2 text-xs font-mono font-semibold min-w-0">
                  <FileCode2 className="w-4 h-4 text-sky-600 dark:text-sky-400 shrink-0" />
                  <span className="inline-flex items-center px-2 py-0.5 text-[11px] font-mono font-semibold tabular-nums rounded-full border bg-indigo-500/15 text-indigo-700 dark:text-indigo-300 border-indigo-500/30">
                    #{activeScript.order}
                  </span>
                  <span
                    className={`inline-flex items-center px-2 py-0.5 text-[11px] font-sans font-medium rounded-full border ${registryPillClass(activeScript.registryName)}`}
                  >
                    {activeScript.registryName}
                  </span>
                  <span className="break-all whitespace-normal leading-snug">
                    {activeScript.scriptName}
                  </span>
                </div>
                <div className="flex items-center flex-wrap gap-2 text-[11px] font-mono text-muted-foreground mt-1">
                  <span>{activeScript.id}</span>
                  {(() => {
                    const activeLive = activeScript.live;
                    if (!activeLive) return null;
                    if (activeLive.hasChecksumMismatch) {
                      return (
                        <Badge variant="destructive" className="font-sans">
                          Checksum Mismatch{activeLive.appliedAt ? ` · Applied ${formatLocalTimestamp(activeLive.appliedAt)}` : ""}
                        </Badge>
                      );
                    }
                    if (activeLive.isApplied) {
                      return (
                        <Badge variant="success" className="font-sans">
                          Applied{activeLive.appliedAt ? ` ${formatLocalTimestamp(activeLive.appliedAt)}` : ""}
                        </Badge>
                      );
                    }
                    return (
                      <Badge variant="warning" className="font-sans">
                        Pending
                      </Badge>
                    );
                  })()}
                  {activeChecksum && (
                    <span className="inline-flex items-center gap-1.5" title={`SHA-256: ${activeChecksum}`}>
                      <span className="text-[11px] font-mono text-muted-foreground">
                        sha256:{activeChecksum.slice(0, 12)}...
                      </span>
                      <CopyInlineButton text={activeChecksum} label="Copy SHA-256" />
                    </span>
                  )}
                </div>
              </div>
            </div>
            {activeScript.live?.hasChecksumMismatch && (
              <div className="px-4 sm:px-5 py-2.5 border-b border-destructive/30 bg-destructive/10 text-xs space-y-1.5">
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <span className="font-medium text-destructive inline-flex items-center gap-1.5">
                    <AlertTriangle className="w-3.5 h-3.5 shrink-0" />
                    Applied script checksum mismatch
                  </span>
                  {activeScript.live.updateChecksumSql && (
                    <CopyInlineButton text={activeScript.live.updateChecksumSql} label="Copy UPDATE SQL" />
                  )}
                </div>
                <div className="grid grid-cols-1 sm:grid-cols-2 gap-1.5 font-mono text-[11px]">
                  <div className="truncate" title={activeScript.live.storedChecksumSha256 ?? ""}>
                    <span className="text-muted-foreground font-sans mr-1">DB Hash:</span>
                    <span>{activeScript.live.storedChecksumSha256 ?? "-"}</span>
                  </div>
                  <div className="truncate" title={activeScript.live.currentChecksumSha256 ?? ""}>
                    <span className="text-muted-foreground font-sans mr-1">Disk Hash:</span>
                    <span>{activeScript.live.currentChecksumSha256 ?? "-"}</span>
                  </div>
                </div>
              </div>
            )}
            <div className="px-4 sm:px-5 py-2 border-b border-border bg-muted/20">
              <div className="inline-flex max-w-full overflow-x-auto items-center rounded-md bg-muted p-0.5 border border-border">
                <button
                  type="button"
                  onClick={() => setDetailTab("up")}
                  className={`px-2.5 py-1 rounded text-xs font-medium transition cursor-pointer whitespace-nowrap shrink-0 ${
                    effectiveDetailTab === "up"
                      ? "bg-background text-foreground shadow-xs"
                      : "text-muted-foreground hover:text-foreground"
                  }`}
                >
                  Up SQL
                </button>
                <button
                  type="button"
                  disabled={!activeScript.hasUndoSql}
                  onClick={() => setDetailTab("undo")}
                  title={
                    activeScript.hasUndoSql
                      ? "View companion .undo.sql rollback script"
                      : "No .undo.sql file for this script"
                  }
                  className={`px-2.5 py-1 rounded text-xs font-medium transition whitespace-nowrap shrink-0 ${
                    !activeScript.hasUndoSql
                      ? "text-muted-foreground/40 cursor-not-allowed"
                      : effectiveDetailTab === "undo"
                        ? "bg-background text-foreground shadow-xs cursor-pointer"
                        : "text-muted-foreground hover:text-foreground cursor-pointer"
                  }`}
                >
                  Undo SQL
                </button>
                <button
                  type="button"
                  onClick={() => setDetailTab("ddl")}
                  className={`px-2.5 py-1 rounded text-xs font-medium transition cursor-pointer whitespace-nowrap shrink-0 ${
                    effectiveDetailTab === "ddl"
                      ? "bg-background text-foreground shadow-xs"
                      : "text-muted-foreground hover:text-foreground"
                  }`}
                >
                  DDL Operations
                </button>
              </div>
            </div>

            {effectiveDetailTab === "ddl" ? (
              <RunlistDdlPanel scriptId={activeScript.id} fullHeight />
            ) : (
              <div className="flex-1 overflow-auto">
                <ChunkedSqlViewer
                  cacheKey={`${activeScript.id}:${effectiveDetailTab}`}
                  chunkUrl={(offset, lines) =>
                    effectiveDetailTab === "undo"
                      ? API_ROUTES.runlistUndoSqlChunk(activeScript.id, offset, lines)
                      : API_ROUTES.runlistSqlChunk(activeScript.id, offset, lines)
                  }
                  rawUrl={
                    effectiveDetailTab === "undo"
                      ? API_ROUTES.runlistUndoSqlRaw(activeScript.id)
                      : API_ROUTES.runlistSqlRaw(activeScript.id)
                  }
                  searchUrl={(query, fromLine, maxMatches) =>
                    effectiveDetailTab === "undo"
                      ? API_ROUTES.runlistUndoSqlSearch(activeScript.id, query, fromLine, maxMatches)
                      : API_ROUTES.runlistSqlSearch(activeScript.id, query, fromLine, maxMatches)
                  }
                />
              </div>
            )}
          </>
        )}
      </main>
    </div>
  );
}

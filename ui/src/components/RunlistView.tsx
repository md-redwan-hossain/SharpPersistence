import { useEffect, useMemo, useState } from "react";
import { AlertTriangle, FileCode2, Filter, Loader2, Search } from "lucide-react";
import { API_ROUTES } from "../lib/apiRoutes";
import {
  fetchValidatedJson,
  UiRunlistSchema,
  type UiRunlist,
  type UiRunlistScript,
} from "../schemas/apiSchemas";
import { Badge } from "./ui/badge";
import { Card, CardContent } from "./ui/card";
import { Input } from "./ui/input";
import { SqlCodeBlock } from "./ui/sql-code-block";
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

export function RunlistView() {
  const [runlist, setRunlist] = useState<UiRunlist | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [search, setSearch] = useState("");
  const [registryFilter, setRegistryFilter] = useState<string>("__all__");
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [sqlCache, setSqlCache] = useState<Record<string, string>>({});
  const [sqlError, setSqlError] = useState<string | null>(null);
  const [loadingSql, setLoadingSql] = useState(false);

  useEffect(() => {
    const controller = new AbortController();
    setLoading(true);
    fetchValidatedJson(API_ROUTES.runlist, UiRunlistSchema, controller.signal)
      .then((data) => {
        setRunlist(data);
        setSelectedId((prev) => prev ?? data.scripts[0]?.id ?? null);
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted) return;
        setError(err instanceof Error ? err.message : String(err));
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });

    return () => controller.abort();
  }, []);

  const registryCounts = useMemo(() => {
    const counts = new Map<string, number>();
    if (!runlist) return [];
    for (const s of runlist.scripts) {
      counts.set(s.registryName, (counts.get(s.registryName) ?? 0) + 1);
    }
    return Array.from(counts.entries()).sort((a, b) => a[0].localeCompare(b[0]));
  }, [runlist]);

  const filtered = useMemo(() => {
    if (!runlist) return [];
    const q = search.trim().toLowerCase();
    return runlist.scripts.filter((s) => {
      if (registryFilter !== "__all__" && s.registryName !== registryFilter) {
        return false;
      }
      if (!q) return true;
      return (
        s.scriptName.toLowerCase().includes(q) ||
        s.registryName.toLowerCase().includes(q) ||
        s.id.toLowerCase().includes(q)
      );
    });
  }, [runlist, search, registryFilter]);

  const activeScript: UiRunlistScript | null = useMemo(() => {
    if (!runlist) return null;
    if (selectedId) {
      const matchInFiltered = filtered.find((s) => s.id === selectedId);
      if (matchInFiltered) return matchInFiltered;
      if (registryFilter === "__all__" && !search.trim()) {
        const match = runlist.scripts.find((s) => s.id === selectedId);
        if (match) return match;
      }
    }
    return filtered[0] ?? runlist.scripts[0] ?? null;
  }, [runlist, filtered, selectedId, registryFilter, search]);

  useEffect(() => {
    setSqlError(null);
    if (!activeScript || sqlCache[activeScript.id] !== undefined) {
      setLoadingSql(false);
      return;
    }

    const controller = new AbortController();
    setLoadingSql(true);
    fetch(API_ROUTES.runlistSql(activeScript.id), { signal: controller.signal })
      .then(async (res) => {
        if (!res.ok) {
          throw new Error(`HTTP ${res.status}`);
        }
        return res.text();
      })
      .then((text) => setSqlCache((prev) => ({ ...prev, [activeScript.id]: text })))
      .catch(() => {
        if (!controller.signal.aborted) {
          setSqlError("-- Failed to load SQL script");
        }
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoadingSql(false);
      });

    return () => controller.abort();
  }, [activeScript, sqlCache]);

  const activeSql = activeScript ? sqlCache[activeScript.id] ?? sqlError ?? "" : "";

  if (loading) {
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

  return (
    <div className="flex flex-col lg:flex-row lg:h-[calc(100vh-6.75rem)] lg:overflow-hidden">
      {/* Left Script List */}
      <aside className="w-full lg:w-96 shrink-0 border-b lg:border-b-0 lg:border-r border-border bg-muted/20 flex flex-col max-h-72 lg:max-h-none">
        <div className="p-3 border-b border-border space-y-2">
          <div className="flex items-center justify-between text-xs">
            <span className="font-semibold">Execution Order</span>
            <span className="text-[11px] font-mono text-muted-foreground tabular-nums">
              {filtered.length === (runlist?.scripts.length ?? 0)
                ? `${runlist?.scripts.length ?? 0} scripts`
                : `${filtered.length} / ${runlist?.scripts.length ?? 0} scripts`}
            </span>
          </div>
          {registryCounts.length > 1 && (
            <div className="relative">
              <Filter className="w-3.5 h-3.5 text-muted-foreground absolute left-2.5 top-2.5 pointer-events-none" />
              <select
                aria-label="Filter by registry"
                value={registryFilter}
                onChange={(e) => setRegistryFilter(e.target.value)}
                className="w-full h-8 pl-8 pr-2.5 rounded-md border border-input bg-background text-xs text-foreground focus:outline-none focus:ring-1 focus:ring-ring"
              >
                <option value="__all__">All registries ({runlist?.scripts.length ?? 0})</option>
                {registryCounts.map(([name, count]) => (
                  <option key={name} value={name}>
                    {name} ({count})
                  </option>
                ))}
              </select>
            </div>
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

        <div className="flex-1 overflow-y-auto divide-y divide-border/70">
          {filtered.length === 0 ? (
            <div className="p-6 text-center text-xs text-muted-foreground">No migration scripts found.</div>
          ) : (
            filtered.map((s) => {
              const isActive = activeScript?.id === s.id;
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
                    <div className="flex items-center gap-1.5">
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
            })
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
                <div className="text-[11px] font-mono text-muted-foreground mt-1">
                  {activeScript.id}
                </div>
              </div>
            </div>
            <RunlistDdlPanel scriptId={activeScript.id} />
            <div className="flex-1 overflow-auto">
              {loadingSql ? (
                <div className="p-4 flex items-center gap-2 text-xs text-muted-foreground">
                  <Loader2 className="w-3.5 h-3.5 animate-spin" />
                  Loading SQL...
                </div>
              ) : (
                <SqlCodeBlock code={activeSql} />
              )}
            </div>
          </>
        )}
      </main>
    </div>
  );
}

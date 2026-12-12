import { useEffect, useRef, useState } from "react";
import { Code2, Loader2, RefreshCw, X } from "lucide-react";
import { API_ROUTES } from "../lib/apiRoutes";
import {
  fetchValidatedJson,
  postValidatedJson,
  UiDdlCheckResultSchema,
  UiScriptDdlsSchema,
  UiScriptLiveCheckSchema,
  type UiDdlCheckResult,
  type UiDdlStatement,
} from "../schemas/apiSchemas";
import { Badge } from "./ui/badge";
import { Button } from "./ui/button";
import { SqlCodeBlock } from "./ui/sql-code-block";

interface Props {
  scriptId: string;
  ddlsUrl?: string;
  checkLiveUrl?: string;
  showHistoryBadge?: boolean;
  fullHeight?: boolean;
}

function getDdlStatusBadge(
  action: string,
  res: UiDdlCheckResult
): { label: string; className: string } {
  if (res.error) {
    return {
      label: "Check Failed",
      className: "bg-rose-500/12 text-rose-700 dark:text-rose-300 border-rose-500/25",
    };
  }

  const normalized = action.trim().toUpperCase();
  const applied = res.passed;
  const className = applied
    ? "bg-emerald-500/12 text-emerald-700 dark:text-emerald-300 border-emerald-500/25"
    : "bg-amber-500/12 text-amber-700 dark:text-amber-300 border-amber-500/25";

  switch (normalized) {
    case "CREATE":
      return { label: applied ? "Already Created" : "Not Created", className };
    case "ADD":
      return { label: applied ? "Already Added" : "Not Added", className };
    case "DROP":
      return { label: applied ? "Already Dropped" : "Still Exists", className };
    case "RENAME":
      return { label: applied ? "Already Renamed" : "Not Renamed", className };
    case "ALTER":
    case "MODIFY":
    default:
      return { label: applied ? "Already Applied" : "Not Applied", className };
  }
}

const DDL_PAGE_SIZE = 100;

export function RunlistDdlPanel({
  scriptId,
  ddlsUrl,
  checkLiveUrl,
  showHistoryBadge = true,
  fullHeight = false,
}: Props) {
  const [ddlOffset, setDdlOffset] = useState(0);
  const resolvedDdlsUrl = ddlsUrl
    ? `${ddlsUrl}${ddlsUrl.includes("?") ? "&" : "?"}offset=${ddlOffset}&limit=${DDL_PAGE_SIZE}`
    : API_ROUTES.runlistDdls(scriptId, { offset: ddlOffset, limit: DDL_PAGE_SIZE });
  const resolvedCheckLiveUrl = checkLiveUrl ?? API_ROUTES.runlistCheckLive(scriptId);
  const [ddlCache, setDdlCache] = useState<
    Record<string, { statements: UiDdlStatement[]; totalCount: number }>
  >({});
  const [results, setResults] = useState<Record<number, UiDdlCheckResult>>({});
  const [checkingRow, setCheckingRow] = useState<Record<number, boolean>>({});
  const [checkingAll, setCheckingAll] = useState(false);
  const [ddlError, setDdlError] = useState<string | null>(null);
  const [allError, setAllError] = useState<string | null>(null);
  const [historyStatus, setHistoryStatus] = useState<boolean | null>(null);
  const [elapsedMs, setElapsedMs] = useState<number | null>(null);
  const [modalStmt, setModalStmt] = useState<UiDdlStatement | null>(null);
  const activeScriptRef = useRef(scriptId);
  const checkOneAbortsRef = useRef<Map<number, AbortController>>(new Map());
  const checkAllAbortRef = useRef<AbortController | null>(null);

  const cacheKey = `${scriptId}::${ddlOffset}`;
  const cachedPage = ddlCache[cacheKey];
  const statements = cachedPage?.statements ?? [];
  const totalDdlCount = cachedPage?.totalCount ?? statements.length;

  useEffect(() => {
    activeScriptRef.current = scriptId;
    for (const c of checkOneAbortsRef.current.values()) c.abort();
    checkOneAbortsRef.current.clear();
    checkAllAbortRef.current?.abort();
    setDdlOffset(0);
    setResults({});
    setCheckingRow({});
    setCheckingAll(false);
    setDdlError(null);
    setAllError(null);
    setHistoryStatus(null);
    setElapsedMs(null);
    setModalStmt(null);
    return () => {
      for (const c of checkOneAbortsRef.current.values()) c.abort();
      checkOneAbortsRef.current.clear();
      checkAllAbortRef.current?.abort();
    };
  }, [scriptId]);

  const hasCachedDdls = cachedPage !== undefined;

  useEffect(() => {
    if (hasCachedDdls) return;

    const controller = new AbortController();
    fetchValidatedJson(resolvedDdlsUrl, UiScriptDdlsSchema, controller.signal)
      .then((data) => {
        if (controller.signal.aborted) return;
        setDdlCache((prev) => ({
          ...prev,
          [cacheKey]: {
            statements: data.statements,
            totalCount: data.totalCount || data.statements.length,
          },
        }));
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted) return;
        setDdlError(err instanceof Error ? err.message : String(err));
      });

    return () => controller.abort();
  }, [cacheKey, hasCachedDdls, resolvedDdlsUrl]);

  useEffect(() => {
    if (!modalStmt) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") setModalStmt(null);
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [modalStmt]);

  const handleCheckOne = async (stmt: UiDdlStatement) => {
    const targetScriptId = scriptId;
    checkOneAbortsRef.current.get(stmt.index)?.abort();
    const controller = new AbortController();
    checkOneAbortsRef.current.set(stmt.index, controller);

    setCheckingRow((prev) => ({ ...prev, [stmt.index]: true }));
    setAllError(null);
    try {
      const res = await postValidatedJson(
        API_ROUTES.ddlCheckLive,
        {
          action: stmt.action,
          objectType: stmt.objectType,
          schema: stmt.schema,
          tableName: stmt.tableName,
          objectName: stmt.objectName,
          target: stmt.target,
        },
        UiDdlCheckResultSchema,
        controller.signal
      );
      if (controller.signal.aborted || activeScriptRef.current !== targetScriptId) return;
      setResults((prev) => ({ ...prev, [stmt.index]: res }));
    } catch (err: unknown) {
      if (controller.signal.aborted || activeScriptRef.current !== targetScriptId) return;
      const msg = err instanceof Error ? err.message : String(err);
      setResults((prev) => ({
        ...prev,
        [stmt.index]: { index: stmt.index, target: stmt.target, passed: false, existsInDb: false, detail: msg, error: msg },
      }));
    } finally {
      if (checkOneAbortsRef.current.get(stmt.index) === controller) {
        checkOneAbortsRef.current.delete(stmt.index);
      }
      if (activeScriptRef.current === targetScriptId) {
        setCheckingRow((prev) => ({ ...prev, [stmt.index]: false }));
      }
    }
  };

  const handleCheckAll = async () => {
    const targetScriptId = scriptId;
    for (const c of checkOneAbortsRef.current.values()) c.abort();
    checkOneAbortsRef.current.clear();
    checkAllAbortRef.current?.abort();
    const controller = new AbortController();
    checkAllAbortRef.current = controller;

    setCheckingAll(true);
    setAllError(null);
    try {
      const data = await fetchValidatedJson(
        resolvedCheckLiveUrl,
        UiScriptLiveCheckSchema,
        controller.signal
      );
      if (controller.signal.aborted || activeScriptRef.current !== targetScriptId) return;
      setElapsedMs(data.elapsedMs);
      setHistoryStatus(data.isAppliedInHistory);
      if (!data.connected || data.error) {
        setAllError(data.error ?? "Could not connect to database.");
        return;
      }
      const next: Record<number, UiDdlCheckResult> = {};
      for (const r of data.results) {
        if (r.index !== null) next[r.index] = r;
      }
      setResults(next);
    } catch (err: unknown) {
      if (controller.signal.aborted || activeScriptRef.current !== targetScriptId) return;
      setAllError(err instanceof Error ? err.message : String(err));
    } finally {
      if (!controller.signal.aborted && activeScriptRef.current === targetScriptId) {
        setCheckingAll(false);
      }
    }
  };

  if (ddlError) {
    return (
      <div className="px-4 sm:px-5 py-2 text-xs text-rose-600 dark:text-rose-400 bg-rose-500/5 border-b border-rose-500/20">
        Failed to parse DDL statements: {ddlError}
      </div>
    );
  }

  if (statements.length === 0) {
    if (!fullHeight) return null;
    if (!hasCachedDdls) {
      return (
        <div className="p-6 flex items-center gap-2 text-xs text-muted-foreground">
          <Loader2 className="w-3.5 h-3.5 animate-spin" />
          Parsing DDL operations...
        </div>
      );
    }
    return (
      <div className="p-6 text-center text-xs text-muted-foreground">
        No DDL operations found in this script.
      </div>
    );
  }

  return (
    <>
      <div className={fullHeight ? "flex flex-col flex-1 min-h-0 bg-muted/10" : "border-b border-border bg-muted/20"}>
        <div className="px-4 sm:px-5 py-2.5 flex flex-wrap items-center justify-between gap-2 border-b border-border/70">
          <div className="flex items-center gap-2 text-xs font-semibold">
            <span>DDL Operations ({totalDdlCount})</span>
            {showHistoryBadge && historyStatus !== null && (
              <Badge variant={historyStatus ? "success" : "warning"}>
                {historyStatus ? "In history" : "Not in history"}
              </Badge>
            )}
            {elapsedMs !== null && (
              <span className="text-[11px] font-mono font-normal text-muted-foreground">{elapsedMs} ms</span>
            )}
          </div>
          <Button variant="outline" size="sm" disabled={checkingAll} onClick={handleCheckAll}>
            <RefreshCw className={`w-3.5 h-3.5 ${checkingAll ? "animate-spin" : ""}`} />
            Check All
          </Button>
        </div>

        {allError && (
          <div className="px-4 sm:px-5 py-2 text-xs text-rose-600 dark:text-rose-400 bg-rose-500/5 border-b border-rose-500/20">
            {allError}
          </div>
        )}

        <div className={fullHeight ? "flex-1 overflow-y-auto divide-y divide-border/60" : "max-h-56 overflow-y-auto divide-y divide-border/60"}>
          {statements.map((stmt) => {
            const res = results[stmt.index];
            const busy = Boolean(checkingRow[stmt.index]) || checkingAll;
            return (
              <div key={stmt.index} className="px-4 sm:px-5 py-2 flex flex-wrap items-center justify-between gap-2 text-xs">
                <div className="flex items-center gap-2 min-w-0">
                  <Badge variant={stmt.action === "DROP" ? "destructive" : "success"} className="w-16 justify-center shrink-0">
                    {stmt.action}
                  </Badge>
                  <Badge variant="outline" className="shrink-0">
                    {stmt.objectType}
                  </Badge>
                  <span className="font-mono font-medium truncate text-foreground">{stmt.target}</span>
                </div>

                <div className="flex items-center gap-2 shrink-0">
                  {res && (() => {
                    const status = getDdlStatusBadge(stmt.action, res);
                    return (
                      <span
                        title={res.error ?? res.detail}
                        className={`inline-flex items-center px-2 py-0.5 text-[11px] font-medium rounded-full border whitespace-nowrap ${status.className}`}
                      >
                        {status.label}
                      </span>
                    );
                  })()}
                  <Button variant="ghost" size="sm" onClick={() => setModalStmt(stmt)}>
                    <Code2 className="w-3.5 h-3.5" />
                    SQL
                  </Button>
                  <Button variant="outline" size="sm" disabled={busy} onClick={() => handleCheckOne(stmt)}>
                    {busy ? <Loader2 className="w-3.5 h-3.5 animate-spin" /> : "Check"}
                  </Button>
                </div>
              </div>
            );
          })}
        </div>
        {totalDdlCount > DDL_PAGE_SIZE && (
          <div className="px-4 py-2 border-t border-border bg-card flex items-center justify-between text-xs text-muted-foreground shrink-0">
            <span>
              Showing {ddlOffset + 1}-{Math.min(ddlOffset + statements.length, totalDdlCount)} of {totalDdlCount} DDL statements
            </span>
            <div className="flex items-center gap-1.5">
              <Button
                variant="outline"
                size="sm"
                className="h-7 px-2 text-xs"
                disabled={ddlOffset === 0}
                onClick={() => setDdlOffset((prev) => Math.max(0, prev - DDL_PAGE_SIZE))}
              >
                Previous
              </Button>
              <Button
                variant="outline"
                size="sm"
                className="h-7 px-2 text-xs"
                disabled={ddlOffset + statements.length >= totalDdlCount}
                onClick={() => setDdlOffset((prev) => prev + DDL_PAGE_SIZE)}
              >
                Next
              </Button>
            </div>
          </div>
        )}
      </div>

      {modalStmt && (
        <div
          className="fixed inset-0 z-50 bg-black/50 flex items-center justify-center p-4"
          onClick={() => setModalStmt(null)}
        >
          <div
            className="bg-card border border-border rounded-lg shadow-xl w-full max-w-3xl max-h-[80vh] flex flex-col overflow-hidden"
            onClick={(e) => e.stopPropagation()}
          >
            <div className="px-4 py-3 border-b border-border flex items-center justify-between gap-2">
              <div className="flex items-center gap-2 text-xs min-w-0">
                <Badge variant={modalStmt.action === "DROP" ? "destructive" : "success"}>{modalStmt.action}</Badge>
                <Badge variant="outline">{modalStmt.objectType}</Badge>
                <span className="font-mono font-semibold truncate">{modalStmt.target}</span>
              </div>
              <Button variant="ghost" size="icon" onClick={() => setModalStmt(null)} aria-label="Close">
                <X className="w-4 h-4" />
              </Button>
            </div>
            <div className="flex-1 overflow-auto">
              <SqlCodeBlock code={modalStmt.sql} maxHeightClass="max-h-[65vh]" />
            </div>
          </div>
        </div>
      )}
    </>
  );
}

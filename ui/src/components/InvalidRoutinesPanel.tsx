import { useEffect, useRef, useState } from "react";
import { AlertTriangle, Check, Copy, Loader2, Search, XCircle } from "lucide-react";
import { API_ROUTES } from "../lib/apiRoutes";
import {
  fetchValidatedJson,
  UiInvalidRoutinePageSchema,
  type UiInvalidRoutinePage,
  type UiInvalidRoutineSummary,
} from "../schemas/apiSchemas";
import { Badge } from "./ui/badge";
import { Button } from "./ui/button";
import { Card, CardHeader, CardTitle } from "./ui/card";
import { Combobox } from "./ui/combobox";
import { PaginationBar } from "./ui/pagination-bar";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "./ui/table";

const DEFAULT_PAGE_SIZE = 50;
const OBJECT_TYPES = ["PROCEDURE", "FUNCTION", "PACKAGE", "PACKAGE BODY", "TRIGGER", "VIEW"] as const;

interface Props {
  summary: UiInvalidRoutineSummary;
}

export function InvalidRoutinesPanel({ summary }: Props) {
  const [page, setPage] = useState<UiInvalidRoutinePage | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [offset, setOffset] = useState(0);
  const [limit, setLimit] = useState(DEFAULT_PAGE_SIZE);
  const [objectType, setObjectType] = useState<string>("ALL");
  const [schema, setSchema] = useState<string>("ALL");
  const [searchInput, setSearchInput] = useState("");
  const [debouncedSearch, setDebouncedSearch] = useState("");
  const [copiedHint, setCopiedHint] = useState<string | null>(null);
  const abortRef = useRef<AbortController | null>(null);

  useEffect(() => {
    setOffset(0);
    setObjectType("ALL");
    setSchema("ALL");
    setSearchInput("");
    setDebouncedSearch("");
  }, [summary]);

  useEffect(() => {
    const timer = window.setTimeout(() => {
      setDebouncedSearch(searchInput.trim());
      setOffset(0);
    }, 300);
    return () => window.clearTimeout(timer);
  }, [searchInput]);

  useEffect(() => {
    abortRef.current?.abort();
    const controller = new AbortController();
    abortRef.current = controller;
    setLoading(true);
    setError(null);

    const url = API_ROUTES.doctorInvalidRoutines({
      offset,
      limit,
      type: objectType,
      search: debouncedSearch,
      schema,
    });

    fetchValidatedJson(url, UiInvalidRoutinePageSchema, controller.signal)
      .then((data) => {
        if (controller.signal.aborted) return;
        setPage(data);
        if (data.error) setError(data.error);
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted) return;
        setError(err instanceof Error ? err.message : String(err));
      })
      .finally(() => {
        if (abortRef.current === controller) setLoading(false);
      });

    return () => controller.abort();
  }, [summary, offset, limit, objectType, debouncedSearch, schema]);

  const handleCopyHint = (hint: string) => {
    if (!navigator.clipboard?.writeText) return;
    void navigator.clipboard.writeText(hint).then(
      () => {
        setCopiedHint(hint);
        window.setTimeout(() => setCopiedHint((cur) => (cur === hint ? null : cur)), 1600);
      },
      () => {},
    );
  };

  const countsByType = page?.countsByType ?? summary.countsByType;
  const scannedSchemas = page?.scannedSchemas ?? summary.scannedSchemas;
  const totalCount = page?.totalCount ?? summary.totalCount;
  const filteredCount = page?.filteredCount ?? summary.totalCount;
  const items = page?.items ?? [];

  return (
    <Card className="overflow-hidden">
      <CardHeader className="flex-col items-stretch gap-3 pb-3 border-b border-border/70">
        <div className="w-full flex flex-wrap items-center justify-between gap-2">
          <div className="flex items-center gap-2">
            <CardTitle>Invalid Oracle Objects ({totalCount.toLocaleString()})</CardTitle>
            {loading && <Loader2 className="w-3.5 h-3.5 animate-spin text-muted-foreground" />}
          </div>
          <div className="flex flex-wrap items-center gap-2">
            {scannedSchemas.length > 1 && (
              <Combobox
                value={schema}
                onValueChange={(v) => {
                  setSchema(v);
                  setOffset(0);
                }}
                options={[
                  { value: "ALL", label: `All Schemas (${scannedSchemas.length})` },
                  ...scannedSchemas.map((s) => ({ value: s, label: s })),
                ]}
                searchPlaceholder="Search schemas..."
                emptyText="No matching schema."
                ariaLabel="Filter by schema"
                className="font-mono min-w-44"
              />
            )}
            <div className="relative">
              <Search className="w-3.5 h-3.5 text-muted-foreground absolute left-2.5 top-1/2 -translate-y-1/2 pointer-events-none" />
              <input
                type="text"
                value={searchInput}
                onChange={(e) => setSearchInput(e.target.value)}
                placeholder="Search object name..."
                className="h-8 w-52 sm:w-64 rounded-md border border-border bg-background pl-8 pr-3 text-xs text-foreground placeholder:text-muted-foreground focus:outline-none focus:ring-1 focus:ring-ring"
              />
            </div>
          </div>
        </div>

        <div className="flex flex-wrap items-center gap-1.5">
          <button
            type="button"
            onClick={() => {
              setObjectType("ALL");
              setOffset(0);
            }}
            className={`inline-flex items-center gap-1.5 px-2.5 py-1 rounded-full text-[11px] font-medium border transition cursor-pointer ${
              objectType === "ALL"
                ? "bg-foreground text-background border-foreground"
                : "bg-muted/50 text-muted-foreground border-border hover:text-foreground hover:bg-muted"
            }`}
          >
            <span>All</span>
            <span className={`text-[10px] ${objectType === "ALL" ? "opacity-80" : "text-muted-foreground"}`}>
              {totalCount.toLocaleString()}
            </span>
          </button>
          {OBJECT_TYPES.map((t) => {
            const count = countsByType[t] ?? 0;
            if (count === 0 && objectType !== t) return null;
            const active = objectType === t;
            return (
              <button
                key={t}
                type="button"
                onClick={() => {
                  setObjectType(t);
                  setOffset(0);
                }}
                className={`inline-flex items-center gap-1.5 px-2.5 py-1 rounded-full text-[11px] font-medium border transition cursor-pointer ${
                  active
                    ? "bg-foreground text-background border-foreground"
                    : "bg-muted/50 text-muted-foreground border-border hover:text-foreground hover:bg-muted"
                }`}
              >
                <span>{t}</span>
                <span className={`text-[10px] ${active ? "opacity-80" : "text-muted-foreground"}`}>
                  {count.toLocaleString()}
                </span>
              </button>
            );
          })}
        </div>
      </CardHeader>

      <div className="p-4 sm:p-5 space-y-3">
        {error && (
          <div className="rounded-md border border-destructive/40 bg-destructive/10 px-3 py-2 text-xs text-destructive">
            {error}
          </div>
        )}

        {!error && items.length === 0 && !loading ? (
          <div className="rounded-lg border border-border/70 p-6 text-center text-xs text-muted-foreground">
            No invalid Oracle objects match the selected filters.
          </div>
        ) : (
          <div className="rounded-lg border border-border/80 overflow-x-auto">
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead className="w-24">Status</TableHead>
                  <TableHead className="w-32">Type</TableHead>
                  <TableHead className="min-w-48">Object</TableHead>
                  <TableHead className="min-w-64">Compilation Error / Reason</TableHead>
                  <TableHead className="w-40 text-right">Recompile</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {items.map((item) => {
                  const qualified =
                    item.isUnqualifiedOwner || !item.owner
                      ? item.objectName
                      : `${item.owner}.${item.objectName}`;
                  const rowKey = `${item.owner}::${item.objectType}::${item.objectName}`;
                  return (
                    <TableRow key={rowKey}>
                      <TableCell className="align-top">
                        {item.hasCompileErrors ? (
                          <Badge variant="destructive" className="gap-1">
                            <XCircle className="w-3 h-3" />
                            Error
                          </Badge>
                        ) : (
                          <Badge variant="warning" className="gap-1">
                            <AlertTriangle className="w-3 h-3" />
                            Stale
                          </Badge>
                        )}
                      </TableCell>
                      <TableCell className="align-top">
                        <Badge variant="secondary" className="font-mono text-[10px]">
                          {item.objectType}
                        </Badge>
                      </TableCell>
                      <TableCell className="align-top font-mono text-xs font-medium text-foreground">
                        {qualified}
                      </TableCell>
                      <TableCell className="align-top text-xs space-y-1">
                        {item.hasCompileErrors ? (
                          <>
                            {item.errors.map((err) => (
                              <div key={err.sequence} className="font-mono text-[11px] leading-snug text-foreground">
                                <span className="text-muted-foreground mr-1.5">
                                  L{err.line}:{err.position}
                                </span>
                                <span>{err.text}</span>
                              </div>
                            ))}
                            {item.hasMoreErrors && (
                              <span className="inline-block text-[10px] text-muted-foreground">
                                (+more errors)
                              </span>
                            )}
                          </>
                        ) : (
                          <span className="text-muted-foreground">
                            INVALID (stale dependency; no recorded compile errors)
                          </span>
                        )}
                      </TableCell>
                      <TableCell className="align-top text-right">
                        <Button
                          size="sm"
                          variant="outline"
                          onClick={() => handleCopyHint(item.compileHint)}
                          title={item.compileHint}
                          className="h-7 px-2 text-[11px] font-mono"
                        >
                          {copiedHint === item.compileHint ? (
                            <Check className="w-3 h-3 text-emerald-500" />
                          ) : (
                            <Copy className="w-3 h-3" />
                          )}
                          {copiedHint === item.compileHint ? "Copied" : "Copy SQL"}
                        </Button>
                      </TableCell>
                    </TableRow>
                  );
                })}
              </TableBody>
            </Table>
          </div>
        )}

        <PaginationBar
          offset={offset}
          limit={limit}
          filteredCount={filteredCount}
          returnedCount={items.length}
          loading={loading}
          onOffsetChange={setOffset}
          onLimitChange={setLimit}
          itemLabel="objects"
        />
      </div>
    </Card>
  );
}

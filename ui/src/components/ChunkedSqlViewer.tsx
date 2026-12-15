import { useCallback, useEffect, useRef, useState } from "react";
import { ArrowDown, ArrowUp, Download, Loader2, Search, X } from "lucide-react";
import { fetchValidatedJson, UiSqlChunkSchema } from "../schemas/apiSchemas";
import { streamSqlSearch, type SqlSearchDone, type SqlSearchHit } from "../lib/sse";
import { Button } from "./ui/button";
import { Input } from "./ui/input";
import { SqlCodeBlock } from "./ui/sql-code-block";

const INITIAL_CHUNK_LINES = 500;
const STEP_SMALL = 500;
const STEP_LARGE = 2000;
const SEARCH_PAGE_SIZE = 100;

function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(2)} MB`;
  return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB`;
}

interface ChunkedSqlViewerProps {
  cacheKey: string;
  chunkUrl: (offset: number, lines: number) => string;
  rawUrl: string;
  searchUrl: (query: string, fromLine?: number, maxMatches?: number) => string;
  emptyLabel?: string;
}

export function ChunkedSqlViewer({
  cacheKey,
  chunkUrl,
  rawUrl,
  searchUrl,
  emptyLabel = "SQL file is empty.",
}: ChunkedSqlViewerProps) {
  const [lines, setLines] = useState<string[]>([]);
  const [windowStart, setWindowStart] = useState(0);
  const [totalLines, setTotalLines] = useState(0);
  const [totalBytes, setTotalBytes] = useState(0);
  const [fileName, setFileName] = useState("");
  const [loading, setLoading] = useState(true);
  const [loadingMore, setLoadingMore] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [highlightLine, setHighlightLine] = useState<number | null>(null);

  const [jumpInput, setJumpInput] = useState("");
  const [searchInput, setSearchInput] = useState("");
  const [activeSearchQuery, setActiveSearchQuery] = useState("");
  const [searching, setSearching] = useState(false);
  const [searchHits, setSearchHits] = useState<SqlSearchHit[]>([]);
  const [searchDone, setSearchDone] = useState<SqlSearchDone | null>(null);
  const [searchError, setSearchError] = useState<string | null>(null);
  const [visibleHitsCount, setVisibleHitsCount] = useState(50);

  const abortRef = useRef<AbortController | null>(null);
  const closeSearchRef = useRef<(() => void) | null>(null);
  const chunkUrlRef = useRef(chunkUrl);
  chunkUrlRef.current = chunkUrl;
  const searchUrlRef = useRef(searchUrl);
  searchUrlRef.current = searchUrl;
  const fileVersionRef = useRef<string | null>(null);

  const loadWindow = useCallback(
    async (offset: number, count: number, mode: "replace" | "append" | "prepend", targetHighlight?: number | null) => {
      abortRef.current?.abort();
      const controller = new AbortController();
      abortRef.current = controller;

      if (mode === "replace") {
        setLoading(true);
        setError(null);
      } else {
        setLoadingMore(true);
      }

      try {
        const chunk = await fetchValidatedJson(
          chunkUrlRef.current(offset, count),
          UiSqlChunkSchema,
          controller.signal
        );
        if (controller.signal.aborted) return;

        const nextVersion = chunk.fileVersion ?? null;
        if (
          mode !== "replace" &&
          nextVersion !== null &&
          fileVersionRef.current !== null &&
          nextVersion !== fileVersionRef.current
        ) {
          fileVersionRef.current = nextVersion;
          void loadWindow(0, INITIAL_CHUNK_LINES, "replace", null);
          return;
        }

        if (nextVersion !== null) {
          fileVersionRef.current = nextVersion;
        }

        setTotalLines(chunk.totalLines);
        setTotalBytes(chunk.totalBytes);
        setFileName(chunk.fileName);

        if (mode === "replace") {
          setWindowStart(chunk.lineOffset);
          setLines(chunk.lines);
          setHighlightLine(targetHighlight ?? null);
        } else if (mode === "append") {
          setLines((prev) => [...prev, ...chunk.lines]);
        } else {
          setWindowStart(chunk.lineOffset);
          setLines((prev) => [...chunk.lines, ...prev]);
        }
      } catch (e) {
        if (controller.signal.aborted) return;
        setError(e instanceof Error ? e.message : "Failed to load SQL chunk.");
      } finally {
        if (!controller.signal.aborted) {
          setLoading(false);
          setLoadingMore(false);
        }
      }
    },
    []
  );

  useEffect(() => {
    closeSearchRef.current?.();
    closeSearchRef.current = null;
    fileVersionRef.current = null;
    setSearchInput("");
    setActiveSearchQuery("");
    setSearchHits([]);
    setSearchDone(null);
    setSearchError(null);
    setSearching(false);
    setVisibleHitsCount(50);
    setJumpInput("");
    setHighlightLine(null);

    void loadWindow(0, INITIAL_CHUNK_LINES, "replace", null);

    return () => {
      abortRef.current?.abort();
      closeSearchRef.current?.();
      closeSearchRef.current = null;
    };
  }, [cacheKey, loadWindow]);

  const windowEnd = windowStart + lines.length;
  const hasPrev = windowStart > 0;
  const hasNext = windowEnd < totalLines;
  const remainingLines = Math.max(0, totalLines - windowEnd);

  const handleLoadNext = (step: number) => {
    if (loadingMore || !hasNext) return;
    void loadWindow(windowEnd, step, "append");
  };

  const handleLoadPrev = (step: number) => {
    if (loadingMore || !hasPrev) return;
    const nextStart = Math.max(0, windowStart - step);
    const count = windowStart - nextStart;
    void loadWindow(nextStart, count, "prepend");
  };

  const handleJumpToLine = (oneBasedLine: number) => {
    if (totalLines <= 0) return;
    const clamped = Math.max(1, Math.min(totalLines, oneBasedLine));
    const offset = Math.max(0, clamped - 1 - 25);
    void loadWindow(offset, INITIAL_CHUNK_LINES, "replace", clamped);
  };

  const handleJumpSubmit = (e: React.FormEvent) => {
    e.preventDefault();
    const parsed = Number.parseInt(jumpInput.trim(), 10);
    if (!Number.isNaN(parsed) && parsed > 0) {
      handleJumpToLine(parsed);
    }
  };

  const stopSearch = () => {
    closeSearchRef.current?.();
    closeSearchRef.current = null;
    setSearching(false);
  };

  const runSearch = (q: string, fromLine: number, append: boolean) => {
    stopSearch();
    setActiveSearchQuery(q);
    if (!append) {
      setSearchHits([]);
      setVisibleHitsCount(50);
    } else {
      setVisibleHitsCount((c) => c + SEARCH_PAGE_SIZE);
    }
    setSearchDone(null);
    setSearchError(null);
    setSearching(true);

    const pending: SqlSearchHit[] = [];
    let flushTimer: number | null = null;
    const flush = () => {
      if (pending.length === 0) return;
      const batch = pending.splice(0, pending.length);
      setSearchHits((prev) => [...prev, ...batch]);
    };

    const close = streamSqlSearch(searchUrlRef.current(q, fromLine, SEARCH_PAGE_SIZE), {
      onHit: (hit) => {
        pending.push(hit);
        if (flushTimer === null) {
          flushTimer = window.setTimeout(() => {
            flushTimer = null;
            flush();
          }, 50);
        }
      },
      onDone: (summary) => {
        if (flushTimer !== null) {
          window.clearTimeout(flushTimer);
          flushTimer = null;
        }
        flush();
        setSearchDone(summary);
        setSearching(false);
        closeSearchRef.current = null;
      },
      onError: (msg) => {
        if (flushTimer !== null) {
          window.clearTimeout(flushTimer);
          flushTimer = null;
        }
        flush();
        setSearchError(msg);
        setSearching(false);
        closeSearchRef.current = null;
      },
    });

    closeSearchRef.current = () => {
      if (flushTimer !== null) {
        window.clearTimeout(flushTimer);
        flushTimer = null;
      }
      close();
    };
  };

  const handleSearchSubmit = (e: React.FormEvent) => {
    e.preventDefault();
    const q = searchInput.trim();
    if (!q) {
      stopSearch();
      setActiveSearchQuery("");
      setSearchHits([]);
      setSearchDone(null);
      setSearchError(null);
      return;
    }

    runSearch(q, 1, false);
  };

  if (loading) {
    return (
      <div className="p-4 flex items-center gap-2 text-xs text-muted-foreground">
        <Loader2 className="w-3.5 h-3.5 animate-spin" />
        Loading SQL...
      </div>
    );
  }

  if (error) {
    return (
      <div className="p-4 text-xs text-destructive font-mono">
        {error}
      </div>
    );
  }

  return (
    <div className="flex flex-col">
      <div className="px-3 sm:px-4 py-2 border-b border-border bg-muted/20 flex flex-wrap items-center justify-between gap-2 text-xs">
        <div className="flex items-center flex-wrap gap-2 font-mono text-[11px] text-muted-foreground tabular-nums">
          <span>
            {totalLines === 0
              ? emptyLabel
              : `Lines ${(windowStart + 1).toLocaleString()}–${windowEnd.toLocaleString()} of ${totalLines.toLocaleString()}`}
          </span>
          {totalBytes > 0 && <span>· {formatBytes(totalBytes)}</span>}
        </div>

        <div className="flex items-center flex-wrap gap-2">
          <form onSubmit={handleSearchSubmit} className="flex items-center gap-1">
            <div className="relative">
              <Search className="w-3 h-3 text-muted-foreground absolute left-2 top-1/2 -translate-y-1/2 pointer-events-none" />
              <Input
                value={searchInput}
                onChange={(e) => setSearchInput(e.target.value)}
                placeholder="Search full file..."
                className="h-7 w-40 sm:w-48 pl-6 pr-2 text-xs"
              />
            </div>
            {searching ? (
              <Button type="button" variant="outline" size="sm" onClick={stopSearch} className="h-7 px-2 text-[11px]">
                <X className="w-3 h-3 mr-1" />
                Stop
              </Button>
            ) : (
              <Button type="submit" variant="secondary" size="sm" className="h-7 px-2 text-[11px]">
                Find
              </Button>
            )}
          </form>

          {totalLines > INITIAL_CHUNK_LINES && (
            <form onSubmit={handleJumpSubmit} className="flex items-center gap-1">
              <Input
                type="number"
                min={1}
                max={totalLines}
                value={jumpInput}
                onChange={(e) => setJumpInput(e.target.value)}
                placeholder="Line #"
                className="h-7 w-24 text-xs font-mono"
              />
              <Button type="submit" variant="outline" size="sm" className="h-7 px-2 text-[11px]">
                Go
              </Button>
            </form>
          )}

          <a
            href={rawUrl}
            download={fileName || undefined}
            className="inline-flex items-center gap-1 h-7 px-2.5 rounded-md border border-border bg-background hover:bg-muted text-[11px] font-medium text-foreground transition"
            title="Download full raw SQL file"
          >
            <Download className="w-3 h-3" />
            Raw
          </a>
        </div>
      </div>

      {(searching || searchHits.length > 0 || searchDone !== null || searchError !== null) && (
        <div className="px-3 sm:px-4 py-2 border-b border-border bg-muted/30 text-xs">
          <div className="flex items-center justify-between gap-2 mb-1.5">
            <span className="font-mono text-[11px] text-muted-foreground flex items-center gap-1.5">
              {searching && <Loader2 className="w-3 h-3 animate-spin" />}
              {searching
                ? `Streaming matches... (${searchHits.length.toLocaleString()} found so far)`
                : searchError
                  ? searchError
                  : `${searchHits.length.toLocaleString()} match${searchHits.length === 1 ? "" : "es"} across ${searchDone?.scannedLines.toLocaleString() ?? totalLines.toLocaleString()} lines`}
            </span>
            <Button
              type="button"
              variant="ghost"
              size="sm"
              onClick={() => {
                stopSearch();
                setSearchHits([]);
                setSearchDone(null);
                setSearchError(null);
              }}
              className="h-6 px-1.5 text-[11px]"
            >
              Clear
            </Button>
          </div>
          {searchHits.length > 0 && (
            <div className="max-h-40 overflow-y-auto space-y-0.5 font-mono text-[11px]">
              {searchHits.slice(0, visibleHitsCount).map((hit, idx) => (
                <button
                  key={`${hit.lineNumber}-${idx}`}
                  type="button"
                  onClick={() => handleJumpToLine(hit.lineNumber)}
                  className="w-full text-left px-2 py-1 rounded hover:bg-muted flex items-baseline gap-2 cursor-pointer"
                >
                  <span className="text-sky-600 dark:text-sky-400 shrink-0 tabular-nums">
                    L{hit.lineNumber}
                  </span>
                  <span className="truncate text-foreground/90">{hit.preview}</span>
                </button>
              ))}
              {searchHits.length > visibleHitsCount && (
                <div className="pt-1">
                  <Button
                    type="button"
                    variant="outline"
                    size="sm"
                    onClick={() => setVisibleHitsCount((c) => c + 100)}
                    className="h-6 px-2 text-[11px]"
                  >
                    Show 100 more matches ({(searchHits.length - visibleHitsCount).toLocaleString()} remaining)
                  </Button>
                </div>
              )}
              {!searching && searchDone?.hasMore && searchDone.nextFromLine && activeSearchQuery && (
                <div className="pt-1">
                  <Button
                    type="button"
                    variant="outline"
                    size="sm"
                    onClick={() => runSearch(activeSearchQuery, searchDone.nextFromLine!, true)}
                    className="h-6 px-2 text-[11px]"
                  >
                    Load next {SEARCH_PAGE_SIZE} matches (from line {searchDone.nextFromLine.toLocaleString()})
                  </Button>
                </div>
              )}
            </div>
          )}
        </div>
      )}

      {hasPrev && (
        <div className="px-3 sm:px-4 py-2 border-b border-border bg-muted/15 flex items-center justify-center gap-2">
          <Button
            type="button"
            variant="outline"
            size="sm"
            disabled={loadingMore}
            onClick={() => handleLoadPrev(STEP_SMALL)}
            className="h-7 px-3 text-xs"
          >
            {loadingMore ? <Loader2 className="w-3 h-3 animate-spin mr-1" /> : <ArrowUp className="w-3 h-3 mr-1" />}
            Load previous {Math.min(STEP_SMALL, windowStart).toLocaleString()} lines
          </Button>
        </div>
      )}

      <SqlCodeBlock
        code={lines.join("\n")}
        startLineNumber={windowStart + 1}
        highlightLine={highlightLine}
      />

      {hasNext && (
        <div className="px-3 sm:px-4 py-3 border-t border-border bg-muted/15 flex flex-wrap items-center justify-center gap-2">
          <Button
            type="button"
            variant="outline"
            size="sm"
            disabled={loadingMore}
            onClick={() => handleLoadNext(STEP_SMALL)}
            className="h-8 px-3 text-xs"
          >
            {loadingMore ? <Loader2 className="w-3.5 h-3.5 animate-spin mr-1.5" /> : <ArrowDown className="w-3.5 h-3.5 mr-1.5" />}
            Load next {Math.min(STEP_SMALL, remainingLines).toLocaleString()} lines
          </Button>
          {remainingLines > STEP_SMALL && (
            <Button
              type="button"
              variant="secondary"
              size="sm"
              disabled={loadingMore}
              onClick={() => handleLoadNext(STEP_LARGE)}
              className="h-8 px-3 text-xs"
            >
              Load next {Math.min(STEP_LARGE, remainingLines).toLocaleString()} lines
            </Button>
          )}
          <span className="text-[11px] font-mono text-muted-foreground tabular-nums">
            ({remainingLines.toLocaleString()} lines remaining)
          </span>
        </div>
      )}
    </div>
  );
}

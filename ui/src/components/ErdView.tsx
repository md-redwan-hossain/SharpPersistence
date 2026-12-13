import { useEffect, useMemo, useRef, useState } from "react";
import { Filter, Loader2, Mouse, RotateCcw, Search, ZoomIn, ZoomOut } from "lucide-react";
import { API_ROUTES } from "../lib/apiRoutes";
import { usePanZoom } from "../hooks/usePanZoom";
import {
  fetchValidatedJson,
  UiErdSchema,
  type UiErd,
  type UiErdNode,
  type UiOverview,
} from "../schemas/apiSchemas";
import { Button } from "./ui/button";
import { Combobox } from "./ui/combobox";

interface Props {
  overview: UiOverview;
  initialRegistry?: string | null;
  onInspectTable: (key: string) => void;
}

const REGISTRY_COLORS = [
  "#0ea5e9",
  "#8b5cf6",
  "#10b981",
  "#f59e0b",
  "#ec4899",
  "#14b8a6",
  "#f97316",
  "#6366f1",
];

const CARD_W = 300;
const TITLE_LINE_H = 15;
const SUBTITLE_LINE_H = 13;
const COL_LINE_H = 13;
const ROW_PAD_Y = 7;
const MAX_ROWS = 10;
const GAP_X = 88;
const GAP_Y = 64;

const TITLE_MAX_CHARS = 24;
const TITLE_MAX_CHARS_RO = 20;
const SUBTITLE_MAX_CHARS = 40;
const COL_NAME_MAX_CHARS = 24;
const COL_TYPE_MAX_CHARS = 18;

interface MeasuredColumn {
  columnName: string;
  propertyName?: string;
  isPrimaryKey: boolean;
  isForeignKey: boolean;
  nameLines: string[];
  typeLines: string[];
  y: number;
  height: number;
}

interface MeasuredCard {
  x: number;
  y: number;
  h: number;
  headerH: number;
  titleLines: string[];
  subtitleLines: string[];
  columns: MeasuredColumn[];
  overflowY: number;
  isExpanded: boolean;
  hasOverflow: boolean;
  hiddenCount: number;
  node: UiErdNode;
}

function wrapText(text: string, maxChars: number): string[] {
  if (!text) return [""];
  if (text.length <= maxChars) return [text];

  const lines: string[] = [];
  let remaining = text;

  while (remaining.length > maxChars) {
    let splitIdx = -1;
    for (let i = maxChars; i >= Math.floor(maxChars * 0.4); i--) {
      const ch = remaining[i];
      if (ch === " " || ch === "." || ch === "_" || ch === "(" || ch === ",") {
        splitIdx = ch === " " ? i : i + 1;
        break;
      }
    }

    if (splitIdx <= 0 || splitIdx > remaining.length) {
      splitIdx = maxChars;
    }

    const chunk = remaining.slice(0, splitIdx).trimEnd();
    if (chunk.length > 0) {
      lines.push(chunk);
    }
    remaining = remaining.slice(splitIdx).trimStart();
  }

  if (remaining.length > 0) {
    lines.push(remaining);
  }

  return lines.length > 0 ? lines : [text];
}

function measureCard(node: UiErdNode, isExpanded: boolean): Omit<MeasuredCard, "x" | "y"> {
  const titleLines = wrapText(
    node.shortEntityName,
    node.excludeFromMigrations ? TITLE_MAX_CHARS_RO : TITLE_MAX_CHARS,
  );
  const subtitleLines = wrapText(node.qualifiedName, SUBTITLE_MAX_CHARS);
  const headerH = 10 + titleLines.length * TITLE_LINE_H + 3 + subtitleLines.length * SUBTITLE_LINE_H + 8;

  const hasOverflow = node.columns.length > MAX_ROWS;
  const visibleCols = isExpanded ? node.columns : node.columns.slice(0, MAX_ROWS);
  const columns: MeasuredColumn[] = [];
  let cursorY = headerH + 6;

  for (const col of visibleCols) {
    const prefix = col.isPrimaryKey ? "PK " : col.isForeignKey ? "FK " : "";
    const nameLines = wrapText(`${prefix}${col.columnName}`, COL_NAME_MAX_CHARS);
    const typeLines = wrapText(col.sqlType, COL_TYPE_MAX_CHARS);
    const lineCount = Math.max(nameLines.length, typeLines.length);
    const height = lineCount * COL_LINE_H + ROW_PAD_Y;

    columns.push({
      columnName: col.columnName,
      propertyName: col.propertyName,
      isPrimaryKey: col.isPrimaryKey,
      isForeignKey: col.isForeignKey,
      nameLines,
      typeLines,
      y: cursorY + 10,
      height,
    });

    cursorY += height;
  }

  const overflowY = cursorY + 12;
  const h = hasOverflow ? cursorY + 24 : cursorY + 8;

  return {
    h,
    headerH,
    titleLines,
    subtitleLines,
    columns,
    overflowY,
    isExpanded,
    hasOverflow,
    hiddenCount: Math.max(0, node.columns.length - MAX_ROWS),
    node,
  };
}

type EntityFilterMode = "regular" | "readonly" | "all";

function matchesEntityMode(excludeFromMigrations: boolean, mode: EntityFilterMode): boolean {
  if (mode === "regular") return !excludeFromMigrations;
  if (mode === "readonly") return excludeFromMigrations;
  return true;
}

export function ErdView({ overview, initialRegistry, onInspectTable }: Props) {
  const defaultFilter =
    initialRegistry ??
    overview.registries[0]?.name ??
    "";

  const [activeRegistry, setActiveRegistry] = useState<string>(defaultFilter);
  const [entityMode, setEntityMode] = useState<EntityFilterMode>("regular");
  const [search, setSearch] = useState("");
  const [debouncedSearch, setDebouncedSearch] = useState("");

  useEffect(() => {
    const id = setTimeout(() => setDebouncedSearch(search.trim()), 250);
    return () => clearTimeout(id);
  }, [search]);

  useEffect(() => {
    if (initialRegistry) {
      setActiveRegistry(initialRegistry);
    }
  }, [initialRegistry]);

  useEffect(() => {
    if (overview.registries.length > 0) {
      setActiveRegistry((prev) => prev || overview.registries[0].name);
    }
  }, [overview.registries]);
  const [erdCache, setErdCache] = useState<Record<string, UiErd>>({});
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const {
    zoom,
    pan,
    setPan,
    dragging,
    setDragging,
    wheelZoomEnabled,
    setWheelZoomEnabled,
    canvasRef,
    zoomIn,
    zoomOut,
    reset: resetView,
  } = usePanZoom({
    initialPan: { x: 36, y: 36 },
    minZoom: 0.35,
    maxZoom: 2,
    wheelStep: 0.08,
    zoomStep: 0.15,
  });
  const [viewport, setViewport] = useState({ width: 1200, height: 800 });

  const [expandedNodes, setExpandedNodes] = useState<Set<string>>(() => new Set());
  const [selectedCardKey, setSelectedCardKey] = useState<string | null>(null);
  const didDragRef = useRef(false);

  useEffect(() => {
    setSelectedCardKey(null);
  }, [activeRegistry, entityMode]);

  useEffect(() => {
    if (selectedCardKey === null) return;
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === "Escape") setSelectedCardKey(null);
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [selectedCardKey]);

  const toggleNodeExpanded = (key: string) => {
    setExpandedNodes((prev) => {
      const next = new Set(prev);
      if (next.has(key)) next.delete(key);
      else next.add(key);
      return next;
    });
  };

  useEffect(() => {
    const el = canvasRef.current;
    if (!el) return;

    const updateSize = () => setViewport({ width: el.clientWidth || 1200, height: el.clientHeight || 800 });
    updateSize();
    const ro = new ResizeObserver(updateSize);
    ro.observe(el);

    return () => {
      ro.disconnect();
    };
  }, []);

  const registryColorMap = useMemo(() => {
    const map = new Map<string, string>();
    overview.registries.forEach((r, idx) => {
      map.set(r.name, REGISTRY_COLORS[idx % REGISTRY_COLORS.length]);
    });
    return map;
  }, [overview.registries]);

  const cacheKey = `${activeRegistry}::${entityMode}::${debouncedSearch}`;
  const erd = erdCache[cacheKey] ?? null;
  const hasCachedErd = Boolean(erd);

  useEffect(() => {
    if (!activeRegistry) {
      setError(null);
      return;
    }

    if (hasCachedErd) {
      setError(null);
      return;
    }

    const controller = new AbortController();
    setLoading(true);
    setError(null);
    const url = API_ROUTES.erd(activeRegistry, debouncedSearch, entityMode);

    fetchValidatedJson(url, UiErdSchema, controller.signal)
      .then((data) => {
        if (controller.signal.aborted) return;
        setErdCache((prev) => {
          const next = { ...prev, [cacheKey]: data };
          const keys = Object.keys(next);
          if (keys.length > 30) {
            const overflow = keys.length - 30;
            for (let i = 0; i < overflow; i++) {
              if (keys[i] !== cacheKey) delete next[keys[i]];
            }
          }
          return next;
        });
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted) return;
        setError(err instanceof Error ? err.message : String(err));
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });

    return () => controller.abort();
  }, [activeRegistry, entityMode, debouncedSearch, cacheKey, hasCachedErd]);

  const { modeCounts, registryFilteredCounts } = useMemo(() => {
    const regCounts = new Map<string, number>();
    let regular = 0;
    let readOnly = 0;

    for (const reg of overview.registries) {
      const regReadOnly =
        reg.readOnlyTableCount ?? reg.tables.filter((t) => t.excludeFromMigrations).length;
      const regTotal = reg.totalTableCount ?? reg.tables.length;
      const regRegular = reg.regularTableCount ?? (regTotal - regReadOnly);

      const matchingInReg =
        entityMode === "regular"
          ? regRegular
          : entityMode === "readonly"
            ? regReadOnly
            : regTotal;

      if (activeRegistry === reg.name) {
        regular = regRegular;
        readOnly = regReadOnly;
      }

      regCounts.set(reg.name, matchingInReg);
    }

    return {
      modeCounts: { regular, readOnly, all: regular + readOnly },
      registryFilteredCounts: regCounts,
    };
  }, [overview.registries, activeRegistry, entityMode]);

  const collapsedCards = useMemo(() => {
    if (!erd) return [];
    return erd.nodes
      .filter((n) => matchesEntityMode(n.excludeFromMigrations, entityMode))
      .map((node) => ({ node, measured: measureCard(node, false) }));
  }, [erd, entityMode]);

  const layout = useMemo(() => {
    const positions = new Map<string, MeasuredCard>();
    if (!erd || collapsedCards.length === 0) return { positions, edges: [] };

    const cols = Math.max(2, Math.ceil(Math.sqrt(collapsedCards.length)));
    let rowY = 0;

    for (let r = 0; r < Math.ceil(collapsedCards.length / cols); r++) {
      let maxRowH = 0;
      for (let c = 0; c < cols; c++) {
        const idx = r * cols + c;
        if (idx >= collapsedCards.length) break;
        const { node, measured: collapsed } = collapsedCards[idx];
        const measured = expandedNodes.has(node.key) ? measureCard(node, true) : collapsed;
        if (measured.h > maxRowH) maxRowH = measured.h;
        positions.set(node.key, {
          ...measured,
          x: c * (CARD_W + GAP_X),
          y: rowY,
        });
      }
      rowY += maxRowH + GAP_Y;
    }

    const edges = erd.edges
      .map((edge) => {
        const from = positions.get(edge.fromKey);
        const to = positions.get(edge.toKey);
        if (!from || !to) return null;
        const fromRight = from.x < to.x;
        return {
          ...edge,
          fromX: fromRight ? from.x + CARD_W : from.x,
          fromY: from.y + from.headerH + 14,
          toX: fromRight ? to.x : to.x + CARD_W,
          toY: to.y + to.headerH + 14,
        };
      })
      .filter((e): e is NonNullable<typeof e> => e !== null);

    return { positions, edges };
  }, [erd, collapsedCards, expandedNodes]);

  const visibleScene = useMemo(() => {
    const pad = 220;
    const minX = (-pan.x - pad) / zoom;
    const minY = (-pan.y - pad) / zoom;
    const maxX = (-pan.x + viewport.width + pad) / zoom;
    const maxY = (-pan.y + viewport.height + pad) / zoom;

    const cards: [string, MeasuredCard][] = [];
    for (const entry of layout.positions.entries()) {
      const pos = entry[1];
      if (pos.x + CARD_W >= minX && pos.x <= maxX && pos.y + pos.h >= minY && pos.y <= maxY) {
        cards.push(entry);
        if (cards.length >= 250) break;
      }
    }

    const visibleKeys = new Set(cards.map(([k]) => k));
    const edges = layout.edges.filter((edge) => {
      if (!visibleKeys.has(edge.fromKey) && !visibleKeys.has(edge.toKey)) return false;
      const edgeMinX = Math.min(edge.fromX, edge.toX);
      const edgeMaxX = Math.max(edge.fromX, edge.toX);
      const edgeMinY = Math.min(edge.fromY, edge.toY);
      const edgeMaxY = Math.max(edge.fromY, edge.toY);
      return edgeMaxX >= minX && edgeMinX <= maxX && edgeMaxY >= minY && edgeMinY <= maxY;
    });

    return { cards, edges };
  }, [layout, pan.x, pan.y, zoom, viewport.width, viewport.height]);

  const connectedKeys = useMemo(() => {
    const set = new Set<string>();
    if (!selectedCardKey) return set;
    for (const edge of layout.edges) {
      if (edge.fromKey === selectedCardKey) set.add(edge.toKey);
      if (edge.toKey === selectedCardKey) set.add(edge.fromKey);
    }
    return set;
  }, [layout.edges, selectedCardKey]);

  const orderedEdges = useMemo(() => {
    if (!selectedCardKey) return visibleScene.edges;
    const background: typeof visibleScene.edges = [];
    const foreground: typeof visibleScene.edges = [];
    for (const edge of visibleScene.edges) {
      if (edge.fromKey === selectedCardKey || edge.toKey === selectedCardKey) {
        foreground.push(edge);
      } else {
        background.push(edge);
      }
    }
    return [...background, ...foreground];
  }, [visibleScene.edges, selectedCardKey]);

  return (
    <div className="flex flex-col h-[calc(100vh-6.5rem)] lg:h-[calc(100vh-3.5rem)]">
      {/* Toolbar */}
      <div className="px-3 sm:px-4 py-2 border-b border-border bg-muted/30 flex flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap items-center gap-2">
          <Combobox
            value={activeRegistry}
            onValueChange={setActiveRegistry}
            options={overview.registries.map((r) => ({
              value: r.name,
              label: `${r.name} (${registryFilteredCounts.get(r.name) ?? 0})`,
            }))}
            icon={<Filter className="w-3.5 h-3.5" />}
            searchPlaceholder="Search registries..."
            emptyText="No matching registry."
            ariaLabel="Filter by registry"
            className="min-w-52"
          />

          <div className="relative">
            <Search className="w-3.5 h-3.5 text-muted-foreground absolute left-2.5 top-1/2 -translate-y-1/2 pointer-events-none" />
            <input
              type="text"
              value={search}
              onChange={(e) => setSearch(e.target.value)}
              placeholder="Search tables or entities..."
              aria-label="Search ERD tables"
              className="h-8 w-52 sm:w-60 rounded-md border border-border bg-background pl-8 pr-3 text-xs text-foreground placeholder:text-muted-foreground focus:outline-none focus:ring-1 focus:ring-ring"
            />
          </div>

          <div className="inline-flex items-center rounded-md border border-border bg-background p-0.5 text-xs">
            {(
              [
                { id: "regular", label: "Regular", count: modeCounts.regular },
                { id: "readonly", label: "Read Only", count: modeCounts.readOnly },
                { id: "all", label: "All", count: modeCounts.all },
              ] as const
            ).map((opt) => {
              const isSelected = entityMode === opt.id;
              return (
                <button
                  key={opt.id}
                  type="button"
                  onClick={() => setEntityMode(opt.id)}
                  className={`px-2.5 py-1 rounded-sm font-medium transition cursor-pointer whitespace-nowrap ${
                    isSelected
                      ? "bg-primary text-primary-foreground shadow-xs"
                      : "text-muted-foreground hover:text-foreground hover:bg-muted/60"
                  }`}
                >
                  {opt.label} ({opt.count})
                </button>
              );
            })}
          </div>
        </div>

        <div className="flex items-center gap-1">
            <Button
              size="icon"
              variant="outline"
              onClick={zoomOut}
              title="Zoom out"
            >
              <ZoomOut className="w-3.5 h-3.5" />
            </Button>
            <span className="text-xs font-mono tabular-nums w-11 text-center">{Math.round(zoom * 100)}%</span>
            <Button
              size="icon"
              variant="outline"
              onClick={zoomIn}
              title="Zoom in"
            >
              <ZoomIn className="w-3.5 h-3.5" />
            </Button>
            <Button
              size="icon"
              variant="outline"
              onClick={resetView}
              title="Reset view"
            >
              <RotateCcw className="w-3.5 h-3.5" />
            </Button>
            <Button
              variant={wheelZoomEnabled ? "default" : "outline"}
              size="sm"
              onClick={() => setWheelZoomEnabled((v) => !v)}
              aria-pressed={wheelZoomEnabled}
              title={wheelZoomEnabled ? "Disable mouse wheel zoom" : "Enable mouse wheel zoom"}
            >
              <Mouse className="w-3.5 h-3.5" />
              <span>Wheel Zoom: {wheelZoomEnabled ? "On" : "Off"}</span>
            </Button>
          </div>
      </div>

      {erd && typeof erd.totalMatchingNodes === "number" && erd.totalMatchingNodes > erd.nodes.length && (
        <div className="px-3 py-1.5 bg-amber-500/10 border-b border-amber-500/30 text-xs text-amber-700 dark:text-amber-300 flex items-center justify-between gap-2 shrink-0">
          <span>
            Showing {erd.nodes.length} of {erd.totalMatchingNodes} matching entities (ERD view is capped at {erd.nodes.length} nodes). Narrow the search filter to inspect specific entities.
          </span>
        </div>
      )}

      {/* Pan/Zoom SVG Canvas */}
      <div
        ref={canvasRef}
        className="flex-1 overflow-hidden bg-muted/20 relative cursor-grab active:cursor-grabbing select-none"
        onMouseDown={(e) => {
          didDragRef.current = false;
          setDragging({ startX: e.clientX, startY: e.clientY, origX: pan.x, origY: pan.y });
        }}
        onMouseMove={(e) => {
          if (!dragging) return;
          const dx = e.clientX - dragging.startX;
          const dy = e.clientY - dragging.startY;
          if (Math.abs(dx) > 4 || Math.abs(dy) > 4) {
            didDragRef.current = true;
          }
          setPan({
            x: dragging.origX + dx,
            y: dragging.origY + dy,
          });
        }}
        onMouseUp={() => setDragging(null)}
        onMouseLeave={() => setDragging(null)}
        onClick={() => {
          if (!didDragRef.current && selectedCardKey !== null) {
            setSelectedCardKey(null);
          }
        }}
        onTouchStart={(e) => {
          if (e.touches.length !== 1) return;
          const t = e.touches[0];
          didDragRef.current = false;
          setDragging({ startX: t.clientX, startY: t.clientY, origX: pan.x, origY: pan.y });
        }}
        onTouchMove={(e) => {
          if (!dragging || e.touches.length !== 1) return;
          const t = e.touches[0];
          const dx = t.clientX - dragging.startX;
          const dy = t.clientY - dragging.startY;
          if (Math.abs(dx) > 4 || Math.abs(dy) > 4) {
            didDragRef.current = true;
          }
          setPan({
            x: dragging.origX + dx,
            y: dragging.origY + dy,
          });
        }}
        onTouchEnd={() => setDragging(null)}
      >
        {error ? (
          <div className="p-6 text-xs text-rose-500">{error}</div>
        ) : loading && !erd ? (
          <div className="h-full flex items-center justify-center gap-2 text-xs text-muted-foreground">
            <Loader2 className="w-4 h-4 animate-spin" />
            Loading ERD...
          </div>
        ) : layout.positions.size === 0 ? (
          <div className="h-full flex items-center justify-center text-xs text-muted-foreground">
            No {entityMode === "readonly" ? "read-only" : entityMode === "regular" ? "regular" : ""} entities in this view.
          </div>
        ) : (
          <svg className="w-full h-full">
            <defs>
              <marker id="fk-arrow-muted" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="6" markerHeight="6" orient="auto">
                <path d="M 0 1 L 10 5 L 0 9 z" className="fill-muted-foreground/60" />
              </marker>
              <marker id="fk-arrow-out" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="6" markerHeight="6" orient="auto">
                <path d="M 0 1 L 10 5 L 0 9 z" fill="#0ea5e9" />
              </marker>
              <marker id="fk-arrow-in" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="6" markerHeight="6" orient="auto">
                <path d="M 0 1 L 10 5 L 0 9 z" fill="#10b981" />
              </marker>
            </defs>

            <g transform={`translate(${pan.x}, ${pan.y}) scale(${zoom})`}>
              {orderedEdges.map((edge) => {
                const midX = (edge.fromX + edge.toX) / 2;
                const d = `M ${edge.fromX} ${edge.fromY} C ${midX} ${edge.fromY}, ${midX} ${edge.toY}, ${edge.toX} ${edge.toY}`;
                const isOutgoing = selectedCardKey !== null && edge.fromKey === selectedCardKey;
                const isIncoming = selectedCardKey !== null && edge.toKey === selectedCardKey;
                const isActive = isOutgoing || isIncoming;
                const isDimmed = selectedCardKey !== null && !isActive;

                const stroke = isOutgoing ? "#0ea5e9" : isIncoming ? "#10b981" : undefined;
                const markerEnd = isOutgoing
                  ? "url(#fk-arrow-out)"
                  : isIncoming
                    ? "url(#fk-arrow-in)"
                    : "url(#fk-arrow-muted)";

                return (
                  <path
                    key={edge.id}
                    d={d}
                    fill="none"
                    stroke={stroke}
                    className={isActive ? undefined : "stroke-muted-foreground/50"}
                    strokeOpacity={isActive ? 1 : isDimmed ? 0.14 : 0.7}
                    strokeWidth={isActive ? 2.4 : 1.5}
                    markerEnd={markerEnd}
                  >
                    <title>{`${edge.name} (ON DELETE ${edge.onDelete})`}</title>
                  </path>
                );
              })}

              {visibleScene.cards.map(([key, pos]) => {
                const color = registryColorMap.get(pos.node.registryName) ?? "#0ea5e9";
                const subtitleStartY = 10 + pos.titleLines.length * TITLE_LINE_H + 11;
                const isSelected = selectedCardKey === key;
                const isConnected = selectedCardKey !== null && connectedKeys.has(key);
                const isDimmed = selectedCardKey !== null && !isSelected && !isConnected;
                return (
                  <g
                    key={key}
                    transform={`translate(${pos.x}, ${pos.y})`}
                    opacity={isDimmed ? 0.28 : 1}
                    style={{ transition: "opacity 150ms ease" }}
                    className="cursor-pointer"
                    onClick={(e) => {
                      e.stopPropagation();
                      if (didDragRef.current) return;
                      setSelectedCardKey((prev) => (prev === key ? null : key));
                    }}
                  >
                    <rect
                      width={CARD_W}
                      height={pos.h}
                      rx={10}
                      className={`fill-card ${isSelected ? "stroke-sky-500" : "stroke-border"}`}
                      strokeWidth={isSelected ? 2 : 1.2}
                    />
                    <rect width={CARD_W} height={4} rx={2} fill={color} />

                    {pos.node.excludeFromMigrations && (
                      <g transform={`translate(${CARD_W - 58}, 11)`}>
                        <rect
                          width={24}
                          height={16}
                          rx={4}
                          className="fill-amber-500/15 stroke-amber-500/40"
                          strokeWidth={1}
                        />
                        <text
                          x={12}
                          y={11}
                          textAnchor="middle"
                          className="fill-amber-600 dark:fill-amber-400 text-[9px] font-mono font-semibold"
                        >
                          RO
                        </text>
                      </g>
                    )}

                    <g
                      transform={`translate(${CARD_W - 28}, 9)`}
                      onMouseDown={(e) => e.stopPropagation()}
                      onTouchStart={(e) => e.stopPropagation()}
                      onClick={(e) => {
                        e.stopPropagation();
                        onInspectTable(key);
                      }}
                      className="cursor-pointer group"
                      role="button"
                      aria-label={`Open ${pos.node.shortEntityName} in Entities`}
                    >
                      <title>Open in Entities</title>
                      <rect
                        width={20}
                        height={20}
                        rx={5}
                        className="fill-muted/70 group-hover:fill-accent stroke-border"
                        strokeWidth={1}
                      />
                      <path
                        d="M7 13L13 7M9 7H13V11"
                        fill="none"
                        stroke="currentColor"
                        strokeWidth={1.5}
                        strokeLinecap="round"
                        strokeLinejoin="round"
                        className="text-muted-foreground group-hover:text-foreground"
                      />
                    </g>

                    <text x={12} y={21} className="fill-foreground text-[12px] font-bold">
                      {pos.titleLines.map((line, i) => (
                        <tspan key={i} x={12} dy={i === 0 ? 0 : TITLE_LINE_H}>
                          {line}
                        </tspan>
                      ))}
                    </text>

                    <text x={12} y={subtitleStartY} className="fill-muted-foreground text-[10px] font-mono">
                      {pos.subtitleLines.map((line, i) => (
                        <tspan key={i} x={12} dy={i === 0 ? 0 : SUBTITLE_LINE_H}>
                          {line}
                        </tspan>
                      ))}
                    </text>

                    <line x1={0} y1={pos.headerH} x2={CARD_W} y2={pos.headerH} className="stroke-border" />

                    {pos.columns.map((col) => (
                      <g key={col.columnName}>
                        {col.propertyName && col.propertyName !== col.columnName && (
                          <title>{`${col.columnName} (${col.propertyName})`}</title>
                        )}
                        <text
                          x={12}
                          y={col.y}
                          className={`text-[10.5px] font-mono ${
                            col.isPrimaryKey
                              ? "fill-amber-600 dark:fill-amber-400 font-semibold"
                              : col.isForeignKey
                                ? "fill-sky-600 dark:fill-sky-400"
                                : "fill-foreground"
                          }`}
                        >
                          {col.nameLines.map((line, i) => (
                            <tspan key={i} x={12} dy={i === 0 ? 0 : COL_LINE_H}>
                              {line}
                            </tspan>
                          ))}
                        </text>
                        <text
                          x={CARD_W - 12}
                          y={col.y}
                          textAnchor="end"
                          className="fill-muted-foreground text-[9.5px] font-mono"
                        >
                          {col.typeLines.map((line, i) => (
                            <tspan key={i} x={CARD_W - 12} dy={i === 0 ? 0 : COL_LINE_H}>
                              {line}
                            </tspan>
                          ))}
                        </text>
                      </g>
                    ))}

                    {pos.hasOverflow && (
                      <g
                        onMouseDown={(e) => e.stopPropagation()}
                        onTouchStart={(e) => e.stopPropagation()}
                        onClick={(e) => {
                          e.stopPropagation();
                          toggleNodeExpanded(key);
                        }}
                        className="cursor-pointer"
                      >
                        <rect
                          x={4}
                          y={pos.overflowY - 12}
                          width={CARD_W - 8}
                          height={18}
                          rx={4}
                          fill="transparent"
                        />
                        <text
                          x={12}
                          y={pos.overflowY}
                          className="fill-sky-600 dark:fill-sky-400 hover:underline text-[10px] font-medium"
                        >
                          {pos.isExpanded
                            ? "Show less"
                            : `+${pos.hiddenCount} more ${pos.hiddenCount === 1 ? "column" : "columns"}`}
                        </text>
                      </g>
                    )}
                  </g>
                );
              })}
            </g>
          </svg>
        )}
      </div>
    </div>
  );
}

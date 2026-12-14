import { useEffect, useMemo, useRef, useState } from "react";
import { usePanZoom } from "../hooks/usePanZoom";
import {
  ArrowRight,
  GitFork,
  Layers,
  Link2,
  Loader2,
  Mouse,
  Network,
  RotateCcw,
  Table2,
  ZoomIn,
  ZoomOut,
} from "lucide-react";
import { API_ROUTES } from "../lib/apiRoutes";
import {
  fetchValidatedJson,
  UiDependenciesSchema,
  type UiDependencies,
  type UiDependencyEdge,
  type UiDependencyNode,
} from "../schemas/apiSchemas";
import { Badge } from "./ui/badge";
import { Button } from "./ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "./ui/card";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "./ui/table";

interface Props {
  dependencies: UiDependencies | null;
  onLoaded: (data: UiDependencies) => void;
  onOpenInErd: (registryName: string) => void;
  onOpenInEntities: (registryName: string) => void;
}

const NODE_W = 240;
const NODE_H = 116;
const COL_GAP = 150;
const ROW_GAP = 52;
const PORT_PAD = 18;
const PILL_W = 56;
const PILL_H = 22;

function cubicPoint(
  t: number,
  x0: number,
  y0: number,
  x1: number,
  y1: number,
  x2: number,
  y2: number,
  x3: number,
  y3: number
) {
  const mt = 1 - t;
  const mt2 = mt * mt;
  const t2 = t * t;
  return {
    x: mt2 * mt * x0 + 3 * mt2 * t * x1 + 3 * mt * t2 * x2 + t2 * t * x3,
    y: mt2 * mt * y0 + 3 * mt2 * t * y1 + 3 * mt * t2 * y2 + t2 * t * y3,
  };
}

function rectsOverlap(
  ax: number,
  ay: number,
  aw: number,
  ah: number,
  bx: number,
  by: number,
  bw: number,
  bh: number,
  pad = 4
) {
  return (
    ax - pad < bx + bw &&
    ax + aw + pad > bx &&
    ay - pad < by + bh &&
    ay + ah + pad > by
  );
}

export function DependenciesView({ dependencies, onLoaded, onOpenInErd, onOpenInEntities }: Props) {
  const [loading, setLoading] = useState(dependencies === null);
  const [error, setError] = useState<string | null>(null);
  const [selectedNode, setSelectedNode] = useState<string | null>(null);
  const [selectedEdgeId, setSelectedEdgeId] = useState<string | null>(null);
  const [hoveredEdgeId, setHoveredEdgeId] = useState<string | null>(null);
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
    initialPan: { x: 32, y: 32 },
    minZoom: 0.4,
    maxZoom: 2,
    wheelStep: 0.1,
    zoomStep: 0.15,
    wheelRebindKey: dependencies,
  });
  const dragMovedRef = useRef(false);

  useEffect(() => {
    if (dependencies !== null) return;
    const controller = new AbortController();
    setLoading(true);
    setError(null);
    fetchValidatedJson(API_ROUTES.dependencies, UiDependenciesSchema, controller.signal)
      .then(onLoaded)
      .catch((err: unknown) => {
        if (controller.signal.aborted) return;
        setError(err instanceof Error ? err.message : String(err));
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });
    return () => controller.abort();
  }, [dependencies, onLoaded]);

  const layout = useMemo(() => {
    if (!dependencies) return { positions: new Map<string, { x: number; y: number; colIdx: number; node: UiDependencyNode }>(), width: 800, height: 320 };

    const depthByReg = new Map<string, number>();
    const dependents = new Map<string, string[]>();
    const inDegree = new Map<string, number>();
    for (const n of dependencies.nodes) {
      depthByReg.set(n.registryName, 0);
      dependents.set(n.registryName, []);
      inDegree.set(n.registryName, 0);
    }

    const seenEdges = new Set<string>();
    for (const edge of dependencies.edges) {
      if (edge.fromRegistry === edge.toRegistry) continue;
      if (!inDegree.has(edge.fromRegistry) || !inDegree.has(edge.toRegistry)) continue;
      const edgeKey = `${edge.toRegistry}->${edge.fromRegistry}`;
      if (seenEdges.has(edgeKey)) continue;
      seenEdges.add(edgeKey);
      dependents.get(edge.toRegistry)!.push(edge.fromRegistry);
      inDegree.set(edge.fromRegistry, (inDegree.get(edge.fromRegistry) ?? 0) + 1);
    }

    // Kahn's topological layering: O(V + E) and prevents cycles from pushing depths to N
    const queue: string[] = [];
    for (const [reg, deg] of inDegree) {
      if (deg === 0) queue.push(reg);
    }
    const visited = new Set<string>();
    let maxAcyclicDepth = 0;
    let head = 0;
    while (head < queue.length) {
      const current = queue[head++];
      visited.add(current);
      const curDepth = depthByReg.get(current) ?? 0;
      if (curDepth > maxAcyclicDepth) maxAcyclicDepth = curDepth;
      for (const dep of dependents.get(current) ?? []) {
        const nextDepth = curDepth + 1;
        if (nextDepth > (depthByReg.get(dep) ?? 0)) {
          depthByReg.set(dep, nextDepth);
        }
        const rem = (inDegree.get(dep) ?? 1) - 1;
        inDegree.set(dep, rem);
        if (rem === 0) queue.push(dep);
      }
    }

    // Place any cycle participants in a single bounded column after acyclic dependencies
    if (visited.size < dependencies.nodes.length) {
      const cycleDepth = visited.size > 0 ? maxAcyclicDepth + 1 : 0;
      for (const n of dependencies.nodes) {
        if (!visited.has(n.registryName)) {
          depthByReg.set(n.registryName, Math.min(cycleDepth, Math.max(depthByReg.get(n.registryName) ?? 0, cycleDepth)));
        }
      }
    }

    const columns = new Map<number, UiDependencyNode[]>();
    for (const node of dependencies.nodes) {
      const col = depthByReg.get(node.registryName) ?? 0;
      const list = columns.get(col) ?? [];
      list.push(node);
      columns.set(col, list);
    }

    const sortedCols = [...columns.keys()].sort((a, b) => a - b);
    const positions = new Map<string, { x: number; y: number; colIdx: number; node: UiDependencyNode }>();
    let maxRows = 1;

    sortedCols.forEach((colKey, colIdx) => {
      const colNodes = columns.get(colKey) ?? [];
      maxRows = Math.max(maxRows, colNodes.length);
      colNodes.forEach((node, rowIdx) => {
        positions.set(node.registryName, {
          x: colIdx * (NODE_W + COL_GAP),
          y: rowIdx * (NODE_H + ROW_GAP),
          colIdx,
          node,
        });
      });
    });

    const width = Math.max(720, sortedCols.length * (NODE_W + COL_GAP) + 80);
    const height = Math.max(280, maxRows * (NODE_H + ROW_GAP) + 80);
    return { positions, width, height };
  }, [dependencies]);

  const connectedByNode = useMemo(() => {
    const map = new Map<string, Set<string>>();
    if (!dependencies) return map;
    for (const edge of dependencies.edges) {
      let fromSet = map.get(edge.fromRegistry);
      if (!fromSet) {
        fromSet = new Set<string>();
        map.set(edge.fromRegistry, fromSet);
      }
      fromSet.add(edge.toRegistry);

      let toSet = map.get(edge.toRegistry);
      if (!toSet) {
        toSet = new Set<string>();
        map.set(edge.toRegistry, toSet);
      }
      toSet.add(edge.fromRegistry);
    }
    return map;
  }, [dependencies]);

  const edgeRoutes = useMemo(() => {
    const routes = new Map<string, { pathD: string; labelX: number; labelY: number }>();
    if (!dependencies) return routes;

    const outgoingByNode = new Map<string, UiDependencyEdge[]>();
    const incomingByNode = new Map<string, UiDependencyEdge[]>();

    for (const edge of dependencies.edges) {
      if (!layout.positions.has(edge.fromRegistry) || !layout.positions.has(edge.toRegistry)) continue;
      const outList = outgoingByNode.get(edge.fromRegistry) ?? [];
      outList.push(edge);
      outgoingByNode.set(edge.fromRegistry, outList);

      const inList = incomingByNode.get(edge.toRegistry) ?? [];
      inList.push(edge);
      incomingByNode.set(edge.toRegistry, inList);
    }

    const startYByEdge = new Map<string, number>();
    const endYByEdge = new Map<string, number>();

    for (const [reg, list] of outgoingByNode) {
      const pos = layout.positions.get(reg)!;
      list.sort((a, b) => {
        const ay = layout.positions.get(a.toRegistry)!.y;
        const by = layout.positions.get(b.toRegistry)!.y;
        return ay !== by ? ay - by : a.toRegistry.localeCompare(b.toRegistry);
      });
      const usable = NODE_H - PORT_PAD * 2;
      list.forEach((edge, idx) => {
        const y = list.length === 1 ? pos.y + NODE_H / 2 : pos.y + PORT_PAD + (usable * idx) / (list.length - 1);
        startYByEdge.set(edge.id, y);
      });
    }

    for (const [reg, list] of incomingByNode) {
      const pos = layout.positions.get(reg)!;
      list.sort((a, b) => {
        const ay = layout.positions.get(a.fromRegistry)!.y;
        const by = layout.positions.get(b.fromRegistry)!.y;
        return ay !== by ? ay - by : a.fromRegistry.localeCompare(b.fromRegistry);
      });
      const usable = NODE_H - PORT_PAD * 2;
      list.forEach((edge, idx) => {
        const y = list.length === 1 ? pos.y + NODE_H / 2 : pos.y + PORT_PAD + (usable * idx) / (list.length - 1);
        endYByEdge.set(edge.id, y);
      });
    }

    const allNodes = [...layout.positions.values()];
    const nodesByCol = new Map<number, typeof allNodes>();
    const CELL = 128;
    const occupiedGrid = new Map<string, Array<{ x: number; y: number; w: number; h: number }>>();
    const insertRect = (x: number, y: number, w: number, h: number) => {
      const minCx = Math.floor((x - 4) / CELL);
      const maxCx = Math.floor((x + w + 4) / CELL);
      const minCy = Math.floor((y - 4) / CELL);
      const maxCy = Math.floor((y + h + 4) / CELL);
      const rect = { x, y, w, h };
      for (let cx = minCx; cx <= maxCx; cx++) {
        for (let cy = minCy; cy <= maxCy; cy++) {
          const k = `${cx},${cy}`;
          let bucket = occupiedGrid.get(k);
          if (!bucket) {
            bucket = [];
            occupiedGrid.set(k, bucket);
          }
          bucket.push(rect);
        }
      }
    };
    const hasOverlap = (px: number, py: number, pw: number, ph: number): boolean => {
      const minCx = Math.floor((px - 4) / CELL);
      const maxCx = Math.floor((px + pw + 4) / CELL);
      const minCy = Math.floor((py - 4) / CELL);
      const maxCy = Math.floor((py + ph + 4) / CELL);
      for (let cx = minCx; cx <= maxCx; cx++) {
        for (let cy = minCy; cy <= maxCy; cy++) {
          const bucket = occupiedGrid.get(`${cx},${cy}`);
          if (!bucket) continue;
          for (let i = 0; i < bucket.length; i++) {
            const r = bucket[i];
            if (rectsOverlap(px, py, pw, ph, r.x, r.y, r.w, r.h, 4)) return true;
          }
        }
      }
      return false;
    };

    for (const n of allNodes) {
      let colList = nodesByCol.get(n.colIdx);
      if (!colList) {
        colList = [];
        nodesByCol.set(n.colIdx, colList);
      }
      colList.push(n);
      insertRect(n.x, n.y, NODE_W, NODE_H);
    }

    const candidateTs = [0.5, 0.38, 0.62, 0.3, 0.7, 0.24, 0.76];
    const runPillAvoidance = dependencies.edges.length <= 150;

    for (const edge of dependencies.edges) {
      const from = layout.positions.get(edge.fromRegistry);
      const to = layout.positions.get(edge.toRegistry);
      if (!from || !to) continue;

      const startX = from.x;
      const startY = startYByEdge.get(edge.id) ?? from.y + NODE_H / 2;
      const endX = to.x + NODE_W;
      const endY = endYByEdge.get(edge.id) ?? to.y + NODE_H / 2;

      const colSpan = Math.abs(from.colIdx - to.colIdx);
      let c1x = (startX + endX) / 2;
      let c1y = startY;
      let c2x = (startX + endX) / 2;
      let c2y = endY;

      // Only lift long-span edges that would pass through a card in an intermediate column
      if (colSpan > 1) {
        const minCol = Math.min(from.colIdx, to.colIdx);
        const maxCol = Math.max(from.colIdx, to.colIdx);
        let minBlockY = Number.POSITIVE_INFINITY;
        let maxBlockY = Number.NEGATIVE_INFINITY;
        let hasBlocking = false;
        for (let c = minCol + 1; c < maxCol; c++) {
          const colNodes = nodesByCol.get(c);
          if (!colNodes) continue;
          for (const n of colNodes) {
            const tAtNode = (n.x + NODE_W / 2 - startX) / (endX - startX || 1);
            const lineY = startY + (endY - startY) * tAtNode;
            if (lineY >= n.y - 12 && lineY <= n.y + NODE_H + 12) {
              hasBlocking = true;
              if (n.y < minBlockY) minBlockY = n.y;
              if (n.y + NODE_H > maxBlockY) maxBlockY = n.y + NODE_H;
            }
          }
        }

        if (hasBlocking) {
          const aboveY = minBlockY - ROW_GAP / 2;
          const belowY = maxBlockY + ROW_GAP / 2;
          const avgY = (startY + endY) / 2;
          const corridorY = Math.abs(aboveY - avgY) <= Math.abs(belowY - avgY) ? aboveY : belowY;

          c1x = startX - Math.min(72, Math.abs(startX - endX) * 0.25);
          c2x = endX + Math.min(72, Math.abs(startX - endX) * 0.25);
          c1y = corridorY;
          c2y = corridorY;
        }
      }

      const pathD = `M ${startX} ${startY} C ${c1x} ${c1y}, ${c2x} ${c2y}, ${endX} ${endY}`;

      // Pick a pill position on the curve that avoids cards and other pills via O(1) spatial hash
      let chosen = cubicPoint(0.5, startX, startY, c1x, c1y, c2x, c2y, endX, endY);
      if (runPillAvoidance) {
        let foundClean = false;

        for (const t of candidateTs) {
          const pt = cubicPoint(t, startX, startY, c1x, c1y, c2x, c2y, endX, endY);
          const px = pt.x - PILL_W / 2;
          const py = pt.y - PILL_H / 2;
          if (!hasOverlap(px, py, PILL_W, PILL_H)) {
            chosen = pt;
            foundClean = true;
            break;
          }
        }

        if (!foundClean) {
          for (const dy of [-26, 26, -52, 52]) {
            const pt = { x: chosen.x, y: chosen.y + dy };
            const px = pt.x - PILL_W / 2;
            const py = pt.y - PILL_H / 2;
            if (!hasOverlap(px, py, PILL_W, PILL_H)) {
              chosen = pt;
              break;
            }
          }
        }

        insertRect(chosen.x - PILL_W / 2, chosen.y - PILL_H / 2, PILL_W, PILL_H);
      }

      routes.set(edge.id, { pathD, labelX: chosen.x, labelY: chosen.y });
    }

    return routes;
  }, [dependencies, layout]);

  const activeEdge: UiDependencyEdge | null = useMemo(() => {
    if (!dependencies || !selectedEdgeId) return null;
    return dependencies.edges.find((e) => e.id === selectedEdgeId) ?? null;
  }, [dependencies, selectedEdgeId]);

  const activeNodeObj: UiDependencyNode | null = useMemo(() => {
    if (!dependencies || !selectedNode) return null;
    return dependencies.nodes.find((n) => n.registryName === selectedNode) ?? null;
  }, [dependencies, selectedNode]);

  if (loading && !dependencies) {
    return (
      <div className="h-64 flex items-center justify-center gap-2 text-xs text-muted-foreground">
        <Loader2 className="w-4 h-4 animate-spin" />
        Loading registry dependency graph...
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

  if (!dependencies) return null;

  return (
    <div className="lg:h-[calc(100vh-3.5rem)] overflow-y-auto py-3 sm:py-6">
      <div className="w-[90%] mx-auto space-y-5">
        {/* Summary Bar */}
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div className="space-y-1.5">
            <div className="flex flex-wrap items-center gap-2">
              <Badge variant="secondary">{dependencies.nodes.length} registries</Badge>
              <Badge variant="info">{dependencies.edges.length} cross-registry links</Badge>
              <Badge variant="violet">{dependencies.entityTypeReplacements.length} entity type replacements</Badge>
            </div>
            <p className="text-xs text-muted-foreground">
              Left-to-right topological dependency order. Click any registry or edge to inspect.
            </p>
          </div>

          <div className="flex items-center gap-1">
            <Button variant="outline" size="icon" onClick={zoomOut} title="Zoom out">
              <ZoomOut className="w-3.5 h-3.5" />
            </Button>
            <span className="text-[11px] font-mono tabular-nums w-11 text-center text-muted-foreground">
              {Math.round(zoom * 100)}%
            </span>
            <Button variant="outline" size="icon" onClick={zoomIn} title="Zoom in">
              <ZoomIn className="w-3.5 h-3.5" />
            </Button>
            <Button
              variant="outline"
              size="icon"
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

        {/* Interactive Graph Canvas */}
        <Card className="overflow-hidden">
          <CardHeader>
            <CardTitle>
              <Network className="w-4 h-4 text-muted-foreground" />
              Registry Dependency Graph
            </CardTitle>
            {dependencies.edges.length === 0 && (
              <span className="text-xs text-muted-foreground">No cross-registry foreign keys detected.</span>
            )}
          </CardHeader>
          <div
            ref={canvasRef}
            className="relative h-[360px] sm:h-[420px] bg-muted/20 overflow-hidden select-none cursor-grab active:cursor-grabbing touch-none"
            onPointerDown={(e) => {
              if ((e.target as HTMLElement).closest("[data-interactive='true']")) return;
              dragMovedRef.current = false;
              setDragging({ startX: e.clientX, startY: e.clientY, origX: pan.x, origY: pan.y });
            }}
            onPointerMove={(e) => {
              if (!dragging) return;
              if (Math.abs(e.clientX - dragging.startX) > 3 || Math.abs(e.clientY - dragging.startY) > 3) {
                dragMovedRef.current = true;
              }
              setPan({
                x: dragging.origX + (e.clientX - dragging.startX),
                y: dragging.origY + (e.clientY - dragging.startY),
              });
            }}
            onPointerUp={(e) => {
              if (dragging && !dragMovedRef.current && !(e.target as HTMLElement).closest("[data-interactive='true']")) {
                setSelectedNode(null);
                setSelectedEdgeId(null);
              }
              setDragging(null);
            }}
            onPointerLeave={() => setDragging(null)}
          >
            <svg width="100%" height="100%">
              <defs>
                <marker id="dep-arrow" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
                  <path d="M 0 1 L 10 5 L 0 9 z" className="fill-muted-foreground/70" />
                </marker>
                <marker id="dep-arrow-active" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
                  <path d="M 0 1 L 10 5 L 0 9 z" className="fill-sky-500" />
                </marker>
              </defs>

              <g transform={`translate(${pan.x}, ${pan.y}) scale(${zoom})`}>
                {(() => {
                  const hasSelection = selectedNode !== null || selectedEdgeId !== null;
                  const isEdgeActive = (edge: UiDependencyEdge) =>
                    selectedEdgeId === edge.id ||
                    selectedNode === edge.fromRegistry ||
                    selectedNode === edge.toRegistry ||
                    (!hasSelection && hoveredEdgeId === edge.id) ||
                    (hasSelection && hoveredEdgeId === edge.id);

                  const backgroundEdges: UiDependencyEdge[] = [];
                  const foregroundEdges: UiDependencyEdge[] = [];

                  for (const edge of dependencies.edges) {
                    if (!edgeRoutes.has(edge.id)) continue;
                    if (isEdgeActive(edge)) {
                      foregroundEdges.push(edge);
                    } else {
                      backgroundEdges.push(edge);
                    }
                  }

                  const renderEdge = (edge: UiDependencyEdge, isForeground: boolean) => {
                    const route = edgeRoutes.get(edge.id);
                    if (!route) return null;

                    const isSelectedOrConnected =
                      selectedEdgeId === edge.id ||
                      selectedNode === edge.fromRegistry ||
                      selectedNode === edge.toRegistry;
                    const isHovered = hoveredEdgeId === edge.id;
                    const isHighlighted = isSelectedOrConnected || isHovered;
                    const isDimmed = hasSelection && !isSelectedOrConnected;

                    return (
                      <g
                        key={edge.id}
                        data-interactive={isDimmed ? undefined : "true"}
                        className={isDimmed ? "pointer-events-none" : "cursor-pointer"}
                        opacity={isDimmed ? 0.2 : 1}
                        onMouseEnter={isDimmed ? undefined : () => setHoveredEdgeId(edge.id)}
                        onMouseLeave={isDimmed ? undefined : () => setHoveredEdgeId((prev) => (prev === edge.id ? null : prev))}
                        onClick={
                          isDimmed
                            ? undefined
                            : (e) => {
                                e.stopPropagation();
                                setSelectedEdgeId(edge.id);
                                setSelectedNode(null);
                              }
                        }
                      >
                        <path d={route.pathD} fill="none" stroke="transparent" strokeWidth={8} />
                        <path
                          d={route.pathD}
                          fill="none"
                          strokeWidth={isHighlighted ? 2.5 : 1.75}
                          className={isHighlighted ? "stroke-sky-500" : "stroke-muted-foreground/50"}
                          markerEnd={isHighlighted ? "url(#dep-arrow-active)" : "url(#dep-arrow)"}
                        />
                        <g transform={`translate(${route.labelX}, ${route.labelY})`}>
                          <rect
                            x={-PILL_W / 2}
                            y={-PILL_H / 2}
                            width={PILL_W}
                            height={PILL_H}
                            rx={11}
                            className={
                              isHighlighted
                                ? "fill-background stroke-sky-500"
                                : "fill-card stroke-border"
                            }
                            strokeWidth={isForeground && isHighlighted ? 1.5 : 1}
                          />
                          <text
                            textAnchor="middle"
                            dominantBaseline="central"
                            className={`text-[10px] font-mono font-semibold ${
                              isHighlighted ? "fill-sky-600 dark:fill-sky-400" : "fill-muted-foreground"
                            }`}
                          >
                            {edge.foreignKeys.length} FK{edge.foreignKeys.length === 1 ? "" : "s"}
                          </text>
                        </g>
                      </g>
                    );
                  };

                  return (
                    <>
                      {/* Layer 1: Background / dimmed edges */}
                      {backgroundEdges.map((edge) => renderEdge(edge, false))}

                      {/* Layer 2: Registry cards */}
                      {[...layout.positions.values()].map(({ x, y, node }) => {
                        const isSelected = selectedNode === node.registryName;
                        const isConnectedToSelection =
                          selectedNode !== null &&
                          (connectedByNode.get(selectedNode)?.has(node.registryName) ?? false);
                        const isConnectedToEdge =
                          activeEdge !== null &&
                          (activeEdge.fromRegistry === node.registryName || activeEdge.toRegistry === node.registryName);
                        const isDimmed =
                          (selectedNode !== null && !isSelected && !isConnectedToSelection) ||
                          (activeEdge !== null && !isConnectedToEdge);

                        return (
                          <g
                            key={node.registryName}
                            data-interactive="true"
                            transform={`translate(${x}, ${y})`}
                            opacity={isDimmed ? 0.35 : 1}
                            className="cursor-pointer"
                            onClick={(e) => {
                              e.stopPropagation();
                              setSelectedNode(node.registryName);
                              setSelectedEdgeId(null);
                            }}
                          >
                            <rect
                              width={NODE_W}
                              height={NODE_H}
                              rx={12}
                              className={`fill-card ${
                                isSelected ? "stroke-sky-500" : "stroke-border hover:stroke-foreground/40"
                              }`}
                              strokeWidth={isSelected ? 2 : 1.25}
                            />
                            <foreignObject width={NODE_W} height={NODE_H}>
                              <div className="h-full p-3 flex flex-col justify-between">
                                <div className="flex items-start justify-between gap-2">
                                  <span
                                    className="text-xs font-semibold text-foreground leading-snug [overflow-wrap:anywhere]"
                                    title={node.registryName}
                                  >
                                    {node.registryName}
                                  </span>
                                  <span className="px-2 py-0.5 text-[10px] font-mono font-semibold rounded-full bg-blue-600 text-white shadow-xs shrink-0">
                                    #{node.order}
                                  </span>
                                </div>
                                <div className="flex flex-wrap items-center gap-1 text-[10px] font-mono text-muted-foreground">
                                  <span>{node.entityCount} entities</span>
                                  {node.excludedCount > 0 && <span>· {node.excludedCount} RO</span>}
                                  <span>· {node.schemas.slice(0, 2).join(", ")}</span>
                                </div>
                                <div className="flex items-center justify-between text-[10px] font-mono text-muted-foreground border-t border-border/60 pt-1.5">
                                  <span>In: {node.incomingCount} FKs</span>
                                  <span>Out: {node.outgoingCount} FKs</span>
                                </div>
                              </div>
                            </foreignObject>
                          </g>
                        );
                      })}

                      {/* Layer 3: Active / hovered edges & pills on top */}
                      {foregroundEdges.map((edge) => renderEdge(edge, true))}
                    </>
                  );
                })()}
              </g>
            </svg>
          </div>
        </Card>

        {/* Selected Node Inspector */}
        {activeNodeObj && (
          <Card className="overflow-hidden">
            <CardHeader>
              <CardTitle>
                <Layers className="w-4 h-4 text-muted-foreground" />
                {activeNodeObj.registryName}
                <Badge variant="outline">Dependency Order #{activeNodeObj.order}</Badge>
              </CardTitle>
              <div className="flex items-center gap-2">
                <Button variant="outline" size="sm" onClick={() => onOpenInEntities(activeNodeObj.registryName)}>
                  <Table2 className="w-3.5 h-3.5" />
                  Entities
                </Button>
                <Button variant="outline" size="sm" onClick={() => onOpenInErd(activeNodeObj.registryName)}>
                  <GitFork className="w-3.5 h-3.5" />
                  Open in ERD
                </Button>
              </div>
            </CardHeader>
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>Entities</TableHead>
                  <TableHead>Excluded / ReadOnly</TableHead>
                  <TableHead>Schemas</TableHead>
                  <TableHead>Incoming Cross-Registry FKs</TableHead>
                  <TableHead>Outgoing Cross-Registry FKs</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                <TableRow>
                  <TableCell className="font-mono font-semibold tabular-nums">
                    {activeNodeObj.entityCount}
                  </TableCell>
                  <TableCell className="font-mono tabular-nums">
                    {activeNodeObj.excludedCount}
                  </TableCell>
                  <TableCell className="font-mono">
                    <div className="flex flex-wrap gap-1">
                      {activeNodeObj.schemas.map((s) => (
                        <Badge key={s} variant="secondary" className="font-mono">
                          {s}
                        </Badge>
                      ))}
                    </div>
                  </TableCell>
                  <TableCell className="font-mono tabular-nums">
                    {activeNodeObj.incomingCount}
                  </TableCell>
                  <TableCell className="font-mono tabular-nums">
                    {activeNodeObj.outgoingCount}
                  </TableCell>
                </TableRow>
              </TableBody>
            </Table>
          </Card>
        )}

        {/* Selected Edge FK Inspector */}
        {activeEdge && (
          <Card className="overflow-hidden">
            <CardHeader>
              <CardTitle>
                <Link2 className="w-4 h-4 text-muted-foreground" />
                <span>{activeEdge.fromRegistry}</span>
                <ArrowRight className="w-3.5 h-3.5 text-muted-foreground" />
                <span>{activeEdge.toRegistry}</span>
                <Badge variant="info">{activeEdge.foreignKeys.length} FKs</Badge>
              </CardTitle>
            </CardHeader>
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>Constraint</TableHead>
                  <TableHead>From Table</TableHead>
                  <TableHead>References</TableHead>
                  <TableHead>On Delete</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {activeEdge.foreignKeys.map((fk) => (
                  <TableRow key={`${fk.fromTable}-${fk.constraintName}`}>
                    <TableCell className="font-mono font-medium">
                      {fk.constraintName}
                      {fk.isCircular && <Badge variant="warning" className="ml-1.5">DEFERRED</Badge>}
                    </TableCell>
                    <TableCell className="font-mono">
                      <div>{fk.fromTable}({fk.fromColumns.join(", ")})</div>
                      <div className="text-[11px] text-muted-foreground mt-0.5">
                        {fk.fromEntity}{fk.fromProperties.length > 0 ? `.${fk.fromProperties.join(", ")}` : ""}
                      </div>
                    </TableCell>
                    <TableCell className="font-mono">
                      <div className="text-sky-700 dark:text-sky-400">{fk.toTable}({fk.toColumns.join(", ")})</div>
                      <div className="text-[11px] text-muted-foreground mt-0.5">
                        {fk.toEntity}{fk.toProperties.length > 0 ? `.${fk.toProperties.join(", ")}` : ""}
                      </div>
                    </TableCell>
                    <TableCell>
                      <Badge variant="outline">{fk.onDelete.toUpperCase()}</Badge>
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </Card>
        )}

        {/* Entity Type Replacements */}
        <Card className="overflow-hidden">
          <CardHeader>
            <CardTitle>
              <Layers className="w-4 h-4 text-muted-foreground" />
              Entity Type Replacements ({dependencies.entityTypeReplacements.length})
            </CardTitle>
          </CardHeader>
          {dependencies.entityTypeReplacements.length === 0 ? (
            <CardContent className="text-xs text-muted-foreground">
              No <code className="font-mono">ReplaceEntityTypes(...)</code> mappings configured.
            </CardContent>
          ) : (
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>Source Type</TableHead>
                  <TableHead>Owning Entity</TableHead>
                  <TableHead>Owning Registry</TableHead>
                  <TableHead>Target Table</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {dependencies.entityTypeReplacements.map((r) => (
                  <TableRow key={r.sourceEntity}>
                    <TableCell className="font-mono font-medium">
                      <div>{r.shortSourceEntity}</div>
                      <div className="text-[11px] text-muted-foreground font-normal">{r.sourceEntity}</div>
                    </TableCell>
                    <TableCell className="font-mono">
                      <div>{r.shortTargetEntity}</div>
                      <div className="text-[11px] text-muted-foreground font-normal">{r.targetEntity}</div>
                    </TableCell>
                    <TableCell className="font-mono">{r.targetRegistry ?? "—"}</TableCell>
                    <TableCell className="font-mono text-sky-700 dark:text-sky-400">
                      {r.targetTable ?? "—"}
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          )}
        </Card>
      </div>
    </div>
  );
}

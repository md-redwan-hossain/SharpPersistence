import { useCallback, useEffect, useRef, useState } from "react";

export interface PanZoomOptions {
  initialPan: { x: number; y: number };
  minZoom: number;
  maxZoom?: number;
  wheelStep?: number;
  zoomStep?: number;
  wheelRebindKey?: unknown;
}

export interface DragState {
  startX: number;
  startY: number;
  origX: number;
  origY: number;
}

export function usePanZoom({
  initialPan,
  minZoom,
  maxZoom = 2,
  wheelStep = 0.1,
  zoomStep = 0.15,
  wheelRebindKey,
}: PanZoomOptions) {
  const [zoom, setZoom] = useState(1);
  const [pan, setPan] = useState(initialPan);
  const [dragging, setDragging] = useState<DragState | null>(null);
  const [wheelZoomEnabled, setWheelZoomEnabled] = useState(false);
  const canvasRef = useRef<HTMLDivElement | null>(null);

  useEffect(() => {
    const el = canvasRef.current;
    if (!el || !wheelZoomEnabled) return;
    const onWheel = (e: WheelEvent) => {
      e.preventDefault();
      const delta = e.deltaY < 0 ? wheelStep : -wheelStep;
      setZoom((z) => Math.min(maxZoom, Math.max(minZoom, +(z + delta).toFixed(2))));
    };
    el.addEventListener("wheel", onWheel, { passive: false });
    return () => el.removeEventListener("wheel", onWheel);
  }, [wheelZoomEnabled, wheelStep, minZoom, maxZoom, wheelRebindKey]);

  const zoomIn = useCallback(() => {
    setZoom((z) => Math.min(maxZoom, +(z + zoomStep).toFixed(2)));
  }, [maxZoom, zoomStep]);

  const zoomOut = useCallback(() => {
    setZoom((z) => Math.max(minZoom, +(z - zoomStep).toFixed(2)));
  }, [minZoom, zoomStep]);

  const reset = useCallback(() => {
    setZoom(1);
    setPan({ x: initialPan.x, y: initialPan.y });
  }, [initialPan.x, initialPan.y]);

  return {
    zoom,
    setZoom,
    pan,
    setPan,
    dragging,
    setDragging,
    wheelZoomEnabled,
    setWheelZoomEnabled,
    canvasRef,
    zoomIn,
    zoomOut,
    reset,
  };
}

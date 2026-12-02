import { useEffect, useMemo, useState } from "react";
import {
  AlertTriangle,
  CheckCircle2,
  ChevronDown,
  ChevronRight,
  Database,
  Info,
  Loader2,
  RefreshCw,
  X,
  XCircle,
} from "lucide-react";
import type { UiLiveDiffItem, UiTableLiveDiff } from "../schemas/apiSchemas";
import { Badge } from "./ui/badge";
import { Button } from "./ui/button";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "./ui/table";

interface Props {
  open: boolean;
  entityName: string;
  qualifiedName: string;
  diff: UiTableLiveDiff | null;
  loading: boolean;
  error: string | null;
  onRefresh: () => void;
  onClose: () => void;
}

function formatKindLabel(kind: string): string {
  switch (kind) {
    case "MissingInDb":
      return "Missing in DB";
    case "ExtraInDb":
      return "Extra in DB";
    case "TypeMismatch":
      return "Type mismatch";
    case "NullabilityMismatch":
      return "Nullability";
    case "Mismatch":
      return "Mismatch";
    default:
      return kind;
  }
}

function formatCategoryLabel(category: string): string {
  switch (category) {
    case "PrimaryKey":
      return "PK";
    case "ForeignKey":
      return "FK";
    case "CheckConstraint":
      return "Check";
    default:
      return category;
  }
}

function DiffRowsTable({ items }: { items: UiLiveDiffItem[] }) {
  return (
    <div className="rounded-lg border border-border overflow-hidden">
      <Table>
        <TableHeader>
          <TableRow>
            <TableHead className="w-24">Object</TableHead>
            <TableHead>Target</TableHead>
            <TableHead className="w-28">Diff</TableHead>
            <TableHead>Expected (Model)</TableHead>
            <TableHead>Actual (Live DB)</TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {items.map((item, idx) => (
            <TableRow key={`${item.category}-${item.target ?? "table"}-${item.kind}-${idx}`}>
              <TableCell className="whitespace-nowrap">
                <div className="flex items-center gap-1.5">
                  {item.severity === "Error" && <XCircle className="w-3.5 h-3.5 text-rose-500 shrink-0" />}
                  {item.severity === "Warning" && <AlertTriangle className="w-3.5 h-3.5 text-amber-500 shrink-0" />}
                  {item.severity === "Info" && <Info className="w-3.5 h-3.5 text-muted-foreground shrink-0" />}
                  <span className="text-xs text-muted-foreground font-mono">
                    {formatCategoryLabel(item.category)}
                  </span>
                </div>
              </TableCell>
              <TableCell className="font-mono text-xs">
                {item.target ? (
                  <span className="inline-flex items-center px-2 py-0.5 rounded-full border border-border/80 bg-muted/60 text-[11px] font-mono text-foreground">
                    {item.target}
                  </span>
                ) : (
                  <span className="text-muted-foreground">—</span>
                )}
              </TableCell>
              <TableCell className="whitespace-nowrap">
                <Badge variant="secondary" className="font-mono text-[11px]">
                  {formatKindLabel(item.kind)}
                </Badge>
              </TableCell>
              <TableCell className="font-mono text-xs text-foreground break-words">
                {item.expected ?? <span className="text-muted-foreground">—</span>}
              </TableCell>
              <TableCell className="font-mono text-xs text-foreground break-words">
                {item.actual ?? <span className="text-muted-foreground">—</span>}
              </TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </div>
  );
}

export function LiveDbDiffModal({
  open,
  entityName,
  qualifiedName,
  diff,
  loading,
  error,
  onRefresh,
  onClose,
}: Props) {
  const [showUnmapped, setShowUnmapped] = useState(false);

  useEffect(() => {
    if (open) setShowUnmapped(false);
  }, [open]);

  useEffect(() => {
    if (!open) return;
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === "Escape") onClose();
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [open, onClose]);

  const { actionItems, infoItems } = useMemo(() => {
    const items = diff?.items ?? [];
    return {
      actionItems: items.filter((i) => i.severity !== "Info"),
      infoItems: items.filter((i) => i.severity === "Info"),
    };
  }, [diff]);

  if (!open) return null;

  const effectiveError = error ?? diff?.error ?? null;

  return (
    <div
      className="fixed inset-0 z-50 bg-black/50 backdrop-blur-[1px] flex items-center justify-center p-3 sm:p-6"
      onClick={onClose}
      role="dialog"
      aria-modal="true"
      aria-label={`Live DB Diff for ${entityName}`}
    >
      <div
        className="w-full max-w-4xl max-h-[85vh] bg-card border border-border rounded-xl shadow-xl flex flex-col overflow-hidden"
        onClick={(e) => e.stopPropagation()}
      >
        {/* Header */}
        <div className="px-4 sm:px-5 py-3.5 border-b border-border flex items-center justify-between gap-3">
          <div className="flex flex-wrap items-center gap-2 min-w-0">
            <Database className="w-4 h-4 text-muted-foreground shrink-0" />
            <span className="text-sm font-semibold text-foreground truncate">{entityName}</span>
            <span className="inline-flex items-center px-2 py-0.5 rounded-full border border-border/80 bg-muted/60 text-[11px] font-mono text-muted-foreground">
              {qualifiedName}
            </span>
            {!loading && diff?.connected && (
              diff.tableExists ? (
                actionItems.length === 0 ? (
                  <Badge variant="success">In sync</Badge>
                ) : (
                  <Badge variant="destructive">
                    {actionItems.length} {actionItems.length === 1 ? "diff" : "diffs"}
                  </Badge>
                )
              ) : (
                <Badge variant="destructive">Missing in DB</Badge>
              )
            )}
            {!loading && diff && (
              <span className="text-[11px] font-mono text-muted-foreground">
                {diff.elapsedMs}ms
              </span>
            )}
          </div>

          <div className="flex items-center gap-1.5 shrink-0">
            <Button
              size="sm"
              variant="outline"
              onClick={onRefresh}
              disabled={loading}
              className="text-xs"
            >
              <RefreshCw className={`w-3.5 h-3.5 ${loading ? "animate-spin" : ""}`} />
              Re-check
            </Button>
            <Button size="icon" variant="ghost" onClick={onClose} aria-label="Close">
              <X className="w-4 h-4" />
            </Button>
          </div>
        </div>

        {/* Body */}
        <div className="flex-1 overflow-y-auto p-4 sm:p-5 space-y-4">
          {loading ? (
            <div className="h-40 flex items-center justify-center gap-2 text-xs text-muted-foreground">
              <Loader2 className="w-4 h-4 animate-spin" />
              Comparing C# model against live database...
            </div>
          ) : effectiveError ? (
            <div className="rounded-lg border border-rose-500/30 bg-rose-500/[0.04] p-4 flex items-start gap-2.5 text-xs text-rose-600 dark:text-rose-400">
              <XCircle className="w-4 h-4 shrink-0 mt-0.5" />
              <div className="space-y-1 min-w-0">
                <div className="font-semibold">Live database check failed</div>
                <div className="font-mono break-words">{effectiveError}</div>
              </div>
            </div>
          ) : diff && diff.connected ? (
            <>
              {actionItems.length === 0 ? (
                <div className="rounded-lg border border-border bg-muted/30 p-4 flex items-center gap-2.5 text-xs text-foreground">
                  <CheckCircle2 className="w-4 h-4 text-emerald-500 shrink-0" />
                  <span>
                    All mapped columns and constraints on{" "}
                    <code className="px-1.5 py-0.5 rounded bg-muted font-mono text-[11px]">{qualifiedName}</code>{" "}
                    match the live database.
                  </span>
                </div>
              ) : (
                <DiffRowsTable items={actionItems} />
              )}

              {infoItems.length > 0 && (
                <div className="space-y-2">
                  <button
                    type="button"
                    onClick={() => setShowUnmapped((v) => !v)}
                    className="flex items-center gap-1.5 text-xs text-muted-foreground hover:text-foreground transition cursor-pointer"
                  >
                    {showUnmapped ? (
                      <ChevronDown className="w-3.5 h-3.5" />
                    ) : (
                      <ChevronRight className="w-3.5 h-3.5" />
                    )}
                    <span>
                      Unmapped in C# ({infoItems.length} {infoItems.length === 1 ? "object" : "objects"} in live DB)
                    </span>
                  </button>
                  {showUnmapped && <DiffRowsTable items={infoItems} />}
                </div>
              )}
            </>
          ) : null}
        </div>
      </div>
    </div>
  );
}

import { ChevronLeft, ChevronRight } from "lucide-react";
import { Button } from "./button";

interface PaginationBarProps {
  offset: number;
  limit: number;
  filteredCount: number;
  returnedCount: number;
  loading?: boolean;
  onOffsetChange: (nextOffset: number) => void;
  onLimitChange?: (nextLimit: number) => void;
  pageSizeOptions?: readonly number[];
  itemLabel?: string;
  className?: string;
}

export function PaginationBar({
  offset,
  limit,
  filteredCount,
  returnedCount,
  loading = false,
  onOffsetChange,
  onLimitChange,
  pageSizeOptions = [25, 50, 100],
  itemLabel = "results",
  className,
}: PaginationBarProps) {
  if (offset === 0 && filteredCount <= limit) {
    return null;
  }

  const startRow = filteredCount === 0 || returnedCount === 0 ? 0 : offset + 1;
  const endRow = filteredCount === 0 ? 0 : Math.min(offset + returnedCount, filteredCount);
  const canPrev = offset > 0 && !loading;
  const canNext = offset + limit < filteredCount && !loading;

  return (
    <div className={`flex flex-wrap items-center justify-between gap-2 pt-2 text-xs text-muted-foreground${className ? ` ${className}` : ""}`}>
      <span>
        {filteredCount === 0
          ? `Showing 0 ${itemLabel}`
          : `Showing ${startRow.toLocaleString()}–${endRow.toLocaleString()} of ${filteredCount.toLocaleString()} ${itemLabel}`}
      </span>
      <div className="flex items-center gap-2">
        {onLimitChange && (
          <select
            aria-label="Page size"
            value={limit}
            disabled={loading}
            onChange={(e) => {
              onLimitChange(Number(e.target.value));
            }}
            className="h-7 rounded-md border border-border bg-background px-2 text-xs text-foreground focus:outline-none focus:ring-1 focus:ring-ring"
          >
            {pageSizeOptions.map((size) => (
              <option key={size} value={size}>
                {size} / page
              </option>
            ))}
          </select>
        )}
        <Button
          size="sm"
          variant="outline"
          disabled={!canPrev}
          onClick={() => onOffsetChange(Math.max(0, offset - limit))}
        >
          <ChevronLeft className="w-3.5 h-3.5" />
          Previous
        </Button>
        <Button
          size="sm"
          variant="outline"
          disabled={!canNext}
          onClick={() => onOffsetChange(offset + limit)}
        >
          Next
          <ChevronRight className="w-3.5 h-3.5" />
        </Button>
      </div>
    </div>
  );
}

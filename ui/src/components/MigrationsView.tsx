import { useState } from "react";
import { Database, FileCode2, GitCompareArrows, Wand2, Wrench } from "lucide-react";
import type { UiAdaptReport, UiDryRun, UiMigrationStatus, UiRepairScan } from "../schemas/apiSchemas";
import { Badge } from "./ui/badge";
import { RunlistView } from "./RunlistView";
import { DryRunView } from "./DryRunView";
import { RepairView } from "./RepairView";
import { AdaptView } from "./AdaptView";
import { IdempotencyView } from "./IdempotencyView";

type SubTab = "runlist" | "dry-run" | "repair" | "adapt" | "idempotent";

interface Props {
  defaultDialect: string;
  runlistCount: number;
  registries: string[];
  migrationStatus: UiMigrationStatus | null;
  onMigrationStatusLoaded: (data: UiMigrationStatus) => void;
  dryRun: UiDryRun | null;
  onDryRunLoaded: (data: UiDryRun) => void;
  repairScan: UiRepairScan | null;
  onRepairScanLoaded: (data: UiRepairScan) => void;
  adaptReport: UiAdaptReport | null;
  adaptScannedRegistry: string | null;
  onAdaptReportLoaded: (data: UiAdaptReport | null, registry: string | null) => void;
}

export function MigrationsView({
  defaultDialect,
  runlistCount,
  registries,
  migrationStatus,
  onMigrationStatusLoaded,
  dryRun,
  onDryRunLoaded,
  repairScan,
  onRepairScanLoaded,
  adaptReport,
  adaptScannedRegistry,
  onAdaptReportLoaded,
}: Props) {
  const [subTab, setSubTab] = useState<SubTab>("runlist");
  const [visitedTabs, setVisitedTabs] = useState<Record<SubTab, boolean>>({
    runlist: true,
    "dry-run": false,
    repair: false,
    adapt: false,
    idempotent: false,
  });

  const selectSubTab = (next: SubTab) => {
    setSubTab(next);
    setVisitedTabs((prev) => (prev[next] ? prev : { ...prev, [next]: true }));
  };

  const missingCount = repairScan
    ? (repairScan.totalMissingCount ||
        repairScan.registriesWithMissing.reduce((acc, r) => acc + r.missingObjects.length, 0))
    : 0;

  const adaptNeedsAlignment = adaptReport
    ? (adaptReport.needsAlignmentCount || adaptReport.tables.filter((t) => !t.isAligned).length)
    : 0;

  return (
    <div className="flex flex-col">
      {/* Sub-navigation bar */}
      <div className="px-3 sm:px-4 py-2 border-b border-border bg-muted/30 flex flex-wrap items-center justify-between gap-2">
        <div className="inline-flex max-w-full overflow-x-auto items-center rounded-lg bg-muted p-0.5 border border-border">
          <button
            onClick={() => selectSubTab("runlist")}
            className={`inline-flex shrink-0 whitespace-nowrap items-center gap-1.5 px-3 py-1 rounded-md text-xs font-medium transition cursor-pointer ${
              subTab === "runlist"
                ? "bg-background text-foreground shadow-xs"
                : "text-muted-foreground hover:text-foreground"
            }`}
          >
            <FileCode2 className="w-3.5 h-3.5" />
            Runlist
            <Badge variant="secondary" className="ml-0.5 px-1.5 py-0 text-[10px]">
              {runlistCount}
            </Badge>
            {migrationStatus && migrationStatus.checksumMismatchCount > 0 && (
              <Badge variant="destructive" className="px-1.5 py-0 text-[10px]">
                {migrationStatus.checksumMismatchCount} mismatch
              </Badge>
            )}
            {migrationStatus && migrationStatus.pendingCount > 0 && (
              <Badge variant="warning" className="px-1.5 py-0 text-[10px]">
                {migrationStatus.pendingCount} pending
              </Badge>
            )}
          </button>

          <button
            onClick={() => selectSubTab("dry-run")}
            className={`inline-flex shrink-0 whitespace-nowrap items-center gap-1.5 px-3 py-1 rounded-md text-xs font-medium transition cursor-pointer ${
              subTab === "dry-run"
                ? "bg-background text-foreground shadow-xs"
                : "text-muted-foreground hover:text-foreground"
            }`}
          >
            <GitCompareArrows className="w-3.5 h-3.5" />
            Pending Model Changes
            {dryRun && dryRun.changedRegistryCount > 0 && (
              <Badge
                variant={dryRun.dropCount > 0 ? "destructive" : "warning"}
                className="ml-0.5 px-1.5 py-0 text-[10px]"
              >
                {dryRun.changedRegistryCount}
              </Badge>
            )}
          </button>

          <button
            onClick={() => selectSubTab("repair")}
            className={`inline-flex shrink-0 whitespace-nowrap items-center gap-1.5 px-3 py-1 rounded-md text-xs font-medium transition cursor-pointer ${
              subTab === "repair"
                ? "bg-background text-foreground shadow-xs"
                : "text-muted-foreground hover:text-foreground"
            }`}
          >
            <Wrench className="w-3.5 h-3.5" />
            Repair
            {repairScan && missingCount > 0 && (
              <Badge variant="warning" className="ml-0.5 px-1.5 py-0 text-[10px]">
                {missingCount}
              </Badge>
            )}
          </button>

          <button
            onClick={() => selectSubTab("adapt")}
            className={`inline-flex shrink-0 whitespace-nowrap items-center gap-1.5 px-3 py-1 rounded-md text-xs font-medium transition cursor-pointer ${
              subTab === "adapt"
                ? "bg-background text-foreground shadow-xs"
                : "text-muted-foreground hover:text-foreground"
            }`}
          >
            <Database className="w-3.5 h-3.5" />
            Adapt
            {adaptReport && adaptNeedsAlignment > 0 && (
              <Badge variant="secondary" className="ml-0.5 px-1.5 py-0 text-[10px]">
                {adaptNeedsAlignment}
              </Badge>
            )}
          </button>

          <button
            onClick={() => selectSubTab("idempotent")}
            className={`inline-flex shrink-0 whitespace-nowrap items-center gap-1.5 px-3 py-1 rounded-md text-xs font-medium transition cursor-pointer ${
              subTab === "idempotent"
                ? "bg-background text-foreground shadow-xs"
                : "text-muted-foreground hover:text-foreground"
            }`}
          >
            <Wand2 className="w-3.5 h-3.5" />
            Idempotent SQL
          </button>
        </div>

        <span className="text-[11px] text-muted-foreground hidden sm:inline">
          {subTab === "runlist"
            ? "Effective migration script execution order"
            : subTab === "dry-run"
              ? "Read-only preview of pending changes vs. EntityWarden/Snapshots"
              : subTab === "repair"
                ? "Read-only live scan for missing objects from applied scripts"
                : subTab === "adapt"
                  ? "Read-only DB to C# model adaptation report (live DB as source of truth)"
                  : "Convert raw DDL or --allow-empty scripts to idempotent SQL"}
        </span>
      </div>

      <div className={subTab === "runlist" ? "" : "hidden"}>
        {visitedTabs.runlist && (
          <RunlistView
            migrationStatus={migrationStatus}
            onMigrationStatusLoaded={onMigrationStatusLoaded}
          />
        )}
      </div>
      <div className={subTab === "dry-run" ? "" : "hidden"}>
        {visitedTabs["dry-run"] && (
          <DryRunView dryRun={dryRun} onLoaded={onDryRunLoaded} />
        )}
      </div>
      <div className={subTab === "repair" ? "" : "hidden"}>
        {visitedTabs.repair && (
          <RepairView scan={repairScan} onScanLoaded={onRepairScanLoaded} />
        )}
      </div>
      <div className={subTab === "adapt" ? "" : "hidden"}>
        {visitedTabs.adapt && (
          <AdaptView
            registries={registries}
            report={adaptReport}
            scannedRegistry={adaptScannedRegistry}
            onReportLoaded={onAdaptReportLoaded}
          />
        )}
      </div>
      <div className={subTab === "idempotent" ? "" : "hidden"}>
        {visitedTabs.idempotent && (
          <IdempotencyView defaultDialect={defaultDialect} />
        )}
      </div>
    </div>
  );
}

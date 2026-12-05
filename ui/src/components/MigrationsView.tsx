import { useState } from "react";
import { Database, FileCode2, GitCompareArrows, Wrench } from "lucide-react";
import type { UiAdaptReport, UiDryRun, UiMigrationStatus, UiRepairScan } from "../schemas/apiSchemas";
import { Badge } from "./ui/badge";
import { RunlistView } from "./RunlistView";
import { DryRunView } from "./DryRunView";
import { RepairView } from "./RepairView";
import { AdaptView } from "./AdaptView";

type SubTab = "runlist" | "dry-run" | "repair" | "adapt";

interface Props {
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

  const missingCount = repairScan
    ? repairScan.registriesWithMissing.reduce((acc, r) => acc + r.missingObjects.length, 0)
    : 0;

  const adaptNeedsAlignment = adaptReport
    ? adaptReport.tables.filter((t) => !t.isAligned).length
    : 0;

  return (
    <div className="flex flex-col">
      {/* Sub-navigation bar */}
      <div className="px-3 sm:px-4 py-2 border-b border-border bg-muted/30 flex flex-wrap items-center justify-between gap-2">
        <div className="inline-flex max-w-full overflow-x-auto items-center rounded-lg bg-muted p-0.5 border border-border">
          <button
            onClick={() => setSubTab("runlist")}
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
            onClick={() => setSubTab("dry-run")}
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
            onClick={() => setSubTab("repair")}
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
            onClick={() => setSubTab("adapt")}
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
        </div>

        <span className="text-[11px] text-muted-foreground hidden sm:inline">
          {subTab === "runlist"
            ? "Effective migration script execution order"
            : subTab === "dry-run"
              ? "Read-only preview of pending changes vs. DbMigrator/Snapshots"
              : subTab === "repair"
                ? "Read-only live scan for missing objects from applied scripts"
                : "Read-only DB to C# model adaptation report (live DB as source of truth)"}
        </span>
      </div>

      {subTab === "runlist" ? (
        <RunlistView
          migrationStatus={migrationStatus}
          onMigrationStatusLoaded={onMigrationStatusLoaded}
        />
      ) : subTab === "dry-run" ? (
        <DryRunView dryRun={dryRun} onLoaded={onDryRunLoaded} />
      ) : subTab === "repair" ? (
        <RepairView scan={repairScan} onScanLoaded={onRepairScanLoaded} />
      ) : (
        <AdaptView
          registries={registries}
          report={adaptReport}
          scannedRegistry={adaptScannedRegistry}
          onReportLoaded={onAdaptReportLoaded}
        />
      )}
    </div>
  );
}

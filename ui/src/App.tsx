import { useEffect, useMemo, useState } from "react";
import {
  Columns3,
  Database,
  FileCode2,
  GitFork,
  Link2,
  ListFilter,
  Loader2,
  Monitor,
  Moon,
  Network,
  Search,
  ShieldCheck,
  Stethoscope,
  Sun,
  Table2,
} from "lucide-react";
import {
  fetchValidatedJson,
  UiOverviewSchema,
  UiSearchResponseSchema,
  type UiAdaptReport,
  type UiDependencies,
  type UiDoctor,
  type UiDryRun,
  type UiMigrationStatus,
  type UiOverview,
  type UiRepairScan,
  type UiSearchHit,
} from "./schemas/apiSchemas";
import { useTheme } from "./hooks/useTheme";
import { API_ROUTES } from "./lib/apiRoutes";
import { EntityExplorer, tableKey } from "./components/EntityExplorer";
import { ErdView } from "./components/ErdView";
import { DependenciesView } from "./components/DependenciesView";
import { MigrationsView } from "./components/MigrationsView";
import { DoctorView } from "./components/DoctorView";
import { Badge } from "./components/ui/badge";
import { Button } from "./components/ui/button";
import { Card, CardContent } from "./components/ui/card";
import {
  CommandDialog,
  CommandEmpty,
  CommandGroup,
  CommandInput,
  CommandItem,
  CommandList,
} from "./components/ui/command";
import { Tabs, TabsList, TabsTrigger } from "./components/ui/tabs";

type Tab = "entities" | "erd" | "dependencies" | "migrations" | "doctor";

export function App() {
  const { mode: themeMode, cycleTheme } = useTheme();
  const [overview, setOverview] = useState<UiOverview | null>(null);
  const [dependencies, setDependencies] = useState<UiDependencies | null>(null);
  const [dryRun, setDryRun] = useState<UiDryRun | null>(null);
  const [migrationStatus, setMigrationStatus] = useState<UiMigrationStatus | null>(null);
  const [repairScan, setRepairScan] = useState<UiRepairScan | null>(null);
  const [adaptReport, setAdaptReport] = useState<UiAdaptReport | null>(null);
  const [adaptScannedRegistry, setAdaptScannedRegistry] = useState<string | null>(null);
  const [doctor, setDoctor] = useState<UiDoctor | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [tab, setTab] = useState<Tab>("entities");
  const [visitedTabs, setVisitedTabs] = useState<Set<Tab>>(() => new Set<Tab>(["entities"]));
  const switchTab = (next: Tab) => {
    setTab(next);
    setVisitedTabs((prev) => {
      if (prev.has(next)) return prev;
      const copy = new Set(prev);
      copy.add(next);
      return copy;
    });
  };
  const [selectedTableKey, setSelectedTableKey] = useState<string | null>(null);
  const [erdRegistryFilter, setErdRegistryFilter] = useState<string | null>(null);

  // Command palette state + debounced server-side column/index/FK/constraint search
  const [cmdOpen, setCmdOpen] = useState(false);
  const [cmdQuery, setCmdQuery] = useState("");
  const [searchHits, setSearchHits] = useState<UiSearchHit[]>([]);
  const [searching, setSearching] = useState(false);

  useEffect(() => {
    const controller = new AbortController();
    fetchValidatedJson(API_ROUTES.overview, UiOverviewSchema, controller.signal)
      .then(setOverview)
      .catch((err: unknown) => {
        if (controller.signal.aborted) return;
        setError(err instanceof Error ? err.message : String(err));
      });
    return () => controller.abort();
  }, []);

  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      if ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === "k") {
        e.preventDefault();
        setCmdOpen((open) => !open);
      }
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, []);

  useEffect(() => {
    const q = cmdQuery.trim();
    if (!cmdOpen || q.length < 2) {
      setSearchHits([]);
      setSearching(false);
      return;
    }

    const controller = new AbortController();
    setSearching(true);
    const timer = window.setTimeout(() => {
      fetchValidatedJson(
        API_ROUTES.search(q),
        UiSearchResponseSchema,
        controller.signal
      )
        .then((res) => setSearchHits(res.hits))
        .catch(() => {
          if (!controller.signal.aborted) setSearchHits([]);
        })
        .finally(() => {
          if (!controller.signal.aborted) setSearching(false);
        });
    }, 150);

    return () => {
      window.clearTimeout(timer);
      controller.abort();
    };
  }, [cmdOpen, cmdQuery]);

  const matchingEntityGroups = useMemo(() => {
    if (!cmdOpen || !overview) return [];
    const q = cmdQuery.trim().toLowerCase();
    const groups: { name: string; tables: UiOverview["registries"][number]["tables"] }[] = [];
    let remaining = 50;

    for (const reg of overview.registries) {
      if (remaining <= 0) break;
      const matches: UiOverview["registries"][number]["tables"] = [];
      for (const t of reg.tables) {
        if (
          !q ||
          t.shortEntityName.toLowerCase().includes(q) ||
          t.qualifiedName.toLowerCase().includes(q) ||
          reg.name.toLowerCase().includes(q)
        ) {
          matches.push(t);
          remaining--;
          if (remaining <= 0) break;
        }
      }
      if (matches.length > 0) {
        groups.push({ name: reg.name, tables: matches });
      }
    }

    return groups;
  }, [cmdOpen, cmdQuery, overview]);

  const groupedHits = useMemo(() => {
    const localEntityKeys = new Set<string>();
    for (const g of matchingEntityGroups) {
      for (const t of g.tables) {
        localEntityKeys.add(`${t.registryName}::${t.entityName}`);
      }
    }

    const entities: UiSearchHit[] = [];
    const columns: UiSearchHit[] = [];
    const indexes: UiSearchHit[] = [];
    const foreignKeys: UiSearchHit[] = [];
    const constraints: UiSearchHit[] = [];

    for (const h of searchHits) {
      if (h.kind === "Entity") {
        if (!localEntityKeys.has(`${h.registryName}::${h.entityName}`)) {
          entities.push(h);
        }
      } else if (h.kind === "Column") columns.push(h);
      else if (h.kind === "Index") indexes.push(h);
      else if (h.kind === "ForeignKey") foreignKeys.push(h);
      else constraints.push(h);
    }

    return { entities, columns, indexes, foreignKeys, constraints };
  }, [searchHits, matchingEntityGroups]);

  const jumpToEntity = (registryName: string, entityName: string) => {
    setSelectedTableKey(`${registryName}::${entityName}`);
    switchTab("entities");
    setCmdOpen(false);
  };

  if (error) {
    return (
      <div className="min-h-screen flex items-center justify-center p-6 bg-background text-foreground">
        <Card className="max-w-md border-rose-500/40">
          <CardContent className="space-y-1 text-xs">
            <div className="font-semibold text-rose-500">Failed to load migrator overview</div>
            <p className="text-muted-foreground">{error}</p>
          </CardContent>
        </Card>
      </div>
    );
  }

  if (!overview) {
    return (
      <div className="min-h-screen flex items-center justify-center gap-2 bg-background text-muted-foreground text-xs">
        <Loader2 className="w-4 h-4 animate-spin" />
        Loading schema overview...
      </div>
    );
  }

  const ThemeIcon = themeMode === "system" ? Monitor : themeMode === "dark" ? Moon : Sun;
  const themeTitle = `Theme: ${themeMode} (click to cycle)`;

  return (
    <div className="min-h-screen bg-background text-foreground">
      {/* Top Navigation Bar */}
      <header className="min-h-14 px-3 sm:px-4 py-2 lg:py-0 border-b border-border bg-background/95 backdrop-blur flex flex-wrap items-center justify-between gap-2 sm:gap-4 sticky top-0 z-20">
        <div className="flex items-center gap-2.5 min-w-0 flex-1 sm:flex-initial">
          <div className="w-7 h-7 rounded-md bg-primary text-primary-foreground flex items-center justify-center shrink-0">
            <Database className="w-4 h-4" />
          </div>
          <div className="min-w-0">
            <div className="flex items-center gap-2">
              <span className="font-semibold text-sm truncate">{overview.projectName}</span>
              <Badge variant="info">{overview.dialect}</Badge>
            </div>
            <div className="hidden sm:block text-[11px] text-muted-foreground font-mono truncate">
              {overview.registries.length} registries · {overview.totalEntities} entities · {overview.runlistScriptCount} scripts
            </div>
          </div>
        </div>

        <div className="flex items-center gap-1.5 lg:order-3">
          <Button
            variant="outline"
            size="sm"
            onClick={() => setCmdOpen(true)}
            className="text-muted-foreground gap-2"
          >
            <Search className="w-3.5 h-3.5" />
            <span className="hidden sm:inline">Search...</span>
            <kbd className="hidden sm:inline-flex h-4 items-center rounded border border-border bg-muted px-1 font-mono text-[10px]">
              ⌘K
            </kbd>
          </Button>
          <Button variant="outline" size="icon" onClick={cycleTheme} title={themeTitle}>
            <ThemeIcon className="w-3.5 h-3.5" />
          </Button>
        </div>

        <Tabs
          value={tab}
          onValueChange={(v) => switchTab(v as Tab)}
          className="w-full lg:w-auto lg:order-2 overflow-x-auto"
        >
          <TabsList className="w-full lg:w-auto justify-start">
            <TabsTrigger value="entities">
              <Table2 className="w-3.5 h-3.5" />
              Entities
            </TabsTrigger>
            <TabsTrigger value="dependencies">
              <Network className="w-3.5 h-3.5" />
              Dependencies
            </TabsTrigger>
            <TabsTrigger value="migrations">
              <FileCode2 className="w-3.5 h-3.5" />
              Migrations
            </TabsTrigger>
            <TabsTrigger value="doctor">
              <Stethoscope className="w-3.5 h-3.5" />
              Doctor
              {doctor && doctor.errorCount > 0 && (
                <Badge variant="destructive" className="ml-0.5 px-1 py-0 text-[9px]">
                  {doctor.errorCount}
                </Badge>
              )}
              {doctor && doctor.errorCount === 0 && doctor.warningCount > 0 && (
                <Badge variant="warning" className="ml-0.5 px-1 py-0 text-[9px]">
                  {doctor.warningCount}
                </Badge>
              )}
            </TabsTrigger>
            <TabsTrigger value="erd">
              <GitFork className="w-3.5 h-3.5" />
              ERD
            </TabsTrigger>
          </TabsList>
        </Tabs>
      </header>

      {/* Ctrl/Cmd + K Global Search Palette */}
      <CommandDialog
        open={cmdOpen}
        shouldFilter={false}
        onOpenChange={(open) => {
          setCmdOpen(open);
          if (!open) setCmdQuery("");
        }}
      >
        <CommandInput
          value={cmdQuery}
          onValueChange={setCmdQuery}
          placeholder="Search entities, columns, indexes, FKs, constraints..."
        />
        <CommandList>
          <CommandEmpty>
            {searching ? (
              <span className="inline-flex items-center gap-1.5">
                <Loader2 className="w-3.5 h-3.5 animate-spin" />
                Searching schema...
              </span>
            ) : (
              "No matching entities, columns, indexes, or constraints."
            )}
          </CommandEmpty>

          {matchingEntityGroups.map((reg) => (
            <CommandGroup key={reg.name} heading={`Entities — ${reg.name}`}>
              {reg.tables.map((t) => (
                <CommandItem
                  key={tableKey(t)}
                  value={`${t.registryName}::${t.entityName}`}
                  onSelect={() => jumpToEntity(t.registryName, t.entityName)}
                >
                  <span className="flex items-center gap-2 font-medium">
                    <Table2 className="w-3.5 h-3.5 text-muted-foreground" />
                    {t.shortEntityName}
                  </span>
                  <span className="font-mono text-[11px] text-muted-foreground">{t.qualifiedName}</span>
                </CommandItem>
              ))}
            </CommandGroup>
          ))}

          {groupedHits.entities.length > 0 && (
            <CommandGroup heading={`Entities (${groupedHits.entities.length})`}>
              {groupedHits.entities.map((h, i) => (
                <CommandItem
                  key={`ent-${h.registryName}-${h.entityName}-${i}`}
                  value={`${cmdQuery} ${h.name} ${h.detail} ${h.registryName}`}
                  onSelect={() => jumpToEntity(h.registryName, h.entityName)}
                >
                  <span className="flex items-center gap-2 font-medium min-w-0">
                    <Table2 className="w-3.5 h-3.5 text-muted-foreground shrink-0" />
                    <span className="truncate">{h.shortEntityName}</span>
                    <span className="text-[11px] text-muted-foreground truncate">{h.registryName}</span>
                  </span>
                  <span className="font-mono text-[11px] text-muted-foreground shrink-0">{h.qualifiedName}</span>
                </CommandItem>
              ))}
            </CommandGroup>
          )}

          {groupedHits.columns.length > 0 && (
            <CommandGroup heading={`Columns (${groupedHits.columns.length})`}>
              {groupedHits.columns.map((h, i) => (
                <CommandItem
                  key={`col-${h.registryName}-${h.entityName}-${h.name}-${i}`}
                  value={`${cmdQuery} ${h.name} ${h.detail} ${h.qualifiedName}`}
                  onSelect={() => jumpToEntity(h.registryName, h.entityName)}
                >
                  <span className="flex items-center gap-2 min-w-0">
                    <Columns3 className="w-3.5 h-3.5 text-sky-500 shrink-0" />
                    <span className="font-mono font-medium truncate">{h.name}</span>
                    <span className="text-[11px] text-muted-foreground truncate">{h.detail}</span>
                  </span>
                  <span className="font-mono text-[11px] text-muted-foreground shrink-0">{h.shortEntityName}</span>
                </CommandItem>
              ))}
            </CommandGroup>
          )}

          {groupedHits.indexes.length > 0 && (
            <CommandGroup heading={`Indexes (${groupedHits.indexes.length})`}>
              {groupedHits.indexes.map((h, i) => (
                <CommandItem
                  key={`ix-${h.registryName}-${h.entityName}-${h.name}-${i}`}
                  value={`${cmdQuery} ${h.name} ${h.detail} ${h.qualifiedName}`}
                  onSelect={() => jumpToEntity(h.registryName, h.entityName)}
                >
                  <span className="flex items-center gap-2 min-w-0">
                    <ListFilter className="w-3.5 h-3.5 text-emerald-500 shrink-0" />
                    <span className="font-mono font-medium truncate">{h.name}</span>
                    <span className="text-[11px] text-muted-foreground truncate">{h.detail}</span>
                  </span>
                  <span className="font-mono text-[11px] text-muted-foreground shrink-0">{h.shortEntityName}</span>
                </CommandItem>
              ))}
            </CommandGroup>
          )}

          {groupedHits.foreignKeys.length > 0 && (
            <CommandGroup heading={`Foreign Keys (${groupedHits.foreignKeys.length})`}>
              {groupedHits.foreignKeys.map((h, i) => (
                <CommandItem
                  key={`fk-${h.registryName}-${h.entityName}-${h.name}-${i}`}
                  value={`${cmdQuery} ${h.name} ${h.detail} ${h.qualifiedName}`}
                  onSelect={() => jumpToEntity(h.registryName, h.entityName)}
                >
                  <span className="flex items-center gap-2 min-w-0">
                    <Link2 className="w-3.5 h-3.5 text-amber-500 shrink-0" />
                    <span className="font-mono font-medium truncate">{h.name}</span>
                    <span className="text-[11px] text-muted-foreground truncate">{h.detail}</span>
                  </span>
                  <span className="font-mono text-[11px] text-muted-foreground shrink-0">{h.shortEntityName}</span>
                </CommandItem>
              ))}
            </CommandGroup>
          )}

          {groupedHits.constraints.length > 0 && (
            <CommandGroup heading={`Constraints (${groupedHits.constraints.length})`}>
              {groupedHits.constraints.map((h, i) => (
                <CommandItem
                  key={`ck-${h.registryName}-${h.entityName}-${h.name}-${i}`}
                  value={`${cmdQuery} ${h.name} ${h.detail} ${h.qualifiedName}`}
                  onSelect={() => jumpToEntity(h.registryName, h.entityName)}
                >
                  <span className="flex items-center gap-2 min-w-0">
                    <ShieldCheck className="w-3.5 h-3.5 text-violet-500 shrink-0" />
                    <span className="font-mono font-medium truncate">{h.name}</span>
                    <span className="text-[11px] text-muted-foreground truncate">{h.detail}</span>
                  </span>
                  <span className="font-mono text-[11px] text-muted-foreground shrink-0">{h.shortEntityName}</span>
                </CommandItem>
              ))}
            </CommandGroup>
          )}
        </CommandList>
      </CommandDialog>

      {overview.scanError && tab !== "doctor" && (
        <div className="border-b border-amber-500/35 bg-amber-500/10 px-4 py-2 flex flex-wrap items-center justify-between gap-2 text-xs text-amber-800 dark:text-amber-200">
          <div className="min-w-0 truncate">
            <span className="font-semibold">Model scan discovered critical problem(s):</span> {overview.scanError}
          </div>
          <Button size="sm" variant="outline" onClick={() => switchTab("doctor")}>
            <Stethoscope className="w-3.5 h-3.5" />
            Open Doctor Tab
          </Button>
        </div>
      )}

      {visitedTabs.has("entities") && (
        <div className={tab === "entities" ? "flex-1 flex flex-col min-h-0" : "hidden"}>
          <EntityExplorer
            overview={overview}
            selectedKey={selectedTableKey}
            onSelectTable={setSelectedTableKey}
          />
        </div>
      )}

      {visitedTabs.has("erd") && (
        <div className={tab === "erd" ? "flex-1 flex flex-col min-h-0" : "hidden"}>
          <ErdView
            overview={overview}
            initialRegistry={erdRegistryFilter}
            onInspectTable={(key) => {
              setSelectedTableKey(key);
              switchTab("entities");
            }}
          />
        </div>
      )}

      {visitedTabs.has("dependencies") && (
        <div className={tab === "dependencies" ? "flex-1 flex flex-col min-h-0" : "hidden"}>
          <DependenciesView
            dependencies={dependencies}
            onLoaded={setDependencies}
            onOpenInErd={(regName) => {
              setErdRegistryFilter(regName);
              switchTab("erd");
            }}
            onOpenInEntities={(regName) => {
              const first = overview.registries.find((r) => r.name === regName)?.tables[0];
              setSelectedTableKey(first ? tableKey(first) : `${regName}::`);
              switchTab("entities");
            }}
          />
        </div>
      )}

      {visitedTabs.has("migrations") && (
        <div className={tab === "migrations" ? "flex-1 flex flex-col min-h-0" : "hidden"}>
          <MigrationsView
            defaultDialect={overview.dialect}
            runlistCount={overview.runlistScriptCount}
            registries={overview.registries.map((r) => r.name)}
            migrationStatus={migrationStatus}
            onMigrationStatusLoaded={setMigrationStatus}
            dryRun={dryRun}
            onDryRunLoaded={setDryRun}
            repairScan={repairScan}
            onRepairScanLoaded={setRepairScan}
            adaptReport={adaptReport}
            adaptScannedRegistry={adaptScannedRegistry}
            onAdaptReportLoaded={(report, registry) => {
              setAdaptReport(report);
              setAdaptScannedRegistry(registry);
            }}
          />
        </div>
      )}

      {visitedTabs.has("doctor") && (
        <div className={tab === "doctor" ? "flex-1 flex flex-col min-h-0" : "hidden"}>
          <DoctorView doctor={doctor} onDoctorLoaded={setDoctor} />
        </div>
      )}
    </div>
  );
}

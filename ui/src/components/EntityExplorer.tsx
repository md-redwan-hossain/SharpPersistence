import { useEffect, useMemo, useRef, useState } from "react";
import {
  ChevronDown,
  ChevronRight,
  Hash,
  Loader2,
  PanelLeft,
  Search,
  Table2,
} from "lucide-react";
import { API_ROUTES } from "../lib/apiRoutes";
import {
  fetchValidatedJson,
  UiEntityProvenanceSchema,
  UiSearchResponseSchema,
  UiTableDetailSchema,
  UiTableLiveDiffSchema,
  UiTableSummaryArraySchema,
  type UiEntityProvenance,
  type UiOverview,
  type UiTableDetail,
  type UiTableLiveDiff,
  type UiTableSummary,
} from "../schemas/apiSchemas";
import { LiveDbDiffModal } from "./LiveDbDiffModal";
import { ProvenanceModal, type ProvenanceTarget } from "./ProvenanceModal";
import { EntityDetailPane } from "./entity-explorer/EntityDetailPane";
import { Badge } from "./ui/badge";
import { Button } from "./ui/button";
import { Card, CardContent } from "./ui/card";
import { Input } from "./ui/input";
import { Sheet, SheetContent } from "./ui/sheet";

interface Props {
  overview: UiOverview;
  selectedKey: string | null;
  onSelectTable: (key: string) => void;
}

export function tableKey(t: Pick<UiTableSummary, "registryName" | "entityName">): string {
  return `${t.registryName}::${t.entityName}`;
}


const SIDEBAR_PAGE_SIZE = 100;
const REGISTRY_FETCH_PAGE_SIZE = 200;

export function EntityExplorer({ overview, selectedKey, onSelectTable }: Props) {
  const [searchInput, setSearchInput] = useState("");
  const [search, setSearch] = useState("");
  useEffect(() => {
    const timer = window.setTimeout(() => setSearch(searchInput), 120);
    return () => window.clearTimeout(timer);
  }, [searchInput]);
  const [entityMode, setEntityMode] = useState<"regular" | "readonly" | "all">("regular");
  const [collapsed, setCollapsed] = useState<Record<string, boolean>>({});
  const [visibleLimits, setVisibleLimits] = useState<Record<string, number>>({});
  const [mobileOpen, setMobileOpen] = useState(false);
  const [detailCache, setDetailCache] = useState<Record<string, UiTableDetail>>({});
  const [loadingDetail, setLoadingDetail] = useState(false);
  const [detailError, setDetailError] = useState<string | null>(null);
  const [provenanceCache, setProvenanceCache] = useState<Record<string, UiEntityProvenance>>({});
  const [provenanceTarget, setProvenanceTarget] = useState<ProvenanceTarget | null>(null);
  const [loadingProvenance, setLoadingProvenance] = useState(false);
  const [provenanceError, setProvenanceError] = useState<string | null>(null);
  const [loadedTablesByRegistry, setLoadedTablesByRegistry] = useState<Record<string, UiTableSummary[]>>({});
  const [registryPageLoaded, setRegistryPageLoaded] = useState<Record<string, boolean>>({});
  const [registryOffsets, setRegistryOffsets] = useState<Record<string, number>>({});
  const [registryHasMore, setRegistryHasMore] = useState<Record<string, boolean>>({});
  const [loadingRegistries, setLoadingRegistries] = useState<Record<string, boolean>>({});
  const [registryLoadErrors, setRegistryLoadErrors] = useState<Record<string, string | null>>({});
  const [searchedTablesByRegistry, setSearchedTablesByRegistry] = useState<Record<string, UiTableSummary[]>>({});
  const loadingRegistriesRef = useRef<Set<string>>(new Set());
  const registryAbortControllersRef = useRef<Map<string, AbortController>>(new Map());
  const jumpToTargetAbortRef = useRef<AbortController | null>(null);

  useEffect(() => {
    return () => {
      for (const controller of registryAbortControllersRef.current.values()) {
        controller.abort();
      }
      registryAbortControllersRef.current.clear();
      jumpToTargetAbortRef.current?.abort();
      jumpToTargetAbortRef.current = null;
    };
  }, []);

  const loadRegistryPage = (regName: string, offset: number) => {
    const reg = overview.registries.find((r) => r.name === regName);
    if (!reg || (reg.tablesLoaded ?? true) || loadingRegistriesRef.current.has(regName)) {
      return;
    }

    registryAbortControllersRef.current.get(regName)?.abort();
    const controller = new AbortController();
    registryAbortControllersRef.current.set(regName, controller);

    loadingRegistriesRef.current.add(regName);
    setLoadingRegistries((prev) => ({ ...prev, [regName]: true }));
    setRegistryLoadErrors((prev) => ({ ...prev, [regName]: null }));
    fetchValidatedJson(
      API_ROUTES.registryTables(regName, { offset, limit: REGISTRY_FETCH_PAGE_SIZE }),
      UiTableSummaryArraySchema,
      controller.signal
    )
      .then((page) => {
        if (controller.signal.aborted) return;
        const totalExpected = reg.totalTableCount ?? page.length;
        const nextOffset = offset + page.length;
        setLoadedTablesByRegistry((prev) => {
          const existing = prev[regName] ?? [];
          if (offset === 0) {
            const pageSeen = new Set(page.map((t) => t.entityName));
            const preserved = existing.filter((t) => !pageSeen.has(t.entityName));
            return { ...prev, [regName]: [...page, ...preserved] };
          }
          const seen = new Set(existing.map((t) => t.entityName));
          const merged = [...existing];
          for (const item of page) {
            if (!seen.has(item.entityName)) {
              merged.push(item);
              seen.add(item.entityName);
            }
          }
          return { ...prev, [regName]: merged };
        });
        if (offset === 0) {
          setRegistryPageLoaded((prev) => ({ ...prev, [regName]: true }));
        }
        setRegistryOffsets((prev) => ({ ...prev, [regName]: nextOffset }));
        setRegistryHasMore((prev) => ({
          ...prev,
          [regName]: page.length >= REGISTRY_FETCH_PAGE_SIZE && nextOffset < totalExpected,
        }));
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted) return;
        setRegistryLoadErrors((prev) => ({
          ...prev,
          [regName]: err instanceof Error ? err.message : String(err),
        }));
      })
      .finally(() => {
        if (registryAbortControllersRef.current.get(regName) === controller) {
          registryAbortControllersRef.current.delete(regName);
        }
        loadingRegistriesRef.current.delete(regName);
        if (!controller.signal.aborted) {
          setLoadingRegistries((prev) => ({ ...prev, [regName]: false }));
        }
      });
  };

  const ensureRegistryLoaded = (regName: string) => {
    const reg = overview.registries.find((r) => r.name === regName);
    if (!reg || (reg.tablesLoaded ?? true) || registryPageLoaded[regName] || loadingRegistriesRef.current.has(regName)) {
      return;
    }
    loadRegistryPage(regName, 0);
  };

  useEffect(() => {
    if (!selectedKey) return;
    const sep = selectedKey.indexOf("::");
    if (sep <= 0) return;
    const regName = selectedKey.slice(0, sep);
    const entityName = selectedKey.slice(sep + 2);
    ensureRegistryLoaded(regName);

    const reg = overview.registries.find((r) => r.name === regName);
    if (!reg || (reg.tablesLoaded ?? true) || !entityName) return;
    const existing = loadedTablesByRegistry[regName];
    if (existing?.some((t) => t.entityName === entityName)) return;

    const controller = new AbortController();
    fetchValidatedJson(
      API_ROUTES.registryTables(regName, { search: entityName, offset: 0, limit: 25 }),
      UiTableSummaryArraySchema,
      controller.signal
    )
      .then((matches) => {
        if (controller.signal.aborted || matches.length === 0) return;
        setLoadedTablesByRegistry((prev) => {
          const cur = prev[regName] ?? [];
          const seen = new Set(cur.map((t) => t.entityName));
          const additions = matches.filter((m) => !seen.has(m.entityName));
          if (additions.length === 0) return prev;
          return { ...prev, [regName]: [...cur, ...additions] };
        });
      })
      .catch(() => {
        // Non-fatal; ensureRegistryLoaded already surfaces errors on the registry
      });
    return () => controller.abort();
  }, [selectedKey, overview.registries]);

  const effectiveRegistries = useMemo(
    () =>
      overview.registries.map((r) => {
        const cached = loadedTablesByRegistry[r.name];
        const tablesLoaded = (r.tablesLoaded ?? true) || Boolean(registryPageLoaded[r.name]);
        const tables = cached ?? r.tables;
        const readOnlyCount = r.readOnlyTableCount ?? tables.filter((t) => t.excludeFromMigrations).length;
        const totalCount = r.totalTableCount ?? tables.length;
        const regularCount = r.regularTableCount ?? (totalCount - readOnlyCount);
        return {
          ...r,
          tables,
          tablesLoaded,
          totalCount,
          regularCount,
          readOnlyCount,
        };
      }),
    [overview.registries, loadedTablesByRegistry, registryPageLoaded]
  );

  const allSummaries = useMemo(
    () => effectiveRegistries.flatMap((r) => r.tables),
    [effectiveRegistries]
  );

  const modeCounts = useMemo(() => {
    let regular = 0;
    let readOnly = 0;
    for (const r of effectiveRegistries) {
      regular += r.regularCount;
      readOnly += r.readOnlyCount;
    }
    return { regular, readOnly, all: regular + readOnly };
  }, [effectiveRegistries]);

  const [serverMatchedRegistries, setServerMatchedRegistries] = useState<Set<string>>(() => new Set());
  const hasUnloadedRegistries = useMemo(
    () => effectiveRegistries.some((r) => !r.tablesLoaded),
    [effectiveRegistries]
  );

  useEffect(() => {
    const q = search.trim();
    if (q.length < 2 || !hasUnloadedRegistries) {
      setServerMatchedRegistries((prev) => (prev.size === 0 ? prev : new Set()));
      return;
    }

    const controller = new AbortController();
    fetchValidatedJson(API_ROUTES.search(q), UiSearchResponseSchema, controller.signal)
      .then((res) => {
        if (controller.signal.aborted) return;
        const regs = new Set<string>();
        for (const h of res.hits) {
          if (h.kind === "Entity") {
            regs.add(h.registryName);
          }
        }
        setServerMatchedRegistries(regs);
      })
      .catch(() => {
        if (!controller.signal.aborted) {
          setServerMatchedRegistries(new Set());
        }
      });

    return () => controller.abort();
  }, [search, hasUnloadedRegistries]);

  const filteredRegistries = useMemo(() => {
    const q = search.trim().toLowerCase();
    return effectiveRegistries
      .map((r) => {
        const modeCount =
          entityMode === "regular"
            ? r.regularCount
            : entityMode === "readonly"
              ? r.readOnlyCount
              : r.totalCount;
        const orig = overview.registries.find((o) => o.name === r.name);
        const isPartiallyLoaded = !(orig?.tablesLoaded ?? true) && (registryHasMore[r.name] ?? !r.tablesLoaded);

        if (!r.tablesLoaded) {
          const searchKey = `${r.name}::${q}`;
          const serverSearchTables = q ? searchedTablesByRegistry[searchKey] : undefined;
          if (serverSearchTables) {
            const matched = serverSearchTables.filter((t) => {
              if (entityMode === "regular" && t.excludeFromMigrations) return false;
              if (entityMode === "readonly" && !t.excludeFromMigrations) return false;
              return true;
            });
            return {
              ...r,
              tables: matched,
              badgeCount: matched.length,
              hasMoreFromServer: false,
            };
          }
          const nameMatches = !q || r.name.toLowerCase().includes(q) || serverMatchedRegistries.has(r.name);
          const pendingServerSearch = Boolean(q) && !searchedTablesByRegistry[`${r.name}::${q}`];
          return {
            ...r,
            tables: [] as UiTableSummary[],
            badgeCount: nameMatches || pendingServerSearch ? modeCount : 0,
            hasMoreFromServer: true,
          };
        }

        const sourceTables =
          q && isPartiallyLoaded && searchedTablesByRegistry[`${r.name}::${q}`]
            ? searchedTablesByRegistry[`${r.name}::${q}`]
            : r.tables;

        const matchedTables = sourceTables.filter((t) => {
          if (entityMode === "regular" && t.excludeFromMigrations) return false;
          if (entityMode === "readonly" && !t.excludeFromMigrations) return false;
          if (!q) return true;
          return (
            t.shortEntityName.toLowerCase().includes(q) ||
            t.entityName.toLowerCase().includes(q) ||
            t.tableName.toLowerCase().includes(q) ||
            t.qualifiedName.toLowerCase().includes(q) ||
            r.name.toLowerCase().includes(q)
          );
        });

        return {
          ...r,
          tables: matchedTables,
          badgeCount: !q && isPartiallyLoaded ? modeCount : matchedTables.length,
          hasMoreFromServer: !q && isPartiallyLoaded,
        };
      })
      .filter((r) => r.badgeCount > 0 || (search.trim().length > 0 && serverMatchedRegistries.has(r.name)));
  }, [effectiveRegistries, overview.registries, search, entityMode, serverMatchedRegistries, registryHasMore, searchedTablesByRegistry]);

  const inFlightSearchRef = useRef<Map<string, AbortController>>(new Map());

  useEffect(() => {
    return () => {
      for (const c of inFlightSearchRef.current.values()) {
        c.abort();
      }
      inFlightSearchRef.current.clear();
    };
  }, [search]);

  useEffect(() => {
    const q = search.trim();
    const qLower = q.toLowerCase();
    if (!q) return;
    const inFlight = inFlightSearchRef.current;
    for (const reg of filteredRegistries) {
      if (inFlight.size >= 5) break;
      const orig = overview.registries.find((r) => r.name === reg.name);
      const needsServerSearch = !(orig?.tablesLoaded ?? true) && (!reg.tablesLoaded || (registryHasMore[reg.name] ?? false));
      const cacheKey = `${reg.name}::${qLower}`;
      if (needsServerSearch && !searchedTablesByRegistry[cacheKey] && !inFlight.has(cacheKey)) {
        const controller = new AbortController();
        inFlight.set(cacheKey, controller);
        fetchValidatedJson(
          API_ROUTES.registryTables(reg.name, { search: q, offset: 0, limit: REGISTRY_FETCH_PAGE_SIZE }),
          UiTableSummaryArraySchema,
          controller.signal
        )
          .then((matches) => {
            if (inFlight.get(cacheKey) === controller) {
              inFlight.delete(cacheKey);
            }
            if (controller.signal.aborted) return;
            setSearchedTablesByRegistry((prev) => {
              const next = { ...prev, [cacheKey]: matches };
              const activeSuffix = `::${qLower}`;
              const keys = Object.keys(next);
              let remaining = keys.length;
              if (remaining > 50) {
                for (let i = 0; i < keys.length && remaining > 50; i++) {
                  if (!keys[i].endsWith(activeSuffix) && keys[i] !== cacheKey) {
                    delete next[keys[i]];
                    remaining--;
                  }
                }
              }
              return next;
            });
          })
          .catch(() => {
            if (inFlight.get(cacheKey) === controller) {
              inFlight.delete(cacheKey);
            }
          });
      }
    }
  }, [search, filteredRegistries, overview.registries, registryHasMore, searchedTablesByRegistry]);

  const activeSummary = useMemo(() => {
    if (selectedKey) {
      const found = allSummaries.find((t) => tableKey(t) === selectedKey);
      if (found) return found;
      if (selectedKey.endsWith("::")) {
        const regName = selectedKey.slice(0, -2);
        const regFirst = effectiveRegistries.find((r) => r.name === regName)?.tables[0];
        if (regFirst) return regFirst;
      }
    }
    return filteredRegistries[0]?.tables[0] ?? allSummaries[0] ?? null;
  }, [allSummaries, effectiveRegistries, filteredRegistries, selectedKey]);

  const activeKey = activeSummary ? tableKey(activeSummary) : null;
  const activeDetail = activeKey ? detailCache[activeKey] ?? null : null;
  const activeProvenance = activeKey ? provenanceCache[activeKey] ?? null : null;
  const hasCachedDetail = Boolean(activeDetail);
  const hasCachedProvenance = Boolean(activeProvenance);

  useEffect(() => {
    setProvenanceTarget(null);
    setProvenanceError(null);
    setLoadingProvenance(false);
  }, [activeKey]);

  useEffect(() => {
    if (!provenanceTarget || !activeSummary || !activeKey) return;
    if (hasCachedProvenance) {
      setProvenanceError(null);
      setLoadingProvenance(false);
      return;
    }

    const controller = new AbortController();
    setLoadingProvenance(true);
    setProvenanceError(null);
    const key = activeKey;

    fetchValidatedJson(
      API_ROUTES.tableProvenance(activeSummary.registryName, activeSummary.entityName),
      UiEntityProvenanceSchema,
      controller.signal
    )
      .then((data) => {
        if (controller.signal.aborted) return;
        setProvenanceCache((prev) => ({ ...prev, [key]: data }));
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted) return;
        setProvenanceError(err instanceof Error ? err.message : String(err));
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoadingProvenance(false);
      });

    return () => controller.abort();
  }, [provenanceTarget, activeSummary, activeKey, hasCachedProvenance]);

  const openProvenance = (target: ProvenanceTarget) => {
    if (!activeSummary || !activeKey) return;
    setProvenanceTarget(target);
  };

  const columnIndexesMap = useMemo(() => {
    const map = new Map<string, string[]>();
    if (!activeDetail) return map;
    for (const ix of activeDetail.indexes) {
      const cols = new Set<string>([
        ...ix.columns.map((c) => c.toLowerCase()),
        ...(ix.includedColumns ?? []).map((c) => c.toLowerCase()),
      ]);
      for (const col of cols) {
        const list = map.get(col) ?? [];
        list.push(ix.name);
        map.set(col, list);
      }
    }
    return map;
  }, [activeDetail]);

  const columnNullabilityMap = useMemo(() => {
    const map = new Map<string, boolean>();
    if (!activeDetail) return map;
    for (const c of activeDetail.columns) {
      map.set(c.columnName.toLowerCase(), c.isNullable);
    }
    return map;
  }, [activeDetail]);

  useEffect(() => {
    if (!activeSummary || !activeKey) return;
    if (hasCachedDetail) {
      setLoadingDetail(false);
      setDetailError(null);
      return;
    }

    const controller = new AbortController();
    setLoadingDetail(true);
    setDetailError(null);

    const url = API_ROUTES.tableDetail(activeSummary.registryName, activeSummary.entityName);
    fetchValidatedJson(url, UiTableDetailSchema, controller.signal)
      .then((detail) => {
        if (controller.signal.aborted) return;
        setDetailCache((prev) => ({ ...prev, [activeKey]: detail }));
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted) return;
        setDetailError(err instanceof Error ? err.message : String(err));
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoadingDetail(false);
      });

    return () => controller.abort();
  }, [activeSummary, activeKey, hasCachedDetail]);

  const [liveDiffOpen, setLiveDiffOpen] = useState(false);
  const [liveDiff, setLiveDiff] = useState<UiTableLiveDiff | null>(null);
  const [loadingLiveDiff, setLoadingLiveDiff] = useState(false);
  const [liveDiffError, setLiveDiffError] = useState<string | null>(null);
  const liveDiffAbortRef = useRef<AbortController | null>(null);

  useEffect(() => {
    liveDiffAbortRef.current?.abort();
    liveDiffAbortRef.current = null;
    setLiveDiffOpen(false);
    setLiveDiff(null);
    setLoadingLiveDiff(false);
    setLiveDiffError(null);
    return () => {
      liveDiffAbortRef.current?.abort();
      liveDiffAbortRef.current = null;
    };
  }, [activeKey]);

  const runLiveDiff = () => {
    if (!activeSummary) return;
    liveDiffAbortRef.current?.abort();
    const controller = new AbortController();
    liveDiffAbortRef.current = controller;

    setLiveDiffOpen(true);
    setLoadingLiveDiff(true);
    setLiveDiffError(null);
    const url = API_ROUTES.tableLiveDiff(activeSummary.registryName, activeSummary.entityName);
    fetchValidatedJson(url, UiTableLiveDiffSchema, controller.signal)
      .then((res) => {
        if (controller.signal.aborted) return;
        setLiveDiff(res);
      })
      .catch((err: unknown) => {
        if (controller.signal.aborted) return;
        setLiveDiffError(err instanceof Error ? err.message : String(err));
      })
      .finally(() => {
        if (controller.signal.aborted) return;
        setLoadingLiveDiff(false);
      });
  };

  const jumpToTarget = (principalTable: string, principalSchema: string | null, principalEntity: string) => {
    const target =
      allSummaries.find(
        (t) =>
          t.tableName.toLowerCase() === principalTable.toLowerCase() &&
          (t.schema ?? "").toLowerCase() === (principalSchema ?? "").toLowerCase()
      ) ??
      allSummaries.find((t) => t.entityName.toLowerCase() === principalEntity.toLowerCase());
    if (target) {
      onSelectTable(tableKey(target));
      return;
    }

    const q = principalEntity || principalTable;
    if (!q) return;
    jumpToTargetAbortRef.current?.abort();
    const controller = new AbortController();
    jumpToTargetAbortRef.current = controller;
    fetchValidatedJson(API_ROUTES.search(q), UiSearchResponseSchema, controller.signal)
      .then((res) => {
        if (controller.signal.aborted) return;
        const hit =
          res.hits.find(
            (h) =>
              h.kind === "Entity" &&
              h.entityName.toLowerCase() === principalEntity.toLowerCase()
          ) ??
          res.hits.find(
            (h) =>
              h.kind === "Entity" &&
              (h.qualifiedName.split(".").pop() ?? h.qualifiedName).toLowerCase() === principalTable.toLowerCase()
          );
        if (hit) {
          onSelectTable(`${hit.registryName}::${hit.entityName}`);
        }
      })
      .catch(() => {
        // Ignore transient or aborted lookup failure on FK jump
      })
      .finally(() => {
        if (jumpToTargetAbortRef.current === controller) {
          jumpToTargetAbortRef.current = null;
        }
      });
  };

  const sidebarContent = (
    <div className="flex flex-col h-full">
      <div className="p-3 border-b border-border space-y-2">
        <div className="relative">
          <Search className="w-3.5 h-3.5 text-muted-foreground absolute left-2.5 top-2.5" />
          <Input
            value={searchInput}
            onChange={(e) => setSearchInput(e.target.value)}
            placeholder="Filter entities or tables..."
            className="pl-8"
          />
        </div>
        <div className="grid grid-cols-3 rounded-md border border-border bg-muted/40 p-0.5 text-[11px]">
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
                className={`px-1.5 py-1 rounded-sm font-medium transition cursor-pointer whitespace-nowrap truncate ${
                  isSelected
                    ? "bg-primary text-primary-foreground shadow-xs"
                    : "text-muted-foreground hover:text-foreground"
                }`}
                title={`${opt.label} (${opt.count})`}
              >
                {opt.label} ({opt.count})
              </button>
            );
          })}
        </div>
      </div>

      <div className="flex-1 overflow-y-auto p-2 space-y-1">
        {filteredRegistries.map((reg, regIdx) => {
          const isSearching = search.trim().length > 0;
          const hasSelectedInReg = selectedKey?.startsWith(`${reg.name}::`) ?? false;
          const defaultCollapsed =
            !(isSearching && regIdx < 20) &&
            !hasSelectedInReg &&
            overview.totalEntities > SIDEBAR_PAGE_SIZE &&
            overview.registries.length > 1 &&
            regIdx > 0;
          const isCollapsed = hasSelectedInReg ? (collapsed[reg.name] ?? false) : (isSearching && regIdx < 20 ? false : (collapsed[reg.name] ?? defaultCollapsed));
          const limit = visibleLimits[reg.name] ?? SIDEBAR_PAGE_SIZE;
          let visibleTables = reg.tables.slice(0, limit);
          if (hasSelectedInReg && selectedKey) {
            const selectedIdx = reg.tables.findIndex((t) => tableKey(t) === selectedKey);
            if (selectedIdx >= visibleTables.length) {
              visibleTables = [...visibleTables, reg.tables[selectedIdx]];
            }
          }
          const remainingCount = reg.tables.length - visibleTables.length;

          return (
            <div key={reg.name} className="mb-1">
              <button
                onClick={() => {
                  const nextCollapsed = !isCollapsed;
                  setCollapsed((prev) => ({ ...prev, [reg.name]: nextCollapsed }));
                  if (!nextCollapsed && !reg.tablesLoaded) {
                    ensureRegistryLoaded(reg.name);
                  }
                }}
                className="w-full flex items-center justify-between px-2 py-1.5 text-xs font-semibold text-muted-foreground hover:text-foreground rounded-md cursor-pointer"
              >
                <span className="flex items-center gap-1.5 min-w-0">
                  {isCollapsed ? <ChevronRight className="w-3.5 h-3.5 shrink-0" /> : <ChevronDown className="w-3.5 h-3.5 shrink-0" />}
                  <span className="truncate">{reg.name}</span>
                </span>
                <span className="px-1.5 py-0.5 text-[10px] font-mono tabular-nums rounded bg-muted text-muted-foreground">
                  {reg.badgeCount}
                </span>
              </button>

              {!isCollapsed && (
                <div className="mt-0.5 space-y-0.5 pl-2">
                  {!reg.tablesLoaded && (
                    loadingRegistries[reg.name] ? (
                      <div className="px-2.5 py-2 text-xs text-muted-foreground flex items-center gap-2">
                        <Loader2 className="w-3.5 h-3.5 animate-spin shrink-0" />
                        <span>Loading entities...</span>
                      </div>
                    ) : registryLoadErrors[reg.name] ? (
                      <div className="px-2.5 py-2 text-xs text-rose-600 dark:text-rose-400 space-y-1">
                        <div className="truncate" title={registryLoadErrors[reg.name] ?? undefined}>
                          Failed to load: {registryLoadErrors[reg.name]}
                        </div>
                        <button
                          type="button"
                          onClick={() => loadRegistryPage(reg.name, 0)}
                          className="text-primary hover:underline cursor-pointer"
                        >
                          Retry
                        </button>
                      </div>
                    ) : (
                      <button
                        type="button"
                        onClick={() => ensureRegistryLoaded(reg.name)}
                        className="w-full text-left px-2.5 py-2 text-xs text-primary hover:underline cursor-pointer"
                      >
                        Load entities
                      </button>
                    )
                  )}
                  {visibleTables.map((t) => {
                    const key = tableKey(t);
                    const isActive = activeKey === key;
                    return (
                      <button
                        key={key}
                        onClick={() => {
                          onSelectTable(key);
                          setMobileOpen(false);
                        }}
                        className={`w-full text-left px-2.5 py-1.5 rounded-md text-xs flex items-center justify-between gap-2 transition cursor-pointer ${
                          isActive
                            ? "bg-accent text-accent-foreground font-medium"
                            : "text-muted-foreground hover:bg-accent/50 hover:text-foreground"
                        }`}
                      >
                        <span className="flex items-start gap-2 min-w-0">
                          <Table2 className="w-3.5 h-3.5 shrink-0 opacity-70 mt-0.5" />
                          <span className="min-w-0">
                            <span className="block truncate">{t.shortEntityName}</span>
                            <span className="block truncate font-mono text-[10px] text-muted-foreground/80">
                              {t.qualifiedName}
                            </span>
                          </span>
                        </span>
                        <span className="flex items-center gap-1 shrink-0">
                          {t.excludeFromMigrations && <Badge variant="warning">RO</Badge>}
                          <span className="text-[11px] font-mono tabular-nums opacity-70">{t.columnCount}</span>
                        </span>
                      </button>
                    );
                  })}

                  {reg.tablesLoaded && registryLoadErrors[reg.name] && (
                    <div className="px-2.5 py-1.5 text-[11px] text-rose-600 dark:text-rose-400 flex items-center justify-between gap-2">
                      <span className="truncate">{registryLoadErrors[reg.name]}</span>
                      <button
                        type="button"
                        onClick={() => loadRegistryPage(reg.name, registryOffsets[reg.name] ?? reg.tables.length)}
                        className="text-primary hover:underline shrink-0 cursor-pointer"
                      >
                        Retry
                      </button>
                    </div>
                  )}

                  {(remainingCount > 0 || (reg.tablesLoaded && reg.hasMoreFromServer)) && (
                    <button
                      disabled={Boolean(loadingRegistries[reg.name])}
                      onClick={() => {
                        if (remainingCount > 0) {
                          setVisibleLimits((prev) => ({
                            ...prev,
                            [reg.name]: (prev[reg.name] ?? SIDEBAR_PAGE_SIZE) + SIDEBAR_PAGE_SIZE,
                          }));
                        } else if (reg.hasMoreFromServer) {
                          setVisibleLimits((prev) => ({
                            ...prev,
                            [reg.name]: (prev[reg.name] ?? SIDEBAR_PAGE_SIZE) + REGISTRY_FETCH_PAGE_SIZE,
                          }));
                          loadRegistryPage(reg.name, registryOffsets[reg.name] ?? reg.tables.length);
                        }
                      }}
                      className="w-full text-left px-2.5 py-1.5 text-[11px] text-sky-600 dark:text-sky-400 hover:underline cursor-pointer disabled:opacity-50 flex items-center gap-1.5"
                    >
                      {loadingRegistries[reg.name] && <Loader2 className="w-3 h-3 animate-spin shrink-0" />}
                      {remainingCount > 0
                        ? `Show ${Math.min(SIDEBAR_PAGE_SIZE, remainingCount)} more (${remainingCount} loaded remaining)`
                        : `Load more (${Math.max(0, reg.badgeCount - visibleTables.length)} remaining)`}
                    </button>
                  )}
                </div>
              )}
            </div>
          );
        })}

        {overview.postgresEnums.length > 0 && (
          <div className="pt-3 mt-3 border-t border-border px-2">
            <div className="text-[11px] font-semibold uppercase tracking-wider text-muted-foreground mb-1.5">
              PostgreSQL Enums ({overview.postgresEnums.length})
            </div>
            <div className="space-y-1.5">
              {overview.postgresEnums.map((e) => (
                <div key={`${e.schema}.${e.name}`} className="text-xs p-2 rounded-lg bg-card border border-border">
                  <div className="font-mono font-medium text-foreground">
                    {e.schema ? `${e.schema}.${e.name}` : e.name}
                  </div>
                  <div className="mt-1 flex flex-wrap gap-1">
                    {e.labels.map((l) => (
                      <Badge key={l} variant="secondary">
                        {l}
                      </Badge>
                    ))}
                  </div>
                </div>
              ))}
            </div>
          </div>
        )}

        {overview.sequences.length > 0 && (
          <div className="pt-3 mt-3 border-t border-border px-2">
            <div className="text-[11px] font-semibold uppercase tracking-wider text-muted-foreground mb-1.5">
              Sequences ({overview.sequences.length})
            </div>
            <div className="space-y-1.5">
              {overview.sequences.map((s) => (
                <div key={`${s.schema}.${s.name}`} className="text-xs p-2 rounded-lg bg-card border border-border">
                  <div className="font-mono font-medium flex items-center gap-1">
                    <Hash className="w-3 h-3 text-muted-foreground" />
                    {s.schema ? `${s.schema}.${s.name}` : s.name}
                  </div>
                  <div className="text-[11px] text-muted-foreground mt-0.5 font-mono">
                    {s.clrTypeName} {"\u00b7"} start {s.startValue} {"\u00b7"} inc {s.incrementBy}
                    {s.isCyclic ? " \u00b7 CYCLE" : ""}
                  </div>
                </div>
              ))}
            </div>
          </div>
        )}
      </div>
    </div>
  );

  return (
    <div className="flex flex-col lg:flex-row lg:h-[calc(100vh-3.5rem)] lg:overflow-hidden">
      {/* Mobile trigger bar */}
      <div className="lg:hidden px-3 py-2 border-b border-border bg-muted/30 flex items-center justify-between gap-2">
        <Button variant="outline" size="sm" onClick={() => setMobileOpen(true)}>
          <PanelLeft className="w-3.5 h-3.5" />
          <span className="truncate max-w-56">
            {activeSummary ? `${activeSummary.registryName} / ${activeSummary.shortEntityName}` : "Browse Entities"}
          </span>
        </Button>
        <span className="text-[11px] font-mono tabular-nums text-muted-foreground">
          {overview.totalEntities} entities
        </span>
      </div>

      {/* Mobile Sheet Drawer */}
      <Sheet open={mobileOpen} onOpenChange={setMobileOpen}>
        <SheetContent title="Entities">{sidebarContent}</SheetContent>
      </Sheet>

      {/* Desktop Sidebar */}
      <aside className="hidden lg:flex w-72 shrink-0 border-r border-border bg-muted/20 flex-col">
        {sidebarContent}
      </aside>

      {/* Main Detail Pane */}
      <main className="flex-1 min-w-0 overflow-y-auto p-3 sm:p-6">
        {!activeSummary ? (
          <div className="h-full flex items-center justify-center text-sm text-muted-foreground">
            No entities found in the loaded registries.
          </div>
        ) : detailError ? (
          <Card className="max-w-2xl mx-auto border-rose-500/40">
            <CardContent className="text-xs text-rose-600 dark:text-rose-400">{detailError}</CardContent>
          </Card>
        ) : loadingDetail && !activeDetail ? (
          <div className="h-64 flex items-center justify-center gap-2 text-xs text-muted-foreground">
            <Loader2 className="w-4 h-4 animate-spin" />
            Loading {activeSummary.shortEntityName} metadata...
          </div>
        ) : activeDetail ? (
          <EntityDetailPane
            activeDetail={activeDetail}
            columnIndexesMap={columnIndexesMap}
            columnNullabilityMap={columnNullabilityMap}
            onRunLiveDiff={runLiveDiff}
            onOpenProvenance={openProvenance}
            onJumpToTarget={jumpToTarget}
          />
        ) : null}
      </main>

      <ProvenanceModal
        target={provenanceTarget}
        provenance={activeProvenance}
        loading={loadingProvenance}
        error={provenanceError}
        onClose={() => setProvenanceTarget(null)}
      />

      <LiveDbDiffModal
        open={liveDiffOpen}
        entityName={activeDetail?.shortEntityName ?? activeSummary?.shortEntityName ?? ""}
        qualifiedName={activeDetail?.qualifiedName ?? activeSummary?.qualifiedName ?? ""}
        diff={liveDiff}
        loading={loadingLiveDiff}
        error={liveDiffError}
        onRefresh={runLiveDiff}
        onClose={() => setLiveDiffOpen(false)}
      />
    </div>
  );
}

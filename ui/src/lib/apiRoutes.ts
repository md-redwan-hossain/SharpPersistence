export const API_ROUTES = {
  overview: "/api/overview",
  registryTables: (registryName: string) =>
    `/api/registries/${encodeURIComponent(registryName)}/tables`,
  dependencies: "/api/dependencies",
  search: (query: string) => `/api/search?q=${encodeURIComponent(query)}&limit=40`,
  doctor: (checkDb: boolean) => `/api/doctor?checkDb=${checkDb}`,
  doctorIssues: (params: {
    registry: string;
    severity?: string;
    type?: string;
    location?: string;
    search?: string;
    offset: number;
    limit: number;
  }) => {
    const q = new URLSearchParams();
    q.set("registry", params.registry);
    q.set("offset", String(params.offset));
    q.set("limit", String(params.limit));
    if (params.severity && params.severity !== "all") q.set("severity", params.severity);
    if (params.type && params.type !== "all") q.set("type", params.type);
    if (params.location && params.location !== "all") q.set("location", params.location);
    if (params.search && params.search.trim()) q.set("search", params.search.trim());
    return `/api/doctor/issues?${q.toString()}`;
  },
  doctorInvalidRoutines: (params: {
    offset: number;
    limit: number;
    type?: string;
    search?: string;
    schema?: string;
  }) => {
    const q = new URLSearchParams();
    q.set("offset", String(params.offset));
    q.set("limit", String(params.limit));
    if (params.type && params.type !== "ALL") q.set("type", params.type);
    if (params.search && params.search.trim()) q.set("search", params.search.trim());
    if (params.schema && params.schema !== "ALL") q.set("schema", params.schema);
    return `/api/doctor/invalid-routines?${q.toString()}`;
  },
  dryRun: "/api/migrations/dry-run",
  migrationStatus: "/api/migrations/status",
  tableDetail: (registryName: string, entityName: string) =>
    `/api/tables/${encodeURIComponent(registryName)}/${encodeURIComponent(entityName)}`,
  tableProvenance: (registryName: string, entityName: string) =>
    `/api/tables/${encodeURIComponent(registryName)}/${encodeURIComponent(entityName)}/provenance`,
  tableLiveDiff: (registryName: string, entityName: string) =>
    `/api/tables/${encodeURIComponent(registryName)}/${encodeURIComponent(entityName)}/live-diff`,
  erd: (registry: string) =>
    registry === "ALL" ? "/api/erd" : `/api/erd?registry=${encodeURIComponent(registry)}`,
  runlist: "/api/runlist",
  runlistSql: (scriptId: string) => `/api/runlist/${encodeURIComponent(scriptId)}/sql`,
  runlistUndoSql: (scriptId: string) => `/api/runlist/${encodeURIComponent(scriptId)}/undo-sql`,
  runlistDdls: (scriptId: string) => `/api/runlist/${encodeURIComponent(scriptId)}/ddls`,
  runlistCheckLive: (scriptId: string) => `/api/runlist/${encodeURIComponent(scriptId)}/check-live`,
  ddlCheckLive: "/api/ddl/check-live",
  repairFiles: "/api/repair/files",
  repairFileSql: (fileName: string) => `/api/repair/files/${encodeURIComponent(fileName)}`,
  repairFileDdls: (fileName: string) => `/api/repair/files/${encodeURIComponent(fileName)}/ddls`,
  repairFileCheckLive: (fileName: string) => `/api/repair/files/${encodeURIComponent(fileName)}/check-live`,
  repairScan: (params?: string | {
    registry?: string;
    search?: string;
    offset?: number;
    limit?: number;
    refresh?: boolean;
  }) => {
    const p = typeof params === "string" ? { registry: params } : (params ?? {});
    const q = new URLSearchParams();
    if (p.registry && p.registry !== "ALL") q.set("registry", p.registry);
    if (p.search && p.search.trim()) q.set("search", p.search.trim());
    if (p.offset !== undefined) q.set("offset", String(p.offset));
    if (p.limit !== undefined) q.set("limit", String(p.limit));
    if (p.refresh) q.set("refresh", "true");
    const qs = q.toString();
    return qs ? `/api/repair/scan?${qs}` : "/api/repair/scan";
  },
  adaptReport: (params?: string | {
    registry?: string;
    mode?: string;
    issueType?: string;
    search?: string;
    offset?: number;
    limit?: number;
    refresh?: boolean;
  }) => {
    const p = typeof params === "string" ? { registry: params } : (params ?? {});
    const q = new URLSearchParams();
    if (p.registry && p.registry !== "ALL") q.set("registry", p.registry);
    if (p.mode) q.set("mode", p.mode);
    if (p.issueType && p.issueType !== "all") q.set("issueType", p.issueType);
    if (p.search && p.search.trim()) q.set("search", p.search.trim());
    if (p.offset !== undefined) q.set("offset", String(p.offset));
    if (p.limit !== undefined) q.set("limit", String(p.limit));
    if (p.refresh) q.set("refresh", "true");
    const qs = q.toString();
    return qs ? `/api/adapt/report?${qs}` : "/api/adapt/report";
  },
  adaptOtherTable: (schema: string, table: string) =>
    `/api/adapt/other-table?schema=${encodeURIComponent(schema)}&table=${encodeURIComponent(table)}`,
} as const;

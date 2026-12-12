export const API_ROUTES = {
  overview: "/api/overview",
  registryTables: (
    registryName: string,
    params?: { search?: string; offset?: number; limit?: number }
  ) => {
    const base = `/api/registries/${encodeURIComponent(registryName)}/tables`;
    if (!params) return base;
    const q = new URLSearchParams();
    if (params.search && params.search.trim()) q.set("search", params.search.trim());
    if (params.offset !== undefined) q.set("offset", String(params.offset));
    if (params.limit !== undefined) q.set("limit", String(params.limit));
    const qs = q.toString();
    return qs ? `${base}?${qs}` : base;
  },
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
    checkDb?: boolean;
  }) => {
    const q = new URLSearchParams();
    q.set("registry", params.registry);
    q.set("offset", String(params.offset));
    q.set("limit", String(params.limit));
    if (params.checkDb !== undefined) q.set("checkDb", String(params.checkDb));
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
  dryRun: (params?: {
    registry?: string;
    search?: string;
    offset?: number;
    limit?: number;
    refresh?: boolean;
    includeSql?: boolean;
  }) => {
    if (!params) return "/api/migrations/dry-run";
    const q = new URLSearchParams();
    if (params.registry && params.registry !== "ALL") q.set("registry", params.registry);
    if (params.search && params.search.trim()) q.set("search", params.search.trim());
    if (params.offset !== undefined) q.set("offset", String(params.offset));
    if (params.limit !== undefined) q.set("limit", String(params.limit));
    if (params.refresh) q.set("refresh", "true");
    if (params.includeSql === false) q.set("includeSql", "false");
    const qs = q.toString();
    return qs ? `/api/migrations/dry-run?${qs}` : "/api/migrations/dry-run";
  },
  migrationStatus: (params?: {
    search?: string;
    status?: string;
    registry?: string;
    offset?: number;
    limit?: number;
    refresh?: boolean;
  }) => {
    if (!params) return "/api/migrations/status";
    const q = new URLSearchParams();
    if (params.search && params.search.trim()) q.set("search", params.search.trim());
    if (params.status && params.status !== "all") q.set("status", params.status);
    if (params.registry && params.registry !== "ALL") q.set("registry", params.registry);
    if (params.offset !== undefined) q.set("offset", String(params.offset));
    if (params.limit !== undefined) q.set("limit", String(params.limit));
    if (params.refresh) q.set("refresh", "true");
    const qs = q.toString();
    return qs ? `/api/migrations/status?${qs}` : "/api/migrations/status";
  },
  tableDetail: (registryName: string, entityName: string) =>
    `/api/tables/${encodeURIComponent(registryName)}/${encodeURIComponent(entityName)}`,
  tableProvenance: (registryName: string, entityName: string) =>
    `/api/tables/${encodeURIComponent(registryName)}/${encodeURIComponent(entityName)}/provenance`,
  tableLiveDiff: (registryName: string, entityName: string) =>
    `/api/tables/${encodeURIComponent(registryName)}/${encodeURIComponent(entityName)}/live-diff`,
  erd: (registry: string, search?: string) => {
    const params = new URLSearchParams();
    if (registry !== "ALL") params.set("registry", registry);
    if (search && search.trim().length > 0) params.set("q", search.trim());
    const qs = params.toString();
    return qs ? `/api/erd?${qs}` : "/api/erd";
  },
  runlist: (params?: {
    search?: string;
    registry?: string;
    offset?: number;
    limit?: number;
  }) => {
    if (!params) return "/api/runlist";
    const q = new URLSearchParams();
    if (params.search && params.search.trim()) q.set("search", params.search.trim());
    if (params.registry && params.registry !== "ALL") q.set("registry", params.registry);
    if (params.offset !== undefined) q.set("offset", String(params.offset));
    if (params.limit !== undefined) q.set("limit", String(params.limit));
    const qs = q.toString();
    return qs ? `/api/runlist?${qs}` : "/api/runlist";
  },
  runlistSql: (scriptId: string) => `/api/runlist/${encodeURIComponent(scriptId)}/sql`,
  runlistUndoSql: (scriptId: string) => `/api/runlist/${encodeURIComponent(scriptId)}/undo-sql`,
  runlistDdls: (
    scriptId: string,
    params?: { search?: string; offset?: number; limit?: number }
  ) => {
    const base = `/api/runlist/${encodeURIComponent(scriptId)}/ddls`;
    if (!params) return base;
    const q = new URLSearchParams();
    if (params.search && params.search.trim()) q.set("search", params.search.trim());
    if (params.offset !== undefined) q.set("offset", String(params.offset));
    if (params.limit !== undefined) q.set("limit", String(params.limit));
    const qs = q.toString();
    return qs ? `${base}?${qs}` : base;
  },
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

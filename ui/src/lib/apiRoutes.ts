export const API_ROUTES = {
  overview: "/api/overview",
  registryTables: (registryName: string) =>
    `/api/registries/${encodeURIComponent(registryName)}/tables`,
  dependencies: "/api/dependencies",
  search: (query: string) => `/api/search?q=${encodeURIComponent(query)}&limit=40`,
  doctor: (checkDb: boolean) => `/api/doctor?checkDb=${checkDb}`,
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
  repairScan: (registry?: string) =>
    registry && registry !== "ALL"
      ? `/api/repair/scan?registry=${encodeURIComponent(registry)}`
      : "/api/repair/scan",
  adaptReport: (registry?: string) =>
    registry && registry !== "ALL"
      ? `/api/adapt/report?registry=${encodeURIComponent(registry)}`
      : "/api/adapt/report",
  adaptOtherTable: (schema: string, table: string) =>
    `/api/adapt/other-table?schema=${encodeURIComponent(schema)}&table=${encodeURIComponent(table)}`,
} as const;

import { z } from "zod";

export const UiTableSummarySchema = z.object({
  registryName: z.string(),
  entityName: z.string(),
  shortEntityName: z.string(),
  tableName: z.string(),
  schema: z.string().nullable(),
  qualifiedName: z.string(),
  excludeFromMigrations: z.boolean(),
  columnCount: z.number(),
  foreignKeyCount: z.number(),
  indexCount: z.number(),
});

export const UiTableSummaryArraySchema = z.array(UiTableSummarySchema);

export const UiRegistrySummarySchema = z.object({
  name: z.string(),
  tables: z.array(UiTableSummarySchema),
  totalTableCount: z.number().optional(),
  regularTableCount: z.number().optional(),
  readOnlyTableCount: z.number().optional(),
  tablesLoaded: z.boolean().optional(),
});

export const UiPostgresEnumSchema = z.object({
  name: z.string(),
  schema: z.string().nullable(),
  labels: z.array(z.string()),
});

export const UiSequenceSchema = z.object({
  name: z.string(),
  schema: z.string().nullable(),
  clrTypeName: z.string(),
  startValue: z.number(),
  incrementBy: z.number(),
  minValue: z.number().nullable(),
  maxValue: z.number().nullable(),
  isCyclic: z.boolean(),
});

export const UiOverviewSchema = z.object({
  projectName: z.string(),
  startupProjectPath: z.string(),
  dialect: z.string(),
  totalEntities: z.number(),
  runlistScriptCount: z.number(),
  runlistError: z.string().nullable(),
  registries: z.array(UiRegistrySummarySchema),
  postgresEnums: z.array(UiPostgresEnumSchema),
  sequences: z.array(UiSequenceSchema),
  scanError: z.string().nullable().optional(),
});

export const UiPrimaryKeySchema = z.object({
  name: z.string(),
  columns: z.array(z.string()),
});

export const UiColumnSchema = z.object({
  columnName: z.string(),
  propertyName: z.string(),
  clrTypeName: z.string(),
  sqlType: z.string(),
  isNullable: z.boolean(),
  isPrimaryKey: z.boolean(),
  isForeignKey: z.boolean(),
  isIdentity: z.boolean(),
  isOwnedColumn: z.boolean(),
  isConcurrencyToken: z.boolean(),
  isRowVersion: z.boolean(),
  isSystemColumn: z.boolean(),
  maxLength: z.number().nullable(),
  precision: z.number().nullable(),
  scale: z.number().nullable(),
  defaultValueSql: z.string().nullable(),
  computedColumnSql: z.string().nullable(),
  isComputedStored: z.boolean(),
  comment: z.string().nullable(),
});

export const UiForeignKeySchema = z.object({
  name: z.string(),
  dependentColumns: z.array(z.string()),
  dependentProperties: z.array(z.string()),
  principalEntityName: z.string(),
  principalSchema: z.string().nullable(),
  principalTable: z.string(),
  principalQualifiedName: z.string(),
  principalColumns: z.array(z.string()),
  principalProperties: z.array(z.string()),
  onDelete: z.string(),
  isCircular: z.boolean(),
});

export const UiIndexSchema = z.object({
  name: z.string(),
  columns: z.array(z.string()),
  properties: z.array(z.string()).optional(),
  isDescending: z.array(z.boolean()).nullable(),
  isUnique: z.boolean(),
  filterSql: z.string().nullable(),
  includedColumns: z.array(z.string()).nullable(),
  includedProperties: z.array(z.string()).nullable(),
  operatorsByColumn: z.record(z.string(), z.string()).nullable(),
  method: z.string().nullable(),
  tablespace: z.string().nullable(),
  storageParameters: z.record(z.string(), z.string()).nullable(),
});

export const UiCheckConstraintSchema = z.object({
  name: z.string(),
  sql: z.string(),
});

export const UiExclusionConstraintSchema = z.object({
  name: z.string(),
  method: z.string(),
  elements: z.array(z.string()),
  filterSql: z.string().nullable(),
});

export const UiTableDetailSchema = z.object({
  registryName: z.string(),
  entityName: z.string(),
  shortEntityName: z.string(),
  tableName: z.string(),
  schema: z.string().nullable(),
  qualifiedName: z.string(),
  comment: z.string().nullable(),
  excludeFromMigrations: z.boolean(),
  isUnlogged: z.boolean(),
  tablespace: z.string().nullable(),
  storageParameters: z.record(z.string(), z.string()).nullable(),
  primaryKey: UiPrimaryKeySchema.nullable(),
  columns: z.array(UiColumnSchema),
  foreignKeys: z.array(UiForeignKeySchema),
  indexes: z.array(UiIndexSchema),
  checkConstraints: z.array(UiCheckConstraintSchema),
  exclusionConstraints: z.array(UiExclusionConstraintSchema),
});

export const UiErdColumnSchema = z.object({
  columnName: z.string(),
  propertyName: z.string().optional(),
  sqlType: z.string(),
  isPrimaryKey: z.boolean(),
  isForeignKey: z.boolean(),
  isNullable: z.boolean(),
});

export const UiErdNodeSchema = z.object({
  key: z.string(),
  registryName: z.string(),
  entityName: z.string(),
  shortEntityName: z.string(),
  qualifiedName: z.string(),
  excludeFromMigrations: z.boolean(),
  totalColumns: z.number(),
  columns: z.array(UiErdColumnSchema),
});

export const UiErdEdgeSchema = z.object({
  id: z.string(),
  fromKey: z.string(),
  toKey: z.string(),
  name: z.string(),
  onDelete: z.string(),
});

export const UiErdSchema = z.object({
  registryFilter: z.string().nullable(),
  nodes: z.array(UiErdNodeSchema),
  edges: z.array(UiErdEdgeSchema),
  totalMatchingNodes: z.number().nullable().optional(),
});

export const UiRunlistScriptSchema = z.object({
  order: z.number(),
  id: z.string(),
  registryName: z.string(),
  scriptName: z.string(),
  isOverridden: z.boolean(),
  hasUndoSql: z.boolean().default(false),
});

export const UiRunlistSchema = z.object({
  error: z.string().nullable(),
  scripts: z.array(UiRunlistScriptSchema),
  totalCount: z.number().default(0),
  filteredCount: z.number().default(0),
  offset: z.number().default(0),
  limit: z.number().default(0),
  registryCounts: z.record(z.string(), z.number()).nullable().optional(),
});

export const UiSqlMetaSchema = z.object({
  totalBytes: z.number(),
  totalLines: z.number(),
  fileName: z.string(),
  checksumSha256: z.string().nullable().optional(),
});

export const UiSqlIdempotentStatementSchema = z.object({
  index: z.number(),
  action: z.string(),
  objectType: z.string(),
  target: z.string(),
  status: z.string(),
  reason: z.string().nullable().optional(),
});

export const UiSqlIdempotentResponseSchema = z.object({
  dialect: z.string(),
  outputSql: z.string(),
  statements: z.array(UiSqlIdempotentStatementSchema),
  warnings: z.array(z.string()),
  convertedCount: z.number(),
  alreadyIdempotentCount: z.number(),
  manualReviewCount: z.number(),
});

export type UiSqlIdempotentResponse = z.infer<typeof UiSqlIdempotentResponseSchema>;

export const UiMigrationScriptStatusSchema = z.object({
  id: z.string(),
  registryName: z.string(),
  scriptName: z.string(),
  isApplied: z.boolean(),
  hasChecksumMismatch: z.boolean(),
  appliedAt: z.string().nullable(),
  order: z.number().default(0),
  isOverridden: z.boolean().default(false),
  hasUndoSql: z.boolean().default(false),
  storedChecksumSha256: z.string().nullable().optional(),
  currentChecksumSha256: z.string().nullable().optional(),
  updateChecksumSql: z.string().nullable().optional(),
});

export const UiMigrationStatusSchema = z.object({
  appliedCount: z.number(),
  pendingCount: z.number(),
  checksumMismatchCount: z.number(),
  scripts: z.array(UiMigrationScriptStatusSchema),
  totalCount: z.number().default(0),
  filteredCount: z.number().default(0),
  offset: z.number().default(0),
  limit: z.number().default(0),
  registryCounts: z.record(z.string(), z.number()).nullable().optional(),
});

export const UiDoctorItemSchema = z.object({
  severity: z.enum(["Pass", "Info", "Warning", "Error"]),
  message: z.string(),
  hint: z.string().nullable(),
  entityName: z.string().nullable(),
  registryName: z.string().nullable().optional(),
  tableName: z.string().nullable().optional(),
  columnName: z.string().nullable().optional(),
  expected: z.string().nullable().optional(),
  actual: z.string().nullable().optional(),
  propertyName: z.string().nullable().optional(),
  scriptName: z.string().nullable().optional(),
  scriptId: z.string().nullable().optional(),
});

export const UiDoctorRegistrySchema = z.object({
  registryName: z.string(),
  entityCount: z.number(),
  excludedEntityCount: z.number(),
  columnCount: z.number(),
  foreignKeyCount: z.number(),
  constraintCount: z.number(),
  items: z.array(UiDoctorItemSchema),
  errorCount: z.number().default(0),
  warningCount: z.number().default(0),
  infoCount: z.number().default(0),
  totalIssueCount: z.number().default(0),
  invalidEntityCount: z.number().default(0),
  invalidColumnCount: z.number().default(0),
  invalidFkCount: z.number().default(0),
  invalidConstraintCount: z.number().default(0),
});

export const UiInvalidRoutineSummarySchema = z.object({
  totalCount: z.number(),
  countsByType: z.record(z.string(), z.number()),
  scannedSchemas: z.array(z.string()),
});

export const UiInvalidRoutineErrorSchema = z.object({
  sequence: z.number(),
  line: z.number(),
  position: z.number(),
  text: z.string(),
});

export const UiInvalidRoutineItemSchema = z.object({
  owner: z.string(),
  objectType: z.string(),
  objectName: z.string(),
  isUnqualifiedOwner: z.boolean(),
  hasCompileErrors: z.boolean(),
  errors: z.array(UiInvalidRoutineErrorSchema),
  hasMoreErrors: z.boolean(),
  compileHint: z.string(),
});

export const UiInvalidRoutinePageSchema = z.object({
  totalCount: z.number(),
  filteredCount: z.number(),
  offset: z.number(),
  limit: z.number(),
  countsByType: z.record(z.string(), z.number()),
  scannedSchemas: z.array(z.string()),
  items: z.array(UiInvalidRoutineItemSchema),
  error: z.string().nullable().optional(),
});

export type UiInvalidRoutineSummary = z.infer<typeof UiInvalidRoutineSummarySchema>;
export type UiInvalidRoutinePage = z.infer<typeof UiInvalidRoutinePageSchema>;
export type UiInvalidRoutineItem = z.infer<typeof UiInvalidRoutineItemSchema>;

export const UiDoctorSchema = z.object({
  checkedDatabase: z.boolean(),
  passedCount: z.number(),
  infoCount: z.number().default(0),
  warningCount: z.number(),
  errorCount: z.number(),
  wiringChecks: z.array(UiDoctorItemSchema),
  registryReports: z.array(UiDoctorRegistrySchema),
  crossRegistryChecks: z.array(UiDoctorItemSchema),
  migrationCoverageChecks: z.array(UiDoctorItemSchema),
  databaseChecks: z.array(UiDoctorItemSchema),
  invalidRoutines: UiInvalidRoutineSummarySchema.nullable().optional(),
});

export const UiDependencyNodeSchema = z.object({
  order: z.number(),
  registryName: z.string(),
  entityCount: z.number(),
  excludedCount: z.number(),
  schemas: z.array(z.string()),
  incomingCount: z.number(),
  outgoingCount: z.number(),
});

export const UiDependencyFkSchema = z.object({
  constraintName: z.string(),
  fromEntity: z.string(),
  fromTable: z.string(),
  fromColumns: z.array(z.string()),
  fromProperties: z.array(z.string()).default([]),
  toEntity: z.string(),
  toTable: z.string(),
  toColumns: z.array(z.string()),
  toProperties: z.array(z.string()).default([]),
  onDelete: z.string(),
  isCircular: z.boolean(),
});

export const UiDependencyEdgeSchema = z.object({
  id: z.string(),
  fromRegistry: z.string(),
  toRegistry: z.string(),
  foreignKeys: z.array(UiDependencyFkSchema),
});

export const UiEntityTypeReplacementSchema = z.object({
  sourceEntity: z.string(),
  shortSourceEntity: z.string(),
  targetEntity: z.string(),
  shortTargetEntity: z.string(),
  targetRegistry: z.string().nullable(),
  targetTable: z.string().nullable(),
});

export const UiDependenciesSchema = z.object({
  nodes: z.array(UiDependencyNodeSchema),
  edges: z.array(UiDependencyEdgeSchema),
  entityTypeReplacements: z.array(UiEntityTypeReplacementSchema),
});

export const UiDryRunOperationSchema = z.object({
  kind: z.enum(["Add", "Alter", "Drop"]),
  objectType: z.string(),
  target: z.string(),
  summary: z.string(),
});

export const UiDryRunRegistrySchema = z.object({
  registryName: z.string(),
  hasChanges: z.boolean(),
  hasDestructiveChanges: z.boolean(),
  addCount: z.number(),
  alterCount: z.number(),
  dropCount: z.number(),
  operations: z.array(UiDryRunOperationSchema),
  sqlScript: z.string(),
  deferredSqlScript: z.string(),
  totalOperationCount: z.number().default(0),
  filteredOperationCount: z.number().default(0),
  offset: z.number().default(0),
  limit: z.number().default(0),
  sqlTruncated: z.boolean().default(false),
});

export const UiDryRunSchema = z.object({
  changedRegistryCount: z.number(),
  addCount: z.number(),
  alterCount: z.number(),
  dropCount: z.number(),
  registries: z.array(UiDryRunRegistrySchema),
});

export const UiSearchHitSchema = z.object({
  kind: z.enum(["Entity", "Column", "Index", "ForeignKey", "CheckConstraint", "ExclusionConstraint"]),
  name: z.string(),
  detail: z.string(),
  registryName: z.string(),
  entityName: z.string(),
  shortEntityName: z.string(),
  qualifiedName: z.string(),
});

export const UiSearchResponseSchema = z.object({
  query: z.string(),
  hits: z.array(UiSearchHitSchema),
});

export type UiOverview = z.infer<typeof UiOverviewSchema>;
export type UiRegistrySummary = z.infer<typeof UiRegistrySummarySchema>;
export type UiTableSummary = z.infer<typeof UiTableSummarySchema>;
export type UiTableDetail = z.infer<typeof UiTableDetailSchema>;
export type UiErd = z.infer<typeof UiErdSchema>;
export type UiErdNode = z.infer<typeof UiErdNodeSchema>;
export type UiErdEdge = z.infer<typeof UiErdEdgeSchema>;
export type UiRunlist = z.infer<typeof UiRunlistSchema>;
export type UiRunlistScript = z.infer<typeof UiRunlistScriptSchema>;
export type UiMigrationStatus = z.infer<typeof UiMigrationStatusSchema>;
export type UiMigrationScriptStatus = z.infer<typeof UiMigrationScriptStatusSchema>;
export type UiDoctor = z.infer<typeof UiDoctorSchema>;
export type UiDoctorItem = z.infer<typeof UiDoctorItemSchema>;
export type UiDependencies = z.infer<typeof UiDependenciesSchema>;
export type UiDependencyNode = z.infer<typeof UiDependencyNodeSchema>;
export type UiDependencyEdge = z.infer<typeof UiDependencyEdgeSchema>;
export type UiDryRun = z.infer<typeof UiDryRunSchema>;
export type UiDryRunRegistry = z.infer<typeof UiDryRunRegistrySchema>;
export type UiSearchHit = z.infer<typeof UiSearchHitSchema>;
export type UiSearchResponse = z.infer<typeof UiSearchResponseSchema>;

async function extractHttpErrorMessage(res: Response, url: string): Promise<string> {
  try {
    const contentType = res.headers.get("content-type") ?? "";
    if (contentType.includes("application/json")) {
      const body = (await res.json()) as { error?: unknown; message?: unknown };
      if (typeof body?.error === "string" && body.error.trim().length > 0) {
        return body.error;
      }
      if (typeof body?.message === "string" && body.message.trim().length > 0) {
        return body.message;
      }
    }
  } catch {
    // Fall back to HTTP status message
  }
  return `Request to ${url} failed with HTTP ${res.status}`;
}

export async function fetchValidatedJson<T>(
  url: string,
  schema: z.ZodType<T>,
  signal?: AbortSignal
): Promise<T> {
  const res = await fetch(url, { signal });
  if (!res.ok) {
    throw new Error(await extractHttpErrorMessage(res, url));
  }

  const raw: unknown = await res.json();
  const parsed = schema.safeParse(raw);
  if (!parsed.success) {
    const firstIssues = parsed.error.issues
      .slice(0, 3)
      .map((i) => `${i.path.join(".") || "(root)"}: ${i.message}`)
      .join("; ");
    throw new Error(`API schema validation failed for ${url}: ${firstIssues}`);
  }

  return parsed.data;
}


export const UiDdlStatementSchema = z.object({
  index: z.number(),
  action: z.string(),
  objectType: z.string(),
  schema: z.string().nullable(),
  tableName: z.string().nullable(),
  objectName: z.string(),
  target: z.string(),
  sql: z.string(),
});

export const UiScriptDdlsSchema = z.object({
  scriptId: z.string(),
  statements: z.array(UiDdlStatementSchema),
  totalCount: z.number().default(0),
  filteredCount: z.number().default(0),
  offset: z.number().default(0),
  limit: z.number().default(0),
});

export const UiDdlCheckResultSchema = z.object({
  index: z.number().nullable(),
  target: z.string(),
  passed: z.boolean(),
  existsInDb: z.boolean(),
  detail: z.string(),
  error: z.string().nullable(),
});

export const UiScriptLiveCheckSchema = z.object({
  scriptId: z.string(),
  connected: z.boolean(),
  isAppliedInHistory: z.boolean().nullable(),
  elapsedMs: z.number(),
  error: z.string().nullable(),
  results: z.array(UiDdlCheckResultSchema),
});

export const UiFacetProvenanceSchema = z.object({
  facet: z.string(),
  effectiveValue: z.string(),
  setBy: z.string(),
  overrode: z.string().nullable().optional(),
});

export const UiColumnProvenanceSchema = z.object({
  columnName: z.string(),
  propertyName: z.string(),
  setBy: z.string(),
  layerChain: z.array(z.string()),
  facets: z.array(UiFacetProvenanceSchema),
});

export const UiObjectProvenanceSchema = z.object({
  name: z.string(),
  setBy: z.string(),
  layerChain: z.array(z.string()),
});

export const UiMatchedPropertyRuleSchema = z.object({
  scope: z.string(),
  propertyTypeName: z.string(),
  columnCount: z.number(),
});

export const UiMatchedEntityRuleSchema = z.object({
  scope: z.string(),
  phase: z.string(),
  label: z.string(),
  changeCount: z.number(),
});

export const UiEntityProvenanceSchema = z.object({
  registryName: z.string(),
  entityName: z.string(),
  shortEntityName: z.string(),
  qualifiedName: z.string(),
  configClassName: z.string().nullable(),
  configClassFullName: z.string().nullable(),
  tableNameSource: z.string(),
  tableNameChain: z.array(z.string()),
  matchedPropertyRules: z.array(UiMatchedPropertyRuleSchema),
  matchedEntityRules: z.array(UiMatchedEntityRuleSchema),
  replacedEntityTypes: z.array(z.string()),
  primaryKey: UiObjectProvenanceSchema.nullable(),
  columns: z.array(UiColumnProvenanceSchema),
  indexes: z.array(UiObjectProvenanceSchema),
  foreignKeys: z.array(UiObjectProvenanceSchema),
  checkConstraints: z.array(UiObjectProvenanceSchema),
  exclusionConstraints: z.array(UiObjectProvenanceSchema),
});

export type UiFacetProvenance = z.infer<typeof UiFacetProvenanceSchema>;
export type UiColumnProvenance = z.infer<typeof UiColumnProvenanceSchema>;
export type UiObjectProvenance = z.infer<typeof UiObjectProvenanceSchema>;
export type UiEntityProvenance = z.infer<typeof UiEntityProvenanceSchema>;

export type UiDdlStatement = z.infer<typeof UiDdlStatementSchema>;
export type UiScriptDdls = z.infer<typeof UiScriptDdlsSchema>;
export type UiDdlCheckResult = z.infer<typeof UiDdlCheckResultSchema>;
export type UiScriptLiveCheck = z.infer<typeof UiScriptLiveCheckSchema>;

export const UiRepairFileItemSchema = z.object({
  fileName: z.string(),
  sizeBytes: z.number(),
  modifiedUtc: z.string(),
});

export const UiRepairFilesSchema = z.object({
  files: z.array(UiRepairFileItemSchema),
});

export const UiRepairMissingObjectSchema = z.object({
  scriptId: z.string(),
  registryName: z.string(),
  scriptName: z.string(),
  displayMigrationName: z.string(),
  timestampUtc: z.string(),
  objectType: z.string(),
  target: z.string(),
  sql: z.string(),
});

export const UiRepairRegistrySchema = z.object({
  registryName: z.string(),
  missingObjects: z.array(UiRepairMissingObjectSchema),
  repairSql: z.string(),
});

export const UiRepairScanSchema = z.object({
  connected: z.boolean(),
  appliedScriptsScanned: z.number(),
  pendingScriptsCount: z.number(),
  survivingObjectsChecked: z.number(),
  elapsedMs: z.number(),
  error: z.string().nullable().optional(),
  inSyncRegistries: z.array(z.string()),
  registriesWithMissing: z.array(UiRepairRegistrySchema),
  combinedRepairSql: z.string(),
  offset: z.number().default(0),
  limit: z.number().default(50),
  totalMissingCount: z.number().default(0),
  filteredMissingCount: z.number().default(0),
  missingCountsByRegistry: z.record(z.string(), z.number()).nullable().optional(),
});

export type UiRepairFileItem = z.infer<typeof UiRepairFileItemSchema>;
export type UiRepairFiles = z.infer<typeof UiRepairFilesSchema>;
export type UiRepairMissingObject = z.infer<typeof UiRepairMissingObjectSchema>;
export type UiRepairRegistry = z.infer<typeof UiRepairRegistrySchema>;
export type UiRepairScan = z.infer<typeof UiRepairScanSchema>;

export const UiLiveDiffItemSchema = z.object({
  category: z.string(),
  severity: z.enum(["Error", "Warning", "Info"]),
  kind: z.string(),
  target: z.string().nullable().optional(),
  expected: z.string().nullable().optional(),
  actual: z.string().nullable().optional(),
  message: z.string(),
});

export const UiTableLiveDiffSchema = z.object({
  registryName: z.string(),
  entityName: z.string(),
  qualifiedName: z.string(),
  excludeFromMigrations: z.boolean(),
  connected: z.boolean(),
  tableExists: z.boolean(),
  elapsedMs: z.number(),
  error: z.string().nullable().optional(),
  items: z.array(UiLiveDiffItemSchema),
});

export type UiLiveDiffItem = z.infer<typeof UiLiveDiffItemSchema>;
export type UiTableLiveDiff = z.infer<typeof UiTableLiveDiffSchema>;

export const UiAdaptColumnMismatchSchema = z.object({
  propertyName: z.string(),
  columnName: z.string(),
  cSharpSqlType: z.string(),
  cSharpIsNullable: z.boolean(),
  liveSqlType: z.string(),
  liveIsNullable: z.boolean(),
  isTypeMismatch: z.boolean(),
  isNullabilityMismatch: z.boolean(),
  configSnippet: z.string(),
});

export const UiAdaptUnmappedColumnSchema = z.object({
  columnName: z.string(),
  suggestedPropertyName: z.string(),
  liveSqlType: z.string(),
  liveIsNullable: z.boolean(),
  propertySnippet: z.string(),
  configSnippet: z.string().nullable().optional(),
});

export const UiAdaptConstraintSuggestionSchema = z.object({
  kind: z.string(),
  name: z.string(),
  summary: z.string(),
  configSnippet: z.string().nullable().optional(),
  note: z.string().nullable().optional(),
});

export const UiAdaptTableSchema = z.object({
  registryName: z.string(),
  entityName: z.string(),
  schema: z.string(),
  tableName: z.string(),
  qualifiedName: z.string(),
  isAligned: z.boolean(),
  columnMismatches: z.array(UiAdaptColumnMismatchSchema),
  unmappedColumns: z.array(UiAdaptUnmappedColumnSchema),
  constraintSuggestions: z.array(UiAdaptConstraintSuggestionSchema),
});

export const UiAdaptOtherSchemaTablesSchema = z.object({
  schema: z.string(),
  tableNames: z.array(z.string()),
});

export const UiAdaptReportSchema = z.object({
  connected: z.boolean(),
  dialect: z.string(),
  elapsedMs: z.number(),
  error: z.string().nullable().optional(),
  tables: z.array(UiAdaptTableSchema),
  otherTablesBySchema: z.array(UiAdaptOtherSchemaTablesSchema),
  offset: z.number().default(0),
  limit: z.number().default(50),
  totalTables: z.number().default(0),
  filteredTables: z.number().default(0),
  needsAlignmentCount: z.number().default(0),
  alignedCount: z.number().default(0),
  totalOtherTables: z.number().default(0),
  filteredOtherTables: z.number().default(0),
  issueTypeCounts: z.record(z.string(), z.number()).nullable().optional(),
});

export const UiDoctorColumnGroupSchema = z.object({
  columnName: z.string(),
  propertyName: z.string().nullable().optional(),
  items: z.array(UiDoctorItemSchema),
});

export const UiDoctorEntityGroupSchema = z.object({
  entityKey: z.string(),
  tableName: z.string().nullable().optional(),
  tableItems: z.array(UiDoctorItemSchema),
  columns: z.array(UiDoctorColumnGroupSchema),
  totalCount: z.number(),
  hasError: z.boolean(),
  hasWarning: z.boolean(),
});

export const UiDoctorIssuesPageSchema = z.object({
  registryName: z.string(),
  offset: z.number(),
  limit: z.number(),
  totalEntityGroups: z.number(),
  filteredEntityGroups: z.number(),
  totalIssueCount: z.number(),
  severityCounts: z.record(z.string(), z.number()),
  issueTypeCounts: z.record(z.string(), z.number()),
  locationCounts: z.record(z.string(), z.number()),
  ungroupedItems: z.array(UiDoctorItemSchema),
  entityGroups: z.array(UiDoctorEntityGroupSchema),
});

export type UiDoctorColumnGroup = z.infer<typeof UiDoctorColumnGroupSchema>;
export type UiDoctorEntityGroup = z.infer<typeof UiDoctorEntityGroupSchema>;
export type UiDoctorIssuesPage = z.infer<typeof UiDoctorIssuesPageSchema>;

export const UiAdaptOtherTableColumnSchema = z.object({
  name: z.string(),
  sqlType: z.string(),
  isNullable: z.boolean(),
  isPrimaryKey: z.boolean(),
});

export const UiAdaptOtherTableForeignKeySchema = z.object({
  name: z.string(),
  columns: z.array(z.string()),
  principalSchema: z.string(),
  principalTable: z.string(),
  principalColumns: z.array(z.string()),
  onDelete: z.string(),
  isValidated: z.boolean(),
});

export const UiAdaptOtherTableIndexSchema = z.object({
  name: z.string(),
  columns: z.array(z.string()),
  isUnique: z.boolean(),
  hasExpressionKey: z.boolean(),
});

export const UiAdaptOtherTableCheckSchema = z.object({
  name: z.string(),
  isValidated: z.boolean(),
});

export const UiAdaptOtherTableInspectionSchema = z.object({
  connected: z.boolean(),
  found: z.boolean(),
  schema: z.string(),
  tableName: z.string(),
  elapsedMs: z.number(),
  error: z.string().nullable().optional(),
  columns: z.array(UiAdaptOtherTableColumnSchema),
  foreignKeys: z.array(UiAdaptOtherTableForeignKeySchema),
  indexes: z.array(UiAdaptOtherTableIndexSchema),
  checkConstraints: z.array(UiAdaptOtherTableCheckSchema),
});

export type UiAdaptColumnMismatch = z.infer<typeof UiAdaptColumnMismatchSchema>;
export type UiAdaptUnmappedColumn = z.infer<typeof UiAdaptUnmappedColumnSchema>;
export type UiAdaptConstraintSuggestion = z.infer<typeof UiAdaptConstraintSuggestionSchema>;
export type UiAdaptTable = z.infer<typeof UiAdaptTableSchema>;
export type UiAdaptOtherSchemaTables = z.infer<typeof UiAdaptOtherSchemaTablesSchema>;
export type UiAdaptReport = z.infer<typeof UiAdaptReportSchema>;
export type UiAdaptOtherTableInspection = z.infer<typeof UiAdaptOtherTableInspectionSchema>;

export const UiSqlChunkSchema = z.object({
  lineOffset: z.number(),
  lineCount: z.number(),
  totalLines: z.number(),
  totalBytes: z.number(),
  fileName: z.string(),
  lines: z.array(z.string()),
  fileVersion: z.string().nullable().optional(),
});

export type UiSqlChunk = z.infer<typeof UiSqlChunkSchema>;

export async function postValidatedJson<T>(
  url: string,
  body: unknown,
  schema: z.ZodType<T>,
  signal?: AbortSignal
): Promise<T> {
  const res = await fetch(url, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
    signal,
  });
  if (!res.ok) {
    throw new Error(await extractHttpErrorMessage(res, url));
  }
  const raw: unknown = await res.json();
  const parsed = schema.safeParse(raw);
  if (!parsed.success) {
    throw new Error(`API schema validation failed for ${url}`);
  }
  return parsed.data;
}

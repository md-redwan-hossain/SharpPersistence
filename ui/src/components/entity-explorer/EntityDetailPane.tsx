import {
  Code2,
  Database,
  HardDrive,
  KeyRound,
  Layers,
  Link2,
  ListFilter,
  ShieldCheck,
  SlidersHorizontal,
  Table2,
} from "lucide-react";
import type { UiTableDetail } from "../../schemas/apiSchemas";
import type { ProvenanceTarget } from "../ProvenanceModal";
import { Badge } from "../ui/badge";
import { Button } from "../ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "../ui/card";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "../ui/table";

interface EntityDetailPaneProps {
  activeDetail: UiTableDetail;
  columnIndexesMap: Map<string, string[]>;
  columnNullabilityMap: Map<string, boolean>;
  onRunLiveDiff: () => void;
  onOpenProvenance: (target: ProvenanceTarget) => void;
  onJumpToTarget: (principalTable: string, principalSchema: string | null, principalEntity: string) => void;
}

function sameColumnSet(a: readonly string[], b: readonly string[]): boolean {
  if (a.length !== b.length || a.length === 0) return false;
  const setA = new Set(a.map((c) => c.toLowerCase()));
  if (setA.size !== b.length) return false;
  return b.every((c) => setA.has(c.toLowerCase()));
}

export function EntityDetailPane({
  activeDetail,
  columnIndexesMap,
  columnNullabilityMap,
  onRunLiveDiff,
  onOpenProvenance,
  onJumpToTarget,
}: EntityDetailPaneProps) {
  const tableStorageEntries = activeDetail.storageParameters
    ? Object.entries(activeDetail.storageParameters)
    : [];

  return (
          <div className="max-w-6xl mx-auto space-y-5">
            {/* Entity Header Card */}
            <Card>
              <CardContent className="space-y-3">
                <div className="flex flex-col sm:flex-row sm:items-start sm:justify-between gap-4">
                  <div className="min-w-0 flex-1 space-y-1.5">
                    <div className="flex flex-wrap items-center gap-1.5 text-xs text-muted-foreground">
                      <span className="font-medium break-words">{activeDetail.registryName}</span>
                      {activeDetail.excludeFromMigrations ? (
                        <Badge variant="warning">Excluded from Migrations</Badge>
                      ) : (
                        <Badge variant="success">Managed</Badge>
                      )}
                      {activeDetail.isUnlogged && <Badge variant="violet">UNLOGGED</Badge>}
                    </div>
                    <h1 className="text-xl sm:text-2xl font-bold tracking-tight break-words">
                      {activeDetail.shortEntityName}
                    </h1>

                    {/* Row 1: Code & Table Pills */}
                    <div className="pt-0.5 flex flex-wrap items-center gap-2">
                      <span
                        className="inline-flex items-center gap-1.5 px-2.5 py-1 rounded-md bg-muted border border-border font-mono text-xs text-foreground max-w-full break-words"
                        title={activeDetail.entityName}
                      >
                        <Code2 className="w-3.5 h-3.5 shrink-0 text-violet-600 dark:text-violet-400" />
                        <span className="min-w-0 break-words">
                          {activeDetail.entityName.split(".").map((part, idx, arr) => (
                            <span key={idx}>
                              {part}
                              {idx < arr.length - 1 && (
                                <>
                                  .<wbr />
                                </>
                              )}
                            </span>
                          ))}
                        </span>
                      </span>

                      <span className="inline-flex flex-wrap items-center gap-1.5 px-2.5 py-1 rounded-md bg-muted border border-border text-xs text-foreground max-w-full">
                        <Database className="w-3.5 h-3.5 shrink-0 text-sky-600 dark:text-sky-400" />
                        <span className="font-mono break-all">{activeDetail.qualifiedName}</span>
                        {activeDetail.comment && (
                          <span className="text-muted-foreground break-words">({activeDetail.comment})</span>
                        )}
                      </span>
                    </div>

                    {/* Row 2: Tablespace & Storage Parameters Pills (only when configured) */}
                    {(Boolean(activeDetail.tablespace?.trim()) || tableStorageEntries.length > 0) && (
                      <div className="flex flex-wrap items-center gap-2">
                        {Boolean(activeDetail.tablespace?.trim()) && (
                          <span className="inline-flex items-center gap-1.5 px-2.5 py-1 rounded-md bg-muted border border-border text-xs text-muted-foreground max-w-full">
                            <HardDrive className="w-3.5 h-3.5 shrink-0 text-amber-600 dark:text-amber-400" />
                            <span className="inline-flex items-baseline gap-1.5 leading-none">
                              <span>Tablespace:</span>
                              <span className="font-mono font-medium text-foreground">
                                {activeDetail.tablespace}
                              </span>
                            </span>
                          </span>
                        )}

                        {tableStorageEntries.length > 0 && (
                          <span className="inline-flex items-center gap-1.5 px-2.5 py-1 rounded-md bg-muted border border-border text-xs text-muted-foreground max-w-full">
                            <SlidersHorizontal className="w-3.5 h-3.5 shrink-0 text-emerald-600 dark:text-emerald-400" />
                            <span className="inline-flex flex-wrap items-baseline gap-1.5 leading-none">
                              <span>Storage Parameters:</span>
                              <span className="font-mono font-medium text-foreground break-words">
                                {tableStorageEntries.map(([k, v]) => `${k}=${v}`).join(", ")}
                              </span>
                            </span>
                          </span>
                        )}
                      </div>
                    )}
                  </div>

                  <div className="flex flex-col items-end gap-2 shrink-0">
                    <div className="grid grid-cols-4 gap-2 text-center">
                      <StatBox label="Cols" value={activeDetail.columns.length} />
                      <StatBox label="FKs" value={activeDetail.foreignKeys.length} />
                      <StatBox label="Idx" value={activeDetail.indexes.length} />
                      <StatBox
                        label="Checks"
                        value={activeDetail.checkConstraints.length + activeDetail.exclusionConstraints.length}
                      />
                    </div>
                    <div className="flex flex-wrap items-center gap-1.5">
                      <Button
                        variant="outline"
                        size="sm"
                        onClick={onRunLiveDiff}
                        className="text-xs"
                      >
                        <Database className="w-3.5 h-3.5" />
                        Live DB Diff
                      </Button>
                      <Button
                        variant="outline"
                        size="sm"
                        onClick={() => onOpenProvenance({ kind: "entity" })}
                        className="text-xs"
                      >
                        <Layers className="w-3.5 h-3.5" />
                        Config Sources
                      </Button>
                    </div>
                  </div>
                </div>
              </CardContent>
            </Card>

            {/* Columns Card */}
            <Card className="overflow-hidden">
              <CardHeader>
                <CardTitle>
                  <Table2 className="w-4 h-4 text-muted-foreground" />
                  Columns ({activeDetail.columns.length})
                </CardTitle>
                {activeDetail.primaryKey && (
                  <button
                    type="button"
                    onClick={() => onOpenProvenance({ kind: "pk" })}
                    title="Inspect primary key configuration source"
                    className="text-[11px] font-mono text-amber-600 dark:text-amber-400 hover:underline inline-flex items-center gap-1 cursor-pointer"
                  >
                    <KeyRound className="w-3.5 h-3.5" />
                    {activeDetail.primaryKey.name} ({activeDetail.primaryKey.columns.join(", ")})
                  </button>
                )}
              </CardHeader>
              <Table>
                <TableHeader>
                  <TableRow>
                    <TableHead className="w-10">Source</TableHead>
                    <TableHead>DB Column</TableHead>
                    <TableHead>CLR Property</TableHead>
                    <TableHead>DB Data Type</TableHead>
                    <TableHead>Nullability</TableHead>
                    <TableHead>Indexes</TableHead>
                    <TableHead>Default / Computed</TableHead>
                    <TableHead>Comment</TableHead>
                  </TableRow>
                </TableHeader>
                <TableBody>
                  {activeDetail.columns.map((c, idx) => {
                    const colIndexes = columnIndexesMap.get(c.columnName.toLowerCase()) ?? [];
                    return (
                      <TableRow key={`${c.columnName}::${idx}`}>
                        <TableCell className="whitespace-nowrap">
                          <SourceTriggerButton
                            title={`Inspect configuration source for ${c.columnName} (${c.propertyName})`}
                            onClick={() =>
                              onOpenProvenance({
                                kind: "column",
                                columnName: c.columnName,
                                propertyName: c.propertyName,
                              })
                            }
                          />
                        </TableCell>
                        <TableCell className="font-mono whitespace-nowrap">
                          <div className="flex items-center gap-1.5">
                            <span className="font-semibold text-foreground">{c.columnName}</span>
                            {c.isPrimaryKey && <Badge variant="warning">PK</Badge>}
                            {c.isForeignKey && <Badge variant="info">FK</Badge>}
                            {c.isIdentity && <Badge variant="success">ID</Badge>}
                            {c.isOwnedColumn && <Badge variant="violet">OWNED</Badge>}
                            {c.isRowVersion && <Badge variant="destructive">VER</Badge>}
                            {c.isConcurrencyToken && !c.isRowVersion && <Badge variant="destructive">CONC</Badge>}
                          </div>
                        </TableCell>
                        <TableCell className="font-mono text-muted-foreground whitespace-nowrap">
                          {c.propertyName}
                          <span className="ml-1.5 opacity-70">({c.clrTypeName})</span>
                        </TableCell>
                        <TableCell className="font-mono text-sky-700 dark:text-sky-400 whitespace-nowrap">
                          {c.sqlType}
                        </TableCell>
                        <TableCell className="font-mono whitespace-nowrap">
                          {c.isNullable ? (
                            <span className="text-muted-foreground">NULL</span>
                          ) : (
                            <span className="font-semibold text-emerald-700 dark:text-emerald-400">NOT NULL</span>
                          )}
                        </TableCell>
                        <TableCell className="font-mono whitespace-nowrap">
                          {colIndexes.length > 0 ? (
                            <span title={colIndexes.join("\n")}>
                              <Badge variant="secondary" className="tabular-nums">
                                {colIndexes.length}
                              </Badge>
                            </span>
                          ) : (
                            <span className="opacity-40">{"\u2014"}</span>
                          )}
                        </TableCell>
                        <TableCell className="font-mono text-muted-foreground">
                          {c.computedColumnSql ? (
                            <span>
                              <Badge variant="violet">{c.isComputedStored ? "STORED" : "VIRTUAL"}</Badge>{" "}
                              {c.computedColumnSql}
                            </span>
                          ) : c.defaultValueSql ? (
                            c.defaultValueSql
                          ) : (
                            <span className="opacity-40">{"\u2014"}</span>
                          )}
                        </TableCell>
                        <TableCell className="text-muted-foreground max-w-xs">
                          {c.comment ?? <span className="opacity-40">{"\u2014"}</span>}
                        </TableCell>
                      </TableRow>
                    );
                  })}
                </TableBody>
              </Table>
            </Card>

            {/* Foreign Keys */}
            {activeDetail.foreignKeys.length > 0 && (
              <Card className="overflow-hidden">
                <CardHeader>
                  <CardTitle>
                    <Link2 className="w-4 h-4 text-muted-foreground" />
                    Foreign Keys ({activeDetail.foreignKeys.length})
                  </CardTitle>
                </CardHeader>
                <Table>
                  <TableHeader>
                    <TableRow>
                      <TableHead className="w-10">Source</TableHead>
                      <TableHead>Constraint Name</TableHead>
                      <TableHead>Dependent Columns</TableHead>
                      <TableHead>References</TableHead>
                      <TableHead>Relation</TableHead>
                      <TableHead>On Delete</TableHead>
                    </TableRow>
                  </TableHeader>
                  <TableBody>
                    {activeDetail.foreignKeys.map((fk, idx) => {
                      const isRequired =
                        fk.dependentColumns.length > 0 &&
                        fk.dependentColumns.every((col) => columnNullabilityMap.get(col.toLowerCase()) === false);

                      const matchesPk =
                        activeDetail.primaryKey !== null &&
                        sameColumnSet(activeDetail.primaryKey.columns, fk.dependentColumns);
                      const matchesUniqueIx = activeDetail.indexes.some(
                        (ix) => ix.isUnique && !ix.filterSql && sameColumnSet(ix.columns, fk.dependentColumns)
                      );
                      const isOneToOne = matchesPk || matchesUniqueIx;

                      return (
                        <TableRow key={`${fk.name}::${idx}`}>
                          <TableCell className="whitespace-nowrap">
                            <SourceTriggerButton
                              title={`Inspect configuration source for ${fk.name}`}
                              onClick={() => onOpenProvenance({ kind: "fk", name: fk.name })}
                            />
                          </TableCell>
                          <TableCell className="font-mono font-semibold whitespace-nowrap">
                            <div className="flex items-center gap-1.5">
                              <span>{fk.name}</span>
                              {fk.isCircular && <Badge variant="warning">CIRCULAR</Badge>}
                            </div>
                          </TableCell>
                          <TableCell className="font-mono whitespace-nowrap">
                            <div className="text-foreground">{fk.dependentColumns.join(", ")}</div>
                            {fk.dependentProperties.length > 0 && (
                              <div className="text-[11px] text-muted-foreground">
                                {fk.dependentProperties.join(", ")}
                              </div>
                            )}
                          </TableCell>
                          <TableCell className="font-mono whitespace-nowrap">
                            <button
                              onClick={() => onJumpToTarget(fk.principalTable, fk.principalSchema, fk.principalEntityName)}
                              className="text-sky-600 dark:text-sky-400 hover:underline font-semibold cursor-pointer text-left"
                            >
                              {fk.principalQualifiedName}({fk.principalColumns.join(", ")})
                            </button>
                            {fk.principalProperties.length > 0 && (
                              <div className="text-[11px] text-muted-foreground">
                                {(fk.principalEntityName.split(/[.+]/).pop() ?? fk.principalEntityName)}
                                ({fk.principalProperties.join(", ")})
                              </div>
                            )}
                          </TableCell>
                          <TableCell className="whitespace-nowrap">
                            <div className="flex items-center gap-1.5">
                              <Badge variant={isOneToOne ? "violet" : "info"}>
                                {isOneToOne ? "1:1 One-to-One" : "N:1 Many-to-One"}
                              </Badge>
                              <Badge variant={isRequired ? "success" : "secondary"}>
                                {isRequired ? "Required" : "Optional"}
                              </Badge>
                            </div>
                          </TableCell>
                          <TableCell className="whitespace-nowrap">
                            <Badge variant="outline">{fk.onDelete.toUpperCase()}</Badge>
                          </TableCell>
                        </TableRow>
                      );
                    })}
                  </TableBody>
                </Table>
              </Card>
            )}

            {/* Indexes */}
            {activeDetail.indexes.length > 0 && (
              <Card className="overflow-hidden">
                <CardHeader>
                  <CardTitle>
                    <ListFilter className="w-4 h-4 text-muted-foreground" />
                    Indexes ({activeDetail.indexes.length})
                  </CardTitle>
                </CardHeader>
                <Table>
                  <TableHeader>
                    <TableRow>
                      <TableHead className="w-10">Source</TableHead>
                      <TableHead>Index Name</TableHead>
                      <TableHead>Key Columns (Order &amp; Operator)</TableHead>
                      <TableHead>Included Columns</TableHead>
                      <TableHead>Filter (WHERE)</TableHead>
                      <TableHead>Storage &amp; Tablespace</TableHead>
                    </TableRow>
                  </TableHeader>
                  <TableBody>
                    {activeDetail.indexes.map((ix, idx) => {
                      const storageEntries = ix.storageParameters ? Object.entries(ix.storageParameters) : [];
                      return (
                        <TableRow key={`${ix.name}::${idx}`}>
                          <TableCell className="whitespace-nowrap">
                            <SourceTriggerButton
                              title={`Inspect configuration source for ${ix.name}`}
                              onClick={() => onOpenProvenance({ kind: "index", name: ix.name })}
                            />
                          </TableCell>
                          <TableCell className="font-mono whitespace-nowrap">
                            <div className="flex items-center gap-1.5">
                              <span className="font-semibold text-foreground">{ix.name}</span>
                              {ix.isUnique && <Badge variant="success">UNIQUE</Badge>}
                              <Badge variant="violet">{(ix.method ?? "btree").toUpperCase()}</Badge>
                            </div>
                          </TableCell>
                          <TableCell className="font-mono">
                            <div className="flex flex-wrap gap-1.5">
                              {ix.columns.map((col, idx) => {
                                const dir = ix.isDescending?.[idx] ? "DESC" : "ASC";
                                const op = ix.operatorsByColumn?.[col];
                                const prop = ix.properties?.[idx];
                                return (
                                  <span
                                    key={`${col}-${idx}`}
                                    className="inline-flex items-center gap-1 px-2 py-0.5 rounded bg-muted border border-border text-[11px]"
                                  >
                                    <span className="font-medium text-foreground">{col}</span>
                                    {prop && prop !== col && (
                                      <span className="text-muted-foreground">({prop})</span>
                                    )}
                                    <span className={dir === "DESC" ? "text-amber-600 dark:text-amber-400 font-semibold" : "text-muted-foreground"}>
                                      {dir}
                                    </span>
                                    {op && (
                                      <Badge variant="info" className="px-1 py-0 text-[10px]">
                                        {op}
                                      </Badge>
                                    )}
                                  </span>
                                );
                              })}
                            </div>
                          </TableCell>
                          <TableCell className="font-mono text-muted-foreground">
                            {ix.includedColumns && ix.includedColumns.length > 0 ? (
                              <div className="flex flex-wrap gap-1">
                                {ix.includedColumns.map((col, idx) => {
                                  const prop = ix.includedProperties?.[idx];
                                  return (
                                    <Badge key={`${col}-${idx}`} variant="secondary" className="font-mono">
                                      {col}
                                      {prop && prop !== col ? ` (${prop})` : ""}
                                    </Badge>
                                  );
                                })}
                              </div>
                            ) : (
                              <span className="opacity-40">{"\u2014"}</span>
                            )}
                          </TableCell>
                          <TableCell className="font-mono text-amber-600 dark:text-amber-400 max-w-xs break-words">
                            {ix.filterSql ?? <span className="text-muted-foreground opacity-40">{"\u2014"}</span>}
                          </TableCell>
                          <TableCell className="font-mono">
                            {ix.tablespace || storageEntries.length > 0 ? (
                              <div className="flex flex-wrap gap-1">
                                {ix.tablespace && (
                                  <Badge variant="outline">TABLESPACE {ix.tablespace}</Badge>
                                )}
                                {storageEntries.map(([k, v]) => (
                                  <Badge key={k} variant="outline">
                                    {k}={v}
                                  </Badge>
                                ))}
                              </div>
                            ) : (
                              <span className="opacity-40">{"\u2014"}</span>
                            )}
                          </TableCell>
                        </TableRow>
                      );
                    })}
                  </TableBody>
                </Table>
              </Card>
            )}

            {/* Check & Exclusion Constraints */}
            {(activeDetail.checkConstraints.length > 0 || activeDetail.exclusionConstraints.length > 0) && (
              <Card className="overflow-hidden">
                <CardHeader>
                  <CardTitle>
                    <ShieldCheck className="w-4 h-4 text-muted-foreground" />
                    Constraints ({activeDetail.checkConstraints.length + activeDetail.exclusionConstraints.length})
                  </CardTitle>
                </CardHeader>
                <Table>
                  <TableHeader>
                    <TableRow>
                      <TableHead className="w-10">Source</TableHead>
                      <TableHead>Type</TableHead>
                      <TableHead>Constraint Name</TableHead>
                      <TableHead>Expression / Definition</TableHead>
                      <TableHead>Filter (WHERE)</TableHead>
                    </TableRow>
                  </TableHeader>
                  <TableBody>
                    {activeDetail.checkConstraints.map((ck) => (
                      <TableRow key={ck.name}>
                        <TableCell className="whitespace-nowrap">
                          <SourceTriggerButton
                            title={`Inspect configuration source for ${ck.name}`}
                            onClick={() => onOpenProvenance({ kind: "check", name: ck.name })}
                          />
                        </TableCell>
                        <TableCell className="whitespace-nowrap">
                          <Badge variant="success">CHECK</Badge>
                        </TableCell>
                        <TableCell className="font-mono font-semibold whitespace-nowrap">
                          {ck.name}
                        </TableCell>
                        <TableCell className="font-mono text-muted-foreground break-words">
                          {ck.sql}
                        </TableCell>
                        <TableCell className="font-mono text-muted-foreground">
                          <span className="opacity-40">{"\u2014"}</span>
                        </TableCell>
                      </TableRow>
                    ))}
                    {activeDetail.exclusionConstraints.map((ex) => (
                      <TableRow key={ex.name}>
                        <TableCell className="whitespace-nowrap">
                          <SourceTriggerButton
                            title={`Inspect configuration source for ${ex.name}`}
                            onClick={() => onOpenProvenance({ kind: "exclusion", name: ex.name })}
                          />
                        </TableCell>
                        <TableCell className="whitespace-nowrap">
                          <Badge variant="violet">EXCLUDE ({ex.method.toUpperCase()})</Badge>
                        </TableCell>
                        <TableCell className="font-mono font-semibold whitespace-nowrap">
                          {ex.name}
                        </TableCell>
                        <TableCell className="font-mono text-muted-foreground break-words">
                          {ex.elements.join(", ")}
                        </TableCell>
                        <TableCell className="font-mono text-amber-600 dark:text-amber-400 break-words">
                          {ex.filterSql ?? <span className="text-muted-foreground opacity-40">{"\u2014"}</span>}
                        </TableCell>
                      </TableRow>
                    ))}
                  </TableBody>
                </Table>
              </Card>
            )}
          </div>
  );
}

function SourceTriggerButton({ title, onClick }: { title: string; onClick: () => void }) {
  return (
    <button
      type="button"
      onClick={onClick}
      title={title}
      className="inline-flex items-center gap-1 px-2 py-1 rounded-md border border-border bg-background hover:bg-accent text-[11px] font-medium text-muted-foreground hover:text-foreground transition cursor-pointer"
    >
      <Layers className="w-3 h-3" />
    </button>
  );
}

function StatBox({ label, value }: { label: string; value: number }) {
  return (
    <div className="px-2.5 py-1.5 rounded-lg bg-muted/60 border border-border min-w-14">
      <div className="text-sm font-bold font-mono tabular-nums">{value}</div>
      <div className="text-[10px] uppercase tracking-wider text-muted-foreground">{label}</div>
    </div>
  );
}

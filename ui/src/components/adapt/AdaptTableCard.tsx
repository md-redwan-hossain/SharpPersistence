import { CheckCircle2, ChevronDown, ChevronRight } from "lucide-react";
import type { UiAdaptTable } from "../../schemas/apiSchemas";
import { formatAdaptExport } from "../../lib/adaptExport";
import { Badge } from "../ui/badge";
import { CopyInlineButton } from "./CopyInlineButton";

interface AdaptTableCardProps {
  table: UiAdaptTable;
  dialect: string;
  isOpen: boolean;
  onToggle: () => void;
}

export function AdaptTableCard({ table: t, dialect, isOpen, onToggle }: AdaptTableCardProps) {
  const allUnmappedProps = isOpen ? t.unmappedColumns.map((u) => u.propertySnippet).join("\n") : "";
  return (
                  <div className="rounded-lg border border-border bg-card overflow-hidden">
                    <div
                      onClick={t.isAligned ? undefined : onToggle}
                      className={`px-3.5 py-2.5 flex flex-wrap items-center justify-between gap-2 bg-muted/20 ${
                        t.isAligned ? "" : "hover:bg-muted/40 transition cursor-pointer"
                      }`}
                    >
                      <div className="flex flex-wrap items-center gap-2">
                        {!t.isAligned &&
                          (isOpen ? (
                            <ChevronDown className="w-4 h-4 text-muted-foreground" />
                          ) : (
                            <ChevronRight className="w-4 h-4 text-muted-foreground" />
                          ))}
                        <span className="font-semibold text-sm text-foreground">{t.entityName}</span>
                        <span className="px-2 py-0.5 rounded bg-muted/60 border border-border/80 font-mono text-[11px] text-muted-foreground">
                          {t.qualifiedName}
                        </span>
                        <span className="px-2 py-0.5 rounded bg-muted/60 border border-border/80 text-[11px] text-muted-foreground">
                          {t.registryName}
                        </span>
                      </div>

                      <div className="flex items-center gap-2" onClick={(e) => e.stopPropagation()}>
                        {t.isAligned ? (
                          <Badge variant="secondary" className="text-[11px] gap-1 text-emerald-600 dark:text-emerald-400">
                            <CheckCircle2 className="w-3 h-3" /> Aligned
                          </Badge>
                        ) : (
                          <>
                            {t.columnMismatches.length > 0 && (
                              <span className="px-2 py-0.5 rounded bg-muted/60 border border-border/80 text-[11px] text-foreground">
                                {t.columnMismatches.length} mismatch
                              </span>
                            )}
                            {t.unmappedColumns.length > 0 && (
                              <span className="px-2 py-0.5 rounded bg-muted/60 border border-border/80 text-[11px] text-foreground">
                                {t.unmappedColumns.length} unmapped col
                              </span>
                            )}
                            {t.constraintSuggestions.length > 0 && (
                              <span className="px-2 py-0.5 rounded bg-muted/60 border border-border/80 text-[11px] text-foreground">
                                {t.constraintSuggestions.length} constraint
                              </span>
                            )}
                            <CopyInlineButton
                              text={() => formatAdaptExport(dialect, [t], false)}
                              label="Copy Text"
                            />
                            <CopyInlineButton
                              text={() => formatAdaptExport(dialect, [t], true)}
                              label="Copy Markdown"
                            />
                          </>
                        )}
                      </div>
                    </div>

                    {isOpen && !t.isAligned && (
                      <div className="p-3.5 space-y-4 border-t border-border text-xs">
                        {/* Column Mismatches */}
                        {t.columnMismatches.length > 0 && (
                          <div className="space-y-2">
                            <div className="font-medium text-foreground">
                              Type / Nullability Mismatches ({t.columnMismatches.length})
                            </div>
                            <div className="space-y-2">
                              {t.columnMismatches.map((m) => (
                                <div key={m.columnName} className="rounded-md border border-border bg-muted/20 p-2.5 space-y-2">
                                  <div className="flex flex-wrap items-center justify-between gap-2">
                                    <div className="flex flex-wrap items-center gap-2 min-w-0">
                                      <span className="px-1.5 py-0.5 rounded bg-muted/60 border border-border/80 text-[10px] font-medium text-foreground shrink-0">
                                        Type / Null Mismatch
                                      </span>
                                      <span className="font-mono text-[11px] font-semibold text-foreground break-all">
                                        {m.columnName}
                                      </span>
                                      <span className="font-mono text-[11px] text-muted-foreground">
                                        ({m.propertyName})
                                      </span>
                                    </div>
                                    {m.configSnippet && <CopyInlineButton text={m.configSnippet} label="Copy config" />}
                                  </div>
                                  <ul className="list-disc pl-5 space-y-1 text-[11px] text-muted-foreground">
                                    <li className="font-mono">
                                      <span>C#: {m.cSharpSqlType} {m.cSharpIsNullable ? "NULL" : "NOT NULL"}</span>
                                      <span className="mx-1.5">-&gt;</span>
                                      <span className="text-foreground font-medium">
                                        DB: {m.liveSqlType} {m.liveIsNullable ? "NULL" : "NOT NULL"}
                                      </span>
                                    </li>
                                  </ul>
                                  {m.configSnippet && (
                                    <pre className="p-2 rounded bg-background border border-border/70 font-mono text-[11px] overflow-x-auto text-foreground">
                                      {m.configSnippet}
                                    </pre>
                                  )}
                                </div>
                              ))}
                            </div>
                          </div>
                        )}

                        {/* Unmapped Columns in DB */}
                        {t.unmappedColumns.length > 0 && (
                          <div className="space-y-2">
                            <div className="flex items-center justify-between gap-2">
                              <div className="font-medium text-foreground">
                                Unmapped Columns in DB ({t.unmappedColumns.length})
                              </div>
                              <CopyInlineButton text={allUnmappedProps} label="Copy all properties" />
                            </div>
                            <div className="space-y-2">
                              {t.unmappedColumns.map((u) => (
                                <div key={u.columnName} className="rounded-md border border-border bg-muted/20 p-2.5 space-y-2">
                                  <div className="flex flex-wrap items-center justify-between gap-2">
                                    <div className="flex flex-wrap items-center gap-2 min-w-0">
                                      <span className="px-1.5 py-0.5 rounded bg-muted/60 border border-border/80 text-[10px] font-medium text-foreground shrink-0">
                                        Unmapped Column
                                      </span>
                                      <span className="font-mono text-[11px] font-semibold text-foreground break-all">
                                        {u.columnName}
                                      </span>
                                    </div>
                                    <div className="flex items-center gap-1.5 shrink-0">
                                      <CopyInlineButton text={u.propertySnippet} label="Copy property" />
                                      {u.configSnippet && <CopyInlineButton text={u.configSnippet} label="Copy config" />}
                                    </div>
                                  </div>
                                  <ul className="list-disc pl-5 space-y-1 text-[11px] text-muted-foreground">
                                    <li>
                                      <span className="font-mono text-foreground font-medium">
                                        {u.liveSqlType} {u.liveIsNullable ? "NULL" : "NOT NULL"}
                                      </span>{" "}
                                      - exists in DB, not mapped on C# entity
                                    </li>
                                  </ul>
                                  <pre className="p-2 rounded bg-background border border-border/70 font-mono text-[11px] overflow-x-auto text-foreground">
                                    {u.propertySnippet}
                                  </pre>
                                  {u.configSnippet && (
                                    <pre className="p-2 rounded bg-background border border-border/70 font-mono text-[11px] overflow-x-auto text-muted-foreground">
                                      {u.configSnippet}
                                    </pre>
                                  )}
                                </div>
                              ))}
                            </div>
                          </div>
                        )}

                        {/* Constraints & Indexes */}
                        {t.constraintSuggestions.length > 0 && (
                          <div className="space-y-2">
                            <div className="font-medium text-foreground">
                              Unmapped / Differing Constraints &amp; Indexes ({t.constraintSuggestions.length})
                            </div>
                            <div className="space-y-2">
                              {t.constraintSuggestions.map((c) => (
                                <div key={`${c.kind}:${c.name}`} className="rounded-md border border-border bg-muted/20 p-2.5 space-y-2">
                                  <div className="flex flex-wrap items-center justify-between gap-2">
                                    <div className="flex flex-wrap items-center gap-2 min-w-0">
                                      <span className="px-1.5 py-0.5 rounded bg-muted/60 border border-border/80 text-[10px] font-medium text-foreground shrink-0">
                                        {c.kind.replace(/([a-z])([A-Z])/g, "$1 $2")}
                                      </span>
                                      <span className="font-mono text-[11px] font-semibold text-foreground break-all">
                                        {c.name}
                                      </span>
                                    </div>
                                    {c.configSnippet && <CopyInlineButton text={c.configSnippet} label="Copy config" />}
                                  </div>
                                  <ul className="list-disc pl-5 space-y-1 text-[11px] text-muted-foreground">
                                    <li>{c.summary}</li>
                                    {c.note && <li>{c.note}</li>}
                                  </ul>
                                  {c.configSnippet && (
                                    <pre className="p-2 rounded bg-background border border-border/70 font-mono text-[11px] overflow-x-auto text-foreground">
                                      {c.configSnippet}
                                    </pre>
                                  )}
                                </div>
                              ))}
                            </div>
                          </div>
                        )}
                      </div>
                    )}
                  </div>
  );
}

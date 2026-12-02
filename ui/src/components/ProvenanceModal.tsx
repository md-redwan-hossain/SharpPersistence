import { useEffect } from "react";
import { ArrowRight, Layers, Loader2, X } from "lucide-react";
import type { UiEntityProvenance } from "../schemas/apiSchemas";
import { Badge } from "./ui/badge";

export type ProvenanceTarget =
  | { kind: "entity" }
  | { kind: "pk" }
  | { kind: "column"; columnName: string; propertyName: string }
  | { kind: "index"; name: string }
  | { kind: "fk"; name: string }
  | { kind: "check"; name: string }
  | { kind: "exclusion"; name: string };

interface Props {
  target: ProvenanceTarget | null;
  provenance: UiEntityProvenance | null;
  loading: boolean;
  error: string | null;
  onClose: () => void;
}

function sourceBadgeVariant(source: string): "success" | "info" | "violet" | "secondary" {
  if (source.startsWith("Entity Config:")) return "success";
  if (source.startsWith("Global:")) return "info";
  if (source.startsWith("Registry:")) return "violet";
  return "secondary";
}

export function ProvenanceModal({ target, provenance, loading, error, onClose }: Props) {
  useEffect(() => {
    if (!target) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") onClose();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [target, onClose]);

  if (!target) return null;

  const colMatch =
    target.kind === "column" && provenance
      ? provenance.columns.find(
          (c) =>
            c.propertyName.toLowerCase() === target.propertyName.toLowerCase() ||
            c.columnName.toLowerCase() === target.columnName.toLowerCase()
        ) ?? null
      : null;

  const objMatch =
    provenance && target.kind === "pk"
      ? provenance.primaryKey
      : provenance && target.kind === "index"
        ? provenance.indexes.find((i) => i.name.toLowerCase() === target.name.toLowerCase()) ?? null
        : provenance && target.kind === "fk"
          ? provenance.foreignKeys.find((f) => f.name.toLowerCase() === target.name.toLowerCase()) ?? null
          : provenance && target.kind === "check"
            ? provenance.checkConstraints.find((c) => c.name.toLowerCase() === target.name.toLowerCase()) ?? null
            : provenance && target.kind === "exclusion"
              ? provenance.exclusionConstraints.find((e) => e.name.toLowerCase() === target.name.toLowerCase()) ?? null
              : null;

  const titleLabel =
    target.kind === "entity"
      ? provenance
        ? `${provenance.shortEntityName} (${provenance.qualifiedName})`
        : "Entity Configuration Sources"
      : target.kind === "pk"
        ? objMatch?.name ?? "Primary Key"
        : target.kind === "column"
          ? `${target.columnName} (${target.propertyName})`
          : target.name;

  const kindBadge =
    target.kind === "entity"
      ? "Entity"
      : target.kind === "pk"
        ? "Primary Key"
        : target.kind === "column"
          ? "Column"
          : target.kind === "index"
            ? "Index"
            : target.kind === "fk"
              ? "Foreign Key"
              : target.kind === "check"
                ? "Check Constraint"
                : "Exclusion Constraint";

  return (
    <div
      className="fixed inset-0 z-50 bg-black/45 flex items-center justify-center p-4"
      onClick={onClose}
    >
      <div
        className="w-full max-w-3xl max-h-[85vh] rounded-xl border border-border bg-card shadow-xl overflow-hidden flex flex-col"
        onClick={(e) => e.stopPropagation()}
      >
        {/* Header */}
        <div className="px-4 py-3 border-b border-border flex items-center justify-between gap-3">
          <div className="flex flex-wrap items-center gap-2 min-w-0">
            <Layers className="w-4 h-4 text-muted-foreground shrink-0" />
            <Badge variant="outline">{kindBadge}</Badge>
            <span className="font-mono text-xs sm:text-sm font-semibold text-foreground break-all">
              {titleLabel}
            </span>
          </div>
          <button
            type="button"
            onClick={onClose}
            className="p-1 rounded-md text-muted-foreground hover:text-foreground hover:bg-accent transition cursor-pointer shrink-0"
            title="Close"
          >
            <X className="w-4 h-4" />
          </button>
        </div>

        {/* Body */}
        <div className="p-4 overflow-y-auto space-y-4 text-xs">
          {loading ? (
            <div className="py-10 flex items-center justify-center gap-2 text-muted-foreground">
              <Loader2 className="w-4 h-4 animate-spin" />
              Tracing configuration sources...
            </div>
          ) : error ? (
            <div className="p-3 rounded-lg border border-rose-500/40 bg-rose-500/5 text-rose-600 dark:text-rose-400">
              {error}
            </div>
          ) : !provenance ? (
            <div className="py-6 text-center text-muted-foreground">No provenance data available.</div>
          ) : target.kind === "entity" ? (
            <div className="space-y-4">
              <div className="grid grid-cols-1 sm:grid-cols-2 gap-3">
                <div className="p-3 rounded-lg border border-border bg-muted/20 space-y-1">
                  <div className="text-[10px] uppercase tracking-wider font-semibold text-muted-foreground">
                    Entity Configuration Class
                  </div>
                  {provenance.configClassName ? (
                    <>
                      <Badge variant="success" className="font-mono">
                        {provenance.configClassName}
                      </Badge>
                      {provenance.configClassFullName && (
                        <div className="font-mono text-[11px] text-muted-foreground break-all">
                          {provenance.configClassFullName}
                        </div>
                      )}
                    </>
                  ) : (
                    <Badge variant="secondary">Convention only</Badge>
                  )}
                </div>

                <div className="p-3 rounded-lg border border-border bg-muted/20 space-y-1">
                  <div className="text-[10px] uppercase tracking-wider font-semibold text-muted-foreground">
                    Table Naming
                  </div>
                  <ChainPills chain={provenance.tableNameChain} />
                </div>
              </div>

              {provenance.primaryKey && (
                <div className="p-3 rounded-lg border border-border bg-muted/20 space-y-1.5">
                  <div className="text-[10px] uppercase tracking-wider font-semibold text-muted-foreground">
                    Primary Key ({provenance.primaryKey.name})
                  </div>
                  <ChainPills chain={provenance.primaryKey.layerChain} />
                </div>
              )}

              {provenance.matchedEntityRules.length > 0 && (
                <div className="space-y-1.5">
                  <div className="text-[10px] uppercase tracking-wider font-semibold text-muted-foreground">
                    Matched Entity Rules
                  </div>
                  <div className="flex flex-wrap gap-1.5">
                    {provenance.matchedEntityRules.map((r, i) => (
                      <Badge key={i} variant={r.scope === "Global" ? "info" : "violet"} className="font-mono">
                        {r.label} ({r.changeCount} change{r.changeCount === 1 ? "" : "s"})
                      </Badge>
                    ))}
                  </div>
                </div>
              )}

              {provenance.matchedPropertyRules.length > 0 && (
                <div className="space-y-1.5">
                  <div className="text-[10px] uppercase tracking-wider font-semibold text-muted-foreground">
                    Matched Property Rules
                  </div>
                  <div className="flex flex-wrap gap-1.5">
                    {provenance.matchedPropertyRules.map((r, i) => (
                      <Badge key={i} variant={r.scope === "Global" ? "info" : "violet"} className="font-mono">
                        {r.scope}: ConfigureProperties&lt;{r.propertyTypeName}&gt; ({r.columnCount} col
                        {r.columnCount === 1 ? "" : "s"})
                      </Badge>
                    ))}
                  </div>
                </div>
              )}

              {provenance.replacedEntityTypes.length > 0 && (
                <div className="space-y-1.5">
                  <div className="text-[10px] uppercase tracking-wider font-semibold text-muted-foreground">
                    Replaced Entity Types
                  </div>
                  <div className="flex flex-wrap gap-1.5">
                    {provenance.replacedEntityTypes.map((name) => (
                      <Badge key={name} variant="secondary" className="font-mono">
                        {name}
                      </Badge>
                    ))}
                  </div>
                </div>
              )}
            </div>
          ) : target.kind === "column" ? (
            colMatch ? (
              <div className="space-y-4">
                <div className="space-y-1.5">
                  <div className="text-[10px] uppercase tracking-wider font-semibold text-muted-foreground">
                    Layer Chain
                  </div>
                  <ChainPills chain={colMatch.layerChain} />
                </div>

                <div className="rounded-lg border border-border overflow-hidden">
                  <table className="w-full text-left border-collapse">
                    <thead>
                      <tr className="bg-muted/40 border-b border-border text-[10px] uppercase tracking-wider text-muted-foreground">
                        <th className="px-3 py-2 font-semibold">Setting</th>
                        <th className="px-3 py-2 font-semibold">Effective Value</th>
                        <th className="px-3 py-2 font-semibold">Set By</th>
                        <th className="px-3 py-2 font-semibold">Overrode</th>
                      </tr>
                    </thead>
                    <tbody className="divide-y divide-border/60 font-mono text-[11px]">
                      {colMatch.facets.map((f) => (
                        <tr key={f.facet} className="hover:bg-muted/20">
                          <td className="px-3 py-2 font-sans font-medium text-foreground whitespace-nowrap">
                            {f.facet}
                          </td>
                          <td className="px-3 py-2 text-foreground break-words">{f.effectiveValue}</td>
                          <td className="px-3 py-2 whitespace-nowrap">
                            <Badge variant={sourceBadgeVariant(f.setBy)} className="font-mono text-[10px]">
                              {f.setBy}
                            </Badge>
                          </td>
                          <td className="px-3 py-2 text-muted-foreground break-words">
                            {f.overrode ?? <span className="opacity-40">{"\u2014"}</span>}
                          </td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              </div>
            ) : (
              <div className="py-4 text-muted-foreground">
                No trace recorded for column <code className="font-mono">{target.columnName}</code>.
              </div>
            )
          ) : objMatch ? (
            <div className="space-y-3">
              <div className="space-y-1.5">
                <div className="text-[10px] uppercase tracking-wider font-semibold text-muted-foreground">
                  Defined / Modified By
                </div>
                <ChainPills chain={objMatch.layerChain} />
              </div>
            </div>
          ) : (
            <div className="py-4 text-muted-foreground">
              No trace recorded for <code className="font-mono">{titleLabel}</code>.
            </div>
          )}
        </div>
      </div>
    </div>
  );
}

function ChainPills({ chain }: { chain: string[] }) {
  return (
    <div className="flex flex-wrap items-center gap-1.5">
      {chain.map((step, idx) => (
        <span key={`${step}-${idx}`} className="inline-flex items-center gap-1.5">
          {idx > 0 && <ArrowRight className="w-3 h-3 text-muted-foreground shrink-0" />}
          <Badge variant={sourceBadgeVariant(step)} className="font-mono text-[11px]">
            {step}
          </Badge>
        </span>
      ))}
    </div>
  );
}

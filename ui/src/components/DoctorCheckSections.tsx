import { type ReactNode, useMemo, useState } from "react";
import { AlertTriangle, Check, CheckCircle2, Copy, FileCode2, Info, Search, X, XCircle } from "lucide-react";
import { type UiDoctorItem } from "../schemas/apiSchemas";
import { Badge } from "./ui/badge";
import { Card, CardHeader, CardTitle } from "./ui/card";

export interface EntityIssueGroup {
  entityKey: string;
  tableName: string | null;
  tableItems: UiDoctorItem[];
  columns: { columnName: string; propertyName: string | null; items: UiDoctorItem[] }[];
  totalCount: number;
  hasError: boolean;
  hasWarning: boolean;
}

export interface RegistryTabData {
  registryName: string;
  errorCount: number;
  warningCount: number;
  totalCount: number;
  entityGroups: EntityIssueGroup[];
  ungroupedItems: UiDoctorItem[];
}

export function DiagnosticDetailRow({ item }: { item: UiDoctorItem }) {
  const hasDiff = Boolean(item.expected && item.actual);

  return (
    <div className="flex items-start gap-2 text-xs">
      <span
        className={`mt-1.5 w-1.5 h-1.5 rounded-full shrink-0 ${
          item.severity === "Error"
            ? "bg-rose-500"
            : item.severity === "Warning"
              ? "bg-amber-500"
              : "bg-sky-500"
        }`}
      />
      <div className="min-w-0 flex-1 space-y-1">
        {hasDiff ? (
          <div className="flex flex-wrap items-center gap-1.5 font-sans">
            <span className="text-muted-foreground">Model:</span>
            <code className="px-1.5 py-0.5 rounded bg-emerald-500/10 text-emerald-700 dark:text-emerald-400 border border-emerald-500/20 font-mono text-[11px]">
              {item.expected}
            </code>
            <span className="text-muted-foreground">vs Database:</span>
            <code className="px-1.5 py-0.5 rounded bg-rose-500/10 text-rose-700 dark:text-rose-400 border border-rose-500/20 font-mono text-[11px]">
              {item.actual}
            </code>
          </div>
        ) : (
          <div className="font-sans text-foreground break-words">{item.message}</div>
        )}
        {item.hint && (
          <div className="font-sans text-muted-foreground break-words">
            {"\u2192"} {item.hint}
          </div>
        )}
      </div>
    </div>
  );
}

export function ValidInvalidCell({ total, invalid }: { total: number; invalid: number }) {
  const valid = Math.max(0, total - invalid);
  return (
    <span className="inline-flex items-center gap-1.5 font-mono text-xs tabular-nums">
      <span className="inline-flex items-center gap-0.5 text-emerald-600 dark:text-emerald-400 font-semibold">
        <Check className="w-3.5 h-3.5" />
        {valid}
      </span>
      <span className="text-muted-foreground/50">/</span>
      <span
        className={`inline-flex items-center gap-0.5 ${
          invalid > 0 ? "text-rose-600 dark:text-rose-400 font-semibold" : "text-muted-foreground"
        }`}
      >
        <X className="w-3.5 h-3.5" />
        {invalid}
      </span>
    </span>
  );
}

export function SummaryCard({
  label,
  value,
  tone,
}: {
  label: string;
  value: number;
  tone: "emerald" | "sky" | "amber" | "rose";
}) {
  const colors = {
    emerald: "border-emerald-500/30 bg-emerald-500/10 text-emerald-700 dark:text-emerald-400",
    sky: "border-sky-500/30 bg-sky-500/10 text-sky-700 dark:text-sky-400",
    amber: "border-amber-500/30 bg-amber-500/10 text-amber-700 dark:text-amber-400",
    rose: "border-rose-500/30 bg-rose-500/10 text-rose-700 dark:text-rose-400",
  }[tone];

  return (
    <div className={`px-4 py-2.5 rounded-xl border ${colors} min-w-24`}>
      <div className="text-xl font-bold font-mono tabular-nums">{value}</div>
      <div className="text-[10px] uppercase tracking-wider font-semibold opacity-80">{label}</div>
    </div>
  );
}

const SCRIPT_MSG_RE = /^Script\s+'([^']+)'\s+\(([0-9a-fA-F-]+)\)\s+(.+)$/;

interface ScriptIssueGroup {
  key: string;
  scriptName: string;
  scriptId: string | null;
  hasError: boolean;
  problems: {
    severity: UiDoctorItem["severity"];
    text: string;
    tableName: string | null;
    entityName: string | null;
  }[];
  hints: string[];
}

function formatScriptProblemText(item: UiDoctorItem, scriptName: string, scriptId: string | null): string {
  const match = SCRIPT_MSG_RE.exec(item.message);
  const raw = match ? match[3] : item.message.replace(`Script '${scriptName}'`, "").replace(scriptId ? `(${scriptId})` : "", "").trim();
  return raw.length > 0 ? raw[0].toUpperCase() + raw.slice(1) : item.message;
}

function ScriptProblemLine({
  problem,
}: {
  problem: ScriptIssueGroup["problems"][number];
}) {
  const { text, tableName, entityName } = problem;
  const quotedTable = tableName ? `'${tableName}'` : null;
  const parts = quotedTable && text.includes(quotedTable) ? text.split(quotedTable) : null;

  return (
    <li className="flex items-start gap-2 text-xs leading-relaxed">
      {problem.severity === "Error" ? (
        <XCircle className="w-3.5 h-3.5 text-rose-500 shrink-0 mt-0.5" />
      ) : (
        <AlertTriangle className="w-3.5 h-3.5 text-amber-500 shrink-0 mt-0.5" />
      )}
      <span className="min-w-0 flex-1 text-foreground break-words">
        {parts && tableName ? (
          <>
            {parts[0]}
            <code className="mx-0.5 px-1.5 py-0.5 rounded bg-sky-500/10 text-sky-700 dark:text-sky-400 border border-sky-500/20 font-mono text-[11px] font-medium">
              {tableName}
            </code>
            {entityName && entityName !== tableName && (
              <span className="mx-0.5 px-1.5 py-0.5 rounded bg-muted text-muted-foreground border border-border font-mono text-[11px]">
                {entityName}
              </span>
            )}
            {parts.slice(1).join(quotedTable ?? "")}
          </>
        ) : (
          <>
            {text}
            {tableName && (
              <code className="ml-1.5 px-1.5 py-0.5 rounded bg-sky-500/10 text-sky-700 dark:text-sky-400 border border-sky-500/20 font-mono text-[11px] font-medium">
                {tableName}
              </code>
            )}
            {entityName && entityName !== tableName && (
              <span className="ml-1 px-1.5 py-0.5 rounded bg-muted text-muted-foreground border border-border font-mono text-[11px]">
                {entityName}
              </span>
            )}
          </>
        )}
      </span>
    </li>
  );
}

function ScriptIssueCard({ group }: { group: ScriptIssueGroup }) {
  const [copied, setCopied] = useState(false);

  const handleCopyId = () => {
    if (!group.scriptId) return;
    void navigator.clipboard?.writeText(group.scriptId);
    setCopied(true);
    setTimeout(() => setCopied(false), 1500);
  };

  return (
    <div className="rounded-lg border border-border/80 bg-muted/15 overflow-hidden">
      <div className="px-4 py-3 bg-muted/40 border-b border-border/70 space-y-2">
        <div className="flex items-start justify-between gap-3">
          <div className="flex items-start gap-2 min-w-0">
            <FileCode2 className={`w-4 h-4 shrink-0 mt-0.5 ${group.hasError ? "text-rose-500" : "text-amber-500"}`} />
            <div className="min-w-0 space-y-1 text-xs">
              <div className="flex flex-wrap items-baseline gap-x-2 gap-y-0.5">
                <span className="text-[11px] uppercase tracking-wider font-semibold text-muted-foreground shrink-0">
                  Name:
                </span>
                <span className="font-mono font-semibold text-foreground break-all whitespace-normal">
                  {group.scriptName}
                </span>
              </div>
              {group.scriptId && (
                <div className="flex flex-wrap items-center gap-x-2 gap-y-1">
                  <span className="text-[11px] uppercase tracking-wider font-semibold text-muted-foreground shrink-0">
                    ID:
                  </span>
                  <code className="font-mono text-[11px] text-muted-foreground break-all">
                    {group.scriptId}
                  </code>
                  <button
                    type="button"
                    onClick={handleCopyId}
                    className="inline-flex items-center gap-1 px-1.5 py-0.5 rounded text-[10px] font-medium border border-border bg-background hover:bg-accent text-muted-foreground hover:text-foreground transition cursor-pointer"
                    title="Copy script UUID"
                  >
                    {copied ? <Check className="w-3 h-3 text-emerald-500" /> : <Copy className="w-3 h-3" />}
                    {copied ? "Copied" : "Copy"}
                  </button>
                </div>
              )}
            </div>
          </div>

          <Badge variant={group.hasError ? "destructive" : "warning"} className="shrink-0">
            {group.problems.length} {group.problems.length === 1 ? "problem" : "problems"}
          </Badge>
        </div>
      </div>

      <div className="px-4 py-3 space-y-2">
        <div className="text-[11px] uppercase tracking-wider font-semibold text-muted-foreground">
          Problem{group.problems.length === 1 ? "" : "s"}
        </div>
        <ul className="space-y-1.5">
          {group.problems.map((p, idx) => (
            <ScriptProblemLine key={idx} problem={p} />
          ))}
        </ul>
      </div>

      {group.hints.length > 0 && (
        <div className="px-4 py-2.5 bg-muted/20 border-t border-border/60">
          <ul className="list-disc pl-4 space-y-0.5 text-[11px] text-muted-foreground">
            {group.hints.map((h, i) => (
              <li key={i} className="break-words">{h}</li>
            ))}
          </ul>
        </div>
      )}
    </div>
  );
}

const DUPLICATE_OBJ_RE =
  /^Duplicate\s+(constraint|index|table|sequence)\s+name\s+'([^']+)'\s+in\s+schema\s+'([^']+)'\s+on\s+both\s+([^\s]+)\s+and\s+([^\s]+?)\.?$/i;

interface DuplicateTableRef {
  registry: string | null;
  table: string;
}

interface DuplicateIssueGroup {
  key: string;
  kind: string;
  name: string;
  schema: string;
  severity: UiDoctorItem["severity"];
  tables: DuplicateTableRef[];
  registries: string[];
  hint: string | null;
}

function parseTableRef(raw: string): DuplicateTableRef {
  const dotIdx = raw.indexOf(".");
  if (dotIdx > 0 && dotIdx < raw.length - 1) {
    return { registry: raw.slice(0, dotIdx), table: raw.slice(dotIdx + 1) };
  }
  return { registry: null, table: raw };
}

function renderMessageWithCode(message: string) {
  const parts = message.split(/('[^']+')/g);
  return parts.map((part, idx) => {
    if (part.length >= 2 && part.startsWith("'") && part.endsWith("'")) {
      return (
        <code
          key={idx}
          className="px-1.5 py-0.5 mx-0.5 rounded bg-muted font-mono text-[11px] text-foreground"
        >
          {part.slice(1, -1)}
        </code>
      );
    }
    return <span key={idx}>{part}</span>;
  });
}

function DuplicateIssueCard({ group }: { group: DuplicateIssueGroup }) {
  const isError = group.severity === "Error";
  const multiRegistry = group.registries.length > 1;
  return (
    <div className="rounded-lg border border-border bg-card p-3.5 space-y-2.5">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap items-center gap-2 min-w-0">
          {isError ? (
            <XCircle className="w-4 h-4 text-rose-500 shrink-0" />
          ) : (
            <AlertTriangle className="w-4 h-4 text-amber-500 shrink-0" />
          )}
          <span className="text-xs text-muted-foreground">Duplicate {group.kind}</span>
          <code className="px-2 py-0.5 rounded bg-muted font-mono text-xs font-semibold text-foreground">
            {group.name}
          </code>
          <Badge variant="secondary" className="font-mono">
            {group.schema}
          </Badge>
          {!multiRegistry && group.registries.length === 1 && (
            <span className="text-[11px] text-muted-foreground font-mono">
              {group.registries[0]}
            </span>
          )}
        </div>
        <span className="text-[11px] font-mono text-muted-foreground shrink-0">
          {group.tables.length} {group.tables.length === 1 ? "table" : "tables"}
        </span>
      </div>

      <div className="flex flex-wrap gap-1.5 pl-6">
        {group.tables.map((t) => (
          <span
            key={`${t.registry ?? ""}.${t.table}`}
            title={t.registry ? `${t.registry}.${t.table}` : t.table}
            className="inline-flex items-center gap-1 px-2.5 py-0.5 rounded-full border border-border/80 bg-muted/60 text-[11px] font-mono text-foreground"
          >
            {multiRegistry && t.registry && (
              <span className="text-muted-foreground">{t.registry}.</span>
            )}
            <span>{t.table}</span>
          </span>
        ))}
      </div>

      {group.hint && (
        <ul className="list-disc pl-10 text-[11px] text-muted-foreground">
          <li>{group.hint}</li>
        </ul>
      )}
    </div>
  );
}

export function CheckSection({
  title,
  items,
  filterable = false,
  headerActions,
  renderHeaderActions,
}: {
  title: string;
  items: UiDoctorItem[];
  filterable?: boolean;
  headerActions?: ReactNode;
  renderHeaderActions?: (visibleItems: UiDoctorItem[]) => ReactNode;
}) {
  const [schemaFilter, setSchemaFilter] = useState<string>("ALL");
  const [severityFilter, setSeverityFilter] = useState<"all" | "Pass" | "Warning" | "Error">("all");
  const [search, setSearch] = useState("");

  const { passCount, errorCount, warningCount } = useMemo(() => {
    let pass = 0;
    let errs = 0;
    let warns = 0;
    for (const item of items) {
      if (item.severity === "Pass" || item.severity === "Info") pass++;
      else if (item.severity === "Warning") warns++;
      else if (item.severity === "Error") errs++;
    }
    return { passCount: pass, errorCount: errs, warningCount: warns };
  }, [items]);

  const filteredItems = useMemo(() => {
    if (!filterable) return items;
    const q = search.trim().toLowerCase();
    return items.filter((item) => {
      if (severityFilter === "Pass") {
        if (item.severity !== "Pass" && item.severity !== "Info") return false;
      } else if (severityFilter !== "all" && item.severity !== severityFilter) {
        return false;
      }
      if (!q) return true;
      return (
        item.message.toLowerCase().includes(q) ||
        (item.hint?.toLowerCase().includes(q) ?? false) ||
        (item.entityName?.toLowerCase().includes(q) ?? false) ||
        (item.tableName?.toLowerCase().includes(q) ?? false) ||
        (item.columnName?.toLowerCase().includes(q) ?? false) ||
        (item.expected?.toLowerCase().includes(q) ?? false) ||
        (item.actual?.toLowerCase().includes(q) ?? false)
      );
    });
  }, [items, filterable, severityFilter, search]);

  const { plainItems, scriptGroups, duplicateGroups, duplicateSchemas } = useMemo(() => {
    const plain: UiDoctorItem[] = [];
    const groupsMap = new Map<string, ScriptIssueGroup>();
    const dupMap = new Map<string, { group: DuplicateIssueGroup; tableKeys: Set<string>; regSet: Set<string> }>();

    for (const item of filteredItems) {

      const dupMatch = DUPLICATE_OBJ_RE.exec(item.message);
      if (dupMatch) {
        const kind = dupMatch[1].toLowerCase();
        const name = dupMatch[2];
        const schema = dupMatch[3];
        const left = parseTableRef(dupMatch[4]);
        const right = parseTableRef(dupMatch[5]);
        const key = `${kind}|${schema}|${name}`;

        let entry = dupMap.get(key);
        if (!entry) {
          entry = {
            group: {
              key,
              kind,
              name,
              schema,
              severity: item.severity,
              tables: [],
              registries: [],
              hint: item.hint ?? null,
            },
            tableKeys: new Set<string>(),
            regSet: new Set<string>(),
          };
          dupMap.set(key, entry);
        }

        if (item.severity === "Error") entry.group.severity = "Error";
        if (!entry.group.hint && item.hint) entry.group.hint = item.hint;

        for (const ref of [left, right]) {
          const tk = `${ref.registry ?? ""}.${ref.table}`;
          if (!entry.tableKeys.has(tk)) {
            entry.tableKeys.add(tk);
            entry.group.tables.push(ref);
          }
          if (ref.registry && !entry.regSet.has(ref.registry)) {
            entry.regSet.add(ref.registry);
            entry.group.registries.push(ref.registry);
          }
        }
        continue;
      }

      const parsed = SCRIPT_MSG_RE.exec(item.message);
      const scriptName = item.scriptName ?? parsed?.[1] ?? null;
      const scriptId = item.scriptId ?? parsed?.[2] ?? null;

      if (!scriptName) {
        plain.push(item);
        continue;
      }

      const key = scriptId ?? scriptName;
      let group = groupsMap.get(key);
      if (!group) {
        group = {
          key,
          scriptName,
          scriptId,
          hasError: false,
          problems: [],
          hints: [],
        };
        groupsMap.set(key, group);
      }

      if (item.severity === "Error") group.hasError = true;
      group.problems.push({
        severity: item.severity,
        text: formatScriptProblemText(item, scriptName, scriptId),
        tableName: item.tableName ?? null,
        entityName: item.entityName ?? null,
      });

      if (item.hint && !group.hints.includes(item.hint)) {
        group.hints.push(item.hint);
      }
    }

    const dups = Array.from(dupMap.values())
      .map((e) => {
        e.group.tables.sort((a, b) => a.table.localeCompare(b.table));
        return e.group;
      })
      .sort((a, b) => a.schema.localeCompare(b.schema) || b.tables.length - a.tables.length || a.name.localeCompare(b.name));

    const schemas = Array.from(new Set(dups.map((d) => d.schema))).sort((a, b) => a.localeCompare(b));

    return {
      plainItems: plain,
      scriptGroups: Array.from(groupsMap.values()),
      duplicateGroups: dups,
      duplicateSchemas: schemas,
    };
  }, [filteredItems]);

  const visibleDuplicateGroups = useMemo(
    () => (schemaFilter === "ALL" ? duplicateGroups : duplicateGroups.filter((g) => g.schema === schemaFilter)),
    [duplicateGroups, schemaFilter]
  );

  const resolvedHeaderActions = renderHeaderActions ? renderHeaderActions(filteredItems) : headerActions;

  return (
    <Card className="overflow-hidden">
      <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap items-center gap-2">
          <CardTitle>{title}</CardTitle>
          {errorCount > 0 && (
            <Badge variant="destructive">
              {errorCount} {errorCount === 1 ? "error" : "errors"}
            </Badge>
          )}
          {warningCount > 0 && (
            <Badge variant="warning">
              {warningCount} {warningCount === 1 ? "warning" : "warnings"}
            </Badge>
          )}
        </div>
        {(duplicateSchemas.length > 1 || resolvedHeaderActions) && (
          <div className="flex flex-wrap items-center gap-2">
            {duplicateSchemas.length > 1 && (
              <div className="flex flex-wrap items-center gap-1">
                <button
                  type="button"
                  onClick={() => setSchemaFilter("ALL")}
                  className={`px-2 py-0.5 rounded-full text-[11px] font-mono transition cursor-pointer ${
                    schemaFilter === "ALL"
                      ? "bg-primary text-primary-foreground"
                      : "bg-muted text-muted-foreground hover:text-foreground"
                  }`}
                >
                  All ({duplicateGroups.length})
                </button>
                {duplicateSchemas.map((s) => {
                  const count = duplicateGroups.filter((g) => g.schema === s).length;
                  const active = schemaFilter === s;
                  return (
                    <button
                      key={s}
                      type="button"
                      onClick={() => setSchemaFilter(s)}
                      className={`px-2 py-0.5 rounded-full text-[11px] font-mono transition cursor-pointer ${
                        active
                          ? "bg-primary text-primary-foreground"
                          : "bg-muted text-muted-foreground hover:text-foreground"
                      }`}
                    >
                      {s} ({count})
                    </button>
                  );
                })}
              </div>
            )}
            {resolvedHeaderActions}
          </div>
        )}
      </CardHeader>
      {filterable && items.length > 0 && (
        <div className="px-4 sm:px-5 py-2.5 border-t border-b border-border/70 flex flex-wrap items-center justify-between gap-2 bg-muted/15">
          <div className="flex flex-wrap items-center gap-1.5">
            {(
              [
                { id: "all", label: "All", count: items.length },
                { id: "Pass", label: "Info", count: passCount },
                { id: "Warning", label: "Warning", count: warningCount },
                { id: "Error", label: "Error", count: errorCount },
              ] as const
            ).map((pill) => {
              const active = severityFilter === pill.id;
              return (
                <button
                  key={pill.id}
                  type="button"
                  onClick={() => setSeverityFilter(pill.id)}
                  className={`inline-flex items-center gap-1.5 px-2.5 py-1 rounded-full text-[11px] font-medium border transition cursor-pointer ${
                    active
                      ? "bg-foreground text-background border-foreground"
                      : "bg-muted/50 text-muted-foreground border-border hover:text-foreground hover:bg-muted"
                  }`}
                >
                  <span>{pill.label}</span>
                  <span className={`text-[10px] ${active ? "opacity-80" : "text-muted-foreground"}`}>
                    {pill.count}
                  </span>
                </button>
              );
            })}
          </div>
          <div className="relative">
            <Search className="w-3.5 h-3.5 text-muted-foreground absolute left-2.5 top-1/2 -translate-y-1/2 pointer-events-none" />
            <input
              type="text"
              value={search}
              onChange={(e) => setSearch(e.target.value)}
              placeholder="Filter checks..."
              className="h-8 w-56 sm:w-64 rounded-md border border-border bg-background pl-8 pr-3 text-xs text-foreground placeholder:text-muted-foreground focus:outline-none focus:ring-1 focus:ring-ring"
            />
          </div>
        </div>
      )}
      {items.length === 0 ? (
        <div className="px-4 sm:px-5 py-3 text-xs text-muted-foreground">No issues reported.</div>
      ) : filteredItems.length === 0 ? (
        <div className="px-4 sm:px-5 py-6 text-center text-xs text-muted-foreground">
          No checks match the current filter.
        </div>
      ) : (
        <div className="divide-y divide-border/70">
          {visibleDuplicateGroups.length > 0 && (
            <div className="p-4 sm:p-5 space-y-3">
              {visibleDuplicateGroups.map((group) => (
                <DuplicateIssueCard key={group.key} group={group} />
              ))}
            </div>
          )}

          {plainItems.map((item, idx) => (
            <div key={`plain-${idx}`} className="px-4 sm:px-5 py-3 flex items-start gap-3 text-xs">
              {item.severity === "Pass" && <CheckCircle2 className="w-4 h-4 text-emerald-500 shrink-0 mt-0.5" />}
              {item.severity === "Info" && <Info className="w-4 h-4 text-sky-500 shrink-0 mt-0.5" />}
              {item.severity === "Warning" && <AlertTriangle className="w-4 h-4 text-amber-500 shrink-0 mt-0.5" />}
              {item.severity === "Error" && <XCircle className="w-4 h-4 text-rose-500 shrink-0 mt-0.5" />}
              <div className="min-w-0 flex-1">
                <div className="flex flex-wrap items-center gap-2">
                  {(item.entityName || item.tableName) && (
                    <Badge variant="secondary" className="font-mono">
                      {item.entityName && item.tableName && item.entityName !== item.tableName
                        ? `${item.entityName} (${item.tableName})`
                        : item.entityName ?? item.tableName}
                    </Badge>
                  )}
                  <span className="text-foreground break-words leading-relaxed">
                    {renderMessageWithCode(item.message)}
                  </span>
                </div>
                {item.hint && (
                  <ul className="mt-1.5 list-disc pl-4 text-[11px] text-muted-foreground break-words">
                    <li>{item.hint}</li>
                  </ul>
                )}
              </div>
            </div>
          ))}

          {scriptGroups.length > 0 && (
            <div className="p-4 sm:p-5 space-y-3">
              {scriptGroups.map((group) => (
                <ScriptIssueCard key={group.key} group={group} />
              ))}
            </div>
          )}
        </div>
      )}
    </Card>
  );
}

function summarizeConnectionMode(message: string): string | null {
  const m = message.match(/configured via\s+(.+)$/i);
  if (!m) return null;
  return m[1]
    .trim()
    .replace(/\b\w/g, (c) => c.toUpperCase());
}

function summarizeWiringGist(message: string): string {
  const coverageMatch = message.match(/All entity changes are covered by migration scripts/i);
  if (coverageMatch) return "Scripts Up to Date";

  const runlistMatch = message.match(/Migration runlist verified\s*\(([^)]+)\)/i);
  if (runlistMatch) return `Runlist · ${runlistMatch[1]}`;

  const regMatch = message.match(/^(\d+\s+registr(?:y|ies)\s+wired)/i);
  if (regMatch) return regMatch[1];

  return message;
}

export function DiWiringStrip({ items }: { items: UiDoctorItem[] }) {
  const pills: { label: string; title: string }[] = [];
  const alerts: UiDoctorItem[] = [];

  let dbName: string | null = null;
  let naming: string | null = null;
  let dbConfigTitle: string | null = null;
  let connMode: string | null = null;
  let connTitle: string | null = null;

  for (const item of items) {
    if (item.severity !== "Pass") {
      alerts.push(item);
      continue;
    }

    const cfgMatch = item.message.match(/Migrator configured\s*\(Database:\s*([^,]+),\s*Naming:\s*([^)]+)\)/i);
    if (cfgMatch) {
      dbName = cfgMatch[1].trim();
      naming = cfgMatch[2].trim();
      dbConfigTitle = item.message;
      continue;
    }

    const mode = summarizeConnectionMode(item.message);
    if (mode) {
      connMode = mode;
      connTitle = item.message;
      continue;
    }

    pills.push({
      label: summarizeWiringGist(item.message),
      title: item.message,
    });
  }

  if (dbName) {
    const connPart = connMode ? ` (${connMode})` : "";
    const namingPart = naming ? ` · ${naming}` : "";
    pills.unshift({
      label: `${dbName}${connPart}${namingPart}`,
      title: [dbConfigTitle, connTitle].filter(Boolean).join(" | "),
    });
  } else if (connMode) {
    pills.unshift({
      label: connMode,
      title: connTitle ?? connMode,
    });
  }

  return (
    <Card className="overflow-hidden">
      <CardHeader className="py-3 flex flex-row flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap items-center gap-2">
          <CardTitle className="mr-1">DI &amp; Wiring</CardTitle>
          {pills.map((pill, idx) => (
            <span
              key={idx}
              title={pill.title}
              className="inline-flex items-center gap-1.5 rounded-full border border-emerald-500/30 bg-emerald-500/10 px-2.5 py-0.5 text-[11px] font-medium text-emerald-700 dark:text-emerald-300"
            >
              <CheckCircle2 className="w-3.5 h-3.5 text-emerald-500 shrink-0" />
              <span>{pill.label}</span>
            </span>
          ))}
        </div>
      </CardHeader>
      {alerts.length > 0 && (
        <div className="divide-y divide-border/70 border-t border-border/70">
          {alerts.map((item, idx) => (
            <div key={`wiring-alert-${idx}`} className="px-4 sm:px-5 py-3 flex items-start gap-3 text-xs">
              {item.severity === "Warning" && (
                <AlertTriangle className="w-4 h-4 text-amber-500 shrink-0 mt-0.5" />
              )}
              {item.severity === "Error" && (
                <XCircle className="w-4 h-4 text-rose-500 shrink-0 mt-0.5" />
              )}
              <div className="min-w-0 flex-1">
                <span className="text-foreground break-words leading-relaxed">
                  {renderMessageWithCode(item.message)}
                </span>
                {item.hint && (
                  <ul className="mt-1.5 list-disc pl-4 text-[11px] text-muted-foreground break-words">
                    <li>{item.hint}</li>
                  </ul>
                )}
              </div>
            </div>
          ))}
        </div>
      )}
    </Card>
  );
}

function pushExportItem(lines: string[], item: UiDoctorItem, markdown: boolean, indent = "") {
  const sev = item.severity.toUpperCase();
  const bullet = markdown ? `${indent}- ` : `${indent}  `;
  const subIndent = markdown ? `${indent}  ` : `${indent}    `;
  lines.push(`${bullet}[${sev}] ${item.message}`);
  if (item.expected || item.actual) {
    lines.push(`${subIndent}${markdown ? "- " : ""}Expected: ${item.expected ?? "-"} | Actual: ${item.actual ?? "-"}`);
  }
  if (item.hint) {
    lines.push(`${subIndent}${markdown ? "- " : ""}Hint: ${item.hint}`);
  }
}

export function formatLiveDatabaseExport(items: UiDoctorItem[], markdown: boolean): string {
  const lines: string[] = [];
  lines.push(markdown ? `## Live Database (${items.length})` : `LIVE DATABASE (${items.length})`);
  lines.push("");

  for (const item of items) {
    const scope = [
      item.entityName,
      item.tableName && item.tableName !== item.entityName ? `(${item.tableName})` : null,
      item.columnName ? `[${item.columnName}]` : null,
    ]
      .filter(Boolean)
      .join(" ");
    const sev = item.severity.toUpperCase();
    const head = scope ? `[${sev}] ${scope}: ${item.message}` : `[${sev}] ${item.message}`;
    lines.push(markdown ? `- ${head}` : `  ${head}`);
    if (item.expected || item.actual) {
      lines.push(`${markdown ? "  - " : "    "}Expected: ${item.expected ?? "-"} | Actual: ${item.actual ?? "-"}`);
    }
    if (item.hint) {
      lines.push(`${markdown ? "  - " : "    "}Hint: ${item.hint}`);
    }
  }

  return lines.join("\n").trimEnd();
}

export function formatRegistryDiagnosticsExport(tab: RegistryTabData, markdown: boolean): string {
  const count =
    tab.ungroupedItems.length +
    tab.entityGroups.reduce((sum, g) => sum + g.totalCount, 0);
  const lines: string[] = [];
  lines.push(
    markdown
      ? `## Diagnostics by Registry - ${tab.registryName} (${count})`
      : `DIAGNOSTICS BY REGISTRY - ${tab.registryName} (${count})`
  );
  lines.push("");

  if (count === 0) {
    lines.push("No issues match the current filter.");
    return lines.join("\n");
  }

  for (const item of tab.ungroupedItems) {
    pushExportItem(lines, item, markdown);
  }

  if (tab.ungroupedItems.length > 0 && tab.entityGroups.length > 0) {
    lines.push("");
  }

  for (const group of tab.entityGroups) {
    const tableSuffix =
      group.tableName && group.tableName !== group.entityKey ? ` (${group.tableName})` : "";
    lines.push(
      markdown
        ? `### ${group.entityKey}${tableSuffix} (${group.totalCount})`
        : `${group.entityKey}${tableSuffix} (${group.totalCount})`
    );

    for (const item of group.tableItems) {
      pushExportItem(lines, item, markdown);
    }

    for (const col of group.columns) {
      const propSuffix =
        col.propertyName && col.propertyName !== col.columnName ? ` (${col.propertyName})` : "";
      lines.push(markdown ? `- **${col.columnName}**${propSuffix}` : `  ${col.columnName}${propSuffix}`);
      for (const item of col.items) {
        pushExportItem(lines, item, markdown, "  ");
      }
    }

    lines.push("");
  }

  return lines.join("\n").trimEnd();
}

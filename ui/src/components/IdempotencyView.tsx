import { useState } from "react";
import { AlertTriangle, CheckCircle2, Loader2, ShieldCheck, Wand2 } from "lucide-react";
import { API_ROUTES } from "../lib/apiRoutes";
import {
  UiSqlIdempotentResponseSchema,
  type UiSqlIdempotentResponse,
} from "../schemas/apiSchemas";
import { Badge } from "./ui/badge";
import { Button } from "./ui/button";
import { Card, CardContent } from "./ui/card";
import { CopyInlineButton } from "./adapt/CopyInlineButton";

interface Props {
  defaultDialect: string;
}

function normalizeDialectChoice(raw: string): "postgresql" | "oracle" {
  return raw.toLowerCase().includes("oracle") ? "oracle" : "postgresql";
}

export function IdempotencyView({ defaultDialect }: Props) {
  const [dialect, setDialect] = useState<"postgresql" | "oracle">(() =>
    normalizeDialectChoice(defaultDialect)
  );
  const [inputSql, setInputSql] = useState("");
  const [result, setResult] = useState<UiSqlIdempotentResponse | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const handleConvert = async () => {
    if (!inputSql.trim()) {
      setError("Paste one or more SQL statements first.");
      return;
    }

    setLoading(true);
    setError(null);
    try {
      const response = await fetch(API_ROUTES.sqlIdempotent, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ sql: inputSql, dialect }),
      });

      const payload: unknown = await response.json();
      if (!response.ok) {
        const message =
          typeof payload === "object" &&
          payload !== null &&
          "error" in payload &&
          typeof (payload as { error?: unknown }).error === "string"
            ? (payload as { error: string }).error
            : `Conversion failed (HTTP ${response.status}).`;
        throw new Error(message);
      }

      const parsed = UiSqlIdempotentResponseSchema.parse(payload);
      setResult(parsed);
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : String(err));
    } finally {
      setLoading(false);
    }
  };

  return (
    <div className="space-y-4">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="inline-flex items-center gap-1 rounded-lg bg-muted p-0.5 border border-border">
          <button
            type="button"
            onClick={() => setDialect("postgresql")}
            className={`px-3 py-1 rounded-md text-xs font-medium transition cursor-pointer ${
              dialect === "postgresql"
                ? "bg-background text-foreground shadow-xs"
                : "text-muted-foreground hover:text-foreground"
            }`}
          >
            PostgreSQL
          </button>
          <button
            type="button"
            onClick={() => setDialect("oracle")}
            className={`px-3 py-1 rounded-md text-xs font-medium transition cursor-pointer ${
              dialect === "oracle"
                ? "bg-background text-foreground shadow-xs"
                : "text-muted-foreground hover:text-foreground"
            }`}
          >
            Oracle
          </button>
        </div>

        <div className="flex items-center gap-2">
          <Button
            type="button"
            variant="outline"
            size="sm"
            onClick={() => {
              setInputSql("");
              setResult(null);
              setError(null);
            }}
            disabled={!inputSql && !result && !error}
          >
            Clear
          </Button>
          <Button
            type="button"
            size="sm"
            onClick={() => void handleConvert()}
            disabled={loading || !inputSql.trim()}
          >
            {loading ? (
              <Loader2 className="w-3.5 h-3.5 mr-1.5 animate-spin" />
            ) : (
              <Wand2 className="w-3.5 h-3.5 mr-1.5" />
            )}
            Convert to Idempotent SQL
          </Button>
        </div>
      </div>

      {error && (
        <div className="rounded-lg border border-destructive/40 bg-destructive/10 px-3 py-2 text-xs text-destructive flex items-center gap-2">
          <AlertTriangle className="w-4 h-4 shrink-0" />
          <span>{error}</span>
        </div>
      )}

      {result && result.warnings.length > 0 && (
        <div className="rounded-lg border border-amber-500/40 bg-amber-500/10 px-3 py-2 text-xs text-amber-700 dark:text-amber-300 space-y-1">
          {result.warnings.map((w, idx) => (
            <div key={idx} className="flex items-start gap-2">
              <AlertTriangle className="w-4 h-4 shrink-0 mt-0.5" />
              <span>{w}</span>
            </div>
          ))}
        </div>
      )}

      <div className="grid grid-cols-1 lg:grid-cols-2 gap-4">
        <Card>
          <CardContent className="p-3 space-y-2">
            <div className="flex items-center justify-between">
              <span className="text-xs font-medium text-muted-foreground">
                Input DDL / Migration SQL
              </span>
              <span className="text-[11px] text-muted-foreground">
                Preserves header comments &amp; BEGIN/COMMIT
              </span>
            </div>
            <textarea
              value={inputSql}
              onChange={(e) => setInputSql(e.target.value)}
              placeholder="Paste raw DDL or an --allow-empty migration script here..."
              className="w-full min-h-[360px] rounded-md border border-border bg-background p-3 font-mono text-xs leading-relaxed focus:outline-none focus:ring-2 focus:ring-ring resize-y"
              spellCheck={false}
            />
          </CardContent>
        </Card>

        <Card>
          <CardContent className="p-3 space-y-2">
            <div className="flex items-center justify-between gap-2">
              <div className="flex flex-wrap items-center gap-1.5">
                <span className="text-xs font-medium text-muted-foreground">
                  Idempotent Output
                </span>
                {result && (
                  <>
                    <Badge variant="success" className="text-[10px] px-1.5 py-0">
                      {result.convertedCount} converted
                    </Badge>
                    <Badge variant="secondary" className="text-[10px] px-1.5 py-0">
                      {result.alreadyIdempotentCount} already idempotent
                    </Badge>
                    {result.manualReviewCount > 0 && (
                      <Badge variant="warning" className="text-[10px] px-1.5 py-0">
                        {result.manualReviewCount} manual review
                      </Badge>
                    )}
                  </>
                )}
              </div>
              {result?.outputSql && (
                <CopyInlineButton text={result.outputSql} label="Copy SQL" />
              )}
            </div>
            <pre className="w-full min-h-[360px] max-h-[540px] overflow-auto rounded-md border border-border bg-muted/30 p-3 font-mono text-xs leading-relaxed whitespace-pre-wrap break-words">
              {result?.outputSql || "Converted idempotent SQL will appear here."}
            </pre>
          </CardContent>
        </Card>
      </div>

      {result && result.statements.length > 0 && (
        <Card>
          <CardContent className="p-3 space-y-2">
            <div className="text-xs font-medium text-muted-foreground">
              Statement Breakdown ({result.statements.length})
            </div>
            <div className="divide-y divide-border rounded-md border border-border overflow-hidden">
              {result.statements.map((stmt) => (
                <div
                  key={stmt.index}
                  className="px-3 py-2 text-xs flex flex-wrap items-center justify-between gap-2 bg-background"
                >
                  <div className="flex items-center gap-2 min-w-0">
                    <span className="text-[11px] font-mono text-muted-foreground">
                      #{stmt.index}
                    </span>
                    <Badge variant="outline" className="text-[10px] font-mono">
                      {stmt.action} {stmt.objectType}
                    </Badge>
                    <span className="font-mono truncate">{stmt.target}</span>
                  </div>
                  <div className="flex items-center gap-2">
                    {stmt.reason && (
                      <span className="text-[11px] text-muted-foreground hidden md:inline">
                        {stmt.reason}
                      </span>
                    )}
                    {stmt.status === "Converted" ? (
                      <Badge variant="success" className="text-[10px] inline-flex items-center gap-1">
                        <CheckCircle2 className="w-3 h-3" />
                        Converted
                      </Badge>
                    ) : stmt.status === "AlreadyIdempotent" ? (
                      <Badge variant="secondary" className="text-[10px] inline-flex items-center gap-1">
                        <ShieldCheck className="w-3 h-3" />
                        Already Idempotent
                      </Badge>
                    ) : (
                      <Badge variant="warning" className="text-[10px] inline-flex items-center gap-1">
                        <AlertTriangle className="w-3 h-3" />
                        Manual Review
                      </Badge>
                    )}
                  </div>
                </div>
              ))}
            </div>
          </CardContent>
        </Card>
      )}
    </div>
  );
}

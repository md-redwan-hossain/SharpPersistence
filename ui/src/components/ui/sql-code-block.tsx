import { useEffect, useState } from "react";
import { Highlight, themes } from "prism-react-renderer";
import { Check, Copy, WrapText } from "lucide-react";
import { Button } from "./button";
import { useCopyToClipboard } from "../../hooks/useCopyToClipboard";

function useIsDarkMode(): boolean {
  const [isDark, setIsDark] = useState(() =>
    typeof document !== "undefined" && document.documentElement.classList.contains("dark")
  );

  useEffect(() => {
    const root = document.documentElement;
    const update = () => setIsDark(root.classList.contains("dark"));
    update();
    const observer = new MutationObserver(update);
    observer.observe(root, { attributes: true, attributeFilter: ["class"] });
    return () => observer.disconnect();
  }, []);

  return isDark;
}

interface SqlCodeBlockProps {
  code: string;
  showToolbar?: boolean;
  maxHeightClass?: string;
  startLineNumber?: number;
  highlightLine?: number | null;
}

const MAX_HIGHLIGHT_LINES = 2000;

export function SqlCodeBlock({
  code,
  showToolbar = true,
  maxHeightClass,
  startLineNumber = 1,
  highlightLine = null,
}: SqlCodeBlockProps) {
  const isDark = useIsDarkMode();
  const [wrap, setWrap] = useState(false);
  const { copied, copy, reset } = useCopyToClipboard(1600);

  useEffect(() => {
    reset();
  }, [code, reset]);

  const normalized = code.replace(/\r\n/g, "\n").replace(/\r/g, "\n");
  const lines = normalized.length === 0 ? [] : normalized.split("\n");
  const lineCount = lines.length;
  const skipHighlight = lineCount > MAX_HIGHLIGHT_LINES;

  const handleCopy = () => copy(code);

  return (
    <div className="flex flex-col bg-muted/30 dark:bg-zinc-950">
      {showToolbar && (
        <div className="px-3 sm:px-4 py-1.5 border-b border-border flex items-center justify-between gap-2 bg-muted/40">
          <span className="text-[11px] font-mono text-muted-foreground tabular-nums">
            SQL · {lineCount} {lineCount === 1 ? "line" : "lines"}
          </span>
          <div className="flex items-center gap-1.5">
            <Button
              variant={wrap ? "secondary" : "ghost"}
              size="sm"
              onClick={() => setWrap((w) => !w)}
              title="Toggle line wrap"
              className="h-7 px-2 text-[11px]"
            >
              <WrapText className="w-3.5 h-3.5" />
              Wrap
            </Button>
            <Button
              variant="outline"
              size="sm"
              onClick={() => void handleCopy()}
              className="h-7 px-2 text-[11px]"
            >
              {copied ? <Check className="w-3.5 h-3.5 text-emerald-500" /> : <Copy className="w-3.5 h-3.5" />}
              {copied ? "Copied" : "Copy SQL"}
            </Button>
          </div>
        </div>
      )}

      <div className={`overflow-auto ${maxHeightClass ?? ""}`}>
        {skipHighlight ? (
          <pre className="m-0 py-3 px-2 font-mono text-xs leading-relaxed bg-transparent">
            {lines.map((lineText, i) => {
              const lineNum = startLineNumber + i;
              const isHighlighted = highlightLine !== null && lineNum === highlightLine;
              return (
                <div
                  key={lineNum}
                  className={`flex rounded-xs px-1 ${
                    isHighlighted
                      ? "bg-amber-500/20 dark:bg-amber-400/20 ring-1 ring-amber-500/40"
                      : "hover:bg-muted/50 dark:hover:bg-zinc-900/60"
                  }`}
                >
                  <span className="select-none min-w-12 pr-3 text-right text-muted-foreground/50 shrink-0 tabular-nums">
                    {lineNum}
                  </span>
                  <span className={wrap ? "whitespace-pre-wrap break-words min-w-0 flex-1" : "whitespace-pre"}>
                    {lineText.length === 0 ? "\u00A0" : lineText}
                  </span>
                </div>
              );
            })}
          </pre>
        ) : (
          <Highlight theme={isDark ? themes.oneDark : themes.github} code={normalized} language="sql">
            {({ tokens, getLineProps, getTokenProps }) => (
              <pre className="m-0 py-3 px-2 font-mono text-xs leading-relaxed bg-transparent">
                {tokens.map((line, i) => {
                  const lineNum = startLineNumber + i;
                  const isHighlighted = highlightLine !== null && lineNum === highlightLine;
                  const lineProps = getLineProps({ line });
                  return (
                    <div
                      key={lineNum}
                      {...lineProps}
                      className={`${lineProps.className ?? ""} flex rounded-xs px-1 ${
                        isHighlighted
                          ? "bg-amber-500/20 dark:bg-amber-400/20 ring-1 ring-amber-500/40"
                          : "hover:bg-muted/50 dark:hover:bg-zinc-900/60"
                      }`}
                    >
                      <span className="select-none min-w-12 pr-3 text-right text-muted-foreground/50 shrink-0 tabular-nums">
                        {lineNum}
                      </span>
                      <span className={wrap ? "whitespace-pre-wrap break-words min-w-0 flex-1" : "whitespace-pre"}>
                        {line.map((token, key) => (
                          <span key={key} {...getTokenProps({ token })} />
                        ))}
                      </span>
                    </div>
                  );
                })}
              </pre>
            )}
          </Highlight>
        )}
      </div>
    </div>
  );
}

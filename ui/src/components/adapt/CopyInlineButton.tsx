import { Check, Copy } from "lucide-react";
import { useCopyToClipboard } from "../../hooks/useCopyToClipboard";

export function CopyInlineButton({ text, label }: { text: string | (() => string); label?: string }) {
  const { copied, copy } = useCopyToClipboard(1500);

  const handleCopy = () => {
    const value = typeof text === "function" ? text() : text;
    copy(value);
  };

  return (
    <button
      type="button"
      onClick={handleCopy}
      className="inline-flex items-center gap-1 px-2 py-0.5 rounded text-[11px] font-medium bg-muted/60 hover:bg-muted border border-border/80 text-muted-foreground hover:text-foreground transition cursor-pointer shrink-0"
      title={label ?? "Copy snippet"}
    >
      {copied ? <Check className="w-3 h-3 text-emerald-500" /> : <Copy className="w-3 h-3" />}
      {label && <span>{copied ? "Copied" : label}</span>}
    </button>
  );
}

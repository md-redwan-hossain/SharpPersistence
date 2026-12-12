import { useCallback, useEffect, useRef, useState } from "react";

export function useCopyToClipboard<T = true>(resetMs = 1600) {
  const [copiedValue, setCopiedValue] = useState<T | null>(null);
  const timerRef = useRef<number | null>(null);

  useEffect(() => {
    return () => {
      if (timerRef.current !== null) {
        window.clearTimeout(timerRef.current);
      }
    };
  }, []);

  const copy = useCallback(
    (text: string, value: T = true as T) => {
      if (!navigator.clipboard?.writeText) return;
      void navigator.clipboard.writeText(text).then(
        () => {
          if (timerRef.current !== null) {
            window.clearTimeout(timerRef.current);
          }
          setCopiedValue(value);
          timerRef.current = window.setTimeout(() => {
            timerRef.current = null;
            setCopiedValue(null);
          }, resetMs);
        },
        () => {},
      );
    },
    [resetMs],
  );

  const reset = useCallback(() => {
    if (timerRef.current !== null) {
      window.clearTimeout(timerRef.current);
      timerRef.current = null;
    }
    setCopiedValue(null);
  }, []);

  return {
    copied: copiedValue !== null,
    copiedValue,
    copy,
    reset,
  };
}

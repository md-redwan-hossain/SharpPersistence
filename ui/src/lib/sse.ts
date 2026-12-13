export interface SqlSearchHit {
  lineNumber: number;
  preview: string;
}

export interface SqlSearchDone {
  scannedLines: number;
  matchCount: number;
  hasMore?: boolean;
  nextFromLine?: number;
}

export function streamSqlSearch(
  url: string,
  callbacks: {
    onHit: (hit: SqlSearchHit) => void;
    onDone: (summary: SqlSearchDone) => void;
    onError: (message: string) => void;
  }
): () => void {
  const es = new EventSource(url);
  let finished = false;

  es.addEventListener("match", (event) => {
    try {
      const parsed = JSON.parse((event as MessageEvent).data) as SqlSearchHit;
      callbacks.onHit(parsed);
    } catch {
      // Ignore malformed frame
    }
  });

  es.addEventListener("done", (event) => {
    finished = true;
    es.close();
    try {
      const parsed = JSON.parse((event as MessageEvent).data) as SqlSearchDone;
      callbacks.onDone(parsed);
    } catch {
      callbacks.onDone({ scannedLines: 0, matchCount: 0, hasMore: false, nextFromLine: 0 });
    }
  });

  es.addEventListener("error", (event) => {
    const data = (event as MessageEvent).data;
    if (typeof data !== "string" || data.length === 0) return;
    if (finished) return;
    finished = true;
    es.close();
    try {
      const parsed = JSON.parse(data) as { error?: string };
      callbacks.onError(parsed.error || "Search stream failed.");
    } catch {
      callbacks.onError("Search stream failed.");
    }
  });

  es.onerror = () => {
    if (finished) return;
    finished = true;
    es.close();
    callbacks.onError("Search stream disconnected.");
  };

  return () => {
    finished = true;
    es.close();
  };
}

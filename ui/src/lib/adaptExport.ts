import type { UiAdaptTable } from "../schemas/apiSchemas";

export function formatTableExport(t: UiAdaptTable, markdown: boolean): string {
  const lines: string[] = [];
  const sub = markdown ? "### " : "  ";
  const fence = markdown ? "```csharp" : null;
  const closeFence = markdown ? "```" : null;
  const code = (s: string) => (markdown ? `\`${s}\`` : s);
  const indentSnippet = (s: string) => (markdown ? s : `    ${s}`);

  lines.push(markdown
    ? `## ${t.entityName} (${t.qualifiedName}, Registry: ${t.registryName})`
    : `${t.entityName} (${t.qualifiedName}, Registry: ${t.registryName})`);

  if (t.columnMismatches.length > 0) {
    lines.push(`${sub}Type / Nullability Updates (Config Class)`);
    for (const m of t.columnMismatches) {
      const csNull = m.cSharpIsNullable ? "NULL" : "NOT NULL";
      const dbNull = m.liveIsNullable ? "NULL" : "NOT NULL";
      lines.push(
        `${markdown ? "" : "  "}- Column ${code(m.columnName)} (Property ${code(m.propertyName)}): C# ${code(`${m.cSharpSqlType} ${csNull}`)} -> DB ${code(`${m.liveSqlType} ${dbNull}`)}`,
      );
      if (m.configSnippet) {
        if (fence) lines.push(fence);
        lines.push(indentSnippet(m.configSnippet));
        if (closeFence) lines.push(closeFence);
      }
    }
  }

  if (t.unmappedColumns.length > 0) {
    lines.push(`${sub}Unmapped DB Columns${markdown ? " (Entity Class + Config Class)" : ""}`);
    lines.push(`${markdown ? "" : "  "}Entity properties:`);
    if (fence) lines.push(fence);
    for (const u of t.unmappedColumns) {
      lines.push(indentSnippet(u.propertySnippet));
    }
    if (closeFence) lines.push(closeFence);

    const configs = t.unmappedColumns.filter((u) => u.configSnippet).map((u) => u.configSnippet!);
    if (configs.length > 0) {
      lines.push(`${markdown ? "" : "  "}Config lines:`);
      if (fence) lines.push(fence);
      for (const cfg of configs) {
        lines.push(indentSnippet(cfg));
      }
      if (closeFence) lines.push(closeFence);
    }
  }

  if (t.constraintSuggestions.length > 0) {
    lines.push(`${sub}Constraints & Indexes (Config Class)`);
    for (const c of t.constraintSuggestions) {
      lines.push(`${markdown ? "" : "  "}- [${c.kind}] ${code(c.name)}: ${c.summary}`);
      if (c.configSnippet) {
        if (fence) lines.push(fence);
        for (const line of c.configSnippet.split("\n")) {
          lines.push(indentSnippet(line));
        }
        if (closeFence) lines.push(closeFence);
      } else if (c.note) {
        lines.push(`${markdown ? "  - " : "    "}Note: ${c.note}`);
      }
    }
  }

  return lines.join("\n");
}

export function formatAdaptExport(dialect: string, tables: UiAdaptTable[], markdown: boolean): string {
  const targets = tables.filter((t) => !t.isAligned);
  const header = [
    `DB to C# Model Adaptation Report (${dialect})`,
    "Rules:",
    "- Treat the live database as the source of truth; apply ONLY the explicit changes listed below.",
    "- Do NOT remove or rename existing C# properties/constraints that are not mentioned below.",
    `- Include the ${markdown ? "`required`" : "required"} keyword on all added auto-properties (both nullable and non-nullable).`,
    "",
  ];
  return [...header, ...targets.map((t) => formatTableExport(t, markdown))].join(markdown ? "\n" : "\n\n");
}

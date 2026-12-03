export type DoctorObjectKind =
  | "table"
  | "column"
  | "foreign-key"
  | "index"
  | "check"
  | "primary-key"
  | "other";

const OBJECT_TARGET_PREFIX_REGEX =
  /^(INDEX|IX|FK|FOREIGN KEY|FOREIGNKEY|PK|PRIMARY KEY|PRIMARYKEY|CHECK|CK|UNIQUE|UQ|EXCLUSION|SEQUENCE|TRIGGER):\s*/i;

export function stripObjectTargetPrefix(target: string | null | undefined): string | null {
  if (!target) return null;
  return target.replace(OBJECT_TARGET_PREFIX_REGEX, "");
}

export function classifyDoctorObjectTarget(
  columnName: string | null | undefined,
  hasEntityOrTable: boolean
): DoctorObjectKind {
  if (columnName) {
    const col = columnName.toUpperCase();
    if (col.startsWith("FK:") || col.startsWith("FOREIGN KEY:") || col.startsWith("FOREIGNKEY:")) {
      return "foreign-key";
    }
    if (col.startsWith("INDEX:") || col.startsWith("IX:")) {
      return "index";
    }
    if (col.startsWith("CHECK:") || col.startsWith("CK:")) {
      return "check";
    }
    if (col.startsWith("PK:") || col.startsWith("PRIMARY KEY:") || col.startsWith("PRIMARYKEY:")) {
      return "primary-key";
    }
    if (
      col.startsWith("UNIQUE:") ||
      col.startsWith("UQ:") ||
      col.startsWith("EXCLUSION:") ||
      col.startsWith("SEQUENCE:") ||
      col.startsWith("TRIGGER:")
    ) {
      return "other";
    }
    return "column";
  }

  return hasEntityOrTable ? "table" : "other";
}

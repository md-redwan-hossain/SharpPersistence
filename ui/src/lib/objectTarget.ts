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

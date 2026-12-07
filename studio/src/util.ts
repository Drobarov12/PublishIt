// Small pure helpers (unit tested in util.test.ts).

/** Parses `Content-Range: 0-19/137` (or `*\/137`, `0-19/*`). */
export function parseContentRange(value: string | null): { from: number; to: number; total: number | null } | null {
  if (!value) return null;
  const m = /^(?:(\d+)-(\d+)|\*)\/(\d+|\*)$/.exec(value.trim());
  if (!m) return null;
  return {
    from: m[1] ? Number(m[1]) : 0,
    to: m[2] ? Number(m[2]) : -1,
    total: m[3] === "*" ? null : Number(m[3]),
  };
}

export function formatBytes(bytes: number | null | undefined): string {
  if (bytes == null) return "—";
  const units = ["B", "KB", "MB", "GB", "TB"];
  let n = bytes;
  let i = 0;
  while (n >= 1024 && i < units.length - 1) {
    n /= 1024;
    i++;
  }
  return `${i === 0 ? n : n.toFixed(n < 10 ? 1 : 0)} ${units[i]}`;
}

/** Shows a cell value from REST JSON: objects as JSON, null as NULL. */
export function displayValue(value: unknown): string {
  if (value === null || value === undefined) return "NULL";
  if (typeof value === "object") return JSON.stringify(value);
  return String(value);
}

export const COMMON_TYPES = [
  "int8", "int4", "int2", "numeric", "float8", "float4", "text", "varchar", "uuid", "boolean",
  "timestamptz", "timestamp", "date", "time", "interval", "jsonb", "json", "bytea", "text[]", "int8[]", "uuid[]",
];

/** Ready-made RLS policies (docs/07-row-level-security.md). `{col}` is replaced by the owner column. */
export const POLICY_TEMPLATES: {
  label: string;
  command: "ALL" | "SELECT" | "INSERT" | "UPDATE" | "DELETE";
  roles: string[];
  using: string | null;
  check: string | null;
}[] = [
  { label: "Everyone can read", command: "SELECT", roles: ["anon", "authenticated"], using: "true", check: null },
  { label: "Logged-in users can read", command: "SELECT", roles: ["authenticated"], using: "true", check: null },
  { label: "Users read their own rows", command: "SELECT", roles: ["authenticated"], using: "{col} = auth.uid()", check: null },
  { label: "Users insert their own rows", command: "INSERT", roles: ["authenticated"], using: null, check: "{col} = auth.uid()" },
  { label: "Users update their own rows", command: "UPDATE", roles: ["authenticated"], using: "{col} = auth.uid()", check: "{col} = auth.uid()" },
  { label: "Users delete their own rows", command: "DELETE", roles: ["authenticated"], using: "{col} = auth.uid()", check: null },
];

export function quickstart(url: string, anonKey: string): string {
  return `import { createClient } from "@publishit/client";

const publishit = createClient("${url}", "${anonKey}");

const { data, error } = await publishit.from("todos").select("*");`;
}

// ---------- SQL for the table editor (runs through /meta/v1/query as the admin) ----------

/** Quotes an identifier: my "col" → "my ""col""". */
export function ident(name: string): string {
  return `"${name.replace(/"/g, '""')}"`;
}

/** A string literal (standard_conforming_strings is on by default, so only quotes need doubling). */
export function literal(text: string): string {
  return `'${text.replace(/'/g, "''")}'`;
}

export interface CellValue {
  column: string;
  type: string;
  /** null = SQL NULL. */
  value: string | null;
}

const qualified = (schema: string, table: string) => `${ident(schema)}.${ident(table)}`;
const valueSql = (v: CellValue) => (v.value === null ? "NULL" : `${literal(v.value)}::${v.type}`);

export function selectPageSql(schema: string, table: string, opts: { orderBy?: string; desc?: boolean; limit: number; offset: number }): string {
  const t = qualified(schema, table);
  const order = opts.orderBy ? ` ORDER BY ${ident(opts.orderBy)} ${opts.desc ? "DESC" : "ASC"} NULLS LAST` : "";
  return `SELECT count(*) FROM ${t};\nSELECT * FROM ${t}${order} LIMIT ${Math.trunc(opts.limit)} OFFSET ${Math.trunc(opts.offset)};`;
}

export function insertRowSql(schema: string, table: string, values: CellValue[]): string {
  const t = qualified(schema, table);
  if (values.length === 0) return `INSERT INTO ${t} DEFAULT VALUES RETURNING *;`;
  return `INSERT INTO ${t} (${values.map((v) => ident(v.column)).join(", ")}) VALUES (${values.map(valueSql).join(", ")}) RETURNING *;`;
}

export function updateRowSql(schema: string, table: string, set: CellValue[], key: CellValue[]): string {
  if (set.length === 0) throw new Error("Nothing to update");
  return `UPDATE ${qualified(schema, table)} SET ${set.map((v) => `${ident(v.column)} = ${valueSql(v)}`).join(", ")} WHERE ${where(key)} RETURNING *;`;
}

export function deleteRowSql(schema: string, table: string, key: CellValue[]): string {
  return `DELETE FROM ${qualified(schema, table)} WHERE ${where(key)};`;
}

function where(key: CellValue[]): string {
  if (key.length === 0) throw new Error("The table has no primary key");
  return key.map((k) => (k.value === null ? `${ident(k.column)} IS NULL` : `${ident(k.column)} = ${valueSql(k)}`)).join(" AND ");
}

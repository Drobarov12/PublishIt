// Shapes returned by the Meta API (snake_case, see src/PublishIt.Studio/Meta) and the public APIs.

export interface SchemaInfo {
  name: string;
  owner: string;
  system: boolean;
}

export interface ColumnInfo {
  name: string;
  position: number;
  type: string;
  nullable: boolean;
  default: string | null;
  identity: "always" | "by default" | null;
  generated: boolean;
  is_primary_key: boolean;
  is_unique: boolean;
  enum_values: string[] | null;
  comment: string | null;
}

export interface ForeignKeyInfo {
  name: string;
  columns: string[];
  ref_schema: string;
  ref_table: string;
  ref_columns: string[];
}

export interface TableInfo {
  id: number;
  schema: string;
  name: string;
  kind: "table" | "view" | "materialized_view" | "foreign_table";
  rls_enabled: boolean;
  rls_forced: boolean;
  row_estimate: number;
  replica_identity: string;
  realtime: boolean;
  comment: string | null;
  columns: ColumnInfo[];
  primary_key: string[];
  foreign_keys: ForeignKeyInfo[];
  policy_count: number;
}

export interface PolicyInfo {
  schema: string;
  table: string;
  name: string;
  command: "ALL" | "SELECT" | "INSERT" | "UPDATE" | "DELETE";
  permissive: boolean;
  roles: string[];
  using: string | null;
  check: string | null;
}

export interface FunctionInfo {
  id: number;
  schema: string;
  name: string;
  arguments: string;
  result: string;
  language: string;
  volatility: string;
  security_definer: boolean;
  definition: string;
}

export interface EnumInfo {
  schema: string;
  name: string;
  values: string[];
}

export interface QueryResultSet {
  columns: { name: string; type: string }[];
  rows: (string | null)[][];
  row_count: number;
  truncated: boolean;
}

export interface QueryResult {
  result_sets: QueryResultSet[];
  rows_affected: number;
  duration_ms: number;
}

export interface Snippet {
  id: string;
  name: string;
  query: string;
  created_at: string;
  updated_at: string;
}

export interface StudioConfig {
  public_url: string;
  anon_key: string;
  service_role_key: string;
  jwt_expiry: number;
  rest_schemas: string[];
  rest_max_rows: number;
  auto_enable_rls: boolean;
  auth: { site_url: string; signup_enabled: boolean; autoconfirm: boolean; smtp_configured: boolean; redirect_allowlist: string[] };
  storage: { max_file_size: number };
  realtime: { enabled: boolean; status: string | null; publication: string };
  studio_user: string;
}

export interface AuthUser {
  id: string;
  email: string | null;
  phone?: string | null;
  role: string;
  email_confirmed_at: string | null;
  last_sign_in_at: string | null;
  created_at: string;
  banned_until?: string | null;
  app_metadata: Record<string, unknown>;
  user_metadata: Record<string, unknown>;
}

export interface Bucket {
  id: string;
  name: string;
  public: boolean;
  file_size_limit: number | null;
  allowed_mime_types: string[] | null;
  created_at: string;
}

export interface StorageItem {
  name: string;
  id: string | null; // null for folders
  updated_at?: string | null;
  metadata?: { size?: number; mimetype?: string } | null;
}

export type Row = Record<string, unknown>;

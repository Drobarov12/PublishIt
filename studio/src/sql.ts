import { api, meta } from "./api";
import type { QueryResult } from "./types";

/** Runs SQL through the Meta API (admin role, own connection). Values come back as text, like psql shows them. */
export function runSql(query: string): Promise<QueryResult> {
  return api.post<QueryResult>(meta("query"), { query });
}

/** Turns one result set into objects keyed by column name. */
export function toObjects(result: QueryResult, index = 0): Record<string, string | null>[] {
  const set = result.result_sets[index];
  if (!set) return [];
  return set.rows.map((row) => Object.fromEntries(set.columns.map((c, i) => [c.name, row[i]])));
}

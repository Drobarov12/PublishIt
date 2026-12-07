import { describe, expect, it } from "vitest";
import { deleteRowSql, displayValue, formatBytes, ident, insertRowSql, literal, parseContentRange, selectPageSql, updateRowSql } from "./util";
import { encodePath } from "./api";

describe("parseContentRange", () => {
  it("reads ranges and totals", () => {
    expect(parseContentRange("0-19/137")).toEqual({ from: 0, to: 19, total: 137 });
    expect(parseContentRange("*/0")).toEqual({ from: 0, to: -1, total: 0 });
    expect(parseContentRange("0-19/*")).toEqual({ from: 0, to: 19, total: null });
    expect(parseContentRange(null)).toBeNull();
    expect(parseContentRange("bytes 0-1/2")).toBeNull();
  });
});

describe("formatBytes", () => {
  it("uses binary units", () => {
    expect(formatBytes(512)).toBe("512 B");
    expect(formatBytes(1536)).toBe("1.5 KB");
    expect(formatBytes(50 * 1024 * 1024)).toBe("50 MB");
    expect(formatBytes(null)).toBe("—");
  });
});

describe("displayValue", () => {
  it("shows JSON and NULL", () => {
    expect(displayValue(null)).toBe("NULL");
    expect(displayValue([1, 2])).toBe("[1,2]");
    expect(displayValue(5)).toBe("5");
  });
});

describe("encodePath", () => {
  it("keeps slashes", () => {
    expect(encodePath("a b/c#d.png")).toBe("a%20b/c%23d.png");
  });
});

describe("table editor SQL", () => {
  it("quotes identifiers and literals", () => {
    expect(ident('my "col"')).toBe('"my ""col"""');
    expect(literal("it's")).toBe("'it''s'");
  });

  it("builds a page query with a count", () => {
    expect(selectPageSql("public", "todos", { orderBy: "id", desc: true, limit: 50, offset: 100 })).toBe(
      'SELECT count(*) FROM "public"."todos";\nSELECT * FROM "public"."todos" ORDER BY "id" DESC NULLS LAST LIMIT 50 OFFSET 100;',
    );
  });

  it("casts every value to the column type", () => {
    expect(insertRowSql("public", "t", [
      { column: "title", type: "text", value: "x'); DROP TABLE t; --" },
      { column: "done", type: "boolean", value: null },
    ])).toBe(`INSERT INTO "public"."t" ("title", "done") VALUES ('x''); DROP TABLE t; --'::text, NULL) RETURNING *;`);
    expect(insertRowSql("public", "t", [])).toBe('INSERT INTO "public"."t" DEFAULT VALUES RETURNING *;');
    expect(updateRowSql("public", "t", [{ column: "tags", type: "text[]", value: "{a,b}" }], [{ column: "id", type: "bigint", value: "7" }]))
      .toBe(`UPDATE "public"."t" SET "tags" = '{a,b}'::text[] WHERE "id" = '7'::bigint RETURNING *;`);
    expect(deleteRowSql("s", "t", [{ column: "a", type: "integer", value: "1" }, { column: "b", type: "text", value: "x" }]))
      .toBe(`DELETE FROM "s"."t" WHERE "a" = '1'::integer AND "b" = 'x'::text;`);
    expect(() => deleteRowSql("s", "t", [])).toThrow();
  });
});

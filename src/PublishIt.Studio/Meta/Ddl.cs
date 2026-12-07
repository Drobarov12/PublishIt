using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PublishIt.Studio.Meta;

/// <summary>A Meta API error: <c>PI-META-{status}</c>.</summary>
public sealed class MetaException(int status, string message, string? hint = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code => "PI-META-" + Status;
    public string? Hint { get; } = hint;

    public static MetaException BadRequest(string message, string? hint = null) => new(400, message, hint);
}

/// <summary>
/// Builds DDL from typed Meta API requests. Identifiers are always quoted; types must match a strict pattern; text
/// for comments is a quoted literal. Default values and policy expressions are SQL expressions by nature and are
/// passed through: only Studio admins (or the service_role key) reach this, and they can run any SQL anyway.
/// The point is correct SQL for any name, not a security boundary.
/// </summary>
public static partial class Ddl
{
    public const string Publication = "publishit_realtime";

    // A type name (optionally schema-qualified, may have spaces: "double precision"), an optional (n) or (p,s)
    // modifier, an optional time zone clause and array brackets. No quotes, semicolons or other punctuation.
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)?( [A-Za-z_][A-Za-z0-9_]*)*(\(\d{1,4}(, ?\d{1,4})?\))?( with(out)? time zone)?(\[\])*$")]
    private static partial Regex TypePattern();

    public static string Ident(string? name, string what = "name")
    {
        if (string.IsNullOrEmpty(name)) throw MetaException.BadRequest($"'{what}' is required");
        if (System.Text.Encoding.UTF8.GetByteCount(name) > 63)
            throw MetaException.BadRequest($"'{what}' is longer than 63 bytes: {name}");
        if (name.Any(char.IsControl)) throw MetaException.BadRequest($"'{what}' contains control characters");
        return "\"" + name.Replace("\"", "\"\"") + "\"";
    }

    public static string Table(string schema, string table) => Ident(schema, "schema") + "." + Ident(table);

    public static string Type(string? type)
    {
        var t = type?.Trim() ?? "";
        if (t.Length is 0 or > 100 || !TypePattern().IsMatch(t))
            throw MetaException.BadRequest($"Invalid type '{type}'",
                "Use a type name such as text, int8, numeric(10,2), timestamptz, uuid, jsonb, text[] or myschema.my_enum.");
        return t;
    }

    public static string Literal(string? text) => text is null ? "NULL" : "'" + text.Replace("'", "''") + "'";

    // ---------- tables ----------

    public static List<string> CreateTable(JsonObject body)
    {
        var schema = Str(body, "schema") ?? "public";
        var name = Str(body, "name");
        var table = Table(schema, name!);
        var columns = body["columns"] as JsonArray ?? [];

        var defs = new List<string>();
        var pk = new List<string>();
        foreach (var node in columns)
        {
            if (node is not JsonObject c) throw MetaException.BadRequest("Each column must be an object");
            defs.Add(ColumnDefinition(c, inCreateTable: true));
            if (Bool(c, "primary_key") == true) pk.Add(Ident(Str(c, "name"), "column name"));
        }
        if (pk.Count > 0) defs.Add($"PRIMARY KEY ({string.Join(", ", pk)})");

        var statements = new List<string> { $"CREATE TABLE {table} ({string.Join(", ", defs)})" };
        if (Str(body, "comment") is { } comment) statements.Add($"COMMENT ON TABLE {table} IS {Literal(comment)}");
        // RLS is turned on by the event trigger when PUBLISHIT_AUTO_ENABLE_RLS is on; an explicit value wins.
        if (Bool(body, "rls_enabled") is { } rls)
            statements.Add($"ALTER TABLE {table} {(rls ? "ENABLE" : "DISABLE")} ROW LEVEL SECURITY");
        if (Bool(body, "realtime") == true) statements.Add($"ALTER PUBLICATION {Publication} ADD TABLE {table}");
        return statements;
    }

    /// <param name="inPublication">Whether the table is in the realtime publication now (adding twice is an error).</param>
    public static List<string> AlterTable(string schema, string name, JsonObject body, bool inPublication)
    {
        var table = Table(schema, name);
        var s = new List<string>();
        if (Bool(body, "rls_enabled") is { } rls) s.Add($"ALTER TABLE {table} {(rls ? "ENABLE" : "DISABLE")} ROW LEVEL SECURITY");
        if (Bool(body, "rls_forced") is { } forced) s.Add($"ALTER TABLE {table} {(forced ? "FORCE" : "NO FORCE")} ROW LEVEL SECURITY");
        if (Str(body, "replica_identity") is { } identity)
        {
            s.Add(identity.ToLowerInvariant() switch
            {
                "full" => $"ALTER TABLE {table} REPLICA IDENTITY FULL",
                "default" => $"ALTER TABLE {table} REPLICA IDENTITY DEFAULT",
                _ => throw MetaException.BadRequest("'replica_identity' must be 'full' or 'default'"),
            });
        }
        if (Bool(body, "realtime") is { } realtime && realtime != inPublication)
            s.Add($"ALTER PUBLICATION {Publication} {(realtime ? "ADD" : "DROP")} TABLE {table}");
        if (body.ContainsKey("comment")) s.Add($"COMMENT ON TABLE {table} IS {Literal(Str(body, "comment"))}");

        // Renames last, so the statements above still use the old names.
        var newSchema = Str(body, "schema");
        if (newSchema is not null && newSchema != schema)
        {
            s.Add($"ALTER TABLE {table} SET SCHEMA {Ident(newSchema, "schema")}");
            table = Table(newSchema, name);
        }
        if (Str(body, "name") is { } newName && newName != name)
            s.Add($"ALTER TABLE {table} RENAME TO {Ident(newName)}");
        return s;
    }

    public static string DropTable(string schema, string name, bool cascade) =>
        $"DROP TABLE {Table(schema, name)}{(cascade ? " CASCADE" : "")}";

    // ---------- columns ----------

    public static List<string> AddColumn(string schema, string table, JsonObject column)
    {
        var t = Table(schema, table);
        var s = new List<string> { $"ALTER TABLE {t} ADD COLUMN {ColumnDefinition(column, inCreateTable: false)}" };
        if (Str(column, "comment") is { } comment)
            s.Add($"COMMENT ON COLUMN {t}.{Ident(Str(column, "name"), "column name")} IS {Literal(comment)}");
        return s;
    }

    public static List<string> AlterColumn(string schema, string table, string column, JsonObject body)
    {
        var t = Table(schema, table);
        var c = Ident(column, "column name");
        var s = new List<string>();
        if (Str(body, "type") is { } type)
        {
            var ty = Type(type);
            s.Add($"ALTER TABLE {t} ALTER COLUMN {c} TYPE {ty} USING {c}::{ty}");
        }
        if (Bool(body, "nullable") is { } nullable)
            s.Add($"ALTER TABLE {t} ALTER COLUMN {c} {(nullable ? "DROP" : "SET")} NOT NULL");
        if (body.ContainsKey("default"))
        {
            s.Add(Str(body, "default") is { Length: > 0 } def
                ? $"ALTER TABLE {t} ALTER COLUMN {c} SET DEFAULT {def}"
                : $"ALTER TABLE {t} ALTER COLUMN {c} DROP DEFAULT");
        }
        if (body.ContainsKey("comment")) s.Add($"COMMENT ON COLUMN {t}.{c} IS {Literal(Str(body, "comment"))}");
        if (Str(body, "name") is { } newName && newName != column)
            s.Add($"ALTER TABLE {t} RENAME COLUMN {c} TO {Ident(newName, "column name")}");
        return s;
    }

    public static string DropColumn(string schema, string table, string column, bool cascade) =>
        $"ALTER TABLE {Table(schema, table)} DROP COLUMN {Ident(column, "column name")}{(cascade ? " CASCADE" : "")}";

    private static string ColumnDefinition(JsonObject c, bool inCreateTable)
    {
        var sql = $"{Ident(Str(c, "name"), "column name")} {Type(Str(c, "type"))}";
        var identity = Str(c, "identity");
        if (identity is not null)
        {
            sql += identity.ToLowerInvariant() switch
            {
                "always" => " GENERATED ALWAYS AS IDENTITY",
                "by default" or "by_default" => " GENERATED BY DEFAULT AS IDENTITY",
                _ => throw MetaException.BadRequest("'identity' must be 'always' or 'by default'"),
            };
        }
        else if (Str(c, "default") is { Length: > 0 } def)
        {
            sql += " DEFAULT " + def;
        }
        if (Bool(c, "nullable") == false || (Bool(c, "primary_key") == true && inCreateTable)) sql += " NOT NULL";
        if (Bool(c, "unique") == true) sql += " UNIQUE";
        if (!inCreateTable && Bool(c, "primary_key") == true) sql += " PRIMARY KEY";
        if (Str(c, "references") is { } references) sql += " REFERENCES " + References(references);
        return sql;
    }

    /// <summary><c>schema.table(column)</c> or <c>table(column)</c> → quoted reference.</summary>
    private static string References(string text)
    {
        var m = ReferencePattern().Match(text);
        if (!m.Success) throw MetaException.BadRequest($"Invalid 'references' value '{text}'", "Use table(column) or schema.table(column).");
        var schema = m.Groups["schema"].Success ? m.Groups["schema"].Value : "public";
        return $"{Table(schema, m.Groups["table"].Value)} ({Ident(m.Groups["column"].Value, "column name")})";
    }

    [GeneratedRegex(@"^(?:(?<schema>[^.()]+)\.)?(?<table>[^.()]+)\((?<column>[^()]+)\)$")]
    private static partial Regex ReferencePattern();

    // ---------- policies ----------

    private static readonly string[] Commands = ["ALL", "SELECT", "INSERT", "UPDATE", "DELETE"];

    public static string CreatePolicy(JsonObject body)
    {
        var table = Table(Str(body, "schema") ?? "public", Str(body, "table")!);
        var command = (Str(body, "command") ?? "ALL").ToUpperInvariant();
        if (!Commands.Contains(command)) throw MetaException.BadRequest("'command' must be ALL, SELECT, INSERT, UPDATE or DELETE");
        var permissive = Bool(body, "permissive") ?? true;
        var sql = $"CREATE POLICY {Ident(Str(body, "name"))} ON {table} AS {(permissive ? "PERMISSIVE" : "RESTRICTIVE")} " +
                  $"FOR {command} TO {Roles(body)}";
        var usingExpr = Str(body, "using");
        var check = Str(body, "check");
        if (command == "INSERT" && usingExpr is not null)
            throw MetaException.BadRequest("An INSERT policy has no 'using' expression, only 'check'");
        if (command is "SELECT" or "DELETE" && check is not null)
            throw MetaException.BadRequest($"A {command} policy has no 'check' expression, only 'using'");
        if (usingExpr is not null) sql += $" USING ({usingExpr})";
        if (check is not null) sql += $" WITH CHECK ({check})";
        return sql;
    }

    public static List<string> AlterPolicy(string schema, string table, string name, JsonObject body)
    {
        var target = $"{Ident(name)} ON {Table(schema, table)}";
        var parts = "";
        if (body.ContainsKey("roles")) parts += " TO " + Roles(body);
        if (Str(body, "using") is { } usingExpr) parts += $" USING ({usingExpr})";
        if (Str(body, "check") is { } check) parts += $" WITH CHECK ({check})";

        var s = new List<string>();
        if (parts.Length > 0) s.Add($"ALTER POLICY {target}{parts}");
        if (Str(body, "name") is { } newName && newName != name)
            s.Add($"ALTER POLICY {target} RENAME TO {Ident(newName)}");
        return s;
    }

    public static string DropPolicy(string schema, string table, string name) =>
        $"DROP POLICY {Ident(name)} ON {Table(schema, table)}";

    private static string Roles(JsonObject body)
    {
        var roles = (body["roles"] as JsonArray)?.Select(r => r?.GetValue<string>()).ToList() ?? [];
        if (roles.Count == 0) return "PUBLIC";
        return string.Join(", ", roles.Select(r =>
            string.Equals(r, "public", StringComparison.OrdinalIgnoreCase) ? "PUBLIC" : Ident(r, "role")));
    }

    // ---------- JSON helpers ----------

    public static string? Str(JsonObject o, string key)
    {
        var node = o[key];
        if (node is null) return null;
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        throw MetaException.BadRequest($"'{key}' must be a string");
    }

    public static bool? Bool(JsonObject o, string key)
    {
        var node = o[key];
        if (node is null) return null;
        if (node is JsonValue v && v.TryGetValue<bool>(out var b)) return b;
        throw MetaException.BadRequest($"'{key}' must be true or false");
    }
}

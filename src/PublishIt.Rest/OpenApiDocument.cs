using System.Text.Json.Nodes;
using PublishIt.Rest.Schema;

namespace PublishIt.Rest;

/// <summary>
/// Builds an OpenAPI 3.0 description of the exposed tables, views and functions from the schema cache
/// (<c>GET /rest/v1/</c>, service_role only, see D-017). It is meant for tools and the Studio, so it describes
/// shapes and common parameters, not every operator.
/// </summary>
public static class OpenApiDocument
{
    public static JsonObject Build(SchemaSnapshot schema, string schemaName, string publicUrl)
    {
        var paths = new JsonObject();
        var schemas = new JsonObject();

        foreach (var table in schema.Tables.Where(t => t.Schema == schemaName).OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            schemas[table.Name] = RowSchema(table.Columns, table.PrimaryKey);
            var rowRef = new JsonObject { ["$ref"] = $"#/components/schemas/{table.Name}" };
            var rowsResponse = Response("Rows", new JsonObject { ["type"] = "array", ["items"] = rowRef.DeepClone() });
            var filters = table.Columns.Select(c => (JsonNode)Param(c.Name, "query",
                $"Filter, e.g. {c.Name}=eq.value ({c.DataType})")).ToList();

            var item = new JsonObject
            {
                ["get"] = Operation($"Read rows of {table.Name}", [table.Name],
                    [Ref("select"), Ref("order"), Ref("limit"), Ref("offset"), Ref("prefer"), .. filters],
                    null, rowsResponse),
                ["post"] = Operation($"Insert into {table.Name} (upsert with Prefer: resolution=merge-duplicates)", [table.Name],
                    [Ref("select"), Ref("prefer"), Param("on_conflict", "query", "Conflict columns for upserts")],
                    Body(new JsonObject { ["oneOf"] = new JsonArray(rowRef.DeepClone(), new JsonObject { ["type"] = "array", ["items"] = rowRef.DeepClone() }) }),
                    Response("Created", null, "201")),
                // Views are listed with write operations too: simple views are updatable in Postgres.
                ["patch"] = Operation($"Update rows of {table.Name} (filters required)", [table.Name],
                    [Ref("select"), Ref("prefer"), .. filters.Select(f => f.DeepClone())],
                    Body(rowRef.DeepClone()), Response("Updated (204 with return=minimal)", null)),
                ["delete"] = Operation($"Delete rows of {table.Name} (filters required)", [table.Name],
                    [Ref("select"), Ref("prefer"), .. filters.Select(f => f.DeepClone())],
                    null, Response("Deleted (204 with return=minimal)", null)),
            };
            paths["/" + table.Name] = item;
        }

        foreach (var fn in schema.Functions.Where(f => f.Schema == schemaName)
                     .GroupBy(f => f.Name).Select(g => g.First()).OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            var argsSchema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject(fn.Args.Where(a => a.Name.Length > 0)
                    .Select(a => KeyValuePair.Create(a.Name, (JsonNode?)TypeSchema(a.DataType)))),
                ["required"] = new JsonArray(fn.Args.Where(a => a.Name.Length > 0 && !a.HasDefault)
                    .Select(a => (JsonNode)JsonValue.Create(a.Name)).ToArray()),
            };
            var result = fn.ReturnKind switch
            {
                FunctionReturnKind.Void => Response("No content", null, "204"),
                FunctionReturnKind.SetOfRows => Response("Rows", new JsonObject { ["type"] = "array", ["items"] = RowSchema(fn.ReturnColumns, []) }),
                FunctionReturnKind.Row => Response("Row", RowSchema(fn.ReturnColumns, [])),
                FunctionReturnKind.SetOfScalar => Response("Values", new JsonObject { ["type"] = "array", ["items"] = TypeSchema(fn.ReturnType) }),
                _ => Response("Value", TypeSchema(fn.ReturnType)),
            };

            var item = new JsonObject
            {
                ["post"] = Operation($"Call {fn.Name}", ["rpc"], [Ref("prefer")],
                    Body(fn.TakesWholeBody ? new JsonObject() : argsSchema), result),
            };
            if (fn.IsReadOnly)
            {
                item["get"] = Operation($"Call {fn.Name} (stable function)", ["rpc"],
                    [.. fn.Args.Where(a => a.Name.Length > 0).Select(a => (JsonNode)Param(a.Name, "query", a.DataType, !a.HasDefault))],
                    null, result.DeepClone());
            }
            paths["/rpc/" + fn.Name] = item;
        }

        return new JsonObject
        {
            ["openapi"] = "3.0.3",
            ["info"] = new JsonObject
            {
                ["title"] = "PublishIt REST API",
                ["version"] = schema.LoadedAt.ToUnixTimeSeconds().ToString(),
                ["description"] = $"Generated from the '{schemaName}' schema. Row-level security decides which rows each caller sees.",
            },
            ["servers"] = new JsonArray(new JsonObject { ["url"] = publicUrl.TrimEnd('/') + "/rest/v1" }),
            ["security"] = new JsonArray(new JsonObject { ["apikey"] = new JsonArray() }),
            ["paths"] = paths,
            ["components"] = new JsonObject
            {
                ["schemas"] = schemas,
                ["parameters"] = new JsonObject
                {
                    ["select"] = Param("select", "query", "Columns and embeds, e.g. id,title,author:profiles(name)"),
                    ["order"] = Param("order", "query", "e.g. created_at.desc,id"),
                    ["limit"] = Param("limit", "query", "Max rows", type: "integer"),
                    ["offset"] = Param("offset", "query", "Rows to skip", type: "integer"),
                    ["prefer"] = Param("Prefer", "header", "return=representation | count=exact | resolution=merge-duplicates"),
                },
                ["securitySchemes"] = new JsonObject
                {
                    ["apikey"] = new JsonObject { ["type"] = "apiKey", ["in"] = "header", ["name"] = "apikey" },
                    ["bearer"] = new JsonObject { ["type"] = "http", ["scheme"] = "bearer", ["bearerFormat"] = "JWT" },
                },
            },
        };
    }

    /// <summary>Maps a Postgres type name (from format_type) to a JSON schema.</summary>
    public static JsonObject TypeSchema(string pgType)
    {
        if (pgType.EndsWith("[]", StringComparison.Ordinal))
            return new JsonObject { ["type"] = "array", ["items"] = TypeSchema(pgType[..^2]) };

        var baseType = pgType.Split('(')[0].Trim();
        return baseType switch
        {
            "smallint" or "integer" => new JsonObject { ["type"] = "integer", ["format"] = "int32" },
            "bigint" => new JsonObject { ["type"] = "integer", ["format"] = "int64" },
            "numeric" or "real" or "double precision" => new JsonObject { ["type"] = "number", ["format"] = baseType },
            "boolean" => new JsonObject { ["type"] = "boolean" },
            "json" or "jsonb" => new JsonObject { ["description"] = "Any JSON value", ["format"] = baseType },
            "uuid" => new JsonObject { ["type"] = "string", ["format"] = "uuid" },
            "date" => new JsonObject { ["type"] = "string", ["format"] = "date" },
            _ when baseType.StartsWith("timestamp", StringComparison.Ordinal) =>
                new JsonObject { ["type"] = "string", ["format"] = "date-time" },
            _ => new JsonObject { ["type"] = "string", ["format"] = baseType },
        };
    }

    private static JsonObject RowSchema(IReadOnlyList<DbColumn> columns, IReadOnlyList<string> primaryKey)
    {
        var properties = new JsonObject();
        foreach (var c in columns)
        {
            var s = TypeSchema(c.DataType);
            if (primaryKey.Contains(c.Name)) s["description"] = "Primary key";
            if (c.IsNullable) s["nullable"] = true;
            properties[c.Name] = s;
        }
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            // Required on insert: NOT NULL without a default.
            ["required"] = new JsonArray(columns.Where(c => !c.IsNullable && !c.HasDefault)
                .Select(c => (JsonNode)JsonValue.Create(c.Name)).ToArray()),
        };
    }

    private static JsonObject Operation(string summary, string[] tags, IEnumerable<JsonNode> parameters,
        JsonNode? body, JsonNode responses)
    {
        var op = new JsonObject
        {
            ["summary"] = summary,
            ["tags"] = new JsonArray(tags.Select(t => (JsonNode)JsonValue.Create(t)).ToArray()),
            ["parameters"] = new JsonArray(parameters.ToArray()),
            ["responses"] = responses,
        };
        if (body is not null) op["requestBody"] = body;
        return op;
    }

    private static JsonObject Body(JsonNode schema) => new()
    {
        ["required"] = true,
        ["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = schema } },
    };

    private static JsonObject Response(string description, JsonObject? schema, string status = "200")
    {
        var response = new JsonObject { ["description"] = description };
        if (schema is not null)
            response["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = schema } };
        return new JsonObject { [status] = response };
    }

    private static JsonObject Param(string name, string location, string description, bool required = false,
        string type = "string") => new()
    {
        ["name"] = name,
        ["in"] = location,
        ["description"] = description,
        ["required"] = required,
        ["schema"] = new JsonObject { ["type"] = type },
    };

    private static JsonObject Ref(string name) => new() { ["$ref"] = $"#/components/parameters/{name}" };
}

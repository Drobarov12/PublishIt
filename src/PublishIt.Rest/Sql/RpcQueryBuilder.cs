using System.Text.Json;
using PublishIt.Rest.Query;
using PublishIt.Rest.Schema;
using static PublishIt.Rest.Sql.ReadQueryBuilder;

namespace PublishIt.Rest.Sql;

/// <summary>
/// A function call: the chosen overload and the SQL that returns (json body, row count).
/// For void functions <see cref="Main"/> returns nothing useful.
/// </summary>
public sealed record BuiltRpc(DbFunction Function, BuiltSql Main, BuiltSql? Count, int Offset);

/// <summary>
/// Builds <c>/rest/v1/rpc/{name}</c> calls. Arguments are passed by name (<c>"a" := $1::integer</c>), each value as
/// a text parameter cast to the argument's declared type. Functions that return rows can be filtered, ordered
/// and paged like a table (<c>?select=</c>, <c>?id=eq.1</c>, <c>?order=</c>).
/// </summary>
public static class RpcQueryBuilder
{
    /// <summary>
    /// Picks the overload whose argument names fit <paramref name="argNames"/>: every given name must exist and
    /// every argument without a default must be given. With <paramref name="body"/> not an object, only a
    /// function with one unnamed json/jsonb argument fits (it receives the whole body).
    /// </summary>
    public static (DbFunction Function, bool WholeBody) Resolve(SchemaSnapshot schema, string schemaName, string name,
        IReadOnlyCollection<string> argNames, bool bodyIsObject)
    {
        var candidates = schema.FindFunctions(schemaName, name);
        if (candidates.Count == 0)
            throw new RestException(404, "PI-REST-404", $"Function '{name}' not found",
                hint: "If you just created it, the schema cache reloads automatically within a second.");

        var wholeBody = candidates.Where(f => f.TakesWholeBody).ToList();
        if (bodyIsObject)
        {
            var matching = candidates.Where(f => !f.TakesWholeBody && Fits(f, argNames)).ToList();
            if (matching.Count == 1) return (matching[0], false);
            if (matching.Count > 1)
                throw new RestException(300, "PI-REST-300",
                    $"More than one overload of '{name}' accepts the arguments ({string.Join(", ", argNames)})",
                    details: string.Join("; ", matching.Select(Signature)),
                    hint: "Rename an argument or drop an overload so the names tell them apart.");
        }
        if (wholeBody.Count == 1) return (wholeBody[0], true);

        throw new RestException(404, "PI-REST-404",
            $"Function '{name}' has no overload with the arguments ({string.Join(", ", argNames)})",
            details: "Available: " + string.Join("; ", candidates.Select(Signature)));
    }

    private static bool Fits(DbFunction f, IReadOnlyCollection<string> argNames)
    {
        if (f.Args.Any(a => a.Name.Length == 0)) return argNames.Count == 0 && f.Args.All(a => a.HasDefault);
        var names = f.Args.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
        return argNames.All(names.Contains) && f.Args.Where(a => !a.HasDefault).All(a => argNames.Contains(a.Name));
    }

    private static string Signature(DbFunction f) =>
        $"{f.Name}({string.Join(", ", f.Args.Select(a => (a.Name.Length > 0 ? a.Name + " " : "") + a.DataType + (a.HasDefault ? " = default" : "")))})";

    /// <param name="args">Argument values by name. For <paramref name="wholeBody"/> calls, the single entry is the body.</param>
    public static BuiltRpc Build(SchemaSnapshot schema, DbFunction function, bool wholeBody,
        IReadOnlyDictionary<string, JsonElement> args, ReadRequest request, int maxRows, bool singleObject, bool withCount)
    {
        var parameters = new List<string>();
        string P(string value)
        {
            parameters.Add(value);
            return "$" + parameters.Count;
        }

        string argList;
        if (wholeBody)
        {
            var body = args.Values.Single();
            argList = $"{P(body.GetRawText())}::{function.Args[0].DataType}";
        }
        else
        {
            argList = string.Join(", ", function.Args
                .Where(a => args.ContainsKey(a.Name))
                .Select(a => $"{Quote(a.Name)} := {ArgExpression(a, args[a.Name], P)}"));
        }

        var call = $"{Quote(function.Schema)}.{Quote(function.Name)}({argList})";

        switch (function.ReturnKind)
        {
            case FunctionReturnKind.Row:
            case FunctionReturnKind.SetOfRows:
            {
                var table = function.ReturnTable is { } rt && schema.FindTable(rt.Schema, rt.Name) is { } real
                    ? real
                    : new DbTable(function.Schema, function.Name, IsView: true, function.ReturnColumns, []);
                var read = ReadQueryBuilder.Build(schema, table, request, maxRows,
                    singleObject || function.ReturnKind == FunctionReturnKind.Row, withCount,
                    new SqlSource(call, parameters));
                return new BuiltRpc(function, read.Main, read.Count, read.Offset);
            }

            case FunctionReturnKind.SetOfScalar:
                RequireNoRowOptions(request, function);
                return new BuiltRpc(function, new BuiltSql(
                    $"SELECT {(singleObject ? "(json_agg(_v.v) -> 0)::text" : "coalesce(json_agg(_v.v), '[]'::json)::text")}, count(*) " +
                    $"FROM {call} AS _v(v)", parameters), null, 0);

            case FunctionReturnKind.Scalar:
                RequireNoRowOptions(request, function);
                return new BuiltRpc(function, new BuiltSql(
                    $"SELECT to_json(_v.v)::text, 1::bigint FROM (SELECT {call} AS v) _v", parameters), null, 0);

            default: // Void: the caller runs it without reading a result and answers 204.
                RequireNoRowOptions(request, function);
                return new BuiltRpc(function, new BuiltSql($"SELECT {call}", parameters), null, 0);
        }
    }

    /// <summary>
    /// SQL for one argument value, cast to the declared type. Strings are passed as text (Postgres parses them,
    /// so <c>"2026-01-01"</c> works for a date), JSON arrays become Postgres arrays, objects become composite values.
    /// </summary>
    private static string ArgExpression(DbFunctionArg arg, JsonElement value, Func<string, string> p)
    {
        var type = arg.DataType;
        if (value.ValueKind == JsonValueKind.Null) return $"NULL::{type}";
        if (type is "json" or "jsonb") return $"{p(value.GetRawText())}::{type}";

        return value.ValueKind switch
        {
            JsonValueKind.String => $"{p(value.GetString()!)}::{type}",
            JsonValueKind.Array when type.EndsWith("[]", StringComparison.Ordinal) =>
                $"ARRAY(SELECT json_array_elements_text({p(value.GetRawText())}::json))::{type}",
            JsonValueKind.Object => $"json_populate_record(NULL::{type}, {p(value.GetRawText())}::json)",
            _ => $"{p(value.GetRawText())}::{type}",
        };
    }

    private static void RequireNoRowOptions(ReadRequest request, DbFunction function)
    {
        var hasOptions = request.Filters.Count > 0 || request.Order.Count > 0 || request.Limit is not null ||
                         request.Offset > 0 || request.Select is not [{ IsStar: true }];
        if (hasOptions)
            throw RestException.BadRequest(
                $"'{function.Name}' returns {function.ReturnType}, so select, filters, order and paging do not apply");
    }
}

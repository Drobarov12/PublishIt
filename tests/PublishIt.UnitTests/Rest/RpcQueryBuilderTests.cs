using System.Text.Json;
using PublishIt.Rest;
using PublishIt.Rest.Query;
using PublishIt.Rest.Schema;
using PublishIt.Rest.Sql;

namespace PublishIt.UnitTests.Rest;

public class RpcQueryBuilderTests
{
    private static readonly Dictionary<string, JsonElement> NoArgs = [];
    private static readonly ReadRequest NoOptions = new([new SelectItem("*")], [], [], null, 0);

    private static DbFunction Fn(string name, FunctionReturnKind kind, string returnType = "integer",
        char volatility = 'v', params DbFunctionArg[] args) =>
        new("public", name, args, returnType, kind,
            kind is FunctionReturnKind.Row or FunctionReturnKind.SetOfRows
                ? [new DbColumn("id", "integer", true, false), new DbColumn("title", "text", true, false)]
                : [],
            null, volatility);

    private static SchemaSnapshot Schema(params DbFunction[] fns) => new([], [], DateTimeOffset.UtcNow, fns);

    private static Dictionary<string, JsonElement> Args(string json) =>
        JsonDocument.Parse(json).RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());

    [Fact]
    public void Resolve_picks_the_overload_whose_names_fit()
    {
        var one = Fn("add", FunctionReturnKind.Scalar, args: [new("a", "integer", false)]);
        var two = Fn("add", FunctionReturnKind.Scalar, args: [new("a", "integer", false), new("b", "integer", false)]);
        var schema = Schema(one, two);

        Assert.Same(two, RpcQueryBuilder.Resolve(schema, "public", "add", ["a", "b"], true).Function);
        Assert.Same(one, RpcQueryBuilder.Resolve(schema, "public", "add", ["a"], true).Function);
    }

    [Fact]
    public void Resolve_allows_leaving_out_arguments_with_defaults()
    {
        var fn = Fn("f", FunctionReturnKind.Scalar, args: [new("a", "integer", false), new("b", "integer", true)]);
        Assert.Same(fn, RpcQueryBuilder.Resolve(Schema(fn), "public", "f", ["a"], true).Function);

        var ex = Assert.Throws<RestException>(() => RpcQueryBuilder.Resolve(Schema(fn), "public", "f", ["b"], true));
        Assert.Equal(404, ex.Status);
        Assert.Contains("f(a integer, b integer = default)", ex.Details);
    }

    [Fact]
    public void Resolve_reports_unknown_function_and_ambiguous_overloads()
    {
        Assert.Equal(404, Assert.Throws<RestException>(() =>
            RpcQueryBuilder.Resolve(Schema(), "public", "nope", [], true)).Status);

        var a = Fn("f", FunctionReturnKind.Scalar, args: [new("x", "integer", false)]);
        var b = Fn("f", FunctionReturnKind.Scalar, args: [new("x", "text", false)]);
        Assert.Equal(300, Assert.Throws<RestException>(() =>
            RpcQueryBuilder.Resolve(Schema(a, b), "public", "f", ["x"], true)).Status);
    }

    [Fact]
    public void Single_unnamed_json_argument_takes_the_whole_body()
    {
        var fn = Fn("import", FunctionReturnKind.Scalar, args: [new("", "jsonb", false)]);
        var (resolved, whole) = RpcQueryBuilder.Resolve(Schema(fn), "public", "import", ["anything"], bodyIsObject: false);
        Assert.Same(fn, resolved);
        Assert.True(whole);

        var body = JsonDocument.Parse("""[1,2]""").RootElement;
        var built = RpcQueryBuilder.Build(Schema(fn), fn, true, new Dictionary<string, JsonElement> { [""] = body },
            NoOptions, 1000, false, false);
        Assert.Equal("SELECT to_json(_v.v)::text, 1::bigint FROM (SELECT \"public\".\"import\"($1::jsonb) AS v) _v", built.Main.Sql);
        Assert.Equal(["[1,2]"], built.Main.Parameters);
    }

    [Fact]
    public void Arguments_are_passed_by_name_and_cast_to_their_type()
    {
        var fn = Fn("f", FunctionReturnKind.Scalar, args:
        [
            new("n", "integer", false), new("s", "text", false), new("ids", "integer[]", false),
            new("doc", "jsonb", false), new("d", "date", true),
        ]);
        var built = RpcQueryBuilder.Build(Schema(fn), fn, false,
            Args("""{"n":5,"s":"hi","ids":[1,2],"doc":{"k":[1]},"d":null}"""), NoOptions, 1000, false, false);

        Assert.Equal(
            "SELECT to_json(_v.v)::text, 1::bigint FROM (SELECT \"public\".\"f\"(" +
            "\"n\" := $1::integer, \"s\" := $2::text, " +
            "\"ids\" := ARRAY(SELECT json_array_elements_text($3::json))::integer[], " +
            "\"doc\" := $4::jsonb, \"d\" := NULL::date) AS v) _v",
            built.Main.Sql);
        Assert.Equal(["5", "hi", "[1,2]", """{"k":[1]}"""], built.Main.Parameters);
    }

    [Fact]
    public void Row_returning_functions_can_be_filtered_like_tables()
    {
        var fn = Fn("search", FunctionReturnKind.SetOfRows, "record", 's', new DbFunctionArg("q", "text", false));
        var request = new ReadRequest([new SelectItem("title")], [new ConditionNode("id", "gt", false, "1")], [], 10, 0);
        var built = RpcQueryBuilder.Build(Schema(fn), fn, false, Args("""{"q":"milk"}"""), request, 1000, false, false);

        Assert.Equal(
            "SELECT coalesce(json_agg(_r), '[]'::json)::text, count(*) FROM (SELECT t0.\"title\" AS \"title\" " +
            "FROM \"public\".\"search\"(\"q\" := $1::text) t0 WHERE t0.\"id\" > $2 LIMIT 10 OFFSET 0) _r",
            built.Main.Sql);
        Assert.Equal(["milk", "1"], built.Main.Parameters);
    }

    [Fact]
    public void Single_row_functions_return_an_object()
    {
        var fn = Fn("one", FunctionReturnKind.Row, "record");
        var built = RpcQueryBuilder.Build(Schema(fn), fn, false, NoArgs, NoOptions, 1000, false, false);
        Assert.StartsWith("SELECT (json_agg(_r) -> 0)::text", built.Main.Sql);
    }

    [Fact]
    public void Scalar_functions_reject_filters()
    {
        var fn = Fn("now_utc", FunctionReturnKind.Scalar, "timestamp with time zone");
        var request = NoOptions with { Filters = [new ConditionNode("x", "eq", false, "1")] };
        Assert.Throws<RestException>(() =>
            RpcQueryBuilder.Build(Schema(fn), fn, false, NoArgs, request, 1000, false, false));
    }

    [Fact]
    public void Set_of_scalars_aggregates_values()
    {
        var fn = Fn("ids", FunctionReturnKind.SetOfScalar);
        var built = RpcQueryBuilder.Build(Schema(fn), fn, false, NoArgs, NoOptions, 1000, false, false);
        Assert.Equal("SELECT coalesce(json_agg(_v.v), '[]'::json)::text, count(*) FROM \"public\".\"ids\"() AS _v(v)",
            built.Main.Sql);
    }
}

public class SchemaLoaderFunctionTests
{
    private static SchemaLoader.FunctionRow Row(string returnType = "integer", char typtype = 'b', bool set = false,
        string[]? names = null, string[]? types = null, string[]? modes = null, int defaults = 0,
        string relKind = "", string[]? attrNames = null, string[]? attrTypes = null) =>
        new("public", "f", 'v', set, returnType, typtype, relKind == "" ? "" : "public", relKind == "" ? "" : "todos",
            relKind, defaults, names ?? [], types ?? [], modes ?? [], attrNames ?? [], attrTypes ?? []);

    [Fact]
    public void Input_arguments_and_defaults()
    {
        var fn = SchemaLoader.ToFunction(Row(names: ["a", "b", "c"], types: ["integer", "text", "date"], defaults: 2));
        Assert.Equal([("a", false), ("b", true), ("c", true)], fn.Args.Select(a => (a.Name, a.HasDefault)));
        Assert.Equal(FunctionReturnKind.Scalar, fn.ReturnKind);
    }

    [Fact]
    public void Returns_table_becomes_rows_from_table_arguments()
    {
        var fn = SchemaLoader.ToFunction(Row("record", 'p', set: true,
            names: ["q", "id", "title"], types: ["text", "integer", "text"], modes: ["i", "t", "t"]));
        Assert.Equal(FunctionReturnKind.SetOfRows, fn.ReturnKind);
        Assert.Equal(["q"], fn.Args.Select(a => a.Name));
        Assert.Equal(["id", "title"], fn.ReturnColumns.Select(c => c.Name));
    }

    [Fact]
    public void Returns_setof_table_links_to_the_table()
    {
        var fn = SchemaLoader.ToFunction(Row("todos", 'c', set: true, relKind: "r",
            attrNames: ["id", "title"], attrTypes: ["integer", "text"]));
        Assert.Equal(FunctionReturnKind.SetOfRows, fn.ReturnKind);
        Assert.Equal(("public", "todos"), fn.ReturnTable);
        Assert.Equal(2, fn.ReturnColumns.Count);
    }

    [Fact]
    public void Void_and_setof_scalar()
    {
        Assert.Equal(FunctionReturnKind.Void, SchemaLoader.ToFunction(Row("void", 'p')).ReturnKind);
        Assert.Equal(FunctionReturnKind.SetOfScalar, SchemaLoader.ToFunction(Row(set: true)).ReturnKind);
    }

    [Fact]
    public void Single_unnamed_jsonb_argument_takes_whole_body()
    {
        Assert.True(SchemaLoader.ToFunction(Row(types: ["jsonb"])).TakesWholeBody);
        Assert.False(SchemaLoader.ToFunction(Row(names: ["data"], types: ["jsonb"])).TakesWholeBody);
    }
}

public class OpenApiDocumentTests
{
    [Theory]
    [InlineData("integer", "integer")]
    [InlineData("bigint", "integer")]
    [InlineData("numeric(10,2)", "number")]
    [InlineData("boolean", "boolean")]
    [InlineData("text", "string")]
    [InlineData("timestamp with time zone", "string")]
    [InlineData("text[]", "array")]
    public void Postgres_types_map_to_json_schema(string pgType, string jsonType)
    {
        Assert.Equal(jsonType, OpenApiDocument.TypeSchema(pgType)["type"]!.GetValue<string>());
    }

    [Fact]
    public void Document_lists_tables_and_functions()
    {
        var todos = new DbTable("public", "todos", false,
            [new DbColumn("id", "integer", false, true), new DbColumn("title", "text", false, false)], ["id"]);
        var fn = new DbFunction("public", "search", [new DbFunctionArg("q", "text", false)], "todos",
            FunctionReturnKind.SetOfRows, todos.Columns, ("public", "todos"), 's');
        var doc = OpenApiDocument.Build(new SchemaSnapshot([todos], [], DateTimeOffset.UtcNow, [fn]), "public", "http://x/");

        Assert.Equal("http://x/rest/v1", doc["servers"]![0]!["url"]!.GetValue<string>());
        Assert.NotNull(doc["paths"]!["/todos"]!["post"]);
        Assert.NotNull(doc["paths"]!["/rpc/search"]!["get"]);
        Assert.Equal("title", doc["components"]!["schemas"]!["todos"]!["required"]![0]!.GetValue<string>());
        Assert.NotNull(doc.ToJsonString());
    }
}

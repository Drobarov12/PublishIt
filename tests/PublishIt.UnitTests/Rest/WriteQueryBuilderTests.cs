using PublishIt.Rest.Query;
using PublishIt.Rest.Schema;
using PublishIt.Rest.Sql;

namespace PublishIt.UnitTests.Rest;

public class WriteQueryBuilderTests
{
    private static readonly DbTable Todos = new("public", "todos", false,
    [
        new("id", "integer", false, true),
        new("title", "text", false, false),
        new("done", "boolean", false, true, "false"),
    ], ["id"]);

    private static readonly DbTable NoPk = new("public", "logs", false, [new("msg", "text", true, false)], []);

    private static readonly SchemaSnapshot Schema = new([Todos, NoPk], [], DateTimeOffset.UtcNow);

    private static readonly IReadOnlyList<FilterNode> IdIs1 = [new ConditionNode("id", "eq", false, "1")];

    [Fact]
    public void Insert_minimal_uses_json_populate_recordset_with_one_parameter()
    {
        var payload = WritePayload.Parse("""[{"title":"a","done":false},{"title":"b","done":true}]""", allowArray: true);
        var built = WriteQueryBuilder.Insert(Schema, Todos, payload, UpsertMode.None, null, null, false);

        Assert.False(built.Returning);
        Assert.Equal(
            "INSERT INTO \"public\".\"todos\" AS t0 (\"title\", \"done\") SELECT _p.\"title\", _p.\"done\" " +
            "FROM json_populate_recordset(NULL::\"public\".\"todos\", $1::json) _p",
            built.Sql.Sql);
        Assert.Equal([payload.RowsJson], built.Sql.Parameters);
    }

    [Fact]
    public void Bulk_insert_uses_column_default_for_keys_missing_in_some_rows()
    {
        var payload = WritePayload.Parse("""[{"title":"a"},{"title":"b","done":true}]""", allowArray: true);
        var sql = WriteQueryBuilder.Insert(Schema, Todos, payload, UpsertMode.None, null, null, false).Sql.Sql;

        Assert.Equal(
            "INSERT INTO \"public\".\"todos\" AS t0 (\"title\", \"done\") " +
            "SELECT _p.\"title\", CASE WHEN _j.j ? 'done' THEN _p.\"done\" ELSE (false) END " +
            "FROM jsonb_array_elements($1::jsonb) WITH ORDINALITY _j(j, n), " +
            "LATERAL jsonb_populate_record(NULL::\"public\".\"todos\", _j.j) _p ORDER BY _j.n",
            sql);
        Assert.Equal(["done"], payload.PartialColumns);
    }

    [Fact]
    public void Insert_with_representation_wraps_in_cte_and_projects_select()
    {
        var payload = WritePayload.Parse("""{"title":"a"}""", allowArray: true);
        var built = WriteQueryBuilder.Insert(Schema, Todos, payload, UpsertMode.None, null,
            [new SelectItem("id")], false);

        Assert.True(built.Returning);
        Assert.StartsWith("WITH _w AS (INSERT INTO \"public\".\"todos\" AS t0", built.Sql.Sql);
        Assert.Contains("RETURNING t0.*)", built.Sql.Sql);
        Assert.Contains("FROM (SELECT t0.\"id\" AS \"id\" FROM _w t0) _r", built.Sql.Sql);
    }

    [Fact]
    public void Upsert_merge_updates_non_conflict_columns_on_primary_key()
    {
        var payload = WritePayload.Parse("""{"id":1,"title":"a"}""", allowArray: true);
        var built = WriteQueryBuilder.Insert(Schema, Todos, payload, UpsertMode.Merge, null, null, false);

        Assert.EndsWith(" ON CONFLICT (\"id\") DO UPDATE SET \"title\" = EXCLUDED.\"title\"", built.Sql.Sql);
    }

    [Fact]
    public void Upsert_ignore_and_upsert_with_only_key_columns_do_nothing()
    {
        var withTitle = WritePayload.Parse("""{"id":1,"title":"a"}""", allowArray: true);
        Assert.EndsWith(" ON CONFLICT (\"id\") DO NOTHING",
            WriteQueryBuilder.Insert(Schema, Todos, withTitle, UpsertMode.Ignore, null, null, false).Sql.Sql);

        var onlyId = WritePayload.Parse("""{"id":1}""", allowArray: true);
        Assert.EndsWith(" ON CONFLICT (\"id\") DO NOTHING",
            WriteQueryBuilder.Insert(Schema, Todos, onlyId, UpsertMode.Merge, null, null, false).Sql.Sql);
    }

    [Fact]
    public void Upsert_uses_on_conflict_columns_when_given()
    {
        var payload = WritePayload.Parse("""{"id":1,"title":"a","done":true}""", allowArray: true);
        var sql = WriteQueryBuilder.Insert(Schema, Todos, payload, UpsertMode.Merge, ["title"], null, false).Sql.Sql;
        Assert.EndsWith(" ON CONFLICT (\"title\") DO UPDATE SET \"id\" = EXCLUDED.\"id\", \"done\" = EXCLUDED.\"done\"", sql);
    }

    [Fact]
    public void Upsert_without_primary_key_or_on_conflict_is_rejected()
    {
        var payload = WritePayload.Parse("""{"msg":"x"}""", allowArray: true);
        var ex = Assert.Throws<RestException>(() =>
            WriteQueryBuilder.Insert(Schema, NoPk, payload, UpsertMode.Merge, null, null, false));
        Assert.Contains("on_conflict", ex.Message);
    }

    [Fact]
    public void Unknown_columns_are_rejected()
    {
        var payload = WritePayload.Parse("""{"nope":1}""", allowArray: true);
        var ex = Assert.Throws<RestException>(() =>
            WriteQueryBuilder.Insert(Schema, Todos, payload, UpsertMode.None, null, null, false));
        Assert.Equal(400, ex.Status);
        Assert.Contains("nope", ex.Message);
    }

    [Fact]
    public void Empty_object_inserts_default_values()
    {
        var payload = WritePayload.Parse("{}", allowArray: true);
        var sql = WriteQueryBuilder.Insert(Schema, Todos, payload, UpsertMode.None, null, null, false).Sql;
        Assert.Equal("INSERT INTO \"public\".\"todos\" AS t0 DEFAULT VALUES", sql.Sql);
        Assert.Empty(sql.Parameters);
    }

    [Fact]
    public void Update_puts_body_first_then_filter_parameters()
    {
        var payload = WritePayload.Parse("""{"done":true}""", allowArray: false);
        var built = WriteQueryBuilder.Update(Schema, Todos, payload, IdIs1, false, null, false);

        Assert.Equal(
            "UPDATE \"public\".\"todos\" AS t0 SET \"done\" = _p.\"done\" " +
            "FROM json_populate_recordset(NULL::\"public\".\"todos\", $1::json) _p WHERE t0.\"id\" = $2",
            built.Sql.Sql);
        Assert.Equal(["[{\"done\":true}]", "1"], built.Sql.Parameters);
    }

    [Fact]
    public void Update_and_delete_without_filters_are_rejected_unless_allowed()
    {
        var payload = WritePayload.Parse("""{"done":true}""", allowArray: false);
        Assert.Throws<RestException>(() => WriteQueryBuilder.Update(Schema, Todos, payload, [], false, null, false));
        Assert.Throws<RestException>(() => WriteQueryBuilder.Delete(Schema, Todos, [], false, null, false));

        Assert.Equal("DELETE FROM \"public\".\"todos\" AS t0",
            WriteQueryBuilder.Delete(Schema, Todos, [], true, null, false).Sql.Sql);
    }

    [Fact]
    public void Update_with_empty_object_is_rejected()
    {
        var payload = WritePayload.Parse("{}", allowArray: false);
        Assert.Throws<RestException>(() => WriteQueryBuilder.Update(Schema, Todos, payload, IdIs1, false, null, false));
    }

    [Fact]
    public void Delete_with_representation_returns_deleted_rows()
    {
        var built = WriteQueryBuilder.Delete(Schema, Todos, IdIs1, false, [new SelectItem("*")], singleObject: true);
        Assert.Equal(
            "WITH _w AS (DELETE FROM \"public\".\"todos\" AS t0 WHERE t0.\"id\" = $1 RETURNING t0.*) " +
            "SELECT (json_agg(_r) -> 0)::text, count(*) FROM (SELECT t0.* FROM _w t0) _r",
            built.Sql.Sql);
    }
}

public class WritePayloadTests
{
    [Fact]
    public void Object_is_wrapped_in_an_array()
    {
        var p = WritePayload.Parse(""" {"a":1} """, allowArray: true);
        Assert.Equal(["a"], p.Columns);
        Assert.Equal("""[{"a":1}]""", p.RowsJson);
        Assert.Equal(1, p.RowCount);
    }

    [Fact]
    public void Array_columns_are_the_union_of_keys_in_order()
    {
        var p = WritePayload.Parse("""[{"a":1},{"b":2,"a":3},{"c":null}]""", allowArray: true);
        Assert.Equal(["a", "b", "c"], p.Columns);
        Assert.Equal(3, p.RowCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("42")]
    [InlineData("[1,2]")]
    public void Invalid_bodies_are_rejected(string body)
    {
        var ex = Assert.Throws<RestException>(() => WritePayload.Parse(body, allowArray: true));
        Assert.Equal(400, ex.Status);
    }

    [Fact]
    public void Arrays_are_rejected_when_only_an_object_is_allowed()
    {
        Assert.Throws<RestException>(() => WritePayload.Parse("""[{"a":1}]""", allowArray: false));
    }

    [Theory]
    [InlineData("return=representation", true, UpsertMode.None)]
    [InlineData("return=minimal, resolution=merge-duplicates", false, UpsertMode.Merge)]
    [InlineData("Resolution=Ignore-Duplicates,return=representation", true, UpsertMode.Ignore)]
    [InlineData("", false, UpsertMode.None)]
    public void Prefer_header_is_parsed(string header, bool representation, UpsertMode upsert)
    {
        var prefs = WritePreferences.Parse([header]);
        Assert.Equal(representation, prefs.ReturnRepresentation);
        Assert.Equal(upsert, prefs.Upsert);
    }
}

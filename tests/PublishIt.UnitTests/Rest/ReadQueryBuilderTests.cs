using PublishIt.Rest.Query;
using PublishIt.Rest.Schema;
using PublishIt.Rest.Sql;

namespace PublishIt.UnitTests.Rest;

public class ReadQueryBuilderTests
{
    private static readonly DbTable Todos = new("public", "todos", false,
    [
        new("id", "integer", false, true),
        new("title", "text", false, false),
        new("done", "boolean", false, true),
        new("author_id", "uuid", true, false),
        new("reviewer_id", "uuid", true, false),
        new("weird\"name", "text", true, false),
    ], ["id"]);

    private static readonly DbTable Profiles = new("public", "profiles", false,
    [
        new("id", "uuid", false, false),
        new("username", "text", false, false),
    ], ["id"]);

    private static readonly DbTable Comments = new("public", "comments", false,
    [
        new("id", "integer", false, true),
        new("todo_id", "integer", false, false),
        new("body", "text", false, false),
    ], ["id"]);

    private static SchemaSnapshot Schema(bool twoProfileFks = false)
    {
        var fks = new List<DbForeignKey>
        {
            new("todos_author_id_fkey", "public", "todos", ["author_id"], "public", "profiles", ["id"]),
            new("comments_todo_id_fkey", "public", "comments", ["todo_id"], "public", "todos", ["id"]),
        };
        if (twoProfileFks)
            fks.Add(new("todos_reviewer_id_fkey", "public", "todos", ["reviewer_id"], "public", "profiles", ["id"]));
        return new SchemaSnapshot([Todos, Profiles, Comments], fks, DateTimeOffset.UtcNow);
    }

    private static BuiltRead Build(string query, bool single = false, bool count = false, int maxRows = 1000,
        bool twoProfileFks = false)
    {
        var pairs = query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p =>
        {
            var eq = p.IndexOf('=');
            return new KeyValuePair<string, string?>(p[..eq], p[(eq + 1)..]);
        });
        return ReadQueryBuilder.Build(Schema(twoProfileFks), Todos, RequestParser.ParseRead(pairs), maxRows, single, count);
    }

    [Fact]
    public void Select_star_produces_json_agg_with_limit()
    {
        var q = Build("");

        Assert.Equal(
            "SELECT coalesce(json_agg(_r), '[]'::json)::text, count(*) FROM (SELECT t0.* FROM \"public\".\"todos\" t0 LIMIT 1000 OFFSET 0) _r",
            q.Main.Sql);
        Assert.Empty(q.Main.Parameters);
        Assert.Null(q.Count);
    }

    [Fact]
    public void Columns_filters_order_and_paging()
    {
        var q = Build("select=id,name:title&done=eq.false&order=id.desc&limit=10&offset=20");

        Assert.Equal(
            "SELECT coalesce(json_agg(_r), '[]'::json)::text, count(*) FROM (" +
            "SELECT t0.\"id\" AS \"id\", t0.\"title\" AS \"name\" FROM \"public\".\"todos\" t0 " +
            "WHERE t0.\"done\" = $1 ORDER BY t0.\"id\" DESC LIMIT 10 OFFSET 20) _r",
            q.Main.Sql);
        Assert.Equal(["false"], q.Main.Parameters);
    }

    [Fact]
    public void Values_are_always_parameters_never_inlined()
    {
        var q = Build("title=eq.'; DROP TABLE todos; --");

        Assert.DoesNotContain("DROP", q.Main.Sql);
        Assert.Equal(["'; DROP TABLE todos; --"], q.Main.Parameters);
    }

    [Fact]
    public void Unknown_columns_are_rejected_everywhere()
    {
        Assert.Throws<RestException>(() => Build("select=nope"));
        Assert.Throws<RestException>(() => Build("nope=eq.1"));
        Assert.Throws<RestException>(() => Build("order=nope"));
        Assert.Throws<RestException>(() => Build("or=(id.eq.1,nope.eq.2)"));
    }

    [Fact]
    public void Identifiers_with_quotes_are_escaped()
    {
        var q = Build("weird\"name=eq.x");
        Assert.Contains("WHERE t0.\"weird\"\"name\" = $1", q.Main.Sql);
        Assert.Equal("\"a\"\"b\"", ReadQueryBuilder.Quote("a\"b"));
    }

    [Fact]
    public void Operators_map_to_sql()
    {
        var q = Build("title=like.a*b&id=in.(1,2,3)&done=is.true&author_id=not.is.null&title=ilike.*x");

        Assert.Contains("t0.\"title\" LIKE $1", q.Main.Sql);
        Assert.Contains("t0.\"id\" IN ($2, $3, $4)", q.Main.Sql);
        Assert.Contains("t0.\"done\" IS TRUE", q.Main.Sql);
        Assert.Contains("NOT (t0.\"author_id\" IS NULL)", q.Main.Sql);
        Assert.Contains("t0.\"title\" ILIKE $5", q.Main.Sql);
        Assert.Equal(["a%b", "1", "2", "3", "%x"], q.Main.Parameters);
    }

    [Fact]
    public void Empty_in_list_matches_nothing()
    {
        Assert.Contains("WHERE false", Build("id=in.()").Main.Sql);
    }

    [Fact]
    public void Is_only_accepts_known_literals()
    {
        Assert.Throws<RestException>(() => Build("done=is.maybe"));
    }

    [Fact]
    public void Logic_groups_render_with_parentheses()
    {
        var q = Build("or=(id.eq.1,and(done.is.false,title.eq.x))");

        Assert.Contains("WHERE (t0.\"id\" = $1 OR (t0.\"done\" IS FALSE AND t0.\"title\" = $2))", q.Main.Sql);
    }

    [Fact]
    public void Limit_is_capped_by_max_rows()
    {
        Assert.Contains("LIMIT 50 ", Build("limit=5000", maxRows: 50).Main.Sql);
        Assert.Contains("LIMIT 5 ", Build("limit=5", maxRows: 50).Main.Sql);
    }

    [Fact]
    public void Count_query_has_its_own_parameters()
    {
        var q = Build("done=eq.true", count: true);

        Assert.Equal("SELECT count(*) FROM \"public\".\"todos\" t0 WHERE t0.\"done\" = $1", q.Count!.Sql);
        Assert.Equal(["true"], q.Count.Parameters);
        Assert.Equal(["true"], q.Main.Parameters);
    }

    [Fact]
    public void Single_object_returns_first_element()
    {
        Assert.StartsWith("SELECT (json_agg(_r) -> 0)::text", Build("", single: true).Main.Sql);
    }

    [Fact]
    public void Many_to_one_embed_uses_row_to_json()
    {
        var q = Build("select=id,author:profiles(username)");

        Assert.Contains(
            "(SELECT row_to_json(_e1) FROM (SELECT e1.\"username\" AS \"username\" FROM \"public\".\"profiles\" e1 " +
            "WHERE e1.\"id\" = t0.\"author_id\") _e1) AS \"author\"",
            q.Main.Sql);
    }

    [Fact]
    public void One_to_many_embed_uses_json_agg()
    {
        var q = Build("select=id,comments(body)");

        Assert.Contains(
            "(SELECT coalesce(json_agg(_e1), '[]'::json) FROM (SELECT e1.\"body\" AS \"body\" FROM \"public\".\"comments\" e1 " +
            "WHERE e1.\"todo_id\" = t0.\"id\") _e1) AS \"comments\"",
            q.Main.Sql);
    }

    [Fact]
    public void Ambiguous_embed_requires_hint()
    {
        var ex = Assert.Throws<RestException>(() => Build("select=*,profiles(*)", twoProfileFks: true));
        Assert.Equal("PI-REST-300", ex.Code);

        var q = Build("select=*,reviewer:profiles!todos_reviewer_id_fkey(*)", twoProfileFks: true);
        Assert.Contains("e1.\"id\" = t0.\"reviewer_id\"", q.Main.Sql);
    }

    [Fact]
    public void Embed_without_relationship_is_rejected()
    {
        // profiles has no FK to comments
        var ex = Assert.Throws<RestException>(() =>
            ReadQueryBuilder.Build(Schema(), Profiles,
                RequestParser.ParseRead([new("select", "*,comments(*)")]), 1000, false, false));
        Assert.Contains("Could not find a relationship", ex.Message);
    }

    [Fact]
    public void Embed_of_unknown_table_is_rejected()
    {
        Assert.Throws<RestException>(() => Build("select=*,nope(*)"));
    }

    [Fact]
    public void Embed_columns_are_validated_against_the_embedded_table()
    {
        Assert.Throws<RestException>(() => Build("select=*,author:profiles(title)"));
    }
}

using PublishIt.Rest.Query;

namespace PublishIt.UnitTests.Rest;

public class RequestParserTests
{
    private static ReadRequest Parse(string query, string? range = null)
    {
        var pairs = query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p =>
        {
            var eq = p.IndexOf('=');
            return new KeyValuePair<string, string?>(p[..eq], p[(eq + 1)..]);
        });
        return RequestParser.ParseRead(pairs, range);
    }

    [Fact]
    public void Defaults_to_select_star_without_filters()
    {
        var r = Parse("");

        Assert.Single(r.Select);
        Assert.True(r.Select[0].IsStar);
        Assert.Empty(r.Filters);
        Assert.Null(r.Limit);
        Assert.Equal(0, r.Offset);
    }

    [Fact]
    public void Parses_columns_aliases_and_embeds()
    {
        var r = Parse("select=id,name:title,author:profiles(id,username),comments(*)");

        Assert.Equal(4, r.Select.Count);
        Assert.Equal(new SelectItem("id"), r.Select[0]);
        Assert.Equal("title", r.Select[1].Name);
        Assert.Equal("name", r.Select[1].Alias);
        Assert.Equal("profiles", r.Select[2].Name);
        Assert.Equal("author", r.Select[2].Alias);
        Assert.Equal(["id", "username"], r.Select[2].Children!.Select(c => c.Name));
        Assert.True(r.Select[3].IsEmbed);
        Assert.True(r.Select[3].Children![0].IsStar);
    }

    [Fact]
    public void Parses_fk_hint_and_nested_embeds()
    {
        var r = Parse("select=*,profiles!todos_author_fkey(id,teams(name))");

        var embed = r.Select[1];
        Assert.Equal("profiles", embed.Name);
        Assert.Equal("todos_author_fkey", embed.Hint);
        Assert.Equal("teams", embed.Children![1].Name);
        Assert.True(embed.Children[1].IsEmbed);
    }

    [Theory]
    [InlineData("select=id,,title")]
    [InlineData("select=profiles(id")]
    [InlineData("select=id)")]
    [InlineData("select=:id")]
    [InlineData("select=id::text")]
    [InlineData("select=data->a")]
    [InlineData("select=title!hint")]
    [InlineData("select=x:*")]
    public void Rejects_bad_select(string query)
    {
        var ex = Assert.Throws<RestException>(() => Parse(query));
        Assert.Equal(400, ex.Status);
    }

    [Fact]
    public void Parses_simple_and_negated_filters()
    {
        var r = Parse("age=gte.18&status=not.eq.done&name=ilike.*ann*");

        Assert.Equal(new ConditionNode("age", "gte", false, "18"), r.Filters[0]);
        Assert.Equal(new ConditionNode("status", "eq", true, "done"), r.Filters[1]);
        Assert.Equal(new ConditionNode("name", "ilike", false, "*ann*"), r.Filters[2]);
    }

    [Fact]
    public void Same_column_twice_gives_two_filters()
    {
        var r = Parse("id=gt.1&id=lt.10");
        Assert.Equal(2, r.Filters.Count);
    }

    [Fact]
    public void Value_may_contain_dots()
    {
        var r = Parse("email=eq.a.b@example.com");
        Assert.Equal("a.b@example.com", ((ConditionNode)r.Filters[0]).Value);
    }

    [Fact]
    public void Parses_logic_groups_with_nesting_and_quotes()
    {
        var r = Parse("or=(a.eq.1,and(b.gt.2,c.not.is.null),d.eq.\"x,y\")");

        var or = Assert.IsType<LogicNode>(r.Filters[0]);
        Assert.True(or.IsOr);
        Assert.Equal(3, or.Children.Count);
        Assert.Equal(new ConditionNode("a", "eq", false, "1"), or.Children[0]);
        var and = Assert.IsType<LogicNode>(or.Children[1]);
        Assert.False(and.IsOr);
        Assert.Equal(new ConditionNode("c", "is", true, "null"), and.Children[1]);
        Assert.Equal(new ConditionNode("d", "eq", false, "x,y"), or.Children[2]);
    }

    [Fact]
    public void Parses_negated_logic_group()
    {
        var r = Parse("not.and=(a.eq.1,b.eq.2)");

        var group = Assert.IsType<LogicNode>(r.Filters[0]);
        Assert.True(group.Negated);
        Assert.False(group.IsOr);
    }

    [Theory]
    [InlineData("age=18")]
    [InlineData("age=foo.18")]
    [InlineData("age=")]
    [InlineData("or=a.eq.1")]
    [InlineData("or=(a.eq.1")]
    [InlineData("or=(a)")]
    [InlineData("author.name=eq.x")]
    public void Rejects_bad_filters(string query)
    {
        Assert.Throws<RestException>(() => Parse(query));
    }

    [Fact]
    public void Parses_in_lists_with_quotes()
    {
        Assert.Equal(["1", "2", "a,b", "say \"hi\""],
            RequestParser.ParseInList("(1,2,\"a,b\",\"say \\\"hi\\\"\")"));
        Assert.Empty(RequestParser.ParseInList("()"));
        Assert.Throws<RestException>(() => RequestParser.ParseInList("1,2"));
    }

    [Fact]
    public void Parses_order()
    {
        var r = Parse("order=created_at.desc.nullslast,id");

        Assert.Equal(new OrderTerm("created_at", true, false), r.Order[0]);
        Assert.Equal(new OrderTerm("id"), r.Order[1]);
    }

    [Theory]
    [InlineData("order=id.sideways")]
    [InlineData("order=id,,name")]
    [InlineData("limit=-1")]
    [InlineData("limit=abc")]
    [InlineData("offset=1.5")]
    public void Rejects_bad_order_and_paging(string query)
    {
        Assert.Throws<RestException>(() => Parse(query));
    }

    [Fact]
    public void Parses_limit_and_offset()
    {
        var r = Parse("limit=20&offset=40");
        Assert.Equal(20, r.Limit);
        Assert.Equal(40, r.Offset);
    }

    [Theory]
    [InlineData("0-9", 0, 10)]
    [InlineData("items=10-19", 10, 10)]
    [InlineData("5-5", 5, 1)]
    public void Range_header_sets_offset_and_limit(string range, int offset, int limit)
    {
        var r = Parse("", range);
        Assert.Equal(offset, r.Offset);
        Assert.Equal(limit, r.Limit);
    }

    [Fact]
    public void Open_ended_range_sets_only_offset()
    {
        var r = Parse("", "10-");
        Assert.Equal(10, r.Offset);
        Assert.Null(r.Limit);
    }

    [Theory]
    [InlineData("9-0")]
    [InlineData("abc")]
    [InlineData("-5")]
    public void Invalid_range_is_416(string range)
    {
        var ex = Assert.Throws<RestException>(() => Parse("", range));
        Assert.Equal(416, ex.Status);
    }

    [Fact]
    public void Reserved_params_are_not_filters()
    {
        var r = Parse("apikey=abc&columns=a,b&on_conflict=id");
        Assert.Empty(r.Filters);
    }
}

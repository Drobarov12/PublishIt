using System.Text.Json.Nodes;
using PublishIt.Core.Configuration;
using PublishIt.Studio;
using PublishIt.Studio.Meta;
using PublishIt.UnitTests.Storage;

namespace PublishIt.UnitTests.Studio;

public class StudioSessionsTests
{
    private static PublishItOptions Options(string password = "studio-password-1", bool enabled = true) => new()
    {
        JwtSecret = new string('s', 40), StudioEnabled = enabled, StudioUsername = "admin", StudioPassword = password,
    };

    [Fact]
    public void Credentials_are_checked_exactly()
    {
        var s = new StudioSessions(Options());
        Assert.True(s.CheckCredentials("admin", "studio-password-1"));
        Assert.False(s.CheckCredentials("admin", "studio-password-2"));
        Assert.False(s.CheckCredentials("Admin", "studio-password-1"));
        Assert.False(s.CheckCredentials(null, null));
        Assert.False(new StudioSessions(Options(enabled: false)).CheckCredentials("admin", "studio-password-1"));
    }

    [Fact]
    public void Tokens_validate_until_they_expire()
    {
        var clock = new ManualClock(DateTimeOffset.Parse("2026-12-07T10:00:00Z"));
        var s = new StudioSessions(Options(), clock);
        var (token, expiresAt) = s.Create("admin");

        Assert.Equal(clock.GetUtcNow() + StudioSessions.Lifetime, expiresAt);
        Assert.Equal("admin", s.Validate(token));
        clock.Advance(StudioSessions.Lifetime + TimeSpan.FromSeconds(1));
        Assert.Null(s.Validate(token));
    }

    [Fact]
    public void Tampered_or_foreign_tokens_are_rejected()
    {
        var s = new StudioSessions(Options());
        var (token, _) = s.Create("admin");

        Assert.Null(s.Validate(token + "x"));
        Assert.Null(s.Validate("nodot"));
        Assert.Null(s.Validate(""));
        Assert.Null(s.Validate("!!!.???"));
        // Change the signature's first character (it carries 6 full bits, so the bytes always change).
        var dot = token.IndexOf('.');
        var forged = token[..(dot + 1)] + (token[dot + 1] == 'A' ? 'B' : 'A') + token[(dot + 2)..];
        Assert.Null(s.Validate(forged));

        // A new password invalidates every existing session.
        Assert.Null(new StudioSessions(Options(password: "another-password-9")).Validate(token));
        // A disabled Studio accepts nothing.
        Assert.Null(new StudioSessions(Options(enabled: false)).Validate(token));
    }

    [Fact]
    public void Failed_logins_lock_out_an_ip_for_the_rest_of_the_minute()
    {
        var clock = new ManualClock(DateTimeOffset.Parse("2026-12-07T10:00:05Z"));
        var s = new StudioSessions(Options(), clock);
        for (var i = 0; i < StudioSessions.MaxFailedLoginsPerMinute; i++)
        {
            Assert.False(s.IsLockedOut("1.2.3.4"));
            s.RecordFailure("1.2.3.4");
        }
        Assert.True(s.IsLockedOut("1.2.3.4"));
        Assert.False(s.IsLockedOut("5.6.7.8"));

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(s.IsLockedOut("1.2.3.4"));
    }

    [Fact]
    public void Studio_is_active_only_with_credentials()
    {
        Assert.True(Options().StudioActive);
        Assert.False(new PublishItOptions { StudioEnabled = true }.StudioActive);
        Assert.False(Options(enabled: false).StudioActive);
    }
}

public class DdlTests
{
    private static JsonObject J(string json) => JsonNode.Parse(json)!.AsObject();

    [Theory]
    [InlineData("users", "\"users\"")]
    [InlineData("Weird \"Name\"", "\"Weird \"\"Name\"\"\"")]
    [InlineData("drop table x; --", "\"drop table x; --\"")]
    public void Identifiers_are_quoted(string name, string expected) => Assert.Equal(expected, Ddl.Ident(name));

    [Fact]
    public void Identifiers_are_validated()
    {
        Assert.Throws<MetaException>(() => Ddl.Ident(""));
        Assert.Throws<MetaException>(() => Ddl.Ident(new string('a', 64)));
        Assert.Throws<MetaException>(() => Ddl.Ident("a\nb"));
    }

    [Theory]
    [InlineData("text")]
    [InlineData("int8")]
    [InlineData("numeric(10,2)")]
    [InlineData("numeric(10, 2)")]
    [InlineData("varchar(200)")]
    [InlineData("double precision")]
    [InlineData("timestamp(3) with time zone")]
    [InlineData("text[]")]
    [InlineData("int4[][]")]
    [InlineData("public.my_enum")]
    public void Valid_types(string type) => Assert.Equal(type, Ddl.Type(type));

    [Theory]
    [InlineData("")]
    [InlineData("text; drop table x")]
    [InlineData("text)")]
    [InlineData("\"quoted\"")]
    [InlineData("text -- comment")]
    [InlineData("int4(1)(2)")]
    [InlineData("varchar('x')")]
    public void Invalid_types(string type) => Assert.Throws<MetaException>(() => Ddl.Type(type));

    [Fact]
    public void Literal_doubles_quotes() => Assert.Equal("'it''s'", Ddl.Literal("it's"));

    [Fact]
    public void Create_table_with_keys_identity_defaults_and_references()
    {
        var sql = Ddl.CreateTable(J("""
            {"schema":"app","name":"todos","comment":"My todos","rls_enabled":true,"realtime":true,"columns":[
              {"name":"id","type":"int8","identity":"always","primary_key":true},
              {"name":"title","type":"text","nullable":false,"unique":true},
              {"name":"owner","type":"uuid","default":"auth.uid()","references":"auth.users(id)"},
              {"name":"list_id","type":"int8","references":"lists(id)"}]}
            """));
        Assert.Equal(
            "CREATE TABLE \"app\".\"todos\" (\"id\" int8 GENERATED ALWAYS AS IDENTITY NOT NULL, \"title\" text NOT NULL UNIQUE, " +
            "\"owner\" uuid DEFAULT auth.uid() REFERENCES \"auth\".\"users\" (\"id\"), " +
            "\"list_id\" int8 REFERENCES \"public\".\"lists\" (\"id\"), PRIMARY KEY (\"id\"))", sql[0]);
        Assert.Equal("COMMENT ON TABLE \"app\".\"todos\" IS 'My todos'", sql[1]);
        Assert.Equal("ALTER TABLE \"app\".\"todos\" ENABLE ROW LEVEL SECURITY", sql[2]);
        Assert.Equal("ALTER PUBLICATION publishit_realtime ADD TABLE \"app\".\"todos\"", sql[3]);
    }

    [Fact]
    public void Alter_table_renames_last_and_only_touches_the_publication_on_change()
    {
        var sql = Ddl.AlterTable("public", "a", J("""{"name":"b","rls_forced":true,"realtime":true,"replica_identity":"full","comment":null}"""),
            inPublication: false);
        Assert.Equal(
        [
            "ALTER TABLE \"public\".\"a\" FORCE ROW LEVEL SECURITY",
            "ALTER TABLE \"public\".\"a\" REPLICA IDENTITY FULL",
            "ALTER PUBLICATION publishit_realtime ADD TABLE \"public\".\"a\"",
            "COMMENT ON TABLE \"public\".\"a\" IS NULL",
            "ALTER TABLE \"public\".\"a\" RENAME TO \"b\"",
        ], sql);

        Assert.Empty(Ddl.AlterTable("public", "a", J("""{"realtime":true}"""), inPublication: true));
        Assert.Throws<MetaException>(() => Ddl.AlterTable("public", "a", J("""{"replica_identity":"weird"}"""), false));
        Assert.Throws<MetaException>(() => Ddl.AlterTable("public", "a", J("""{"rls_enabled":"yes"}"""), false));
    }

    [Fact]
    public void Alter_column()
    {
        var sql = Ddl.AlterColumn("public", "t", "c", J("""{"type":"int8","nullable":false,"default":null,"name":"d"}"""));
        Assert.Equal(
        [
            "ALTER TABLE \"public\".\"t\" ALTER COLUMN \"c\" TYPE int8 USING \"c\"::int8",
            "ALTER TABLE \"public\".\"t\" ALTER COLUMN \"c\" SET NOT NULL",
            "ALTER TABLE \"public\".\"t\" ALTER COLUMN \"c\" DROP DEFAULT",
            "ALTER TABLE \"public\".\"t\" RENAME COLUMN \"c\" TO \"d\"",
        ], sql);
        Assert.Equal("ALTER TABLE \"public\".\"t\" ALTER COLUMN \"c\" SET DEFAULT now()",
            Ddl.AlterColumn("public", "t", "c", J("""{"default":"now()"}"""))[0]);
    }

    [Fact]
    public void Add_and_drop()
    {
        Assert.Equal("ALTER TABLE \"public\".\"t\" ADD COLUMN \"id\" uuid DEFAULT gen_random_uuid() PRIMARY KEY",
            Ddl.AddColumn("public", "t", J("""{"name":"id","type":"uuid","default":"gen_random_uuid()","primary_key":true}"""))[0]);
        Assert.Equal("DROP TABLE \"public\".\"t\" CASCADE", Ddl.DropTable("public", "t", cascade: true));
        Assert.Equal("ALTER TABLE \"public\".\"t\" DROP COLUMN \"c\"", Ddl.DropColumn("public", "t", "c", cascade: false));
    }

    [Fact]
    public void Policies()
    {
        Assert.Equal(
            "CREATE POLICY \"own\" ON \"public\".\"t\" AS PERMISSIVE FOR UPDATE TO \"authenticated\" " +
            "USING (owner = auth.uid()) WITH CHECK (owner = auth.uid())",
            Ddl.CreatePolicy(J("""{"table":"t","name":"own","command":"update","roles":["authenticated"],"using":"owner = auth.uid()","check":"owner = auth.uid()"}""")));
        Assert.Equal(
            "CREATE POLICY \"p\" ON \"public\".\"t\" AS RESTRICTIVE FOR ALL TO PUBLIC USING (true)",
            Ddl.CreatePolicy(J("""{"table":"t","name":"p","permissive":false,"roles":["public"],"using":"true"}""")));
        Assert.Throws<MetaException>(() => Ddl.CreatePolicy(J("""{"table":"t","name":"p","command":"TRUNCATE"}""")));
        Assert.Throws<MetaException>(() => Ddl.CreatePolicy(J("""{"table":"t","name":"p","command":"SELECT","check":"true"}""")));

        Assert.Equal(
        [
            "ALTER POLICY \"p\" ON \"public\".\"t\" TO \"anon\", \"authenticated\" USING (true)",
            "ALTER POLICY \"p\" ON \"public\".\"t\" RENAME TO \"q\"",
        ], Ddl.AlterPolicy("public", "t", "p", J("""{"roles":["anon","authenticated"],"using":"true","name":"q"}""")));
        Assert.Equal("DROP POLICY \"p\" ON \"public\".\"t\"", Ddl.DropPolicy("public", "t", "p"));
    }
}

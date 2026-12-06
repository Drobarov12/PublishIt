using PublishIt.Database;

namespace PublishIt.UnitTests;

public class MigrationTests
{
    [Fact]
    public void Migrations_are_embedded_in_order()
    {
        var names = EmbeddedMigrations.All.Select(m => m.Name).ToList();

        Assert.NotEmpty(names);
        Assert.Equal("0001_extensions", names[0]);
        Assert.Equal(names.OrderBy(n => n, StringComparer.Ordinal), names);
        Assert.Equal(names.Count, names.Distinct().Count());
    }

    [Fact]
    public void Migration_names_follow_the_NNNN_name_convention()
    {
        foreach (var m in EmbeddedMigrations.All)
            Assert.Matches(@"^\d{4}_[a-z0-9_]+$", m.Name);
    }

    [Fact]
    public void Checksum_ignores_line_ending_style()
    {
        var lf = EmbeddedMigrations.Normalize("SELECT 1;\nSELECT 2;\n");
        var crlf = EmbeddedMigrations.Normalize("SELECT 1;\r\nSELECT 2;\r\n");

        Assert.Equal(EmbeddedMigrations.Checksum(lf), EmbeddedMigrations.Checksum(crlf));
    }

    [Fact]
    public void Embedded_sql_has_no_carriage_returns()
    {
        Assert.All(EmbeddedMigrations.All, m => Assert.DoesNotContain('\r', m.Sql));
    }
}

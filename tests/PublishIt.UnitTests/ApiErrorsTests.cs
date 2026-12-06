using Npgsql;
using PublishIt.Core.Http;

namespace PublishIt.UnitTests;

public class ApiErrorsTests
{
    private static PostgresException Pg(string sqlState) =>
        new("message text", "ERROR", "ERROR", sqlState);

    [Theory]
    [InlineData("23505", 409)] // unique violation
    [InlineData("23503", 409)] // foreign key violation
    [InlineData("23502", 400)] // not null violation
    [InlineData("22P02", 400)] // invalid text representation
    [InlineData("42P01", 404)] // undefined table
    [InlineData("42703", 400)] // undefined column
    [InlineData("P0001", 400)] // raise exception
    [InlineData("57014", 504)] // statement timeout
    [InlineData("53300", 503)] // too many connections
    [InlineData("XX000", 500)] // internal error
    public void Maps_sqlstate_to_http_status(string sqlState, int expected)
    {
        var (status, error) = ApiErrors.FromPostgres(Pg(sqlState));

        Assert.Equal(expected, status);
        Assert.Equal(sqlState, error.Code);
        Assert.Equal("message text", error.Message);
    }

    [Fact]
    public void Insufficient_privilege_is_401_for_anon_and_403_otherwise()
    {
        Assert.Equal(401, ApiErrors.FromPostgres(Pg("42501"), "anon").Status);
        Assert.Equal(403, ApiErrors.FromPostgres(Pg("42501"), "authenticated").Status);
    }
}

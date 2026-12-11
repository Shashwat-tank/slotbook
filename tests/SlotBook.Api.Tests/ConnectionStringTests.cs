using SlotBook.Api.Infrastructure;

namespace SlotBook.Api.Tests;

public class ConnectionStringTests
{
    [Fact]
    public void Converts_postgres_urls()
    {
        var cs = ConnectionStrings.Normalize("postgresql://bob:p%40ss@db.example.com/shop?sslmode=require");
        Assert.Contains("Host=db.example.com", cs);
        Assert.Contains("Database=shop", cs);
        Assert.Contains("Username=bob", cs);
        Assert.Contains("Password=p@ss", cs);
        Assert.Contains("SSL Mode=Require", cs);
    }

    [Fact]
    public void Leaves_npgsql_strings_alone()
    {
        const string cs = "Host=localhost;Database=x";
        Assert.Equal(cs, ConnectionStrings.Normalize(cs));
    }
}

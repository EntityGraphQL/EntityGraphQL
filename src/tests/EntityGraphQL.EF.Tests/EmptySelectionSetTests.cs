using System.Text.Json;
using EntityGraphQL.Schema;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EntityGraphQL.EF.Tests;

// an empty selection set ({}, allowed since the September 2026 GraphQL spec) or one whose fields are all skipped is an
// object with no fields - over EF (sqlite throws if untranslatable) and beside service fields on the two-pass path
public class EmptySelectionSetTests
{
    [Theory]
    [InlineData("{ movies {} }", "{\"movies\":[{}]}")]
    [InlineData("{ movies { name director {} actors {} } }", "{\"movies\":[{\"name\":\"A New Hope\",\"director\":{},\"actors\":[{},{}]}]}")]
    [InlineData("{ movies { name @skip(if: true) director { name @skip(if: true) } } }", "{\"movies\":[{\"director\":{}}]}")]
    [InlineData("{ movies { director {} actors {} config { type } } }", "{\"movies\":[{\"director\":{},\"actors\":[{},{}],\"config\":{\"type\":\"Something\"}}]}")]
    public void EmptySelectionSetOverEf(string query, string expected)
    {
        var schema = SchemaBuilder.FromObject<TestDbContext>();
        schema.AddType<ProjectConfig>("Config").AddAllFields();
        schema.Type<Movie>().AddField("config", "Config").Resolve<ConfigService>((m, srv) => srv.Get(m.Id));

        using var factory = new TestDbContextFactory();
        var data = factory.CreateContext();
        data.Movies.Add(
            new Movie("A New Hope")
            {
                Id = 10,
                Director = new Director("George Lucas"),
                Actors = [new("Alec Guinness") { Id = 1 }, new("Mark Hamill") { Id = 2 }],
            }
        );
        data.SaveChanges();
        var services = new ServiceCollection().AddSingleton(new ConfigService()).BuildServiceProvider();

        var result = schema.ExecuteRequestWithContext(new QueryRequest { Query = query }, data, services, null);

        Assert.True(result.Errors == null, result.Errors == null ? "" : string.Join(" | ", result.Errors.Select(e => e.Message)));
        Assert.Equal(expected, JsonSerializer.Serialize(result.Data, new JsonSerializerOptions { IncludeFields = true }));
    }
}

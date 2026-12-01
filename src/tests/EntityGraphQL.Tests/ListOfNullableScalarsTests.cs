using System;
using System.Collections.Generic;
using System.Linq;
using EntityGraphQL.Schema;
using Xunit;

namespace EntityGraphQL.Tests;

/// <summary>
/// A list of a nullable value type (List&lt;double?&gt;, int?[]) is a list of its scalar with nullable items
/// </summary>
public class ListOfNullableScalarsTests
{
    private class Row
    {
        public List<double?> Values { get; set; } = [];
        public int?[] Counts { get; set; } = [];
        public IEnumerable<Guid?> Ids { get; set; } = [];
        public string?[] Labels { get; set; } = [];
        public string[] Names { get; set; } = [];
    }

    private class RowContext
    {
        public List<Row> Rows { get; set; } = [];
    }

    [Fact]
    public void A_list_of_a_nullable_value_type_is_a_list_of_its_scalar()
    {
        var schema = SchemaBuilder.FromObject<RowContext>();

        var row = schema.Type<Row>();
        Assert.Equal("Float", row.GetField("values", null).ReturnType.SchemaType.Name);
        Assert.Equal("Int", row.GetField("counts", null).ReturnType.SchemaType.Name);
        Assert.Equal("ID", row.GetField("ids", null).ReturnType.SchemaType.Name);

        var sdl = schema.ToGraphQLSchemaString();
        Assert.Contains("values: [Float]!", sdl);
        Assert.Contains("counts: [Int]!", sdl);
        Assert.Contains("ids: [ID]!", sdl);
        Assert.Contains("labels: [String]!", sdl);
        Assert.Contains("names: [String!]!", sdl);
    }

    [Fact]
    public void A_list_of_a_nullable_value_type_returns_its_nulls()
    {
        var schema = new SchemaProvider<RowContext>();
        schema.AddType<Row>("Row", null).AddAllFields();
        schema.Query().AddField("rows", ctx => ctx.Rows, null);

        var context = new RowContext { Rows = [new Row { Values = [1.5, null], Counts = [null, 2] }] };
        var result = schema.ExecuteRequestWithContext(new QueryRequest { Query = "{ rows { values counts } }" }, context, null, null);

        Assert.Null(result.Errors);
        dynamic rows = result.Data!["rows"]!;
        var first = Enumerable.First(rows);
        Assert.Equal(new double?[] { 1.5, null }, (IEnumerable<double?>)first.values);
        Assert.Equal(new int?[] { null, 2 }, (IEnumerable<int?>)first.counts);
    }
}

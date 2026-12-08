using System;
using System.Collections.Generic;
using System.Linq;
using EntityGraphQL.Compiler;
using EntityGraphQL.Schema;
using EntityGraphQL.Schema.Directives;
using EntityGraphQL.Schema.FieldExtensions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EntityGraphQL.Tests;

/// <summary>
/// Tests for behaviors added/clarified in the September 2026 GraphQL specification, and older spec rules found
/// missing while checking it
/// </summary>
public class GraphQLSpec2026Tests
{
    private static QueryResult Run(string query, SchemaProvider<TestDataContext>? schema = null)
    {
        schema ??= SchemaBuilder.FromObject<TestDataContext>();
        var context = new TestDataContext().FillWithTestData();
        context.Projects.First().Owner = context.People.First();
        return schema.ExecuteRequestWithContext(new QueryRequest { Query = query }, context, null, null);
    }

    private static string Errors(QueryResult result) => result.Errors == null ? "" : string.Join(" | ", result.Errors.Select(e => e.Message));

    private static string Json(QueryResult result) => System.Text.Json.JsonSerializer.Serialize(result.Data, new System.Text.Json.JsonSerializerOptions { IncludeFields = true });

    [Theory]
    [InlineData("{ people {} }", "{\"people\":[{}]}")]
    [InlineData("{ people { id manager {} } }", "{\"people\":[{\"id\":99,\"manager\":null}]}")]
    [InlineData("{ projects { id owner {} } }", "{\"projects\":[{\"id\":55,\"owner\":{}}]}")]
    [InlineData("{ projects { tasks {} } }", "{\"projects\":[{\"tasks\":[{},{},{},{}]}]}")]
    [InlineData("{ person(id: 99) {} }", "{\"person\":{}}")]
    [InlineData("{ people { ... on Person {} } }", "{\"people\":[{}]}")]
    [InlineData("{ people { ...F } } fragment F on Person {}", "{\"people\":[{}]}")]
    // every field skipped is an empty selection too - it returned the whole Person object
    [InlineData("{ people { id @skip(if: true) } }", "{\"people\":[{}]}")]
    [InlineData("{ projects { owner { id @skip(if: true) } } }", "{\"projects\":[{\"owner\":{}}]}")]
    public void EmptySelectionSet_IsAllowed(string query, string expected)
    {
        var result = Run(query);
        Assert.True(result.Errors == null, Errors(result));
        Assert.Equal(expected, Json(result));
    }

    [Theory]
    [InlineData("offset", "{ people {} }", "{\"people\":{}}")]
    [InlineData("offset", "{ people { items {} } }", "{\"people\":{\"items\":[{}]}}")]
    [InlineData("connection", "{ people {} }", "{\"people\":{}}")]
    [InlineData("connection", "{ people { edges { node {} } } }", "{\"people\":{\"edges\":[{\"node\":{}}]}}")]
    public void EmptySelectionSet_WithPaging(string paging, string query, string expected)
    {
        var schema = SchemaBuilder.FromObject<TestDataContext>();
        var field = schema.Query().ReplaceField("people", c => c.People, "People");
        if (paging == "offset")
            field.UseOffsetPaging();
        else
            field.UseConnectionPaging();
        var result = Run(query, schema);
        Assert.True(result.Errors == null, Errors(result));
        Assert.Equal(expected, Json(result));
    }

    [Theory]
    [InlineData("{ projects { config {} } }", "{\"projects\":[{\"config\":{}}]}")]
    [InlineData("{ projects { config { type @skip(if: true) } } }", "{\"projects\":[{\"config\":{}}]}")]
    [InlineData("{ configs {} }", "{\"configs\":[{},{}]}")]
    [InlineData("{ projects { id config {} owner {} } }", "{\"projects\":[{\"id\":55,\"config\":{},\"owner\":{}}]}")]
    public void EmptySelectionSet_OnServiceFields(string query, string expected)
    {
        var schema = SchemaBuilder.FromObject<TestDataContext>();
        schema.AddType<ProjectConfig>("ProjectConfig", "Config").AddAllFields();
        schema.Type<Project>().AddField("config", "Config").Resolve<ServiceFieldTests.ConfigService>((p, srv) => srv.Get(p.Id));
        schema.Query().AddField("configs", "Configs").Resolve<ServiceFieldTests.ConfigService>((db, srv) => new List<ProjectConfig> { srv.Get(1), srv.Get(2) });
        var services = new ServiceCollection().AddSingleton(new ServiceFieldTests.ConfigService()).BuildServiceProvider();
        var context = new TestDataContext().FillWithTestData();
        context.Projects.First().Owner = context.People.First();

        var result = schema.ExecuteRequestWithContext(new QueryRequest { Query = query }, context, services, null);

        Assert.True(result.Errors == null, Errors(result));
        Assert.Equal(expected, Json(result));
    }

    [Theory]
    [InlineData("{ characters {} }")]
    [InlineData("{ characters { ... on Human {} } }")]
    [InlineData("{ characters { ... on Human { name @skip(if: true) } } }")]
    public void EmptySelectionSet_OnUnion(string query)
    {
        var schema = SchemaBuilder.FromObject<StarWarsUnionTest.StarWarsContext>();
        schema.Type<StarWarsUnionTest.Character>().AddAllPossibleTypes();
        var context = new StarWarsUnionTest.StarWarsContext { Characters = [new StarWarsUnionTest.Human { Id = 1, Name = "Luke" }, new StarWarsUnionTest.Droid { Id = 2, Name = "R2" }] };

        var result = schema.ExecuteRequestWithContext(new QueryRequest { Query = query }, context, null, null);

        Assert.True(result.Errors == null, Errors(result));
        Assert.Equal("{\"characters\":[{},{}]}", Json(result));
    }

    [Theory]
    [InlineData("{ people { id {} } }")]
    [InlineData("{ people { id { x } } }")]
    [InlineData("{ people { gender {} } }")]
    public void SelectionSetOnLeafField_IsError(string query)
    {
        var result = Run(query);
        Assert.NotNull(result.Errors);
        Assert.Contains("is a leaf field and can not have a selection set", Errors(result));
    }

    [Fact]
    public void MissingSelectionSetOnObjectField_IsStillError()
    {
        var result = Run("{ people }");
        Assert.Contains("requires a selection set", Errors(result));
    }

    private class OldDirective : Directives.DirectiveProcessor<OldDirective.Args>
    {
        public override string Name => "old";
        public override string Description => "An old directive";
        public override List<Directives.ExecutableDirectiveLocation> Location => [Directives.ExecutableDirectiveLocation.Field];
        public override string? DeprecationReason => "Use @new";

        public class Args
        {
            public int? Level { get; set; }

            [Obsolete("Not used")]
            public int? Unused { get; set; }
        }
    }

    private static SchemaProvider<TestDataContext> SchemaWithOldDirective()
    {
        var schema = SchemaBuilder.FromObject<TestDataContext>();
        schema.AddDirective(new OldDirective());
        return schema;
    }

    [Fact]
    public void Introspection_DeprecatedDirective_HiddenByDefault_VisibleWithIncludeDeprecated()
    {
        var schema = SchemaWithOldDirective();
        var hidden = Run("{ __schema { directives { name } } }", schema);
        Assert.True(hidden.Errors == null, Errors(hidden));
        Assert.DoesNotContain("\"old\"", Json(hidden));

        var shown = Run("{ __schema { directives(includeDeprecated: true) { name isDeprecated deprecationReason } } }", schema);
        Assert.True(shown.Errors == null, Errors(shown));
        Assert.Contains("{\"name\":\"old\",\"isDeprecated\":true,\"deprecationReason\":\"Use @new\"}", Json(shown));
        Assert.Contains("{\"name\":\"skip\",\"isDeprecated\":false,\"deprecationReason\":null}", Json(shown));
    }

    [Fact]
    public void Introspection_DeprecatedDirectiveArgument_HiddenByDefault()
    {
        var result = Run("{ __schema { directives(includeDeprecated: true) { name args { name } all: args(includeDeprecated: true) { name isDeprecated } } } }", SchemaWithOldDirective());
        Assert.True(result.Errors == null, Errors(result));
        Assert.Contains("{\"name\":\"old\",\"args\":[{\"name\":\"level\"}],\"all\":[{\"name\":\"level\",\"isDeprecated\":false},{\"name\":\"unused\",\"isDeprecated\":true}]}", Json(result));
    }

    [Fact]
    public void Sdl_DeprecatedDirective_IsAnnotated()
    {
        var sdl = SchemaWithOldDirective().ToGraphQLSchemaString();
        Assert.Contains("directive @old(level: Int, unused: Int @deprecated(reason: \"Not used\")) @deprecated(reason: \"Use @new\") on FIELD", sdl);
    }

    private class RepeatDirective : Directives.DirectiveProcessor<RepeatDirective.Args>
    {
        public override string Name => "repeat";
        public override string Description => "A repeatable directive";
        public override List<Directives.ExecutableDirectiveLocation> Location => [Directives.ExecutableDirectiveLocation.Field];
        public override bool IsRepeatable => true;
        public override string? DeprecationReason => "Say \"no\" \\ to\nrepeats";

        public class Args
        {
            public int? Times { get; set; }
        }
    }

    [Fact]
    public void Sdl_RepeatableDirective_IsAnnotatedAfterDirectives()
    {
        var schema = SchemaBuilder.FromObject<TestDataContext>();
        schema.AddDirective(new RepeatDirective());
        var sdl = schema.ToGraphQLSchemaString();
        // DirectiveDefinition: directive @Name ArgumentsDefinition? Directives? repeatable? on DirectiveLocations
        Assert.Contains("directive @repeat(times: Int) @deprecated(reason: \"Say \\\"no\\\" \\\\ to\\nrepeats\") repeatable on FIELD", sdl);

        var result = Run("{ people @repeat(times: 1) @repeat(times: 2) { id } }", schema);
        Assert.True(result.Errors == null, Errors(result));
    }

    [Fact]
    public void Sdl_DeprecationReason_IsEscaped()
    {
        var schema = SchemaBuilder.FromObject<TestDataContext>();
        schema.Type<Person>().GetField("name", null).Deprecate("Use \"fullName\"\ninstead");
        var sdl = schema.ToGraphQLSchemaString();
        Assert.Contains("@deprecated(reason: \"Use \\\"fullName\\\"\\ninstead\")", sdl);
    }

    [Fact]
    public void DeprecatedDirective_StillWorks()
    {
        var result = Run("{ people @old(level: 1) { id } }", SchemaWithOldDirective());
        Assert.True(result.Errors == null, Errors(result));
    }

    [Fact]
    public void Introspection_TypeKindAndDirectiveLocation_AreEnumTypes()
    {
        var result = Run(
            """
            {
              kind: __type(name: "__TypeKind") { kind enumValues { name } }
              location: __type(name: "__DirectiveLocation") { kind enumValues { name } }
              type: __type(name: "__Type") { fields { name type { kind name ofType { kind name } } } }
              directive: __type(name: "__Directive") { fields { name type { kind ofType { kind ofType { kind ofType { name } } } } } }
              __schema { directives { name locations } }
            }
            """
        );
        Assert.True(result.Errors == null, Errors(result));
        var json = Json(result);
        Assert.Contains(
            "\"kind\":{\"kind\":\"ENUM\",\"enumValues\":[{\"name\":\"SCALAR\"},{\"name\":\"OBJECT\"},{\"name\":\"INTERFACE\"},{\"name\":\"UNION\"},{\"name\":\"ENUM\"},{\"name\":\"INPUT_OBJECT\"},{\"name\":\"LIST\"},{\"name\":\"NON_NULL\"}]}",
            json
        );
        Assert.Contains("{\"name\":\"DIRECTIVE_DEFINITION\"}", json);
        // kind: __TypeKind!, locations: [__DirectiveLocation!]!
        Assert.Contains("{\"name\":\"kind\",\"type\":{\"kind\":\"NON_NULL\",\"name\":null,\"ofType\":{\"kind\":\"ENUM\",\"name\":\"__TypeKind\"}}}", json);
        Assert.Contains(
            "{\"name\":\"locations\",\"type\":{\"kind\":\"NON_NULL\",\"ofType\":{\"kind\":\"LIST\",\"ofType\":{\"kind\":\"NON_NULL\",\"ofType\":{\"name\":\"__DirectiveLocation\"}}}}}",
            json
        );
        // the values themselves are unchanged
        Assert.Contains("{\"name\":\"skip\",\"locations\":[\"FIELD\",\"FRAGMENT_SPREAD\",\"INLINE_FRAGMENT\"]}", json);
    }

    [Fact]
    public void Sdl_DoesNotIncludeIntrospectionEnums()
    {
        var sdl = SchemaBuilder.FromObject<TestDataContext>().ToGraphQLSchemaString();
        Assert.DoesNotContain("__TypeKind", sdl);
        Assert.DoesNotContain("__DirectiveLocation", sdl);
    }

    [GraphQLOneOf]
    private class First
    {
        public Second? Second { get; set; }
    }

    private class Second
    {
        [GraphQLNotNull]
        public First First { get; set; } = null!;
    }

    private class CycleA
    {
        [GraphQLNotNull]
        public CycleB B { get; set; } = null!;
    }

    private class CycleB
    {
        [GraphQLNotNull]
        public CycleA A { get; set; } = null!;
    }

    private class NullableCycleA
    {
        [GraphQLNotNull]
        public NullableCycleB B { get; set; } = null!;
    }

    private class NullableCycleB
    {
        public NullableCycleA? A { get; set; }
    }

    private class ListCycle
    {
        [GraphQLNotNull]
        public List<ListCycle> Children { get; set; } = [];
    }

    [GraphQLOneOf]
    private class OneOfWithExit
    {
        public OneOfWithExit? Nested { get; set; }
        public int? Value { get; set; }
    }

    [Fact]
    public void InputObject_OneOfWithUnbreakableCycle_IsSchemaError()
    {
        // First @oneOf { second: Second } and Second { first: First! } - no finite value exists
        var schema = SchemaBuilder.FromObject<TestDataContext>();
        schema.AddInputType<First>("First", "").AddAllFields();
        var ex = Assert.Throws<EntityGraphQLSchemaException>(schema.Validate);
        Assert.Contains("can never be given a value", ex.Message);
    }

    [Fact]
    public void InputObject_NonNullCycle_IsSchemaError()
    {
        var schema = SchemaBuilder.FromObject<TestDataContext>();
        schema.AddInputType<CycleA>("CycleA", "").AddAllFields();
        var ex = Assert.Throws<EntityGraphQLSchemaException>(schema.Validate);
        Assert.Contains("can never be given a value", ex.Message);
    }

    [Fact]
    public void InputObject_BreakableCycles_AreAllowed()
    {
        var schema = SchemaBuilder.FromObject<TestDataContext>();
        schema.AddInputType<NullableCycleA>("NullableCycleA", "").AddAllFields();
        schema.AddInputType<ListCycle>("ListCycle", "").AddAllFields();
        schema.AddInputType<OneOfWithExit>("OneOfWithExit", "").AddAllFields();
        schema.Validate();
    }

    private static QueryResult Echo(string literal)
    {
        var schema = SchemaBuilder.FromObject<TestDataContext>();
        schema.Query().AddField("echo", new { s = "" }, (db, a) => a.s, "Returns s");
        return Run($"{{ echo(s: \"{literal}\") }}", schema);
    }

    [Theory]
    [InlineData("\\uD83D\\uDE00")]
    [InlineData("\\u{1F600}")]
    public void UnicodeEscape_SurrogatePairAndCodePoint_AreParsed(string literal)
    {
        var result = Echo(literal);
        Assert.True(result.Errors == null, Errors(result));
        Assert.Equal("\U0001F600", result.Data!["echo"]);
    }

    [Theory]
    [InlineData("\\uD83D", "leading surrogate must be followed")]
    [InlineData("\\uD83Dx", "leading surrogate must be followed")]
    [InlineData("\\uD83D\\u0041", "leading surrogate must be followed")]
    [InlineData("\\uDE00", "trailing surrogate must follow")]
    [InlineData("\\uD83D\\u{DE00}", "a surrogate pair must be two fixed-width escapes")]
    public void UnicodeEscape_LoneSurrogate_IsError(string literal, string message)
    {
        var result = Echo(literal);
        Assert.Contains(message, Errors(result));
    }
}

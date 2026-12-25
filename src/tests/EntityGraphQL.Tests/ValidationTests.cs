using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using EntityGraphQL.Schema;
using EntityGraphQL.Schema.FieldExtensions;
using EntityGraphQL.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EntityGraphQL.Tests;

public class ValidationTests
{
    [Fact]
    public void TestValidationAttributesOnMutationArgs()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.AddMutationsFrom<ValidationTestsMutations>(new SchemaBuilderOptions { AutoCreateInputTypes = true });
        var gql = new QueryRequest
        {
            Query =
                @"mutation Mutate {
                addMovie(price: 150 rating: ""this is too long"", cast: [{ actor: """" character: ""Barney"" }]) {
                    id
                }
            }",
        };

        var testContext = new ValidationTestsContext();
        var results = schema.ExecuteRequestWithContext(gql, testContext, null, null);
        Assert.NotNull(results.Errors);
        Assert.Equal(7, results.Errors.Count);
        Assert.Contains("Field 'addMovie' - Title is required", results.Errors.Select(e => e.Message));
        Assert.Contains("Field 'addMovie' - Date is required", results.Errors.Select(e => e.Message));
        Assert.Contains("Field 'addMovie' - Genre must be specified", results.Errors.Select(e => e.Message));
        Assert.Contains("Field 'addMovie' - Price must be between $1 and $100", results.Errors.Select(e => e.Message));
        Assert.Contains("Field 'addMovie' - Rating must be less than 5 characters", results.Errors.Select(e => e.Message));
        Assert.Contains("Field 'addMovie' - Actor is required", results.Errors.Select(e => e.Message));
        Assert.Contains("Field 'addMovie' - Character must be less than 5 characters", results.Errors.Select(e => e.Message));
    }

    [Fact]
    public void TestValidationAttributesOnMutationArgsInline()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.AddMutationsFrom<ValidationTestsMutations>(new SchemaBuilderOptions { AutoCreateInputTypes = true });
        var gql = new QueryRequest
        {
            Query =
                @"mutation Mutate {
                addMovieInline(price: 150 rating: ""this is too long"") {
                    id
                }
            }",
        };

        var testContext = new ValidationTestsContext();
        var results = schema.ExecuteRequestWithContext(gql, testContext, null, null);
        Assert.NotNull(results.Errors);
        Assert.Equal(3, results.Errors.Count);
        Assert.Equal("Field 'addMovieInline' - Title is required", results.Errors[0].Message);
        Assert.Equal("Field 'addMovieInline' - Price must be between $1 and $100", results.Errors[1].Message);
        Assert.Equal("Field 'addMovieInline' - Rating must be less than 5 characters", results.Errors[2].Message);
    }

    [Fact]
    public void TestValidationAttributesOnNestedMutationArgs()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.AddMutationsFrom<ValidationTestsMutations>(new SchemaBuilderOptions { AutoCreateInputTypes = true });
        var gql = new QueryRequest
        {
            Query =
                @"mutation Mutate {
                addMovie(title: ""movie name"" releaseDate: ""2020-01-01"" genre: ""Comedy"" price: 99 rating: ""short"", cast: [{ actor: """" character: ""Barney"" }]) {
                    id
                }
            }",
        };

        var testContext = new ValidationTestsContext();
        var results = schema.ExecuteRequestWithContext(gql, testContext, null, null);
        Assert.NotNull(results.Errors);
        Assert.Equal(2, results.Errors.Count);
        Assert.Equal("Field 'addMovie' - Actor is required", results.Errors[0].Message);
        Assert.Equal("Field 'addMovie' - Character must be less than 5 characters", results.Errors[1].Message);
    }

    [Fact]
    public void TestCustomValidationOnMutationArgs()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.Mutation().Add(AddPerson).AddValidator<PersonValidator>();
        var gql = new QueryRequest
        {
            Query =
                @"mutation Mutate {
                addPerson(name: ""Luke"")
            }",
        };

        var testContext = new ValidationTestsContext();
        var results = schema.ExecuteRequestWithContext(gql, testContext, null, null);
        Assert.NotNull(results.Errors);
        Assert.Single(results.Errors);
        Assert.Equal("Field 'addPerson' - Name can't be Luke", results.Errors[0].Message);
    }

    [Fact]
    public void TestTrulyAsyncValidatorOnMutation_ErrorsAreObserved()
    {
        // a validator with real async work (awaits before adding its error) - previously the returned Task
        // was discarded so the error raced the request and was lost
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.Mutation().Add(AddPerson).AddValidator<TrulyAsyncValidator>();
        var gql = new QueryRequest { Query = @"mutation Mutate { addPerson(name: ""Anyone"") }" };

        var results = schema.ExecuteRequestWithContext(gql, new ValidationTestsContext(), null, null);
        Assert.NotNull(results.Errors);
        Assert.Contains(results.Errors, e => e.Message.Contains("Async validation failed"));
    }

    [Fact]
    public void TestGraphQLValidatorWithInlineArgs()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();

        schema.AddMutationsFrom<ValidationTestsMutations>(new SchemaBuilderOptions() { AutoCreateInputTypes = true });

        var gql = new QueryRequest
        {
            Query =
                @"mutation Mutate($arg: CastMemberArg) {
                updateCastMemberWithGraphQLValidator(arg: $arg)
            }",
            Variables = new QueryVariables() { { "arg", new { Actor = "Neil", Character = "Barn" } } },
        };

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddSingleton<IGraphQLValidator, GraphQLValidator>();
        var testContext = new ValidationTestsContext();
        var results = schema.ExecuteRequestWithContext(gql, testContext, serviceCollection.BuildServiceProvider(), null);
        Assert.NotNull(results.Errors);
        Assert.Single(results.Errors);
        Assert.Equal("Test Error", results.Errors[0].Message);
    }

    [Fact]
    public void TestErrorContainsAliasPath_WithGraphQLValidator()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();

        schema.AddMutationsFrom<ValidationTestsMutations>(new SchemaBuilderOptions() { AutoCreateInputTypes = true });

        var gql = new QueryRequest
        {
            Query =
                @"mutation Mutate($arg: CastMemberArg) {
                a: updateCastMemberWithGraphQLValidator(arg: $arg)
                b: updateCastMemberWithGraphQLValidator(arg: $arg)
            }",
            Variables = new QueryVariables() { { "arg", new { Actor = "Neil", Character = "Barn" } } },
        };

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddTransient<IGraphQLValidator, GraphQLValidator>();
        var testContext = new ValidationTestsContext();
        var results = schema.ExecuteRequestWithContext(gql, testContext, serviceCollection.BuildServiceProvider(), null);
        Assert.NotNull(results.Errors);
        Assert.Equal(2, results.Errors.Count);
        Assert.Equal("Test Error", results.Errors[0].Message);
        var paths = results.Errors.Where(e => e.Path != null).SelectMany(e => e.Path!);
        Assert.Equal(2, paths.Count());
        Assert.Contains("a", paths);
        Assert.Contains("b", paths);
    }

    [Fact]
    public void TestCustomValidationDelegateOnMutation()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema
            .Mutation()
            .Add(AddPerson)
            .AddValidator(context =>
            {
                if (context.Arguments is PersonArgs args)
                {
                    if (args.Name == "Luke")
                        context.AddError("Name can't be Luke");
                }
            });
        var gql = new QueryRequest
        {
            Query =
                @"mutation Mutate {
                addPerson(name: ""Luke"")
            }",
        };

        var testContext = new ValidationTestsContext();
        var results = schema.ExecuteRequestWithContext(gql, testContext, null, null);
        Assert.NotNull(results.Errors);
        Assert.Single(results.Errors);
        Assert.Equal("Field 'addPerson' - Name can't be Luke", results.Errors[0].Message);
    }

    [Fact]
    public void TestCustomValidationAttributeOnMutationMethod()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.Mutation().AddFrom<ValidationTestsMutations>();
        var gql = new QueryRequest
        {
            Query =
                @"mutation Mutate {
                addPersonValidatorAttribute(name: ""Luke"")
            }",
        };

        var testContext = new ValidationTestsContext();
        var results = schema.ExecuteRequestWithContext(gql, testContext, null, null);
        Assert.NotNull(results.Errors);
        Assert.Single(results.Errors);
        Assert.Equal("Field 'addPersonValidatorAttribute' - Name can't be Luke", results.Errors[0].Message);
    }

    [Fact]
    public void TestCustomValidationAttributeOnMutationMethodArgType()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema
            .Mutation()
            .Add(
                "addPersonValidatorOnArgs",
                (PersonArgsWithValidator args) =>
                {
                    return true;
                }
            );
        var gql = new QueryRequest
        {
            Query =
                @"mutation Mutate {
                addPersonValidatorOnArgs(name: ""Luke"")
            }",
        };

        var testContext = new ValidationTestsContext();
        var results = schema.ExecuteRequestWithContext(gql, testContext, null, null);
        Assert.NotNull(results.Errors);
        Assert.Single(results.Errors);
        Assert.Equal("Field 'addPersonValidatorOnArgs' - Name can't be Luke", results.Errors[0].Message);
    }

    [Fact]
    public void TestValidationAttributesOnQueryFieldArgs()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.Query().ReplaceField("movies", new MovieQueryArgsWithAttributes(), (ctx, args) => ctx.Movies.Where(m => m.Title.Contains(args.Title)), "Movies");
        var gql = new QueryRequest
        {
            Query =
                @"query {
                movies(price: 150 title: ""this is too long"") {
                    id
                }
            }",
        };

        var testContext = new ValidationTestsContext();
        var results = schema.ExecuteRequestWithContext(gql, testContext, null, null);
        Assert.NotNull(results.Errors);
        Assert.Equal(3, results.Errors.Count);
        Assert.Equal("Field 'movies' - Genre is required", results.Errors[0].Message);
        Assert.Equal("Field 'movies' - Title must be less than 5 characters", results.Errors[1].Message);
        Assert.Equal("Field 'movies' - Price must be between $1 and $100", results.Errors[2].Message);
    }

    [Fact]
    public void TestCustomValidationValidatorOnQueryFieldArgs()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.Query().ReplaceField("movies", new MovieQueryArgs(), (ctx, args) => ctx.Movies.Where(m => m.Title.Contains(args.Title)), "Get a list of Movies").AddValidator<MovieValidator>();
        var gql = new QueryRequest
        {
            Query =
                @"query {
                movies(price: 150) {
                    id
                }
            }",
        };

        var testContext = new ValidationTestsContext();
        var results = schema.ExecuteRequestWithContext(gql, testContext, null, null);
        Assert.NotNull(results.Errors);
        Assert.Equal(2, results.Errors.Count);
        Assert.Equal("Field 'movies' - You can't use 150 for the price", results.Errors[0].Message);
        Assert.Equal("Field 'movies' - Empty or null Title is an invalid search term", results.Errors[1].Message);
    }

    [Fact]
    public void TestCustomValidationValidatorOnQueryFieldAnonArgs()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema
            .Query()
            .ReplaceField(
                "movies",
                // use anonymous type args
                new { search = (string?)null },
                (ctx, args) => ctx.Movies.Where(m => m.Title.Contains(args.search!)),
                "Movies"
            )
            .AddValidator<MovieValidatorAnon>();
        var gql = new QueryRequest
        {
            Query =
                @"query {
                movies {
                    id
                }
            }",
        };

        var testContext = new ValidationTestsContext();
        var results = schema.ExecuteRequestWithContext(gql, testContext, null, null);
        Assert.NotNull(results.Errors);
        Assert.Single(results.Errors);
        Assert.Equal("Field 'movies' - search arg cannot be empty or null", results.Errors[0].Message);
    }

    [Fact]
    public void TestCustomValidationValidatorDelegateOnQueryFieldArgs()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema
            .Query()
            .ReplaceField("movies", new MovieQueryArgs(), (ctx, args) => ctx.Movies.Where(m => m.Title.Contains(args.Title)), "Get a list of Movies")
            .AddValidator(
                (context) =>
                {
                    if (context.Arguments is MovieQueryArgs args)
                    {
                        if (args.Price == 150)
                            context.AddError("You can't use 150 for the price");
                        if (string.IsNullOrEmpty(args.Title))
                            context.AddError("Empty or null Title is an invalid search term");
                    }
                }
            );
        var gql = new QueryRequest
        {
            Query =
                @"query {
                movies(price: 150) {
                    id
                }
            }",
        };

        var testContext = new ValidationTestsContext();
        var results = schema.ExecuteRequestWithContext(gql, testContext, null, null);
        Assert.NotNull(results.Errors);
        Assert.Equal(2, results.Errors.Count);
        Assert.Equal("Field 'movies' - You can't use 150 for the price", results.Errors[0].Message);
        Assert.Equal("Field 'movies' - Empty or null Title is an invalid search term", results.Errors[1].Message);
    }

    [Fact]
    public void TestCustomValidationValidatorDelegateAsyncOnQueryFieldArgs()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema
            .Query()
            .ReplaceField("movies", new MovieQueryArgs(), (ctx, args) => ctx.Movies.Where(m => m.Title.Contains(args.Title)), "Get a list of Movies")
            .AddValidator(async context =>
            {
                // pretend await
                await System.Threading.Tasks.Task.Run(() =>
                {
                    if (context.Arguments is MovieQueryArgs args)
                    {
                        if (args.Price == 150)
                            context.AddError("You can't use 150 for the price");
                        if (string.IsNullOrEmpty(args.Title))
                            context.AddError("Empty or null Title is an invalid search term");
                    }
                });
            });
        var gql = new QueryRequest
        {
            Query =
                @"query {
                movies(price: 150) {
                    id
                }
            }",
        };

        var testContext = new ValidationTestsContext();
        var results = schema.ExecuteRequestWithContext(gql, testContext, null, null);
        Assert.NotNull(results.Errors);
        Assert.Equal(2, results.Errors.Count);
        Assert.Equal("Field 'movies' - You can't use 150 for the price", results.Errors[0].Message);
        Assert.Equal("Field 'movies' - Empty or null Title is an invalid search term", results.Errors[1].Message);
    }

    [Fact]
    public void TestCustomValidationAttributeOnQueryFieldArgs()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.Query().ReplaceField("movies", new MovieQueryArgsWithValidator(), (ctx, args) => ctx.Movies.Where(m => m.Title.Contains(args.Title)), "Movies");
        var gql = new QueryRequest
        {
            Query =
                @"query {
                movies(title: """") {
                    id
                }
            }",
        };

        var testContext = new ValidationTestsContext();
        var results = schema.ExecuteRequestWithContext(gql, testContext, null, null);
        Assert.NotNull(results.Errors);
        Assert.Equal(2, results.Errors.Count);
        Assert.Equal("Field 'movies' - Genre is required", results.Errors[0].Message);
        Assert.Equal("Field 'movies' - Empty or null Title is an invalid search term", results.Errors[1].Message);
    }

    [Fact]
    public void TestValidationAttributesOnGraphQLInputType()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.AddMutationsFrom<ValidationTestsMutations>(new SchemaBuilderOptions { AutoCreateInputTypes = true });
        var gql = new QueryRequest
        {
            Query =
                @"mutation {
                addPersonWithGraphQLInputType(person: { 
                    personName: ""ThisNameIsTooLong"", 
                    age: 150 
                }) {
                    id
                }
            }",
        };

        var testContext = new ValidationTestsContext();
        var results = schema.ExecuteRequestWithContext(gql, testContext, null, null);

        Assert.NotNull(results.Errors);
        Assert.True(results.Errors.Count >= 1, $"Expected at least 1 error but got {results.Errors.Count}. Errors: {string.Join(", ", results.Errors.Select(e => e.Message))}");
        Assert.Contains(results.Errors, e => e.Message.Contains("Person name must be less than 5 characters"));
        Assert.Contains(results.Errors, e => e.Message.Contains("Age must be between 0 and 100"));
    }

    [Fact]
    public void TestValidationAttributesOnGraphQLInputTypePassValidData()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.AddMutationsFrom<ValidationTestsMutations>(new SchemaBuilderOptions { AutoCreateInputTypes = true });
        var gql = new QueryRequest
        {
            Query =
                @"mutation {
                addPersonWithGraphQLInputType(person: { 
                    personName: ""John"", 
                    age: 25 
                }) {
                    id
                }
            }",
        };

        var testContext = new ValidationTestsContext();
        var results = schema.ExecuteRequestWithContext(gql, testContext, null, null);

        // Debug info in case of unexpected errors
        if (results.Errors != null)
        {
            Assert.Fail($"Unexpected errors: {string.Join(", ", results.Errors.Select(e => e.Message))}");
        }

        Assert.Null(results.Errors);
        Assert.NotNull(results.Data);
    }

    [Fact]
    public void TestNestedValidationAttributesOnGraphQLInputType()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.AddMutationsFrom<ValidationTestsMutations>(new SchemaBuilderOptions { AutoCreateInputTypes = true });
        var gql = new QueryRequest
        {
            Query =
                @"mutation {
                addPersonWithNestedGraphQLInputType(person: { 
                    personName: ""John"",
                    age: 25,
                    address: {
                        street: ""ThisStreetNameIsWayTooLong"",
                        zipCode: ""12""
                    }
                }) {
                    id
                }
            }",
        };

        var testContext = new ValidationTestsContext();
        var results = schema.ExecuteRequestWithContext(gql, testContext, null, null);
        Assert.NotNull(results.Errors);
        Assert.Equal(2, results.Errors.Count);
        Assert.Contains(results.Errors, e => e.Message.Contains("Street must be less than 20 characters"));
        Assert.Contains(results.Errors, e => e.Message.Contains("Zip code must be exactly 5 characters"));
    }

    private static QueryResult Execute(SchemaProvider<ValidationTestsContext> schema, string query, IServiceProvider? services = null) =>
        schema.ExecuteRequestWithContext(new QueryRequest { Query = query }, new ValidationTestsContext { Movies = [new Movie { Id = 1, Title = "Heat" }] }, services, null);

    private static SchemaProvider<ValidationTestsContext> SchemaWithMutations()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.AddMutationsFrom<ValidationTestsMutations>(new SchemaBuilderOptions { AutoCreateInputTypes = true });
        return schema;
    }

    private static void AssertMembers(QueryResult result, string message, params string[] memberNames)
    {
        Assert.NotNull(result.Errors);
        var error = Assert.Single(result.Errors, e => e.Message == message);
        Assert.NotNull(error.Extensions);
        Assert.Equal(memberNames, Assert.IsAssignableFrom<IEnumerable<string>>(error.Extensions["memberNames"]));
    }

    [Fact]
    public void TestMemberNamesOnQueryFieldArgs()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.Query().ReplaceField("movies", new MovieQueryArgsWithAttributes(), (ctx, args) => ctx.Movies.Where(m => m.Title.Contains(args.Title)), "Movies");

        var result = Execute(schema, @"{ movies(price: 150 title: ""this is too long"") { id } }");

        Assert.Equal(3, result.Errors!.Count);
        AssertMembers(result, "Field 'movies' - Genre is required", "genre");
        AssertMembers(result, "Field 'movies' - Title must be less than 5 characters", "title");
        AssertMembers(result, "Field 'movies' - Price must be between $1 and $100", "price");
    }

    [Fact]
    public void TestMemberNamesOnMutationArgsAndNestedInput()
    {
        var result = Execute(SchemaWithMutations(), @"mutation { addMovie(price: 150 rating: ""this is too long"", cast: [{ actor: """" character: ""Barney"" }]) { id } }");

        Assert.Equal(7, result.Errors!.Count);
        AssertMembers(result, "Field 'addMovie' - Title is required", "title");
        AssertMembers(result, "Field 'addMovie' - Date is required", "releaseDate");
        AssertMembers(result, "Field 'addMovie' - Price must be between $1 and $100", "price");
        AssertMembers(result, "Field 'addMovie' - Actor is required", "actor");
        AssertMembers(result, "Field 'addMovie' - Character must be less than 5 characters", "character");
    }

    [Fact]
    public void TestMemberNamesOnInlineMutationArgs()
    {
        var result = Execute(SchemaWithMutations(), @"mutation { addMovieInline(price: 150 rating: ""this is too long"") { id } }");

        Assert.Equal(3, result.Errors!.Count);
        AssertMembers(result, "Field 'addMovieInline' - Title is required", "title");
        AssertMembers(result, "Field 'addMovieInline' - Price must be between $1 and $100", "price");
        AssertMembers(result, "Field 'addMovieInline' - Rating must be less than 5 characters", "rating");
    }

    [Fact]
    public void TestMemberNamesOnInputTypeArgument()
    {
        var result = Execute(
            SchemaWithMutations(),
            @"mutation { addPersonWithNestedGraphQLInputType(person: { personName: ""TooLongName"", age: 25, address: { street: ""Short"", zipCode: ""12"" } }) { id } }"
        );

        Assert.Equal(2, result.Errors!.Count);
        AssertMembers(result, "Field 'addPersonWithNestedGraphQLInputType' - Person name must be less than 5 characters", "personName");
        AssertMembers(result, "Field 'addPersonWithNestedGraphQLInputType' - Zip code must be exactly 5 characters", "zipCode");
    }

    [Fact]
    public void TestMemberNamesAreTheSchemaNames()
    {
        // Code is an argument, and a field of the nested input type under another name
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.Mutation().Add("renamed", (RenamedArgs args) => true, new SchemaBuilderOptions { AutoCreateInputTypes = true });

        var result = Execute(schema, @"mutation { renamed(code: ""too long"", nested: { inputCode: ""too long"" }) }");

        Assert.Equal(2, result.Errors!.Count);
        AssertMembers(result, "Field 'renamed' - Argument code is too long", "code");
        AssertMembers(result, "Field 'renamed' - Nested code is too long", "inputCode");
    }

    [Fact]
    public void TestMemberNamesOnRequiredFieldArg()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.Query().AddField("movieById", new { movieId = ArgumentHelper.Required<int>() }, (ctx, args) => ctx.Movies.FirstOrDefault(m => m.Id == args.movieId), "Movie");

        var result = Execute(schema, "{ movieById { id } }");

        Assert.Single(result.Errors!);
        AssertMembers(result, "Field 'movieById' - missing required argument 'movieId'", "movieId");
    }

    [Fact]
    public void TestSameMessageOnTwoMembersIsOneErrorWithBothNames()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.Mutation().Add("localized", (LocalizedArgs args) => true);

        var culture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("af");
            var result = Execute(schema, @"mutation { localized(name: ""toolong"", email: ""toolong"") }");
            Assert.Single(result.Errors!);
            AssertMembers(result, "Field 'localized' - Die veld is te lank.", "name", "email");

            CultureInfo.CurrentUICulture = new CultureInfo("en");
            result = Execute(schema, @"mutation { localized(name: ""toolong"", email: ""ok"") }");
            Assert.Single(result.Errors!);
            AssertMembers(result, "Field 'localized' - This field is too long.", "name");
        }
        finally
        {
            CultureInfo.CurrentUICulture = culture;
        }
    }

    [Fact]
    public void TestObjectLevelErrorHasNoMemberNames()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.Mutation().Add("range", (ObjectLevelArgs args) => true);

        var result = Execute(schema, "mutation { range(min: 2, max: 1) }");

        Assert.Equal(2, result.Errors!.Count);
        Assert.DoesNotContain("memberNames", Assert.Single(result.Errors, e => e.Message == "Field 'range' - Range is not valid").Extensions ?? []);
        AssertMembers(result, "Field 'range' - Min must be less than max", "min", "max");
    }

    [Theory]
    [InlineData("mutation { custom(name: \"x\") }")]
    [InlineData("{ custom(name: \"x\") { id } }")]
    [InlineData("mutation { customAttribute(name: \"x\") }")]
    [InlineData("{ customAttribute(name: \"x\") { id } }")]
    public void TestAddErrorWithExtensions(string query)
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.Mutation().Add("custom", (PersonArgs args) => true).AddValidator<ExtensionsValidator>();
        schema.Query().AddField("custom", new PersonArgs(), (ctx, args) => ctx.Movies.Where(m => m.Title == args.Name), "Movies").AddValidator<ExtensionsValidator>();
        schema.Mutation().Add("customAttribute", (ArgsWithExtensionsValidator args) => true);
        schema.Query().AddField("customAttribute", new ArgsWithExtensionsValidator(), (ctx, args) => ctx.Movies.Where(m => m.Title == args.Name), "Movies");

        var result = Execute(schema, query);

        // each error keeps its own extensions, including two that only differ in them
        Assert.Equal(["Not valid", "Not valid", "Plain"], result.Errors!.Select(e => e.Message.Split(" - ")[1]));
        Assert.Equal(1, result.Errors![0].Extensions!["code"]);
        Assert.Equal(2, result.Errors[1].Extensions!["code"]);
        Assert.DoesNotContain("code", result.Errors[2].Extensions ?? []);
    }

    [Fact]
    public void TestExtensionsOfExceptionThrownInMutation()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.Mutation().Add("throws", ThrowWithExtensions);

        var result = Execute(schema, "mutation { throws }");

        var error = Assert.Single(result.Errors!);
        Assert.Equal("Nope", error.Message);
        Assert.Equal(7, error.Extensions!["code"]);
    }

    [Theory]
    [InlineData("mutation { nestedArgs(code: \"x\", nested: { inputCode: \"x\" }) }")]
    [InlineData("mutation { nestedInline(nested: { inputCode: \"x\" }) }")]
    [InlineData("{ nestedQuery(nested: { inputCode: \"x\" }) { id } }")]
    public void TestExtensionsOfExceptionThrownInOnValidate(string query)
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        var options = new SchemaBuilderOptions { AutoCreateInputTypes = true };
        schema.Mutation().Add("nestedArgs", (RenamedArgs args) => true, options);
        schema.Mutation().Add("nestedInline", (RenamedInput nested) => true, options);
        schema.Query().AddField("nestedQuery", new { nested = (RenamedInput?)null }, (ctx, args) => ctx.Movies, "Movies");
        schema.Type<RenamedInput>().OnValidate += _ => throw new EntityGraphQLException("Nope", new Dictionary<string, object> { { "code", 7 } });

        var result = Execute(schema, query);

        var error = Assert.Single(result.Errors!);
        Assert.EndsWith("Nope", error.Message);
        Assert.Equal(7, error.Extensions!["code"]);
    }

    private static bool ThrowWithExtensions() => throw new EntityGraphQLException("Nope", new Dictionary<string, object> { { "code", 7 } });

    [Fact]
    public void TestMemberNamesOnSubscriptionArgs()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.Subscription().Add("onMovie", ([StringLength(5, ErrorMessage = "Genre is too long")] string genre) => new Broadcaster<Movie>());

        var result = Execute(schema, @"subscription { onMovie(genre: ""too long"") { id } }");

        Assert.Single(result.Errors!);
        AssertMembers(result, "Field 'onMovie' - Genre is too long", "genre");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TestMemberNamesOnServiceFieldArgs(bool bulk)
    {
        // the bulk loader, and the data a service field reads from the context, are built and validated apart from the field
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        var field = schema.Type<Movie>().AddField("score", new ScoreArgs(), "Score").Resolve<ScoreService>((movie, args, scores) => scores.Score(movie.Title.Substring(0, args.Length)));
        if (bulk)
            field.ResolveBulk<ScoreService, int, int>(movie => movie.Id, (ids, args, scores) => scores.ScoreAll(ids, args.Length));
        var services = new ServiceCollection().AddSingleton(new ScoreService()).BuildServiceProvider();

        var result = Execute(schema, "{ movies { score(length: 20) } }", services);

        Assert.Single(result.Errors!);
        AssertMembers(result, "Field 'score' - Length is too long", "length");
    }

    [Fact]
    public void TestMemberNamesOnFieldUsedInFilter()
    {
        var schema = SchemaBuilder.FromObject<ValidationTestsContext>();
        schema.Type<Movie>().AddField("startsWith", new { prefix = ArgumentHelper.Required<string>() }, (movie, args) => movie.Title.StartsWith(args.prefix), "Prefix");
        schema.Query().GetField("movies", null).UseFilter();

        var result = Execute(schema, @"{ movies(filter: ""startsWith == true"") { id } }");

        Assert.Single(result.Errors!);
        AssertMembers(result, "Field 'movies' - Field 'startsWith' - missing required argument 'prefix'", "prefix");
    }

    [Fact]
    public void TestErrorsWithEqualListExtensionsAreEqual()
    {
        static GraphQLError Error(params string[] names) => new("Same", new Dictionary<string, object> { { "memberNames", names.ToList() } });

        Assert.Single(new[] { Error("a"), Error("a") }.Distinct());
        Assert.Equal(2, new[] { Error("a"), Error("b") }.Distinct().Count());
    }

    private static bool AddPerson(PersonArgs args)
    {
        return true;
    }
}

internal class TrulyAsyncValidator : IArgumentValidator
{
    public async System.Threading.Tasks.Task ValidateAsync(ArgumentValidatorContext context)
    {
        // a validator doing real async work (e.g. a DB/API check) - errors added after the await must
        // still be observed by the request
        await System.Threading.Tasks.Task.Delay(20);
        context.AddError("Async validation failed");
    }
}

internal class PersonValidator : IArgumentValidator
{
    public System.Threading.Tasks.Task ValidateAsync(ArgumentValidatorContext context)
    {
        if (context.Arguments is PersonArgs args)
        {
            if (args.Name == "Luke")
                context.AddError("Name can't be Luke");
        }
        else if (context.Arguments is PersonArgsWithValidator args2)
        {
            if (args2.Name == "Luke")
                context.AddError("Name can't be Luke");
        }
        return System.Threading.Tasks.Task.CompletedTask;
    }
}

internal class MovieValidator : IArgumentValidator
{
    public System.Threading.Tasks.Task ValidateAsync(ArgumentValidatorContext context)
    {
        if (context.Arguments is MovieQueryArgs args)
        {
            if (args.Price == 150)
                context.AddError("You can't use 150 for the price");
            if (string.IsNullOrEmpty(args.Title))
                context.AddError("Empty or null Title is an invalid search term");
        }
        else if (context.Arguments is MovieQueryArgsWithValidator args2)
        {
            if (string.IsNullOrEmpty(args2.Genre))
                context.AddError("Genre is required");
            if (string.IsNullOrEmpty(args2.Title))
                context.AddError("Empty or null Title is an invalid search term");
        }
        return System.Threading.Tasks.Task.CompletedTask;
    }
}

internal class MovieValidatorAnon : IArgumentValidator
{
    public System.Threading.Tasks.Task ValidateAsync(ArgumentValidatorContext context)
    {
        dynamic? args = context.Arguments;
        if (string.IsNullOrEmpty(args?.search))
            context.AddError("search arg cannot be empty or null");
        return System.Threading.Tasks.Task.CompletedTask;
    }
}

internal class MovieQueryArgs
{
    public string Title { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public string Genre { get; set; } = string.Empty;
}

internal class MovieQueryArgsWithAttributes
{
    [StringLength(5, ErrorMessage = "Title must be less than 5 characters")]
    public string Title { get; set; } = string.Empty;

    [Range(1, 100, ErrorMessage = "Price must be between $1 and $100")]
    public decimal Price { get; set; }

    [Required(ErrorMessage = "Genre is required")]
    public string Genre { get; set; } = string.Empty;
}

[ArgumentValidator(typeof(MovieValidator))]
internal class MovieQueryArgsWithValidator
{
    public string Title { get; set; } = string.Empty;
    public string Genre { get; set; } = string.Empty;
}

internal class ValidationTestsContext
{
    public List<Movie> Movies { get; set; } = [];
    public List<Person> People { get; set; } = [];
}

internal class ValidationTestsMutations
{
    [GraphQLMutation]
    public static Expression<Func<ValidationTestsContext, Movie?>> AddMovie(MovieArg movie)
    {
        var newMovie = new Movie { Id = new Random().Next(), Title = movie.Title };
        return c => c.Movies.SingleOrDefault(m => m.Id == newMovie.Id);
    }

    [GraphQLMutation]
    public static Expression<Func<ValidationTestsContext, Movie?>> AddMovieInline(
        [Required(ErrorMessage = "Title is required")] string title,
        [Range(1, 100, ErrorMessage = "Price must be between $1 and $100")] decimal price,
        [StringLength(5, ErrorMessage = "Rating must be less than 5 characters")] string rating
    )
    {
        var newMovie = new Movie { Id = new Random().Next(), Title = title };
        return c => c.Movies.SingleOrDefault(m => m.Id == newMovie.Id);
    }

    [GraphQLMutation]
    [ArgumentValidator(typeof(PersonValidator))]
    public static bool AddPersonValidatorAttribute(PersonArgs _)
    {
        return true;
    }

    [GraphQLMutation]
    public static bool UpdateCastMemberWithGraphQLValidator(CastMemberArg arg, IGraphQLValidator validator)
    {
        validator.AddError("Test Error");
        return true;
    }

    [GraphQLMutation]
    public static Expression<Func<ValidationTestsContext, Person?>> AddPersonWithGraphQLInputType([GraphQLInputType] PersonMutationArgs person)
    {
        var newPerson = new Person { Id = new Random().Next(), Name = person.PersonName };
        return c => c.People.SingleOrDefault(p => p.Id == newPerson.Id);
    }

    [GraphQLMutation]
    public static Expression<Func<ValidationTestsContext, Person?>> AddPersonWithNestedGraphQLInputType([GraphQLInputType] PersonWithAddressMutationArgs person)
    {
        var newPerson = new Person { Id = new Random().Next(), Name = person.PersonName };
        return c => c.People.SingleOrDefault(p => p.Id == newPerson.Id);
    }
}

[GraphQLArguments]
internal class MovieArg
{
    [Required(ErrorMessage = "Title is required")]
    public string Title { get; set; } = string.Empty;

    [Required(ErrorMessage = "Date is required")]
    public DateTime ReleaseDate { get; set; }

    [Required(ErrorMessage = "Genre must be specified")]
    public string Genre { get; set; } = string.Empty;

    [Range(1, 100, ErrorMessage = "Price must be between $1 and $100")]
    public decimal Price { get; set; }

    [StringLength(5, ErrorMessage = "Rating must be less than 5 characters")]
    public string Rating { get; set; } = string.Empty;

    public IList<CastMemberArg> Cast { get; set; } = [];
}

internal class CastMemberArg
{
    [Required(ErrorMessage = "Actor is required")]
    [StringLength(20, ErrorMessage = "Actor Name must be less than 20 characters")]
    public string Actor { get; set; } = string.Empty;

    [StringLength(5, ErrorMessage = "Character must be less than 5 characters")]
    public string Character { get; set; } = string.Empty;
}

[GraphQLArguments]
internal class PersonArgs
{
    public string Name { get; set; } = string.Empty;
}

[GraphQLArguments]
[ArgumentValidator(typeof(PersonValidator))]
internal class PersonArgsWithValidator
{
    public string Name { get; set; } = string.Empty;
}

[GraphQLInputType]
internal class PersonMutationArgs
{
    [StringLength(5, ErrorMessage = "Person name must be less than 5 characters")]
    public string PersonName { get; set; } = default!;

    [Range(0, 100, ErrorMessage = "Age must be between 0 and 100")]
    public int Age { get; set; }
}

[GraphQLInputType]
internal class PersonWithAddressMutationArgs
{
    [StringLength(5, ErrorMessage = "Person name must be less than 5 characters")]
    public string PersonName { get; set; } = default!;

    [Range(0, 100, ErrorMessage = "Age must be between 0 and 100")]
    public int Age { get; set; }

    public AddressInput Address { get; set; } = default!;
}

internal class AddressInput
{
    [StringLength(20, ErrorMessage = "Street must be less than 20 characters")]
    public string Street { get; set; } = default!;

    [StringLength(5, MinimumLength = 5, ErrorMessage = "Zip code must be exactly 5 characters")]
    public string ZipCode { get; set; } = default!;
}

[GraphQLArguments]
internal class RenamedArgs
{
    [StringLength(5, ErrorMessage = "Argument code is too long")]
    public string Code { get; set; } = string.Empty;

    public RenamedInput Nested { get; set; } = new();
}

internal class RenamedInput
{
    [GraphQLField("inputCode")]
    [StringLength(5, ErrorMessage = "Nested code is too long")]
    public string Code { get; set; } = string.Empty;
}

[GraphQLArguments]
internal class LocalizedArgs
{
    [StringLength(5, ErrorMessageResourceType = typeof(LocalizedMessages), ErrorMessageResourceName = nameof(LocalizedMessages.TooLong))]
    public string Name { get; set; } = string.Empty;

    [StringLength(5, ErrorMessageResourceType = typeof(LocalizedMessages), ErrorMessageResourceName = nameof(LocalizedMessages.TooLong))]
    public string Email { get; set; } = string.Empty;
}

/// <summary>
/// Stands in for the class generated from a .resx file
/// </summary>
public static class LocalizedMessages
{
    public static string TooLong => CultureInfo.CurrentUICulture.Name == "af" ? "Die veld is te lank." : "This field is too long.";
}

[GraphQLArguments]
internal class ObjectLevelArgs : IValidatableObject
{
    public int Min { get; set; }
    public int Max { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        yield return new ValidationResult("Range is not valid");
        yield return new ValidationResult("Min must be less than max", [nameof(Min), nameof(Max)]);
    }
}

[GraphQLArguments]
[ArgumentValidator(typeof(ExtensionsValidator))]
internal class ArgsWithExtensionsValidator
{
    public string Name { get; set; } = string.Empty;
}

internal class ExtensionsValidator : IArgumentValidator
{
    public System.Threading.Tasks.Task ValidateAsync(ArgumentValidatorContext context)
    {
        context.AddError("Not valid", new Dictionary<string, object> { { "code", 1 } });
        context.AddError("Not valid", new Dictionary<string, object> { { "code", 2 } });
        context.AddError("Plain");
        return System.Threading.Tasks.Task.CompletedTask;
    }
}

internal class ScoreArgs
{
    [Range(1, 10, ErrorMessage = "Length is too long")]
    public int Length { get; set; } = 1;
}

internal class ScoreService
{
    public int Score(string title) => title.Length;

    public IDictionary<int, int> ScoreAll(IEnumerable<int> ids, int length) => ids.ToDictionary(id => id, _ => length);
}

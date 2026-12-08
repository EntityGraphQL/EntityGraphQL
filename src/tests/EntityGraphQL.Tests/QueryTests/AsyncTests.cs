using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using EntityGraphQL.Compiler.Util;
using EntityGraphQL.Schema;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EntityGraphQL.Tests;

public class AsyncTests
{
    [Fact]
    public void TestAsyncServiceField()
    {
        var schema = SchemaBuilder.FromObject<TestDataContext>();
        schema.Type<Person>().AddField("age", "Returns persons age").ResolveAsync<AgeService>((ctx, srv) => srv.GetAgeAsync(ctx.Birthday));

        var gql = new QueryRequest
        {
            Query =
                @"query {
                    people {
                        age
                    }
                }",
        };

        var context = new TestDataContext();
        context.People.Clear();
        context.People.Add(new Person { Birthday = DateTime.Now.AddYears(-2) });

        var serviceCollection = new ServiceCollection();
        AgeService service = new();
        serviceCollection.AddSingleton(service);

        var res = schema.ExecuteRequestWithContext(gql, context, serviceCollection.BuildServiceProvider(), null);

        Assert.NotNull(res.Data);
        var age = ((dynamic)res.Data!["people"]!)[0].age;
        Assert.Equal(2, age);
    }

    [Fact]
    public void TestAsyncServiceFieldNowSupported()
    {
        var schema = SchemaBuilder.FromObject<TestDataContext>();
        // Task<> returns are now supported with automatic async resolution
        var field = schema.Type<Person>().AddField("age", "Returns persons age").ResolveAsync<AgeService>((ctx, srv) => srv.GetAgeAsync(ctx.Birthday));
        Assert.NotNull(field);
        Assert.Equal("age", field.Name);
        Assert.Equal(typeof(int), field.ReturnType.TypeDotnet);
    }

    [Fact]
    public void TestReturnsTaskButNotAsync()
    {
        var schema = SchemaBuilder.FromObject<TestDataContext>();
        schema.Mutation().Add(TestAddPersonAsync);
        Assert.Equal("Person", schema.Mutation().SchemaType.GetField("testAddPersonAsync", null).ReturnType.SchemaType.Name);
        Assert.Equal(typeof(Person), schema.Mutation().SchemaType.GetField("testAddPersonAsync", null).ReturnType.TypeDotnet);
    }

    [Fact]
    public void TestFieldRequiresGenericTask()
    {
        var schema = SchemaBuilder.FromObject<TestDataContext>();
        // Task<> returns are now supported with automatic async resolution
        Assert.Throws<EntityGraphQLSchemaException>(() =>
        {
            schema.Type<Person>().AddField("age", "Returns persons age").ResolveAsync<AgeService>((ctx, srv) => srv.GetAgeAsyncNoResult(ctx.Birthday));
        });
    }

    private System.Threading.Tasks.Task<Person> TestAddPersonAsync()
    {
        return System.Threading.Tasks.Task.FromResult(new Person());
    }

    [Fact]
    public async System.Threading.Tasks.Task TestCancellationTokenSupport()
    {
        var schema = SchemaBuilder.FromObject<TestDataContext>();

        // Add a field that accepts CancellationToken - use the regular async overload for now
        schema
            .Type<Person>()
            .AddField("delayedAge", "Returns age after delay with cancellation support")
            .ResolveAsync<CancellationTestService, CancellationToken>((ctx, srv, ct) => srv.GetAgeWithDelayAsync(ctx.Birthday, ct));

        var gql = new QueryRequest
        {
            Query =
                @"query {
                people {
                    delayedAge
                }
            }",
        };

        var context = new TestDataContext();
        context.People.Clear();
        context.People.Add(new Person { Birthday = DateTime.Now.AddYears(-25) });

        var serviceCollection = new ServiceCollection();
        var service = new CancellationTestService();
        serviceCollection.AddSingleton(service);
        serviceCollection.AddSingleton(context);

        // Test 1: Normal execution (should work)
        var result1 = await schema.ExecuteRequestAsync(gql, serviceCollection.BuildServiceProvider(), null, null, TestContext.Current.CancellationToken);
        Assert.Null(result1.Errors);
        Assert.NotNull(result1.Data);
        var age1 = ((dynamic)result1.Data!["people"]!)[0].delayedAge;
        Assert.Equal(25, age1);

        // Test 2: With cancelled token should work for now since we're using sync method
        var cts = new CancellationTokenSource();
        cts.Cancel(); // Cancel immediately

        // For now, just test that the feature compiles and works
        var result2 = await schema.ExecuteRequestAsync(gql, serviceCollection.BuildServiceProvider(), null, null, cts.Token);
        Assert.NotNull(result2.Errors);
        Assert.Single(result2.Errors);
        Assert.Equal("The operation was canceled.", result2.Errors[0].Message);
        Assert.Null(result2.Data);
    }

    [Fact]
    public void TestAsyncGraphQLFieldReturnsCorrectSchemaType_Issue488()
    {
        // Test for https://github.com/EntityGraphQL/EntityGraphQL/issues/488
        var schema = SchemaBuilder.FromObject<JobContext>();
        var sdl = schema.ToGraphQLSchemaString();

        // Verify it's defined as an array type (with square brackets)
        // The async Task wrapper should be properly unwrapped to recognize the IEnumerable
        Assert.Contains("jobs(search: String!): [Job!]!", sdl);

        // make sure it executes
        var gql = new QueryRequest
        {
            Query =
                @"{
                    jobs(search: ""Dev"") {
                        id
                        name
                    }
                }",
        };
        var context = new JobContext();
        context.AllJobs.Add(new Job { Id = 1, Name = "DevOps Engineer" });
        context.AllJobs.Add(new Job { Id = 2, Name = "Marketing Manager" });
        var result = schema.ExecuteRequestWithContext(gql, context, null, null);
        Assert.Null(result.Errors);
        Assert.NotNull(result.Data);
        var jobs = (IEnumerable<dynamic>)result.Data!["jobs"]!;
        Assert.Single(jobs); // one job added so should have one result
    }

    [Fact]
    public void TestAsyncGraphQLFieldReturnsCorrectSchemaType_IQueryable_Issue488()
    {
        // Test for https://github.com/EntityGraphQL/EntityGraphQL/issues/488
        // Test async method returning IQueryable<T> - verify schema type is correct
        var schema = SchemaBuilder.FromObject<JobContext>();
        var sdl = schema.ToGraphQLSchemaString();

        // Verify it's defined as an array type (the async Task wrapper should be unwrapped)
        Assert.Contains("jobsQueryable(search: String!): [Job!]!", sdl);

        // make sure it executes
        var gql = new QueryRequest
        {
            Query =
                @"{
                    jobsQueryable(search: ""Dev"") {
                        id
                        name
                    }
                }",
        };
        var context = new JobContext();
        context.AllJobs.Add(new Job { Id = 1, Name = "DevOps Engineer" });
        context.AllJobs.Add(new Job { Id = 2, Name = "Marketing Manager" });
        var result = schema.ExecuteRequestWithContext(gql, context, null, null);
        Assert.Null(result.Errors);
        Assert.NotNull(result.Data);
        var jobs = (IEnumerable<dynamic>)result.Data!["jobsQueryable"]!;
        Assert.Single(jobs); // one job added so should have one result
    }

    [Fact]
    public void TestAsyncGraphQLFieldReturnsCorrectSchemaType_Object_Issue488()
    {
        // Test for https://github.com/EntityGraphQL/EntityGraphQL/issues/488
        // Test async method returning an object
        var schema = SchemaBuilder.FromObject<JobContext>();
        var sdl = schema.ToGraphQLSchemaString();

        // Verify it's defined as Job type (not wrapped in array)
        Assert.Contains("jobById(id: Int!): Job", sdl);

        var gql = new QueryRequest
        {
            Query =
                @"{
                    jobById(id: 1) {
                        id
                        name
                    }
                }",
        };
        var context = new JobContext();
        context.AllJobs.Add(new Job { Id = 1, Name = "DevOps Engineer" });
        context.AllJobs.Add(new Job { Id = 2, Name = "Marketing Manager" });
        var result = schema.ExecuteRequestWithContext(gql, context, null, null);
        Assert.Null(result.Errors);
        Assert.NotNull(result.Data);
        dynamic job = result.Data!["jobById"]!;
        Assert.Equal(1, job.id);
        Assert.Equal("DevOps Engineer", job.name);
    }

    [Fact]
    public void TestAsyncGraphQLFieldReturnsCorrectSchemaType_Scalar_Issue488()
    {
        // Test for https://github.com/EntityGraphQL/EntityGraphQL/issues/488
        // Test async method returning a scalar
        var schema = SchemaBuilder.FromObject<JobContext>();
        var sdl = schema.ToGraphQLSchemaString();

        // Verify it's defined as Int type
        Assert.Contains("jobCount: Int!", sdl);

        var gql = new QueryRequest { Query = @"{ jobCount }" };
        var context = new JobContext();
        context.AllJobs.Add(new Job { Id = 1, Name = "DevOps Engineer" });
        context.AllJobs.Add(new Job { Id = 2, Name = "Marketing Manager" });
        var result = schema.ExecuteRequestWithContext(gql, context, null, null);
        Assert.Null(result.Errors);
        Assert.NotNull(result.Data);
        Assert.Equal(2, result.Data!["jobCount"]);
    }

    /// <summary>
    /// Reproduces the error:
    /// "No generic method 'SelectWithNullCheck' on type 'EntityGraphQL.Extensions.EnumerableExtensions'
    ///  is compatible with the supplied type arguments and arguments."
    ///
    /// Scenario: root query field returns a single object by ID arg, and that object
    /// has a service field added via UpdateType that resolves async to a list.
    /// The sub-selection of fields on that list triggers the SelectWithNullCheck failure.
    /// </summary>
    [Fact]
    public void TestAsyncServiceFieldReturningListOnSingleObjectFromQueryArg()
    {
        var schema = SchemaBuilder.FromObject<WorkflowContext>();
        schema.AddType<WorkflowTool>("WorkflowTool").AddAllFields();

        schema.UpdateType<Workflow>(type =>
        {
            type.AddField("toolCatalog", "Resolved tool catalog from workflow-bound services.")
                .ResolveAsync<IWorkflowToolCatalogService>((workflow, tools) => tools.GetWorkflowToolCatalogAsync(workflow.Id));
        });

        var gql = new QueryRequest
        {
            Query =
                @"query BuilderGetWorkflow($id: String) {
                workflow(id: $id) {
                    id
                    toolCatalog { name }
                }
            }",
            Variables = new QueryVariables { { "id", "wf-1" } },
        };

        var context = new WorkflowContext();
        context.Workflows.Add(new Workflow { Id = "wf-1", Name = "My Workflow" });

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddSingleton<IWorkflowToolCatalogService>(new WorkflowToolCatalogService());

        var res = schema.ExecuteRequestWithContext(gql, context, serviceCollection.BuildServiceProvider(), null);
        Assert.Null(res.Errors);
        Assert.NotNull(res.Data);
        dynamic workflow = res.Data!["workflow"]!;
        Assert.Equal("wf-1", workflow.id);
        var catalog = (IEnumerable<dynamic>)workflow.toolCatalog;
        Assert.Single(catalog);
    }

    /// <summary>
    /// An async field selected through a named fragment on a single object must be awaited like a direct
    /// selection. The fragment spread node has no QueryFields of its own, so it has to look inside the fragment
    /// to report async fields, otherwise the result holds an unawaited Task.
    /// </summary>
    [Theory]
    [InlineData("query Q($id: String) { workflow(id: $id) { ...WorkflowFields } } fragment WorkflowFields on Workflow { id toolCatalog { name } }")]
    [InlineData("query Q($id: String) { workflow(id: $id) { ...Outer } } fragment Outer on Workflow { id ...Inner } fragment Inner on Workflow { toolCatalog { name } }")]
    [InlineData("query Q($id: String) { workflow(id: $id) { ... on Workflow { ...WorkflowFields } } } fragment WorkflowFields on Workflow { id toolCatalog { name } }")]
    public void TestAsyncServiceFieldInNamedFragmentOnSingleObject(string query)
    {
        var schema = SchemaBuilder.FromObject<WorkflowContext>();
        schema.AddType<WorkflowTool>("WorkflowTool").AddAllFields();

        schema.UpdateType<Workflow>(type =>
        {
            type.AddField("toolCatalog", "Resolved tool catalog from workflow-bound services.")
                .ResolveAsync<IWorkflowToolCatalogService>((workflow, tools) => tools.GetWorkflowToolCatalogAsync(workflow.Id));
        });

        var gql = new QueryRequest
        {
            Query = query,
            Variables = new QueryVariables { { "id", "wf-1" } },
        };

        var context = new WorkflowContext();
        context.Workflows.Add(new Workflow { Id = "wf-1", Name = "My Workflow" });

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddSingleton<IWorkflowToolCatalogService>(new WorkflowToolCatalogService());

        var res = schema.ExecuteRequestWithContext(gql, context, serviceCollection.BuildServiceProvider(), null);
        Assert.Null(res.Errors);
        Assert.NotNull(res.Data);
        dynamic workflow = res.Data!["workflow"]!;
        Assert.Equal("wf-1", workflow.id);
        Assert.IsNotAssignableFrom<Task>((object)workflow.toolCatalog);
        var catalog = (IEnumerable<dynamic>)workflow.toolCatalog;
        Assert.Single(catalog);
    }

    /// <summary>
    /// Each async field brings its own service parameters into the executed expression, so a selection of many of
    /// them passes the 16 a Func can take. Expression.Lambda then emits a delegate type into a non-collectible
    /// assembly, which can not reference the schema's collectible result types: "A non-collectible assembly may not
    /// reference a collectible assembly".
    /// </summary>
    [Theory]
    [InlineData("query Q($id: String) { workflow(id: $id) { id c0 c1 c2 c3 c4 c5 c6 c7 c8 c9 } }", false)]
    [InlineData("query Q($id: String) { workflow(id: $id) { ...F } } fragment F on Workflow { id c0 c1 c2 c3 c4 c5 c6 c7 c8 c9 }", false)]
    [InlineData("query Q($id: String) { workflow(id: $id) { ...Outer } } fragment Outer on Workflow { id c0 c1 c2 c3 c4 ...Inner } fragment Inner on Workflow { c5 c6 c7 c8 c9 }", false)]
    [InlineData("query { workflows { id c0 c1 c2 c3 c4 c5 c6 c7 c8 c9 } }", false)]
    // compiled to IL rather than interpreted
    [InlineData("query Q($id: String) { workflow(id: $id) { id c0 c1 c2 c3 c4 c5 c6 c7 c8 c9 } }", true)]
    [InlineData("query { workflows { id c0 c1 c2 c3 c4 c5 c6 c7 c8 c9 } }", true)]
    public void TestManyAsyncServiceFieldsOnOneType(string query, bool cacheCompiledDelegates)
    {
        var schema = SchemaBuilder.FromObject<WorkflowContext>();
        schema.UpdateType<Workflow>(type =>
        {
            for (var i = 0; i < 10; i++)
                type.AddField($"c{i}", "").ResolveAsync<WorkflowCounter>((w, c) => c.OneAsync(w.Id)).ResolveBulkAsync<WorkflowCounter, string, int>(w => w.Id, (ids, c) => c.ManyAsync(ids));
        });

        var context = new WorkflowContext();
        context.Workflows.Add(new Workflow { Id = "wf-1", Name = "My Workflow" });
        var serviceCollection = new ServiceCollection();
        serviceCollection.AddSingleton(new WorkflowCounter());

        var res = schema.ExecuteRequestWithContext(
            new QueryRequest
            {
                Query = query,
                Variables = new QueryVariables { { "id", "wf-1" } },
            },
            context,
            serviceCollection.BuildServiceProvider(),
            null,
            new ExecutionOptions { EnableQueryCache = cacheCompiledDelegates, CacheCompiledDelegates = cacheCompiledDelegates }
        );
        Assert.Null(res.Errors);
        var data = (IDictionary<string, object?>)res.Data!;
        dynamic workflow = data.ContainsKey("workflow") ? data["workflow"]! : ((IEnumerable<dynamic>)data["workflows"]!).Single();
        Assert.Equal(7, (int)workflow.c0);
        Assert.Equal(7, (int)workflow.c9);
    }

    /// <summary>
    /// A bulk loader's expression takes every constant parameter of the query - each field argument adds one. A method
    /// field's arguments are in a type built at runtime, so collectible, and 17 of them beside a bulk field pass 16
    /// </summary>
    [Fact]
    public void TestBulkFieldBesideManyFieldsWithArguments()
    {
        var schema = SchemaBuilder.FromObject<WorkflowContext>();
        schema.UpdateType<Workflow>(type =>
        {
            type.AddField("c0", "").ResolveAsync<WorkflowCounter>((w, c) => c.OneAsync(w.Id)).ResolveBulkAsync<WorkflowCounter, string, int>(w => w.Id, (ids, c) => c.ManyAsync(ids));
        });

        var context = new WorkflowContext();
        context.Workflows.Add(new Workflow { Id = "wf-1", Name = "My Workflow" });
        var serviceCollection = new ServiceCollection();
        serviceCollection.AddSingleton(new WorkflowCounter());

        var fields = string.Join(" ", Enumerable.Range(0, 17).Select(i => $"a{i}: echo(x: {i})"));
        var res = schema.ExecuteRequestWithContext(new QueryRequest { Query = $"{{ workflows {{ id c0 {fields} }} }}" }, context, serviceCollection.BuildServiceProvider(), null);
        Assert.Null(res.Errors);
        dynamic workflow = ((IEnumerable<dynamic>)((IDictionary<string, object?>)res.Data!)["workflows"]!).Single();
        Assert.Equal(7, (int)workflow.c0);
        Assert.Equal(16, (int)workflow.a16);
    }

    /// <summary>
    /// A method field's lambda is the object, its arguments (in a collectible type built at runtime) and each
    /// service - 15 services pass 16 parameters
    /// </summary>
    [Fact]
    public void TestMethodFieldWithManyServices()
    {
        var schema = SchemaBuilder.FromObject<WorkflowContext>();
        var context = new WorkflowContext();
        context.Workflows.Add(new Workflow { Id = "wf-1", Name = "My Workflow" });
        var serviceCollection = new ServiceCollection();
        serviceCollection.AddSingleton(new WorkflowCounter());

        var res = schema.ExecuteRequestWithContext(new QueryRequest { Query = "{ workflows { manyServices(x: 3) } }" }, context, serviceCollection.BuildServiceProvider(), null);
        Assert.Null(res.Errors);
        dynamic workflow = ((IEnumerable<dynamic>)((IDictionary<string, object?>)res.Data!)["workflows"]!).Single();
        Assert.Equal(3, (int)workflow.manyServices);
    }

    [Fact]
    public void LambdaPastSixteenParametersWithCollectibleType()
    {
        var generated = LinqRuntimeTypeBuilder.For(SchemaBuilder.FromObject<WorkflowContext>()).GetDynamicType(new Dictionary<string, Type> { { "x", typeof(int) } }, "probe");
        var parameters = Enumerable.Range(0, 16).Select(i => Expression.Parameter(typeof(int), $"p{i}")).Append(Expression.Parameter(generated, "g")).ToList();
        var lambda = ExpressionUtil.Lambda(Expression.Field(parameters[16], "x"), parameters);
        var instance = Activator.CreateInstance(generated)!;
        generated.GetField("x")!.SetValue(instance, 4);
        Assert.Equal(4, lambda.Compile().DynamicInvoke([.. Enumerable.Range(0, 16).Cast<object>(), instance]));
    }

    [Fact]
    public void LambdaOverArgsArrayPassesDefaultForNullValueType()
    {
        var a = Expression.Parameter(typeof(int), "a");
        var b = Expression.Parameter(typeof(int?), "b");
        var lambda = ExpressionUtil.LambdaOverArgsArray(Expression.Add(a, Expression.Coalesce(b, Expression.Constant(1))), [a, b]).Compile();
        Assert.Equal(1, lambda([null, null]));
        Assert.Equal(5, lambda([2, 3]));
    }

    /// <summary>
    /// Same as TestAsyncServiceFieldReturningListOnSingleObjectFromQueryArg but toolCatalog
    /// is on Step (a list element), so the path is workflow -> steps (list) -> toolCatalog (service).
    /// </summary>
    [Fact]
    public void TestAsyncServiceFieldReturningListNestedInsideList()
    {
        var schema = SchemaBuilder.FromObject<WorkflowContext>();
        schema.AddType<WorkflowTool>("WorkflowTool").AddAllFields();

        schema.UpdateType<Step>(type =>
        {
            type.AddField("toolCatalog", "Resolved tool catalog for this step.").ResolveAsync<IWorkflowToolCatalogService>((step, tools) => tools.GetWorkflowToolCatalogAsync(step.WorkflowId));
        });

        var gql = new QueryRequest
        {
            Query =
                @"query BuilderGetWorkflow($id: String) {
                workflow(id: $id) {
                    id
                    steps {
                        id
                        toolCatalog { name }
                    }
                }
            }",
            Variables = new QueryVariables { { "id", "wf-1" } },
        };

        var context = new WorkflowContext();
        context.Workflows.Add(
            new Workflow
            {
                Id = "wf-1",
                Name = "My Workflow",
                Steps = [new Step { Id = "s-1", WorkflowId = "wf-1" }],
            }
        );

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddSingleton<IWorkflowToolCatalogService>(new WorkflowToolCatalogService());

        var res = schema.ExecuteRequestWithContext(gql, context, serviceCollection.BuildServiceProvider(), null);
        Assert.Null(res.Errors);
        Assert.NotNull(res.Data);
        dynamic workflow = res.Data!["workflow"]!;
        Assert.Equal("wf-1", workflow.id);
        var steps = (IEnumerable<dynamic>)workflow.steps;
        Assert.Single(steps);
        var catalog = (IEnumerable<dynamic>)((dynamic)steps.First()).toolCatalog;
        Assert.Single(catalog);
        Assert.Equal("tool-a", ((dynamic)catalog.First()).name);
    }

    /// <summary>
    /// Same as TestAsyncServiceFieldReturningListNestedInsideList but the service returns
    /// Task{List{T}} (a concrete collection type) rather than Task{IEnumerable{T}}.
    /// Verifies that SelectWithNullCheck can be called regardless of the concrete async return type.
    /// </summary>
    [Fact]
    public void TestAsyncServiceFieldReturningConcreteListNestedInsideList()
    {
        var schema = SchemaBuilder.FromObject<WorkflowContext>();
        schema.AddType<WorkflowTool>("WorkflowTool").AddAllFields();

        schema.UpdateType<Step>(type =>
        {
            type.AddField("toolCatalog", "Resolved tool catalog for this step.")
                .ResolveAsync<IWorkflowToolCatalogServiceConcreteReturn>((step, tools) => tools.GetWorkflowToolCatalogAsync(step.WorkflowId));
        });

        var gql = new QueryRequest
        {
            Query =
                @"query BuilderGetWorkflow($id: String) {
                workflow(id: $id) {
                    id
                    steps {
                        id
                        toolCatalog { name }
                    }
                }
            }",
            Variables = new QueryVariables { { "id", "wf-1" } },
        };

        var context = new WorkflowContext();
        context.Workflows.Add(
            new Workflow
            {
                Id = "wf-1",
                Name = "My Workflow",
                Steps = [new Step { Id = "s-1", WorkflowId = "wf-1" }],
            }
        );

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddSingleton<IWorkflowToolCatalogServiceConcreteReturn>(new WorkflowToolCatalogServiceConcreteReturn());

        var res = schema.ExecuteRequestWithContext(gql, context, serviceCollection.BuildServiceProvider(), null);
        Assert.Null(res.Errors);
        Assert.NotNull(res.Data);
        dynamic workflow = res.Data!["workflow"]!;
        Assert.Equal("wf-1", workflow.id);
        var steps = (IEnumerable<dynamic>)workflow.steps;
        Assert.Single(steps);
        var catalog = (IEnumerable<dynamic>)((dynamic)steps.First()).toolCatalog;
        Assert.Single(catalog);
        Assert.Equal("tool-a", ((dynamic)catalog.First()).name);
    }

    private class WorkflowContext
    {
        public List<Workflow> Workflows { get; set; } = [];
    }

    private class Workflow
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public List<Step> Steps { get; set; } = [];

        [GraphQLField]
        public int Echo(int x) => x;

        [GraphQLField]
        public int ManyServices(
            int x,
            WorkflowCounter s0,
            WorkflowCounter s1,
            WorkflowCounter s2,
            WorkflowCounter s3,
            WorkflowCounter s4,
            WorkflowCounter s5,
            WorkflowCounter s6,
            WorkflowCounter s7,
            WorkflowCounter s8,
            WorkflowCounter s9,
            WorkflowCounter s10,
            WorkflowCounter s11,
            WorkflowCounter s12,
            WorkflowCounter s13,
            WorkflowCounter s14
        ) => x;
    }

    private class Step
    {
        public string Id { get; set; } = string.Empty;
        public string WorkflowId { get; set; } = string.Empty;
    }

    private class WorkflowTool
    {
        public string Name { get; set; } = string.Empty;
    }

    private class WorkflowCounter
    {
        public async System.Threading.Tasks.Task<int> OneAsync(string id)
        {
            await System.Threading.Tasks.Task.Delay(10);
            return 7;
        }

        public async System.Threading.Tasks.Task<IDictionary<string, int>> ManyAsync(IEnumerable<string> ids)
        {
            await System.Threading.Tasks.Task.Delay(10);
            return ids.ToDictionary(i => i, _ => 7);
        }
    }

    private interface IWorkflowToolCatalogService
    {
        System.Threading.Tasks.Task<IEnumerable<WorkflowTool>> GetWorkflowToolCatalogAsync(string workflowId);
    }

    private class WorkflowToolCatalogService : IWorkflowToolCatalogService
    {
        public System.Threading.Tasks.Task<IEnumerable<WorkflowTool>> GetWorkflowToolCatalogAsync(string workflowId)
        {
            IEnumerable<WorkflowTool> tools = [new WorkflowTool { Name = "tool-a" }];
            return System.Threading.Tasks.Task.FromResult(tools);
        }
    }

    private interface IWorkflowToolCatalogServiceConcreteReturn
    {
        System.Threading.Tasks.Task<List<WorkflowTool>> GetWorkflowToolCatalogAsync(string workflowId);
    }

    private class WorkflowToolCatalogServiceConcreteReturn : IWorkflowToolCatalogServiceConcreteReturn
    {
        public System.Threading.Tasks.Task<List<WorkflowTool>> GetWorkflowToolCatalogAsync(string workflowId)
        {
            return System.Threading.Tasks.Task.FromResult(new List<WorkflowTool> { new WorkflowTool { Name = "tool-a" } });
        }
    }

    private class JobContext
    {
        [GraphQLIgnore]
        public List<Job> AllJobs { get; set; } = [];

        [GraphQLField("jobs", "Search for jobs")]
        public async Task<IEnumerable<Job>> JobSearch(string search)
        {
            // Simulate async operation
            await System.Threading.Tasks.Task.Delay(1);
            return AllJobs.Where(j => j.Name.Contains(search));
        }

        [GraphQLField("jobsQueryable", "Search for jobs returning IQueryable")]
        public async Task<IQueryable<Job>> JobSearchQueryable(string search)
        {
            // Simulate async operation
            await System.Threading.Tasks.Task.Delay(1);
            return AllJobs.Where(j => j.Name.Contains(search)).AsQueryable();
        }

        [GraphQLField("jobById", "Get a job by ID")]
        public async Task<Job?> GetJobById(int id)
        {
            // Simulate async operation
            await System.Threading.Tasks.Task.Delay(1);
            return AllJobs.FirstOrDefault(j => j.Id == id);
        }

        [GraphQLField("jobCount", "Get total job count")]
        public async Task<int> GetJobCount()
        {
            // Simulate async operation
            await System.Threading.Tasks.Task.Delay(1);
            return AllJobs.Count;
        }
    }

    private class Job
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }
}

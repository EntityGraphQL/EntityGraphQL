using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using EntityGraphQL.Compiler;
using EntityGraphQL.Compiler.EntityQuery;
using EntityGraphQL.Compiler.Util;
using EntityGraphQL.Directives;
using EntityGraphQL.Extensions;
using EntityGraphQL.Schema.Directives;
using EntityGraphQL.Schema.QueryLimits;
using Microsoft.Extensions.Logging;

namespace EntityGraphQL.Schema;

/// <summary>
/// Builds and holds your GraphQL schema definition.
///
/// The schema definition maps an external view of your data model to you internal dotnet model.
/// This allows your internal model to change over time while not break your external API. You can create new versions when needed.
/// </summary>
/// <typeparam name="TContextType">Base Query object context. Ex. DbContext</typeparam>
public class SchemaProvider<TContextType> : ISchemaProvider, IDisposable
{
    public Type QueryContextType => queryType.TypeDotnet;
    public Type MutationType => mutationType.SchemaType.TypeDotnet;
    public Type SubscriptionType => subscriptionType.SchemaType.TypeDotnet;
    public Func<string, string> SchemaFieldNamer { get; }
    public IGqlAuthorizationService AuthorizationService { get; set; }
    public EqlMethodProvider MethodProvider { get; set; }
    private readonly Dictionary<string, ISchemaType> schemaTypes = [];
    private readonly Dictionary<string, IDirectiveProcessor> directives = [];
    private readonly QueryCache queryCache;

    public string QueryContextName => queryType.Name;
    public QueryCache QueryCache => queryCache;

    private readonly SchemaType<TContextType> queryType;
    private readonly ILogger<SchemaProvider<TContextType>>? logger;

    /// <inheritdoc />
    public ILogger? Logger => logger;
    private readonly bool introspectionEnabled;
    private readonly bool isDevelopment;
    private readonly MutationType mutationType;
    private readonly SubscriptionType subscriptionType;
    private readonly Dictionary<Type, IExtensionAttributeHandler> attributeHandlers = [];

    private readonly Dictionary<(Type from, Type to), TryConvertShim> fromToConverters = new();
    private readonly Dictionary<Type, TryConvertShim> toConverters = new();
    private readonly Dictionary<Type, TryConvertShim> fromConverters = new();

    public List<AllowedException> AllowedExceptions { get; } = [];

    // map some types to scalar types
    private readonly Dictionary<Type, GqlTypeInfo> customTypeMappings;
    private static readonly Action<ILogger, Exception> logErrorMessage = LoggerMessage.Define(LogLevel.Error, new EventId(1, "QueryRequest"), "Error executing QueryRequest");
    private static readonly Action<ILogger, string, Exception> logFieldErrorMessage = LoggerMessage.Define<string>(
        LogLevel.Error,
        new EventId(2, "FieldError"),
        "Error executing field '{Field}'"
    );

    public SchemaProvider()
        : this(null, null) { }

    /// <summary>
    /// Create a new GraphQL Schema provider that defines all the types and fields etc.
    /// </summary>
    /// <param name="fieldNamer">A naming function for fields that will be used when using methods that automatically create field names e.g. SchemaType.AddAllFields()</param>
    public SchemaProvider(
        IGqlAuthorizationService? authorizationService = null,
        Func<string, string>? fieldNamer = null,
        ILogger<SchemaProvider<TContextType>>? logger = null,
        bool introspectionEnabled = true,
        bool isDevelopment = false
    )
    {
        AuthorizationService = authorizationService ?? new RoleBasedAuthorization();
        SchemaFieldNamer = fieldNamer ?? SchemaProviderOptions.DefaultFieldNamer;
        MethodProvider = new EqlMethodProvider();
        this.logger = logger;
        this.introspectionEnabled = introspectionEnabled;
        this.isDevelopment = isDevelopment;
        queryCache = new QueryCache();

        // default GQL scalar types
        AddScalarType<int>("Int", "Int scalar");
        AddScalarType<double>("Float", "Float scalar");
        AddScalarType<bool>("Boolean", "Boolean scalar");
        AddScalarType<string>("String", "String scalar");
        AddScalarType<Guid>("ID", "ID scalar");
        AddScalarType<char>("Char", "Char scalar");

        // default custom scalar for DateTime
        AddScalarType<DateTime>("DateTime", "Date with time scalar");
        AddScalarType<DateTimeOffset>("DateTimeOffset", "DateTimeOffset scalar");

        // default custom scalar for TimeSpan
        AddScalarType<TimeSpan>("TimeSpan", "TimeSpan scalar");
        AddScalarType<DateOnly>("DateOnly", "Date value only scalar");
        AddScalarType<TimeOnly>("TimeOnly", "Time value only scalar");

        customTypeMappings = new Dictionary<Type, GqlTypeInfo>
        {
            { typeof(sbyte), new GqlTypeInfo(() => Type("Int"), typeof(sbyte)) },
            { typeof(short), new GqlTypeInfo(() => Type("Int"), typeof(short)) },
            { typeof(ushort), new GqlTypeInfo(() => Type("Int"), typeof(ushort)) },
            { typeof(long), new GqlTypeInfo(() => Type("Int"), typeof(long)) },
            { typeof(ulong), new GqlTypeInfo(() => Type("Int"), typeof(ulong)) },
            { typeof(byte), new GqlTypeInfo(() => Type("Int"), typeof(byte)) },
            { typeof(uint), new GqlTypeInfo(() => Type("Int"), typeof(uint)) },
            { typeof(float), new GqlTypeInfo(() => Type("Float"), typeof(float)) },
            { typeof(decimal), new GqlTypeInfo(() => Type("Float"), typeof(decimal)) },
            { typeof(byte[]), new GqlTypeInfo(() => Type("String"), typeof(byte[])) },
        };

        var queryContext = new SchemaType<TContextType>(this, "Query", null, null, GqlTypes.QueryObject);
        this.queryType = queryContext;
        schemaTypes.Add(queryContext.Name, queryContext);

        // these types are added to the schema if a field is added to the type in ControllerType
        this.mutationType = new MutationType(this, "Mutation", null, null);
        this.subscriptionType = new SubscriptionType(this, "Subscription");

        if (introspectionEnabled)
        {
            // add types first as fields from the other types may refer to these types
            AddEnum<Models.TypeKind>("__TypeKind", "An enum describing what kind of type a given `__Type` is.");
            AddEnum<Models.DirectiveLocation>(
                "__DirectiveLocation",
                "A Directive can be adjacent to many parts of the GraphQL language, a __DirectiveLocation describes one such possible adjacencies."
            );
            var typeElement = AddType<Models.TypeElement>("__Type", "Information about types");
            AddType<Models.EnumValue>("__EnumValue", "Information about enums").AddAllFields();
            AddType<Models.InputValue>(
                    "__InputValue",
                    "Arguments provided to Fields or Directives and the input fields of an InputObject are represented as Input Values which describe their type and optionally a default value."
                )
                .AddAllFields();
            AddType<Models.Directive>("__Directive", "Information about directives").AddAllFields();
            AddType<Models.Field>("__Field", "Information about fields").AddAllFields();
            AddType<Models.Schema>(
                    "__Schema",
                    "A GraphQL Schema defines the capabilities of a GraphQL server. It exposes all available types and directives on the server, as well as the entry points for query, mutation, and subscription operations."
                )
                .AddAllFields();

            // add these fields after the other types as the fields reference those types and by default would auto register under the wrong name
            typeElement.AddAllFields();
            typeElement.ReplaceField(
                "enumValues",
                new { includeDeprecated = false },
                (t, p) => t.EnumValues.Where(f => p.includeDeprecated ? f.IsDeprecated || !f.IsDeprecated : !f.IsDeprecated).ToList(),
                "Enum values available on type"
            );

            SetupIntrospectionTypesAndField();
        }

        var include = new IncludeDirectiveProcessor();
        var skip = new SkipDirectiveProcessor();
        directives.Add(include.Name, include);
        directives.Add(skip.Name, skip);

        AddAttributeHandler(new ObsoleteAttributeHandler());
    }

    /// <summary>
    /// Add a custom type converter to convert query variables into the expected dotnet types. I.e. the incoming variables from
    /// the request which may be strings or JSON into the dotnet types on the argument classes.
    /// For example a string to DateTime converter.
    ///
    /// Uses a from-to converter, when both the source and target types are known.
    ///
    /// EntityGraphQL already handles Guid, DateTime, InputTypes from the schema, arrays/lists, System.Text.Json elements, float/double/decimal/int/short/uint/long/etc
    /// </summary>
    /// <typeparam name="TFrom">The source type to convert from</typeparam>
    /// <typeparam name="TTo">The target type to convert to</typeparam>
    /// <param name="convert">A function that does the conversion</param>
    /// <returns>The schema provider for chaining</returns>
    public ISchemaProvider AddCustomTypeConverter<TFrom, TTo>(Func<TFrom, ISchemaProvider, TTo> convert)
    {
        fromToConverters[(typeof(TFrom), typeof(TTo))] = (object? obj, Type to, ISchemaProvider schema, out object? result) =>
        {
            if (obj == null)
            {
                result = default(TTo);
                return false;
            }
            result = convert((TFrom)obj, schema);
            return true;
        };
        MethodProvider.ExtendIsAnySupportedTypes(typeof(TTo));
        return this;
    }

    /// <summary>
    /// Add a custom type converter to convert query variables into the expected dotnet types. I.e. the incoming variables from
    /// the request which may be strings or JSON into the dotnet types on the argument classes.
    /// For example a string to DateTime converter.
    ///
    /// Uses a from-to converter, when both the source and target types are known.
    ///
    /// EntityGraphQL already handles Guid, DateTime, InputTypes from the schema, arrays/lists, System.Text.Json elements, float/double/decimal/int/short/uint/long/etc
    /// </summary>
    /// <typeparam name="TFrom">The source type to convert from</typeparam>
    /// <typeparam name="TTo">The target type to convert to</typeparam>
    /// <param name="tryConvert">A function that does the conversion, returning true if it worked</param>
    /// <returns>The schema provider for chaining</returns>
    public ISchemaProvider AddCustomTypeConverter<TFrom, TTo>(TypeConverterTryFromTo<TFrom, TTo> tryConvert)
    {
        fromToConverters[(typeof(TFrom), typeof(TTo))] = (object? obj, Type to, ISchemaProvider schema, out object? result) =>
        {
            var ok = tryConvert((TFrom)obj!, schema, out var r);
            result = r;
            return ok;
        };
        MethodProvider.ExtendIsAnySupportedTypes(typeof(TTo));
        return this;
    }

    /// <summary>
    /// Add a custom type converter to convert query variables into the expected dotnet types. I.e. the incoming variables from
    /// the request which may be strings or JSON into the dotnet types on the argument classes.
    /// For example a string to DateTime converter.
    ///
    /// Uses a to-only converter, when only the target type is known.
    ///
    /// EntityGraphQL already handles Guid, DateTime, InputTypes from the schema, arrays/lists, System.Text.Json elements, float/double/decimal/int/short/uint/long/etc
    /// </summary>
    /// <typeparam name="TTo">The target type to convert to</typeparam>
    /// <param name="convert">A function that does the conversion</param>
    /// <returns>The schema provider for chaining</returns>
    public ISchemaProvider AddCustomTypeConverter<TTo>(Func<object?, ISchemaProvider, TTo> convert)
    {
        toConverters[typeof(TTo)] = (object? obj, Type to, ISchemaProvider schema, out object? result) =>
        {
            result = convert(obj, schema);
            return true;
        };
        MethodProvider.ExtendIsAnySupportedTypes(typeof(TTo));
        return this;
    }

    /// <summary>
    /// Add a custom type converter to convert query variables into the expected dotnet types. I.e. the incoming variables from
    /// the request which may be strings or JSON into the dotnet types on the argument classes.
    /// For example a string to DateTime converter.
    ///
    /// Uses a to-only converter, when only the target type is known.
    ///
    /// EntityGraphQL already handles Guid, DateTime, InputTypes from the schema, arrays/lists, System.Text.Json elements, float/double/decimal/int/short/uint/long/etc
    /// </summary>
    /// <typeparam name="TTo">The target type to convert to</typeparam>
    /// <param name="tryConvert">A function that does the conversion, returning true if it worked</param>
    /// <returns>The schema provider for chaining</returns>
    public ISchemaProvider AddCustomTypeConverter<TTo>(TypeConverterTryTo<TTo> tryConvert)
    {
        toConverters[typeof(TTo)] = (object? obj, Type to, ISchemaProvider schema, out object? result) =>
        {
            if (tryConvert(obj, to, schema, out var r))
            {
                result = r;
                return true;
            }
            result = null;
            return false;
        };
        MethodProvider.ExtendIsAnySupportedTypes(typeof(TTo));
        return this;
    }

    /// <summary>
    /// Add a custom type converter to convert query variables into the expected dotnet types. I.e. the incoming variables from
    /// the request which may be strings or JSON into the dotnet types on the argument classes.
    /// For example a string to DateTime converter.
    ///
    /// Uses a from-only converter, when only the source type is known.
    ///
    /// EntityGraphQL already handles Guid, DateTime, InputTypes from the schema, arrays/lists, System.Text.Json elements, float/double/decimal/int/short/uint/long/etc
    /// </summary>
    /// <typeparam name="TFrom">The source type to convert from</typeparam>
    /// <param name="convert">A function that does the conversion</param>
    /// <param name="supportedToTypes">The target types this converter supports</param>
    /// <returns>The schema provider for chaining</returns>
    public ISchemaProvider AddCustomTypeConverter<TFrom>(Func<TFrom, Type, ISchemaProvider, object?> convert, params Type[] supportedToTypes)
    {
        fromConverters[typeof(TFrom)] = (object? obj, Type to, ISchemaProvider schema, out object? result) =>
        {
            result = convert((TFrom)obj!, to, schema);
            return true;
        };

        foreach (var toType in supportedToTypes)
        {
            MethodProvider.ExtendIsAnySupportedTypes(toType);
        }
        return this;
    }

    /// <summary>
    /// Add a custom type converter to convert query variables into the expected dotnet types. I.e. the incoming variables from
    /// the request which may be strings or JSON into the dotnet types on the argument classes.
    /// For example a string to DateTime converter.
    ///
    /// Uses a from-only converter, when only the source type is known.
    ///
    /// EntityGraphQL already handles Guid, DateTime, InputTypes from the schema, arrays/lists, System.Text.Json elements, float/double/decimal/int/short/uint/long/etc
    /// </summary>
    /// <typeparam name="TFrom">The source type to convert from</typeparam>
    /// <param name="tryConvert">A function that does the conversion, returning true if it worked</param>
    /// <param name="supportedToTypes">The target types this converter supports</param>
    /// <returns>The schema provider for chaining</returns>
    public ISchemaProvider AddCustomTypeConverter<TFrom>(TypeConverterTryFrom<TFrom> tryConvert, params Type[] supportedToTypes)
    {
        fromConverters[typeof(TFrom)] = (object? obj, Type to, ISchemaProvider schema, out object? result) =>
        {
            return tryConvert((TFrom)obj!, to, schema, out result);
        };

        foreach (var toType in supportedToTypes)
        {
            MethodProvider.ExtendIsAnySupportedTypes(toType);
        }
        return this;
    }

    public bool TryConvertCustom(object? value, Type toType, out object? result)
    {
        var fromType = value?.GetType();

        if (TryConvertFromTo(value, fromType, toType, out result))
        {
            return true;
        }
        if (TryConvertToOnly(value, toType, out result))
        {
            return true;
        }
        if (TryConvertFromOnly(value, fromType, toType, out result))
        {
            return true;
        }

        result = null;
        return false;
    }

    private bool TryConvertFromTo(object? value, Type? fromType, Type toType, out object? result)
    {
        // walk the base-type chain so a converter registered for a base type (e.g. Newtonsoft's JToken)
        // matches values of its subclasses (JArray/JValue/JObject) - the most derived registration wins
        for (var type = fromType; type != null; type = type.BaseType)
        {
            if (fromToConverters.TryGetValue((type, toType), out var shim))
            {
                return shim(value, toType, this, out result);
            }
        }
        result = null;
        return false;
    }

    private bool TryConvertToOnly(object? value, Type toType, out object? result)
    {
        if (toConverters.TryGetValue(toType, out var shim))
        {
            return shim(value, toType, this, out result);
        }
        result = null;
        return false;
    }

    private bool TryConvertFromOnly(object? value, Type? fromType, Type toType, out object? result)
    {
        // walk the base-type chain so a converter registered for a base type (e.g. Newtonsoft's JToken)
        // matches values of its subclasses (JArray/JValue/JObject) - the most derived registration wins
        for (var type = fromType; type != null; type = type.BaseType)
        {
            if (fromConverters.TryGetValue(type, out var shim))
            {
                return shim(value, toType, this, out result);
            }
        }
        result = null;
        return false;
    }

    private delegate bool TryConvertShim(object? value, Type toType, ISchemaProvider schema, out object? result);

    private void SetupIntrospectionTypesAndField()
    {
        if (!introspectionEnabled)
            return;

        // evaluate Fields lazily so we don't end up in endless loop
        // The QueryRequestContext is injected by the engine so introspection only shows the requesting user
        // the types/fields they are authorized to access. ToGraphQLSchemaString() still outputs the full schema;
        // ToGraphQLSchemaString(requestContext) applies the same filtering to SDL.
        Type<Models.TypeElement>("__Type")
            .ReplaceField("fields", new { includeDeprecated = false }, "Fields available on type")
            .Resolve<QueryRequestContext>((t, p, requestContext) => SchemaIntrospection.BuildFieldsForType(this, t.Name!, t.Kind, p.includeDeprecated, requestContext))
            .AsService();

        // per the GraphQL spec (September 2025) deprecated arguments/input fields are hidden unless includeDeprecated is true
        Type<Models.TypeElement>("__Type")
            .ReplaceField(
                "inputFields",
                new { includeDeprecated = false },
                (t, p) => t.InputFields != null ? t.InputFields.Where(f => p.includeDeprecated || !f.IsDeprecated).ToArray() : null,
                "Input fields on the type"
            );
        Type<Models.Field>("__Field")
            .ReplaceField("args", new { includeDeprecated = false }, (f, p) => f.Args.Where(a => p.includeDeprecated || !a.IsDeprecated), "Arguments for the field");
        Type<Models.Directive>("__Directive")
            .ReplaceField("args", new { includeDeprecated = false }, (d, p) => d.Args.Where(a => p.includeDeprecated || !a.IsDeprecated), "Arguments for the directive");
        Type<Models.TypeElement>("__Type").ReplaceField("kind", t => t.Kind!, "The kind of type").Returns("__TypeKind");
        Type<Models.Directive>("__Directive").ReplaceField("locations", d => d.Locations, "Where the directive can be used").Returns("__DirectiveLocation");
        // per the GraphQL spec (September 2026) deprecated directives are hidden unless includeDeprecated is true
        Type<Models.Schema>("__Schema")
            .ReplaceField("directives", new { includeDeprecated = false }, (s, p) => s.Directives.Where(d => p.includeDeprecated || !d.IsDeprecated), "Directives supported by the schema");

        Query()
            .ReplaceField("__schema", "Introspection of the schema")
            .Resolve<QueryRequestContext>((db, requestContext) => SchemaIntrospection.Make(this, requestContext))
            .Returns("__Schema")
            .AsService();
        Query()
            // __type is nullable per the GraphQL spec - an unknown (or unauthorized) type name returns null, not an error
            .ReplaceField("__type", new { name = ArgumentHelper.Required<string>() }, "Query a type by name")
            .Resolve<QueryRequestContext>((db, p, requestContext) => SchemaIntrospection.Make(this, requestContext).Types.FirstOrDefault(s => s.Name == p.name))
            .Returns("__Type")
            .AsService();
    }

    /// <summary>
    /// Execute a query using this schema.
    /// </summary>
    /// <param name="gql">The GraphQL query document</param>
    /// <param name="serviceProvider">A service provider used for looking up the context dependency and services in field selections and mutations</param>
    /// <param name="user">Optional user/ClaimsPrincipal to check access for queries</param>
    /// <param name="options"></param>
    /// <returns></returns>
    public QueryResult ExecuteRequest(QueryRequest gql, IServiceProvider serviceProvider, ClaimsPrincipal? user, ExecutionOptions? options = null)
    {
        return ExecuteRequestAsync(gql, serviceProvider, user, options).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Execute a query using this schema.
    /// </summary>
    /// <param name="gql">The GraphQL query document</param>
    /// <param name="serviceProvider">A service provider used for looking up the context dependency and services in field selections and mutations</param>
    /// <param name="user">Optional user/ClaimsPrincipal to check access for queries</param>
    /// <param name="options"></param>
    /// <returns></returns>
    public async Task<QueryResult> ExecuteRequestAsync(QueryRequest gql, IServiceProvider serviceProvider, ClaimsPrincipal? user, ExecutionOptions? options = null)
    {
        return await DoExecuteRequestAsync(gql, default, serviceProvider, user, options, CancellationToken.None);
    }

    /// <summary>
    /// Execute a query using this schema with cancellation support.
    /// </summary>
    /// <param name="gql">The query</param>
    /// <param name="serviceProvider">A service provider used for looking up dependencies of field selections and mutations</param>
    /// <param name="user">ClaimsPrincipal user to check access against</param>
    /// <param name="options">Execution options</param>
    /// <param name="cancellationToken">Cancellation token for async operations</param>
    /// <returns></returns>
    public async Task<QueryResult> ExecuteRequestAsync(QueryRequest gql, IServiceProvider serviceProvider, ClaimsPrincipal? user, ExecutionOptions? options, CancellationToken cancellationToken)
    {
        return await DoExecuteRequestAsync(gql, default, serviceProvider, user, options, cancellationToken);
    }

    /// <summary>
    /// Execute a query using this schema.
    /// </summary>
    /// <param name="gql">The query</param>
    /// <param name="context">The context object. An instance of the context the schema was build from. This is used anywhere the context is required</param>
    /// <param name="serviceProvider">A service provider used for looking up dependencies of field selections and mutations</param>
    /// <param name="user">Optional user/ClaimsPrincipal to check access for queries</param>
    /// <param name="options"></param>
    /// <returns></returns>
    public QueryResult ExecuteRequestWithContext(QueryRequest gql, TContextType context, IServiceProvider? serviceProvider, ClaimsPrincipal? user, ExecutionOptions? options = null)
    {
        return ExecuteRequestWithContextAsync(gql, context, serviceProvider, user, options).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Execute a query using this schema.
    /// </summary>
    /// <param name="gql">The query</param>
    /// <param name="context">The context object. An instance of the context the schema was build from. This is used anywhere the context is required</param>
    /// <param name="serviceProvider">A service provider used for looking up dependencies of field selections and mutations</param>
    /// <param name="user">Optional user/ClaimsPrincipal to check access for queries</param>
    /// <param name="options"></param>
    /// <returns></returns>
    public async Task<QueryResult> ExecuteRequestWithContextAsync(QueryRequest gql, TContextType context, IServiceProvider? serviceProvider, ClaimsPrincipal? user, ExecutionOptions? options = null)
    {
        return await DoExecuteRequestAsync(gql, context, serviceProvider, user, options, CancellationToken.None);
    }

    private async Task<QueryResult> DoExecuteRequestAsync(
        QueryRequest gql,
        TContextType? overwriteContext,
        IServiceProvider? serviceProvider,
        ClaimsPrincipal? user,
        ExecutionOptions? options,
        CancellationToken cancellationToken = default
    )
    {
        QueryResult result;
        try
        {
            options ??= new ExecutionOptions();
            GraphQLDocument? compiledQuery = null;
            if (options.EnablePersistedQueries)
            {
                var persistedQuery = (PersistedQueryExtension?)ExpressionUtil.ConvertObjectType(gql.Extensions.GetValueOrDefault("persistedQuery"), typeof(PersistedQueryExtension), null);
                if (persistedQuery != null && persistedQuery.Version != 1)
                    throw new EntityGraphQLException(GraphQLErrorCategory.DocumentError, "PersistedQueryNotSupported");

                string? hash = persistedQuery?.Sha256Hash;

                if (hash == null && gql.Query == null)
                    throw new EntityGraphQLException(GraphQLErrorCategory.DocumentError, "Please provide a persisted query hash or a query string");

                if (hash != null)
                {
                    compiledQuery = queryCache.GetCompiledQueryWithHash(hash);
                    if (compiledQuery == null && gql.Query == null)
                        throw new EntityGraphQLException(GraphQLErrorCategory.ExecutionError, "PersistedQueryNotFound");
                    else if (compiledQuery == null)
                    {
                        compiledQuery = GraphQLParser.Parse(gql, this);
                        queryCache.AddCompiledQuery(hash, compiledQuery);
                    }
                }
                else if (compiledQuery == null)
                {
                    // if here they sent query with no hash
                    // persisted queries will not auto cache it (only when you provide the hash) but is QueryCache is enabled we will cache it
                    if (options.EnableQueryCache)
                        compiledQuery = CompileQueryWithCache(gql, options);
                    else
                        compiledQuery = GraphQLParser.Parse(gql, this);
                }
            }
            else if (options.EnableQueryCache)
            {
                compiledQuery = CompileQueryWithCache(gql, options);
            }
            else
            {
                // no cache
                if (gql.Query == null)
                {
                    string? hash = ((PersistedQueryExtension?)ExpressionUtil.ConvertObjectType(gql.Extensions.GetValueOrDefault("persistedQuery"), typeof(PersistedQueryExtension), null))?.Sha256Hash;
                    if (hash != null)
                        throw new EntityGraphQLException(GraphQLErrorCategory.DocumentError, "PersistedQueryNotSupported");

                    throw new EntityGraphQLException(GraphQLErrorCategory.DocumentError, "Query field must be set unless you are using persisted queries");
                }

                compiledQuery = GraphQLParser.Parse(gql, this);
            }

            QueryLimitsValidator.Validate(compiledQuery, gql.OperationName, gql.Variables, options, serviceProvider);

            var fieldRateLimiter = options.FieldRateLimitService ?? (IFieldRateLimitService?)serviceProvider?.GetService(typeof(IFieldRateLimitService));
            AggregateFieldRateLimitLease? leases = null;
            if (fieldRateLimiter != null)
                leases = await FieldRateLimitExecutor.AcquireAsync(compiledQuery, gql.OperationName, fieldRateLimiter, user, options.RateLimitUserKeySelector, cancellationToken);

            // let the authorization service do any async work (e.g. policy evaluation) up front - the
            // IsAuthorized calls made while compiling the query are synchronous
            var requestAuthService = await AuthorizationService.PrepareForRequestAsync(this, user, cancellationToken);

            try
            {
                result = await compiledQuery.ExecuteQueryAsync(
                    overwriteContext,
                    serviceProvider,
                    gql.Variables,
                    gql.OperationName,
                    new QueryRequestContext(requestAuthService, user),
                    options,
                    cancellationToken
                );
            }
            finally
            {
                leases?.Dispose();
            }
        }
        catch (Exception ex)
        {
            return HandleException(ex, cancellationToken);
        }

        return result;
    }

    private QueryResult HandleException(Exception exception, CancellationToken cancellationToken)
    {
        if (!ExecutableGraphQLStatement.IsRequestCancellation(exception, cancellationToken))
            LogException(exception);

        var result = new QueryResult();
        result.AddErrors(GenerateErrors(exception).Distinct());

        return result;
    }

    /// <inheritdoc />
    public void LogException(Exception exception, string? fieldName = null)
    {
        if (logger == null)
            return;
        if (fieldName != null)
            logFieldErrorMessage(logger, fieldName, exception);
        else
            logErrorMessage(logger, exception);
    }

    public IEnumerable<GraphQLError> GenerateErrors(Exception exception, string? fieldName = null)
    {
        return exception switch
        {
            AggregateException aggregateException => aggregateException.InnerExceptions.SelectMany(ie => GenerateErrors(ie, fieldName)),
            EntityGraphQLFieldException fieldException => [new GraphQLError(AllowedExceptionMessage(fieldException, fieldName), fieldName == null ? null : [fieldName], null)],
            EntityGraphQLException graphqlException => graphqlException.Messages.Select(m => new GraphQLError(
                m,
                graphqlException.Path,
                (IDictionary<string, object>?)graphqlException.Extensions,
                graphqlException.Location != null ? [graphqlException.Location] : null
            )),
            TargetInvocationException targetInvocationException => GenerateErrors(targetInvocationException.InnerException!, fieldName),
            _ => [new GraphQLError(AllowedExceptionMessage(exception, fieldName), fieldName == null ? null : [fieldName], null)],
        };
    }

    public string AllowedExceptionMessage(Exception exception, string? fieldName = null)
    {
        var message = IsAllowedException(exception) ? exception.Message : "Error occurred";
        if (fieldName != null)
            message = $"Field '{fieldName}' - {message}";
        return message;
    }

    public bool IsAllowedException(Exception exception) =>
        isDevelopment || AllowedExceptions.Any(e => e.IsAllowed(exception)) || exception.GetType().GetCustomAttribute<AllowedExceptionAttribute>() != null;

    private GraphQLDocument CompileQueryWithCache(QueryRequest gql, ExecutionOptions executionOptions)
    {
        GraphQLDocument? compiledQuery;
        // try to get the compiled query from the cache
        // cache the result
        if (gql.Query == null)
        {
            string? phash = ((PersistedQueryExtension?)ExpressionUtil.ConvertObjectType(gql.Extensions.GetValueOrDefault("persistedQuery"), typeof(PersistedQueryExtension), null))?.Sha256Hash;
            if (phash != null)
                throw new EntityGraphQLException(GraphQLErrorCategory.DocumentError, "PersistedQueryNotSupported");
            throw new EntityGraphQLException(GraphQLErrorCategory.DocumentError, "Query field must be set unless you are using persisted queries");
        }

        (compiledQuery, var hash) = queryCache.GetCompiledQuery(gql.Query, null);
        if (compiledQuery == null)
        {
            compiledQuery = GraphQLParser.Parse(gql, this);
            queryCache.AddCompiledQuery(hash, compiledQuery);
        }

        return compiledQuery;
    }

    /// <summary>
    /// Add a new Object type into the schema with TBaseType as its context.
    /// </summary>
    /// <param name="name">Name of the type</param>
    /// <param name="description">description of the type</param>
    /// <typeparam name="TBaseType"></typeparam>
    /// <returns>The added type for further changes via chaining</returns>
    public SchemaType<TBaseType> AddType<TBaseType>(string name, string? description)
    {
        var gqlType =
            typeof(TBaseType).IsAbstract || typeof(TBaseType).IsInterface ? GqlTypes.Interface
            : typeof(TBaseType).IsEnum ? GqlTypes.Enum
            : GqlTypes.QueryObject;
        var schemaType = new SchemaType<TBaseType>(this, name, description, null, gqlType);
        FinishAddingType(typeof(TBaseType), schemaType);
        return schemaType;
    }

    /// <summary>
    /// Add a new Object type into the schema with contextType as its context
    /// </summary>
    /// <param name="contextType"></param>
    /// <param name="name">Name of the type</param>
    /// <param name="description">description of the type</param>
    /// <returns>The added type for further changes via chaining</returns>
    public ISchemaType AddType(Type contextType, string name, string? description = null)
    {
        var gqlType = contextType.IsAbstract || contextType.IsInterface ? GqlTypes.Interface : GqlTypes.QueryObject;
        var newType = (ISchemaType)Activator.CreateInstance(typeof(SchemaType<>).MakeGenericType(contextType), this, contextType, name, description, null, gqlType, null)!;
        FinishAddingType(contextType, newType);
        return newType;
    }

    /// <summary>
    /// Add a new Object type into the schema with TBaseType as its context
    /// </summary>
    /// <typeparam name="TBaseType"></typeparam>
    /// <param name="name">Name of the type</param>
    /// <param name="description">description of the type</param>
    /// <param name="updateFunc">Callback called with the schema type where you can further update the type</param>
    public SchemaType<TBaseType> AddType<TBaseType>(string name, string description, Action<SchemaType<TBaseType>> updateFunc)
    {
        var type = AddType<TBaseType>(name, description);
        updateFunc(type);
        return type;
    }

    /// <summary>
    /// Adds a new Object type into the schema. The name defaults to the TBaseType name
    /// </summary>
    /// <param name="description">description of the type</param>
    /// <typeparam name="TBaseType"></typeparam>
    /// <returns>The added type for further changes via chaining</returns>
    public SchemaType<TBaseType> AddType<TBaseType>(string description)
    {
        var name = SchemaBuilder.BuildTypeName(typeof(TBaseType));
        return AddType<TBaseType>(name, description);
    }

    public ISchemaType AddType(ISchemaType schemaType)
    {
        FinishAddingType(schemaType.TypeDotnet, schemaType);
        return schemaType;
    }

    private void FinishAddingType(Type contextType, ISchemaType tt)
    {
        tt.RequiredAuthorization = AuthorizationService.GetRequiredAuthFromType(contextType);
        if (string.IsNullOrEmpty(tt.Description))
        {
            tt.Description = contextType.GetCustomAttribute<DescriptionAttribute>()?.Description;
        }
        schemaTypes.Add(tt.Name, tt);
    }

    /// <summary>
    /// Remove TType from the schema
    /// </summary>
    /// <typeparam name="TType"></typeparam>
    /// <returns>The SchemaProvider</returns>
    public ISchemaProvider RemoveType<TType>()
    {
        return RemoveType(GetSchemaType(typeof(TType), false, null).Name);
    }

    /// <summary>
    /// Remove TType from the schema
    /// </summary>
    /// <param name="schemaType"></param>
    /// <returns>The SchemaProvider</returns>
    public ISchemaProvider RemoveType(string schemaType)
    {
        schemaTypes.Remove(schemaType);
        return this;
    }

    /// <summary>
    /// Add a GraphQL Input Object type to the schema. Input types are objects used in arguments of fields or mutations
    /// </summary>
    /// <param name="name">Name of the type. Used as passed. Case sensitive</param>
    /// <param name="description">Description of the input type</param>
    /// <typeparam name="TBaseType"></typeparam>
    /// <returns>The added type for further changes via chaining</returns>
    public SchemaType<TBaseType> AddInputType<TBaseType>(string name, string? description = null)
    {
        return (SchemaType<TBaseType>)AddInputType(typeof(TBaseType), name, description);
    }

    /// <summary>
    /// Add a GraphQL Input Object type to the schema. Input types are objects used in arguments of fields or mutations
    /// </summary>
    /// <param name="name">Name of the type. Used as passed. Case sensitive</param>
    /// <param name="description">Description of the input type</param>
    /// <returns>The added type for further changes via chaining</returns>
    public ISchemaType AddInputType(Type type, string name, string? description = null)
    {
        var newType = (ISchemaType)Activator.CreateInstance(typeof(SchemaType<>).MakeGenericType(type), this, type, name, description, null, GqlTypes.InputObject, null)!;
        FinishAddingType(type, newType);

        return newType;
    }

    /// <summary>
    /// Adds a new scalar type defined to the schema. Dotnet types of clrType will be treated as gqlTypeName
    /// </summary>
    /// <param name="clrType">Dotnet type to mapp to a scalar</param>
    /// <param name="gqlTypeName">GraphQL scalar type name</param>
    /// <param name="description">Description of the scalar type</param>
    /// <returns>The added type for further changes via chaining</returns>
    public ISchemaType AddScalarType(Type clrType, string gqlTypeName, string? description = null)
    {
        var schemaType = (ISchemaType)Activator.CreateInstance(typeof(SchemaType<>).MakeGenericType(clrType), this, gqlTypeName, description, null, GqlTypes.Scalar, null)!;
        schemaTypes.Add(gqlTypeName, schemaType);
        return schemaType;
    }

    /// <summary>
    /// Adds a new scalar type defined to the schema. Dotnet types of TType will be treated as gqlTypeName
    /// </summary>
    /// <param name="gqlTypeName">GraphQL scalar type name</param>
    /// <param name="description">Description of the scalar type</param>
    /// <returns>The added type for further changes via chaining</returns>
    public SchemaType<TType> AddScalarType<TType>(string gqlTypeName, string? description = null)
    {
        var schemaType = new SchemaType<TType>(this, gqlTypeName, description, null, GqlTypes.Scalar);
        schemaTypes.Add(gqlTypeName, schemaType);
        return schemaType;
    }

    /// <summary>
    /// Add any methods marked with GraphQLMutationAttribute in the given object to the schema. Method names are added as using fieldNamer
    /// </summary>
    /// <typeparam name="TType"></typeparam>
    /// <param name="options">Options for the schema builder</param>
    public void AddMutationsFrom<TType>(SchemaBuilderOptions? options = null)
        where TType : class
    {
        mutationType.AddFrom<TType>(options);
    }

    /// <summary>
    /// Add root query fields from methods marked with GraphQLFieldAttribute in the given class. Lets you group
    /// related query field definitions into classes instead of many Query().AddField() calls.
    /// TType must implement IFieldsFor&lt;TContextType&gt; (the schema's query context type).
    /// Shortcut for Query().AddFieldsFrom&lt;TType&gt;(options).
    /// </summary>
    /// <typeparam name="TType">Class containing [GraphQLField] marked methods, implementing IFieldsFor&lt;TContextType&gt;</typeparam>
    /// <param name="options">Options for the schema builder</param>
    public void AddQueryFieldsFrom<TType>(SchemaBuilderOptions? options = null)
        where TType : class, IFieldsFor<TContextType>
    {
        queryType.AddFieldsFrom<TType>(options);
    }

    /// <summary>
    /// Search for a GraphQL type with the given name. Lookup is only done by name.
    ///
    /// Customer type mappings are not searched
    ///
    /// Use the Type<T>() methods for returning typed SchemaType<T>
    /// </summary>
    /// <param name="typeName"></param>
    /// <returns>An ISchemaType if the type is found in the schema</returns>
    /// <exception cref="EntityGraphQLException">If type name not found</exception>
    public ISchemaType GetSchemaType(string typeName, QueryRequestContext? requestContext)
    {
        if (schemaTypes.TryGetValue(typeName, out var schemaType))
            return CheckTypeAccess(schemaType, requestContext);

        throw new EntityGraphQLException(GraphQLErrorCategory.ExecutionError, $"Type {typeName} not found in schema");
    }

    public ISchemaType GetSchemaType(Type dotnetType, QueryRequestContext? requestContext) => GetSchemaType(dotnetType, false, requestContext);

    /// <summary>
    /// Search for a GraphQL type with the given name. Lookup is done by DotNet type first.
    /// Then by the type name. Then the customTypeMappings are searched
    ///
    /// Use the Type<T>() methods for returning typed SchemaType<T>
    /// </summary>
    public ISchemaType GetSchemaType(Type dotnetType, bool inputTypesOnly, QueryRequestContext? requestContext)
    {
        if (TryGetSchemaType(dotnetType, inputTypesOnly, out var schemaType, requestContext))
            return schemaType!;
        throw new EntityGraphQLException(GraphQLErrorCategory.ExecutionError, $"No schema type found for dotnet type '{dotnetType.Name}'. Make sure you add it or add a type mapping.");
    }

    public bool TryGetSchemaType(Type dotnetType, bool inputTypesOnly, out ISchemaType? schemaType, QueryRequestContext? requestContext)
    {
        // look up by the actual type not the name
        schemaType =
            schemaTypes
                .Values.WhereWhen(t => t.GqlType == GqlTypes.Scalar || t.GqlType == GqlTypes.Enum || t.GqlType == GqlTypes.InputObject, inputTypesOnly)
                .FirstOrDefault(t => t.TypeDotnet == dotnetType) ?? schemaTypes.GetValueOrDefault(dotnetType.Name);
        if (inputTypesOnly && schemaType?.GqlType.IsNotValidForInput() == true)
        {
            // chance the Type has an input type that inherits from it
            schemaType = schemaTypes.Values.Where(t => dotnetType.IsAssignableFrom(t.TypeDotnet) && t.GqlType == GqlTypes.InputObject).FirstOrDefault();
        }

        if (schemaType == null && customTypeMappings.TryGetValue(dotnetType, out var typeInfo))
        {
            schemaType = typeInfo.SchemaType;
        }
        if (schemaType == null)
            return false;
        schemaType = CheckTypeAccess(schemaType, requestContext);
        return true;
    }

    public ISchemaType CheckTypeAccess(ISchemaType schemaType, QueryRequestContext? requestContext)
    {
        if (requestContext == null)
            return schemaType;

        if (!requestContext.AuthorizationService.IsAuthorized(requestContext.User, schemaType.RequiredAuthorization))
            throw new EntityGraphQLFieldException($"You are not authorized to access the '{schemaType.Name}' type.");

        return schemaType;
    }

    /// <summary>
    /// Get registered type by TType name
    /// </summary>
    /// <typeparam name="TType"></typeparam>
    /// <returns>The typed SchemaType<TType> object for configuration</returns>
    public SchemaType<TType> Type<TType>()
    {
        return (SchemaType<TType>)GetSchemaType(typeof(TType), false, null);
    }

    /// <summary>
    /// Get registered type by schema type name
    /// </summary>
    /// <typeparam name="TType"></typeparam>
    /// <param name="typeName"></param>
    /// <returns>The typed SchemaType<TType> object for configuration</returns>
    public SchemaType<TType> Type<TType>(string typeName)
    {
        return (SchemaType<TType>)GetSchemaType(typeName, null);
    }

    /// <summary>
    /// Search for a GraphQL type with the given name. Lookup is only done by name.
    ///
    /// Customer type mappings are not searched
    ///
    /// Use the Type<T>() methods for returning typed SchemaType<T>
    /// </summary>
    /// <param name="typeName"></param>
    /// <returns>An ISchemaType if the type is found in the schema</returns>
    public ISchemaType Type(string typeName)
    {
        return GetSchemaType(typeName, null);
    }

    public ISchemaType Type(Type type)
    {
        return GetSchemaType(type, false, null);
    }

    public SchemaType<TType> Type<TType>(Type type)
    {
        return (SchemaType<TType>)GetSchemaType(type, false, null);
    }

    /// <summary>
    /// Find a schema type for TType and update the type with the configure callback
    /// </summary>
    /// <typeparam name="TType"></typeparam>
    /// <param name="configure"></param>
    public void UpdateType<TType>(Action<SchemaType<TType>> configure) => configure(Type<TType>());

    /// <summary>
    /// Returns true if the schema has a type by name defined
    /// </summary>
    /// <param name="typeName"></param>
    /// <returns>True if found. False if not</returns>
    public bool HasType(string typeName)
    {
        if (typeName == QueryContextName)
            return true;

        foreach (var schemaType in schemaTypes.Values)
        {
            if (schemaType.Name == typeName)
                return true;
        }
        foreach (var mappingType in customTypeMappings.Keys)
        {
            if (mappingType.Name == typeName)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns true if the schema has a type that has the given dotnet type as its base context
    /// </summary>
    /// <param name="type"></param>
    /// <returns>True if found. False if not</returns>
    public bool HasType(Type type)
    {
        if (type == queryType.TypeDotnet)
            return true;

        foreach (var schemaType in schemaTypes.Values)
        {
            if (schemaType.TypeDotnet == type)
                return true;
        }
        return customTypeMappings.ContainsKey(type);
    }

    /// <summary>
    /// Add a mapping from a Dotnet type to a GraphQL schema type name. Make sure you have added the GraphQL type
    /// in the schema as a Scalar type or full type
    ///
    /// E.g. schema.AddTypeMapping<NpgsqlPolygon>("[Point!]!");
    /// </summary>
    /// <param name="gqlType">The GraphQL schema type in full form. E.g. [Int!]!, [Int], Int, etc.</param>
    /// <typeparam name="TFromType"></typeparam>
    public void AddTypeMapping<TFromType>(string gqlType)
    {
        var typeInfo = GqlTypeInfo.FromGqlType(this, typeof(TFromType), gqlType);
        // add mapping
        customTypeMappings.Add(typeof(TFromType), typeInfo);
        SetupIntrospectionTypesAndField();
    }

    /// <summary>
    /// Get the GqlTypeInfo for a custom type mapping of dotnetType.
    /// Returns null if there is no mapping
    /// </summary>
    /// <param name="dotnetType"></param>
    /// <returns></returns>
    public GqlTypeInfo? GetCustomTypeMapping(Type dotnetType)
    {
        if (customTypeMappings.TryGetValue(dotnetType, out var typeInfo))
            // a copy - callers use this as a field's ReturnType, which is mutable (IsNullable(), Returns()).
            // Handing out the registered instance let one field's IsNullable() rewrite the mapping for every
            // field of that dotnet type, including ones added later
            return typeInfo.Copy();
        return null;
    }

    /// <summary>
    /// Return the Root Query schema type. Use this to add/remove/modify fields to the root query
    /// </summary>
    /// <returns>Root query schema type</returns>
    public SchemaType<TContextType> Query() => queryType;

    /// <summary>
    /// Provide a callback to update the root query schema type - add/remove/modify fields to the root query
    /// </summary>
    public void UpdateQuery(Action<SchemaType<TContextType>> configure) => configure(queryType);

    /// <summary>
    /// Return the Root Mutation schema type. Use this to add/remove/modify mutation fields
    /// </summary>
    /// <returns>Root mutation schema type</returns>
    public MutationType Mutation() => mutationType;

    /// <summary>
    /// Provide a callback to update the root query schema type - add/remove/modify fields to the root query
    /// </summary>
    public void UpdateMutation(Action<MutationType> configure) => configure(mutationType);

    /// <summary>
    /// Add an Enum type to the schema
    /// </summary>
    /// <param name="name"></param>
    /// <param name="type"></param>
    /// <param name="description"></param>
    public ISchemaType AddEnum(string name, Type type, string description)
    {
        var schemaType = (ISchemaType)Activator.CreateInstance(typeof(SchemaType<>).MakeGenericType(type), this, type, name, description, null, GqlTypes.Enum, null)!;
        FinishAddingType(type, schemaType);
        return schemaType.AddAllFields();
    }

    /// <summary>
    /// Add an Enum type to the schema
    /// </summary>
    /// <param name="name"></param>
    /// <param name="description"></param>
    public SchemaType<TEnum> AddEnum<TEnum>(string name, string description)
    {
        return (SchemaType<TEnum>)AddEnum(name, typeof(TEnum), description);
    }

    /// <summary>
    /// Add an interface type to the schema
    /// </summary>
    /// <param name="type"></param>
    /// <param name="name"></param>
    /// <param name="description"></param>
    /// <returns></returns>
    public ISchemaType AddInterface(Type type, string name, string? description = null)
    {
        var schemaType = (ISchemaType)Activator.CreateInstance(typeof(SchemaType<>).MakeGenericType(type), this, type, name, description, null, GqlTypes.Interface, null)!;
        FinishAddingType(type, schemaType);
        return schemaType;
    }

    /// <summary>
    /// Add an interface type to the schema
    /// </summary>
    /// <param name="name"></param>
    /// <param name="description"></param>
    /// <returns></returns>
    public ISchemaType AddInterface<TInterface>(string name, string? description = null)
    {
        var schemaType = new SchemaType<TInterface>(this, typeof(TInterface), name, description, null, GqlTypes.Interface);
        FinishAddingType(typeof(TInterface), schemaType);
        return schemaType;
    }

    /// <summary>
    /// Add an union type to the schema
    /// </summary>
    /// <param name="type"></param>
    /// <param name="name"></param>
    /// <param name="description"></param>
    /// <returns></returns>
    public ISchemaType AddUnion(Type type, string name, string? description = null)
    {
        var schemaType = new SchemaType<object>(this, type, name, description, null, GqlTypes.Union);
        FinishAddingType(type, schemaType);
        return schemaType;
    }

    /// <summary>
    /// Add an union type to the schema
    /// </summary>
    /// <param name="name"></param>
    /// <param name="description"></param>
    /// <returns></returns>
    public ISchemaType AddUnion<TInterface>(string name, string? description = null)
    {
        var schemaType = new SchemaType<TInterface>(this, typeof(TInterface), name, description, null, GqlTypes.Union);
        FinishAddingType(typeof(TInterface), schemaType);
        return schemaType;
    }

    /// <summary>
    /// Return a list of all Enum types in the schema
    /// </summary>
    /// <returns></returns>
    public List<ISchemaType> GetEnumTypes()
    {
        return schemaTypes.Values.Where(t => t.IsEnum).ToList();
    }

    /// <summary>
    /// Builds a GraphQL schema definition from the schema.
    /// </summary>
    /// <param name="includeDescriptions">Include descriptions (doc strings) in the output. Defaults to true</param>
    /// <returns>String containing the schema definition</returns>
    public string ToGraphQLSchemaString(bool includeDescriptions = true)
    {
        return SchemaGenerator.Make(this, includeDescriptions);
    }

    /// <summary>
    /// Builds a GraphQL schema definition containing only the types and fields the user in <paramref name="requestContext"/>
    /// is authorized to access - the same rules introspection and query execution apply. Useful when handing a schema to a
    /// user or an AI agent where fields they cannot query are noise (or information they should not have).
    ///
    /// Prefer <see cref="ToGraphQLSchemaStringAsync"/>, which uses this schema's <see cref="AuthorizationService"/>. A
    /// QueryRequestContext built with a null authorization service falls back to role checks, so a schema using policies or
    /// a custom service would be filtered by the wrong rules. If you build the context yourself, build it from
    /// <c>await AuthorizationService.PrepareForRequestAsync(schema, user)</c> as query execution does.
    /// </summary>
    /// <param name="requestContext">The user and authorization service to filter by. Null outputs the full schema</param>
    /// <param name="includeDescriptions">Include descriptions (doc strings) in the output. Defaults to true</param>
    /// <returns>String containing the schema definition</returns>
    public string ToGraphQLSchemaString(QueryRequestContext? requestContext, bool includeDescriptions = true)
    {
        return SchemaGenerator.Make(this, includeDescriptions, requestContext);
    }

    /// <summary>
    /// Builds a GraphQL schema definition containing only the types and fields <paramref name="user"/> is authorized to
    /// access, using this schema's <see cref="AuthorizationService"/> exactly as query execution does. The result is
    /// self-consistent SDL: a type left empty by the filtering is removed along with everything referring to it.
    ///
    /// A user who can see no query fields gets a bare <c>type Query</c> - it parses, but schema validation (e.g. graphql-js
    /// validateSchema) rejects a type with no fields. No valid SDL exists for that user; check for it if it matters to you.
    /// </summary>
    /// <param name="user">The user to filter by. Null is an anonymous user (not "no filtering" - use ToGraphQLSchemaString() for that)</param>
    /// <param name="includeDescriptions">Include descriptions (doc strings) in the output. Defaults to true</param>
    /// <param name="cancellationToken">Cancels any async work the authorization service does to prepare</param>
    /// <returns>String containing the schema definition</returns>
    public async Task<string> ToGraphQLSchemaStringAsync(ClaimsPrincipal? user, bool includeDescriptions = true, CancellationToken cancellationToken = default)
    {
        var authorizationService = await AuthorizationService.PrepareForRequestAsync(this, user, cancellationToken);
        return SchemaGenerator.Make(this, includeDescriptions, new QueryRequestContext(authorizationService, user));
    }

    /// <summary>
    /// Return a list of types in the schema that are not the root context Query type
    /// </summary>
    /// <returns></returns>
    public IEnumerable<ISchemaType> GetNonContextTypes()
    {
        return schemaTypes.Values.Where(s => s.Name != queryType.Name).ToList();
    }

    /// <summary>
    /// Return a list of all scalar types in the schema
    /// </summary>
    /// <returns></returns>
    public IEnumerable<ISchemaType> GetScalarTypes()
    {
        return schemaTypes.Values.Where(t => t.IsScalar);
    }

    /// <summary>
    /// Remove type TSchemaType and any field that returns that type
    /// </summary>
    /// <typeparam name="TSchemaType"></typeparam>
    public void RemoveTypeAndAllFields<TSchemaType>()
    {
        RemoveTypeAndAllFields(typeof(TSchemaType).Name);
    }

    /// <summary>
    /// Remove type by name and any field that returns that type
    /// </summary>
    /// <param name="typeName"></param>
    public void RemoveTypeAndAllFields(string typeName)
    {
        foreach (var context in schemaTypes.Values)
        {
            RemoveFieldsOfType(typeName, context);
        }
        schemaTypes.Remove(typeName);
    }

    private static void RemoveFieldsOfType(string schemaType, ISchemaType contextType)
    {
        foreach (var field in contextType.GetFields())
        {
            try
            {
                if (field.ReturnType.SchemaType.Name == schemaType)
                {
                    contextType.RemoveField(field.Name);
                }
            }
            catch (EntityGraphQLException)
            {
                // SchemaType looks up the type in the schema. And there is a chance that type is not in there
                // either not added or removed previously
            }
        }
    }

    /// <summary>
    /// Search for a directive by name. Throws exception if not found
    /// </summary>
    /// <param name="name"></param>
    /// <returns></returns>
    public IDirectiveProcessor GetDirective(string name)
    {
        if (directives.TryGetValue(name, out var directive))
            return directive;
        throw new EntityGraphQLException(GraphQLErrorCategory.ExecutionError, $"Directive {name} not defined in schema");
    }

    /// <summary>
    /// Return a list of directives in the schema
    /// </summary>
    /// <returns></returns>
    public IEnumerable<IDirectiveProcessor> GetDirectives()
    {
        return directives.Values.ToList();
    }

    /// <summary>
    /// Add a directive to the schema
    /// </summary>
    /// <param name="directive"></param>
    /// <exception cref="EntityGraphQLException"></exception>
    public void AddDirective(IDirectiveProcessor directive)
    {
        if (directives.ContainsKey(directive.Name))
            throw new EntityGraphQLSchemaException($"Directive {directive.Name} already exists on schema");
        directives.Add(directive.Name, directive);
    }

    /// <summary>
    /// Build the Query schema by reflection on the context type. Same as SchemaBuilder.FromObject<T>()
    /// </summary>
    /// <param name="options"></param>
    public void PopulateFromContext(SchemaBuilderOptions? options = null)
    {
        options ??= new SchemaBuilderOptions();
        SchemaBuilder.FromObject(this, options);
    }

    /// <summary>
    /// Return the Root Subscription schema type. Use this to add/remove/modify subscription fields
    /// </summary>
    /// <returns>Root subscription schema type</returns>
    public SubscriptionType Subscription() => subscriptionType;

    public IExtensionAttributeHandler? GetAttributeHandlerFor(Type attributeType)
    {
        if (attributeHandlers.TryGetValue(attributeType, out var handler))
            return handler;
        return null;
    }

    public ISchemaProvider AddAttributeHandler(IExtensionAttributeHandler handler)
    {
        foreach (var type in handler.AttributeTypes)
        {
            attributeHandlers.Add(type, handler);
        }
        return this;
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        queryCache.Dispose();
    }

    public void Validate()
    {
        // input types known to accept a finite value - so the cycle check visits each one once
        var fillableInputTypes = new HashSet<ISchemaType>();
        // Check all return types to make sure they are in the schema
        foreach (var schemaType in schemaTypes.Values)
        {
            foreach (var field in schemaType.GetFields())
            {
                try
                {
                    // schema type will throw if if can't look it up
                    var _ = field.ReturnType.SchemaType;
                }
                catch (EntityGraphQLSchemaException)
                {
                    throw new EntityGraphQLSchemaException(
                        $"Field '{field.Name}' on type '{schemaType.Name}' returns type '{(field.ReturnType.TypeDotnet.IsEnumerableOrArray() ? field.ReturnType.TypeDotnet.GetEnumerableOrArrayType() : field.ReturnType.TypeDotnet)}' that is not in the schema"
                    );
                }

                foreach (var arg in field.Arguments.Values)
                {
                    ISchemaType argSchemaType;
                    try
                    {
                        argSchemaType = arg.Type.SchemaType;
                    }
                    // the schema type lookup for an argument is an input-type lookup, which throws
                    // EntityGraphQLException rather than EntityGraphQLSchemaException
                    catch (Exception ex) when (ex is EntityGraphQLSchemaException or EntityGraphQLException)
                    {
                        throw new EntityGraphQLSchemaException(
                            $"Field '{field.Name}' on type '{schemaType.Name}' has argument '{arg.Name}' of type '{arg.Type.TypeDotnet.GetNonNullableOrEnumerableType()}' that is not in the schema"
                        );
                    }
                    ValidateArgumentIsBuildable(schemaType, field, arg, argSchemaType);
                }
            }

            if (schemaType.IsInput && InputObjectHasUnbreakableCycle(schemaType, [], fillableInputTypes))
                throw new EntityGraphQLSchemaException(
                    $"Input type '{schemaType.Name}' can never be given a value: each way to provide one requires another value of a type in the same cycle. Make a field in the cycle nullable or a list."
                );
        }
    }

    // An input object no finite value can be given (GraphQL spec, September 2026). A plain input object needs a value
    // for each of its non-null fields; a OneOf input object needs one of its fields. A type found fillable while
    // assuming those on the path are not is fillable regardless, so that result is cached in fillable
    private static bool InputObjectHasUnbreakableCycle(ISchemaType inputObject, HashSet<ISchemaType> visited, HashSet<ISchemaType> fillable)
    {
        if (fillable.Contains(inputObject))
            return false;
        if (visited.Contains(inputObject))
            return true;
        var nextVisited = new HashSet<ISchemaType>(visited) { inputObject };
        var fields = inputObject.GetFields().Where(f => !f.Name.StartsWith("__", StringComparison.Ordinal));
        var hasCycle = inputObject.Directives.Any(d => d is OneOfDirective)
            ? fields.All(f => InputFieldTypeHasUnbreakableCycle(f.ReturnType, nextVisited, fillable))
            : fields.Any(f => f.ReturnType.TypeNotNullable && InputFieldTypeHasUnbreakableCycle(f.ReturnType, nextVisited, fillable));
        if (!hasCycle)
            fillable.Add(inputObject);
        return hasCycle;
    }

    private static bool InputFieldTypeHasUnbreakableCycle(GqlTypeInfo fieldType, HashSet<ISchemaType> visited, HashSet<ISchemaType> fillable) =>
        !fieldType.IsList && fieldType.SchemaType.IsInput && InputObjectHasUnbreakableCycle(fieldType.SchemaType, visited, fillable);

    /// <summary>
    /// A document variable is built as the dotnet type of the GraphQL type it declares (see
    /// GraphQLParser.ParseVariableDefinitions), so an argument declared as a different dotnet type only works if
    /// that value can be converted. AddTypeMapping is one-way - it decides which GraphQL type to write for a
    /// dotnet type and does not make the reverse trip possible - so mapping a dotnet type onto a scalar that is
    /// registered against another dotnet type fails on the first request that passes a variable for the argument,
    /// with a message naming only the GraphQL types. Fail here instead, where the fix is obvious.
    /// </summary>
    private void ValidateArgumentIsBuildable(ISchemaType parentType, IField field, ArgType arg, ISchemaType argSchemaType)
    {
        // ponytail: list arguments are skipped - a mapping like AddTypeMapping<NpgsqlPolygon>("[Point!]!")
        // deliberately pairs unrelated dotnet types and is only used on the output path. Narrow this if a list
        // argument mismatch ever shows up in the wild.
        if (arg.Type.IsList)
            return;

        var argClrType = arg.Type.TypeDotnet.GetNonNullableType();
        var schemaClrType = argSchemaType.TypeDotnet;
        if (schemaClrType == argClrType || argClrType.IsAssignableFrom(schemaClrType))
            return;

        // Convert.ChangeType covers the built-in mappings (short/long/decimal/... -> Int/Float) but can only start
        // from an IConvertible - anything else needs a custom converter registered for the pair
        if (typeof(IConvertible).IsAssignableFrom(schemaClrType) || HasCustomTypeConverter(schemaClrType, argClrType))
            return;

        throw new EntityGraphQLSchemaException(
            $"Field '{field.Name}' on type '{parentType.Name}' has argument '{arg.Name}' of dotnet type '{argClrType.Name}' but its GraphQL type '{argSchemaType.Name}' is registered against dotnet type '{schemaClrType.Name}'. "
                + $"A variable declared as '{argSchemaType.Name}' is built as '{schemaClrType.Name}' and can not be used for the argument. "
                + $"Register a custom type converter from '{schemaClrType.Name}' to '{argClrType.Name}', or register the scalar against '{argClrType.Name}'."
        );
    }

    /// <summary>
    /// True if any registered converter could be asked to make this conversion. Matches the lookups
    /// TryConvertCustom does, by type only - whether it succeeds depends on the value at runtime.
    /// </summary>
    private bool HasCustomTypeConverter(Type from, Type to) => fromToConverters.ContainsKey((from, to)) || toConverters.ContainsKey(to) || fromConverters.ContainsKey(from);
}

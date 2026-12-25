using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using EntityGraphQL.Compiler;
using EntityGraphQL.Compiler.Util;
using EntityGraphQL.Extensions;
using EntityGraphQL.Schema.FieldExtensions;
using EntityGraphQL.Schema.Validators;

namespace EntityGraphQL.Schema;

/// <summary>
/// Describes an entity field. It's expression based on the base type (your data model) and it's mapped return type
/// </summary>
public class Field : BaseField
{
    public override GraphQLQueryFieldType FieldType { get; } = GraphQLQueryFieldType.Query;

    public IEnumerable<string> RequiredArgumentNames
    {
        get
        {
            if (Arguments == null)
                return new List<string>();

            var required = Arguments.Where(f => f.Value.Type.TypeDotnet.IsConstructedGenericType && f.Value.Type.TypeDotnet.GetGenericTypeDefinition() == typeof(RequiredField<>)).Select(f => f.Key);
            return required.ToList();
        }
    }

    /// <summary>
    /// Set a service-backed resolve on a field constructed without one. Used to build fields programmatically
    /// (e.g. aggregate leaves that reduce a collection using a service). <paramref name="services"/> are the
    /// free service parameters in the resolve body. When <paramref name="extractedFields"/> is supplied it is
    /// used verbatim as the service dependencies (the default extractor mis-handles a reduction over the
    /// context, so callers that build a reduction provide the deps projection explicitly).
    /// </summary>
    internal void SetServiceResolve(
        LambdaExpression resolve,
        IEnumerable<ParameterExpression> services,
        List<GraphQLExtractedField>? extractedFields = null,
        IBulkFieldResolver? aggregateBulkResolver = null,
        IField? aggregateElementField = null
    )
    {
        Services.AddRange(services);
        ProcessResolveExpression(resolve, extractedFields == null, false);
        // an async element field's (or async bulk resolver's) reduction is a Task the engine awaits
        IsAsync = resolve.ReturnType.IsAsyncGenericType() || aggregateBulkResolver?.IsAsync == true;
        AggregateElementField = aggregateElementField;
        if (extractedFields != null)
            ExtractedFieldsFromServices = extractedFields;
        // NOTE: deliberately NOT set as BulkResolver — that would make the normal bulk loader machinery try to
        // resolve it. The aggregate reduces the bulk dictionary itself in pass 2 (see GraphQLScalarField).
        AggregateBulkResolver = aggregateBulkResolver;
        IsAggregateReductionLeaf = true;
    }

    /// <summary>
    /// Set the resolve from an expression returned by a [GraphQLField] expression-factory member at schema
    /// build time. Routes through the same SetUpField path as AddField().Resolve() so the expression fully
    /// composes into the database-bound pass (or gets standard service two-pass handling when the expression
    /// declares service parameters after the context parameter).
    /// </summary>
    internal void SetExpressionResolve(LambdaExpression resolve, List<ParameterExpression> services)
    {
        Services.AddRange(services);
        SetUpField(resolve, services.Count > 0, false, false);
    }

    /// <summary>
    /// True when this field is an aggregate leaf built by <see cref="Schema.FieldExtensions.AggregateExtension"/>
    /// that reduces a collection using a service. Gates the nested reduction two-pass handling in
    /// <see cref="Compiler.GraphQLScalarField"/> so it never hijacks an ordinary service field that happens to
    /// reduce a sub-collection (e.g. <c>p => p.Tasks.Sum(t =&gt; svc.Score(t.Id))</c>).
    /// </summary>
    internal bool IsAggregateReductionLeaf { get; private set; }

    /// <summary>
    /// The bulk resolver of the element field this aggregate leaf reduces, when aggregating a bulk-resolved field.
    /// Used by <see cref="Compiler.GraphQLScalarField"/> to fetch all values in one call and reduce in memory.
    /// </summary>
    internal IBulkFieldResolver? AggregateBulkResolver { get; private set; }

    /// <summary>
    /// The element field an aggregate leaf reduces. An async one's values are fetched under its concurrency limits
    /// </summary>
    internal IField? AggregateElementField { get; private set; }

    protected void ProcessResolveExpression(LambdaExpression resolve, bool withServices, bool hasArguments)
    {
        ResolveExpression = resolve.Body;
        FieldParam = resolve.Parameters.First();
        if (hasArguments)
            ArgumentsParameter = resolve.Parameters.ElementAt(1);

        if (resolve.Body.NodeType == ExpressionType.MemberAccess)
        {
            var memberExp = (MemberExpression)resolve.Body;
            ReturnType.TypeNotNullable = GraphQLNotNullAttribute.IsMemberMarkedNotNull(memberExp.Member) || ReturnType.TypeNotNullable;
            ReturnType.ElementTypeNullable = GraphQLElementTypeNullableAttribute.IsMemberElementMarkedNullable(memberExp.Member) || ReturnType.ElementTypeNullable;
        }

        if (withServices)
        {
            var extractor = new ExpressionExtractor();
            // Services is set by the caller either side of this, so take the lambda's own service parameters too
            var services = Services.Concat(resolve.Parameters.Skip(hasArguments ? 2 : 1));
            ExtractedFieldsFromServices = extractor
                .Extract(ResolveExpression, FieldParam, false, services)
                ?.Select(i => new GraphQLExtractedField(Schema, i.Key, i.Value, FieldParam, ArgumentsParameter))
                .ToList();
        }
    }

    /// <summary>
    /// Create a GraphQL field
    /// </summary>
    /// <param name="schema">Schema it belongs to</param>
    /// <param name="fromType">Schema type the field belongs to</param>
    /// <param name="name">Name of the field</param>
    /// <param name="resolve">Expression for executing the field</param>
    /// <param name="description">Description of the field</param>
    /// <param name="fieldArgsObject">
    ///     You may supply an object containing the argument
    ///     definitions. This is useful for the anonymous argument types used when building fields
    /// </param>
    /// <param name="returnType">Schema return type of the field</param>
    /// <param name="requiredAuth">Any authorization require to query the field</param>
    public Field(
        ISchemaProvider schema,
        ISchemaType fromType,
        string name,
        LambdaExpression? resolve,
        string? description,
        object? fieldArgsObject,
        GqlTypeInfo returnType,
        RequiredAuthorization? requiredAuth
    )
        : base(schema, fromType, name, description, returnType)
    {
        RequiredAuthorization = requiredAuth;
        Extensions = [];

        if (resolve != null)
        {
            ProcessResolveExpression(resolve, false, fieldArgsObject != null);
        }

        if (fieldArgsObject != null)
        {
            Arguments = ExpressionUtil.ObjectToDictionaryArgs(schema, fieldArgsObject);
            ExpressionArgumentType = fieldArgsObject.GetType();
        }
    }

    /// <summary>
    /// Add the fields a bulk resolver's key selector reads to the fields the per-item resolver already
    /// extracts. A bulk resolver builds on a resolver rather than replacing it - the per-item resolver runs
    /// whenever the bulk load can not (e.g. the field is selected below another service field), so a field
    /// with only a bulk resolver has no way to resolve at all.
    /// </summary>
    protected void AddBulkResolverKeyFields(IEnumerable<GraphQLExtractedField> fields)
    {
        if (ExtractedFieldsFromServices == null)
            throw new EntityGraphQLSchemaException(
                $"Field '{Name}' has a bulk resolver but no resolver to bulk load for. Call Resolve<TService>() (or ResolveAsync<TService>()) before ResolveBulk()/ResolveBulkAsync() - it is used for the field whenever the bulk load can not run."
            );
        ExtractedFieldsFromServices.AddRange(fields);
    }

    /// <summary>
    /// Create a GraphQL field
    /// </summary>
    /// <param name="schema">Schema it belongs to</param>
    /// <param name="fromType">Schema type the field belongs to</param>
    /// <param name="name">Name of the field</param>
    /// <param name="resolve">Expression for executing the field</param>
    /// <param name="description">Description of the field</param>
    /// <param name="fieldArgs">List of arguments for the field</param>
    /// <param name="returnType">Schema return type of the field</param>
    /// <param name="requiredAuth">Any authorization require to query the field</param>
    public Field(
        ISchemaProvider schema,
        ISchemaType fromType,
        string name,
        LambdaExpression? resolve,
        string? description,
        Dictionary<string, ArgType>? fieldArgs,
        GqlTypeInfo returnType,
        RequiredAuthorization? requiredAuth
    )
        : base(schema, fromType, name, description, returnType)
    {
        RequiredAuthorization = requiredAuth;
        Extensions = [];

        if (resolve != null)
        {
            ProcessResolveExpression(resolve, false, fieldArgs != null);
        }

        if (fieldArgs != null)
        {
            Arguments = fieldArgs;
            ExpressionArgumentType = LinqRuntimeTypeBuilder.For(schema).GetDynamicType(fieldArgs.ToDictionary(x => x.Key, x => x.Value.RawType), name);
        }
    }

    /// <summary>
    /// Defines if the return type of this field is nullable or not.
    /// </summary>
    /// <param name="nullable"></param>
    /// <returns></returns>
    public new Field IsNullable(bool nullable)
    {
        ReturnType.TypeNotNullable = !nullable;

        return this;
    }

    /// <summary>
    /// Update the return type information for this field
    /// </summary>
    /// <param name="gqlTypeInfo"></param>
    public new Field Returns(GqlTypeInfo gqlTypeInfo)
    {
        return (Field)base.Returns(gqlTypeInfo);
    }

    /// <summary>
    /// Update the return Type of this field
    /// </summary>
    /// <param name="schemaTypeName"></param>
    /// <returns></returns>
    public Field Returns(string schemaTypeName)
    {
        // Sorting, paging and aggregates build their argument and wrapper types from the schema type when they
        // are added: a later Returns that changes it would leave those built from the type the field had before.
        // (Extensions first: reading ReturnType.SchemaType looks the type up by dotnet type, which for a field
        // typed object or IDictionary - what Returns is for - finds none. Those extensions resolved it already.)
        if (Extensions.FirstOrDefault(e => e is SortExtension or IWrapsItemsExtension) is { } builtFrom && Schema.Type(schemaTypeName) != ReturnType.SchemaType)
            throw new EntityGraphQLSchemaException(
                $"Call Returns(\"{schemaTypeName}\") on field '{Name}' before {builtFrom.GetType().Name.Replace("Extension", "")}: it has already built its types from {ReturnType.SchemaType.Name}."
            );
        var schemaType = Schema.Type(schemaTypeName);
        var schemaDotnetType = schemaType.TypeDotnet;
        // The field's own dotnet type (e.g. the List<T>), as GqlTypeInfo holds everywhere else - the
        // schema type's would leave a list field with no element type for UseSort to find. What a Task
        // gives, for an async field. But the named type's, where the field's own is only less specific -
        // a resolve typed object named as Person is a Person, and is converted to one.
        var resolveType = ResolveExpression?.Type;
        if (resolveType != null && resolveType.IsAwaitableGenericType())
            resolveType = resolveType.GetGenericArguments()[0];
        var dotnetType = resolveType ?? schemaDotnetType;
        if (dotnetType != schemaDotnetType && dotnetType.IsAssignableFrom(schemaDotnetType) && !GqlTypeInfo.IsListOf(dotnetType, schemaDotnetType))
            dotnetType = schemaDotnetType;
        var gqlTypeInfo = GqlTypeInfo.ForSchemaType(schemaType, dotnetType);
        // Nullability from the named type, as it always was - a List<int> named as Int stays [Int!]!.
        gqlTypeInfo.TypeNotNullable = schemaDotnetType.IsValueType && !schemaDotnetType.IsNullableType();
        Returns(gqlTypeInfo);
        return this;
    }

    public override (Expression? expression, ParameterExpression? argumentParam) GetExpression(
        Expression fieldExpression,
        Expression? fieldContext,
        BaseGraphQLField? fieldNode,
        ParameterExpression? schemaContext,
        CompileContext compileContext,
        IReadOnlyDictionary<string, object?> args,
        ParameterExpression? docParam,
        IArgumentsTracker? docVariables,
        IEnumerable<GraphQLDirective> directives,
        bool contextChanged,
        bool withoutServiceFields,
        ParameterReplacer replacer
    )
    {
        Expression? expression = fieldExpression;
        // extensions are given the field's own expression as Context. Record the context it is bound to below so an
        // extension compiling a child field can rebuild from it - see CompileContext.GetFieldContext
        if (fieldContext != null && fieldNode != null && !contextChanged && Extensions.Count > 0)
            compileContext.SetFieldContext(fieldNode, fieldContext);
        // don't store parameterReplacer as a class field as GetExpression is called in compiling - i.e. across threads
        (var result, var argumentParam) = PrepareFieldExpression(args, expression!, replacer, expression, fieldNode, docParam, docVariables, contextChanged, withoutServiceFields, compileContext);
        if (result == null)
            return (null, null);
        // the expressions we collect have a different starting parameter. We need to change that
        // if (FieldParam != null)
        if (FieldParam != null && (!contextChanged || IsAsync))
        {
            if (fieldContext != null)
                result = replacer.Replace(result, FieldParam, fieldContext);
            else if (fieldNode?.ParentNode?.NextFieldContext != null && fieldNode?.ParentNode.NextFieldContext.Type != FieldParam.Type)
                result = replacer.Replace(result, FieldParam, fieldNode!.ParentNode.NextFieldContext);
        }
        // need to make sure the schema context param is correct
        if (schemaContext != null && !contextChanged)
        {
            // remaining internal use until the 7.0 refactor threads the actual schema-context ParameterExpression through
#pragma warning disable CS0618
            result = replacer.ReplaceByType(result, schemaContext.Type, schemaContext);
#pragma warning restore CS0618
        }

        return (result, argumentParam);
    }

    private (Expression? fieldExpression, ParameterExpression? argumentParam) PrepareFieldExpression(
        IReadOnlyDictionary<string, object?> args,
        Expression fieldExpression,
        ParameterReplacer replacer,
        Expression context,
        BaseGraphQLField? fieldNode,
        ParameterExpression? docParam,
        IArgumentsTracker? docVariables,
        bool servicesPass,
        bool withoutServiceFields,
        CompileContext compileContext
    )
    {
        object? argumentValue = null;
        Expression? result = fieldExpression;
        var validationErrors = new ArgumentValidationErrors();
        var originalArgParam = ArgumentsParameter;
        ParameterExpression? newArgParam = null;

        if (originalArgParam != null)
        {
            // create a new argument for execution
            newArgParam = Expression.Parameter(originalArgParam.Type, $"{originalArgParam.Name}_exec");
            compileContext.AddArgsToCompileContext(this, args, docParam, docVariables, ref argumentValue, validationErrors, newArgParam);
        }
        if (Extensions.Count > 0)
        {
            foreach (var extension in Extensions)
            {
                if (result != null)
                {
                    var extensionContext = new FieldExtensionExpressionContext
                    {
                        FieldNode = fieldNode!,
                        Expression = result!,
                        ArgumentParameter = newArgParam,
                        Arguments = argumentValue,
                        Context = context,
                        ServicesPass = servicesPass,
                        WithoutServiceFields = withoutServiceFields,
                        ParameterReplacer = replacer,
                        OriginalArgumentParameter = originalArgParam,
                        CompileContext = compileContext,
                    };
                    (result, originalArgParam, newArgParam, argumentValue) = extension.GetExpressionAndArguments(this, extensionContext);
                }
            }
        }

        GraphQLHelper.ValidateAndReplaceFieldArgs(this, originalArgParam, replacer, ref argumentValue, ref result!, validationErrors, newArgParam);

        return (result, newArgParam);
    }

    protected void SetUpField(LambdaExpression fieldExpression, bool withServices, bool hasArguments, bool isAsync)
    {
        ProcessResolveExpression(fieldExpression, withServices, hasArguments);
        var returnType = fieldExpression.Body.Type;

        // Because we use the return type as object to make the compile time interface nicer we need to get the real return type
        if (fieldExpression.Body.NodeType == ExpressionType.Convert)
        {
            returnType = ((UnaryExpression)fieldExpression.Body).Operand.Type;
            ResolveExpression = ((UnaryExpression)ResolveExpression!).Operand;
        }

        if (fieldExpression.Body.NodeType == ExpressionType.Call)
            returnType = ((MethodCallExpression)fieldExpression.Body).Type;

        // do the above before unwrapping Task<>
        returnType = SchemaBuilder.GetReturnType(returnType, out bool returnsAsync);
        if (returnsAsync)
        {
            IsAsync = true;
            // Normalize Task<TCollection> → Task<IEnumerable<T>> in the stored expression so
            // all downstream compilation always sees a consistent Task<IEnumerable<T>> type.
            // Expression.Call (used in MakeSelectWithDynamicType) resolves generic overloads by
            // exact type match, so Task<List<T>>, Task<ICollection<T>> etc. would fail to match
            // the SelectWithNullCheck(Task<IEnumerable<T>>, …) overload without this.
            // We do it here — once at registration — rather than at every compilation site.
            if (ResolveExpression != null)
            {
                // ValueTask<T> has no Select overloads of its own - hand it on as the Task<T> everything below
                // (and the whole compilation pipeline) already handles
                if (ResolveExpression.Type.IsGenericType && ResolveExpression.Type.GetGenericTypeDefinition() == typeof(ValueTask<>))
                    ResolveExpression = Expression.Call(ResolveExpression, ResolveExpression.Type.GetMethod(nameof(ValueTask<object>.AsTask))!);

                var exprType = ResolveExpression.Type;
                if (exprType.IsGenericType && exprType.GetGenericTypeDefinition() == typeof(Task<>))
                {
                    var taskInner = exprType.GetGenericArguments()[0];
                    var elementType = returnType.GetEnumerableOrArrayType();
                    if (elementType != null)
                    {
                        var exactEnumType = typeof(IEnumerable<>).MakeGenericType(elementType);
                        if (
                            taskInner != exactEnumType
                            && taskInner.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>) && i.GetGenericArguments()[0] == elementType)
                        )
                        {
                            ResolveExpression = Expression.Call(typeof(EnumerableExtensions), nameof(EnumerableExtensions.ToEnumerableTask), [taskInner, elementType], ResolveExpression);
                        }
                    }
                }
            }
        }

        if (!isAsync && IsAsync)
            throw new EntityGraphQLSchemaException("Field is synchronous but returns an async type. Use ResolveAsync() or resolve the field expression with .GetAwaiter().GetResult()");

        ReturnType = SchemaBuilder.MakeGraphQlType(Schema, false, returnType, null, Name, FromType);
    }

    public new Field AsService()
    {
        base.AsService();
        return this;
    }
}

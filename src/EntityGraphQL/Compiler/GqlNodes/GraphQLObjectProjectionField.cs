using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using EntityGraphQL.Compiler.Util;
using EntityGraphQL.Extensions;
using EntityGraphQL.Schema;
using EntityGraphQL.Schema.FieldExtensions;

namespace EntityGraphQL.Compiler;

/// <summary>
/// Represents a field node in the GraphQL query. That operates on a single object.
/// query MyQuery {
///     people {
///         id, name
///     }
///     customer { # GraphQLObjectProjectionField
///         id
///     }
/// }
///
/// Builds an expression like
/// ctx => new { Id = ctx.Customer.Id }
/// </summary>
public class GraphQLObjectProjectionField : BaseGraphQLQueryField
{
    /// <summary>
    /// Create a new GraphQLQueryNode. Represents both fields in the query as well as the root level fields on the Query type
    /// </summary>
    /// <param name="name">Name of the field</param>
    /// <param name="nextFieldContext">The next context expression for ObjectProjection is also our field expression e..g person.manager</param>
    /// <param name="rootParameter">The root parameter</param>
    /// <param name="parentNode"></param>
    public GraphQLObjectProjectionField(
        ISchemaProvider schema,
        IField? field,
        string name,
        Expression nextFieldContext,
        ParameterExpression rootParameter,
        IGraphQLNode parentNode,
        IReadOnlyDictionary<string, object?>? arguments
    )
        : base(schema, field, name, nextFieldContext, rootParameter, parentNode, arguments) { }

    public GraphQLObjectProjectionField(GraphQLObjectProjectionField context, Expression? nextFieldContext)
        : base(context, nextFieldContext) { }

    /// <summary>
    /// The dotnet Expression for this node. Could be as simple as (Person p) => p.Name
    /// Or as complex as (DbContext ctx) => ctx.People.Where(...).Select(p => new {...}).First()
    /// If there is a object selection (new {} in a Select() or not) we will build the NodeExpression on
    /// Execute() so we can look up any query fragment selections
    /// </summary>
    protected override Expression? GetFieldExpression(
        CompileContext compileContext,
        IServiceProvider? serviceProvider,
        IReadOnlyDictionary<string, GraphQLFragmentStatement> fragments,
        ParameterExpression? docParam,
        IArgumentsTracker? docVariables,
        ParameterExpression schemaContext,
        bool withoutServiceFields,
        Expression? replacementNextFieldContext,
        List<Type>? possibleNextContextTypes,
        bool contextChanged,
        ParameterReplacer replacer
    )
    {
        var nextFieldContext = HandleBulkServiceResolver(compileContext, withoutServiceFields, NextFieldContext);

        // Detect interleaved paging once so we can use it in both passes.
        bool isInterleavedPagingField =
            Field?.Extensions.Any(e => (e is ConnectionPagingExtension cp && cp.IsInterleavedServiceField) || (e is OffsetPagingExtension op && op.IsInterleavedServiceField)) == true;
        // A root service object only takes part in the two passes when the selection has a bulk resolver to
        // load (see GraphQLListSelectionField) - otherwise it stays on the single-pass path as before.
        var twoPassForBulk = IsRootField && HasServices && !isInterleavedPagingField && HasBulkResolverAtOrBelow(fragments);
        if (twoPassForBulk && withoutServiceFields)
            // taking part in the two passes: the second one projects from what this one materializes
            compileContext.SetFirstPassMaterialized(this);
        if (HasServices && withoutServiceFields && !twoPassForBulk)
        {
            // Detect paging fields where the service is embedded inside the resolver expression
            // (e.g. ctx.People.Where(service.Filter).OrderBy()). The service cannot be separated
            // from the DB expression so the two-pass approach cannot be used for this field.
            if (!isInterleavedPagingField)
                return Field
                    ?.ExtractedFieldsFromServices?.FirstOrDefault()
                    ?.GetNodeExpression(
                        compileContext,
                        serviceProvider,
                        fragments,
                        docParam,
                        docVariables,
                        schemaContext,
                        withoutServiceFields,
                        replacementNextFieldContext,
                        possibleNextContextTypes,
                        contextChanged,
                        replacer
                    );

            if (IsRootField)
                // Root interleaved paging: return null so the caller (CompileAndExecuteNodeAsync)
                // skips the two-pass path and uses the single-pass fallback, which executes the
                // whole field (including the service) in one shot.
                return null;

            // Non-root interleaved paging: fall through. We build the full selection (edges +
            // totalCount etc.) here in the first pass with the service included so that the
            // parent's first-pass anon type contains a complete pre-computed value for this field.
            // The second pass then reads the pre-computed value via ReplaceContext.GetField().
        }

        // Root service object fields (e.g. statusPage { items { bulkField } }) used to return only
        // ExtractedFieldsFromServices here, which skipped nested list selection and left ResolveBulk
        // unregistered — second pass then either N+1'd via Resolve or failed looking up egql__* on
        // the entity. Fall through like root service lists: wrap the service result and select nested
        // non-service / extracted key fields on the first pass.

        if (contextChanged && replacementNextFieldContext != null)
        {
            nextFieldContext = UseFirstPassResult(compileContext, replacementNextFieldContext)
                ? replacementNextFieldContext
                : ReplaceContext(replacementNextFieldContext!, replacer, nextFieldContext!, possibleNextContextTypes);
        }
        (nextFieldContext, var argumentParam) =
            Field?.GetExpression(
                nextFieldContext!,
                replacementNextFieldContext,
                this,
                schemaContext,
                compileContext,
                Arguments,
                docParam,
                docVariables,
                Directives,
                contextChanged,
                withoutServiceFields,
                replacer
            ) ?? (nextFieldContext, null);
        if (nextFieldContext == null)
            return null;

        // An expression typed object or a dictionary interface, of a type the field returns (Returns("Type")):
        // the type's fields are expressions over its own dotnet type, so cast to it, as the bulk resolver path
        // does. Only those - see GqlTypeInfo.NeedsCastTo.
        if (Field?.ReturnType is { IsList: false, TypeDotnet: var returnsType } && GqlTypeInfo.NeedsCastTo(nextFieldContext.Type, returnsType))
            nextFieldContext = Expression.Convert(nextFieldContext, returnsType);

        HandleBeforeRootFieldExpressionBuild(compileContext, GetOperationName(this), Name, contextChanged, IsRootField, ref nextFieldContext);

        (nextFieldContext, _) = ProcessExtensionsPreSelection(nextFieldContext, null, replacer);

        // if we have services and they don't want service fields, return the expression only for extraction.
        // Non-root interleaved paging fields must NOT return early here: they need to continue below
        // to build the full selection (edges + totalCount) in the first pass.
        if (withoutServiceFields && HasServices && !IsRootField && !isInterleavedPagingField)
            return nextFieldContext;

        var selectionContext = nextFieldContext;
        // Root service objects must wrap on the first pass so the service runs once via
        // ProjectWithNullCheck while nested non-service / extracted fields are selected onto an anon.
        bool needsServiceWrap =
            NeedsServiceWrap(withoutServiceFields)
            || ((nextFieldContext.NodeType == ExpressionType.MemberInit || nextFieldContext.NodeType == ExpressionType.New) && IsRootField)
            || (IsRootField && HasServices && withoutServiceFields);

        if (Field?.IsAsync == true && nextFieldContext.Type.IsAwaitableGenericType())
        {
            // for async fields we need to build the selection on the result of the task. Checking the
            // expression's actual type (rather than !contextChanged) matters for the two-pass service-field
            // execution: the second pass sets contextChanged=true even when this field's own expression is
            // still a raw Task<T> that hasn't been awaited yet (it's only "already resolved" for fields whose
            // value came from a prior pass via ReplaceContext, in which case the type here won't be Task<T>).
            var resultType = nextFieldContext.Type.GetGenericArguments()[0];
            selectionContext = Expression.Parameter(resultType, $"{Name}_result");
        }
        else if (needsServiceWrap)
        {
            // we need to build the selection on a parameter of the result type
            selectionContext = Expression.Parameter(nextFieldContext.Type, $"{Name}_result");
        }
        var selectionFields = GetSelectionFields(compileContext, serviceProvider, fragments, docParam, docVariables, withoutServiceFields, selectionContext, schemaContext, contextChanged, replacer);
        if (selectionFields == null || selectionFields.Count == 0)
        {
            // nothing to select on this pass as everything selected is a service field - the services pass selects it
            if ((withoutServiceFields && HasServicesAtOrBelow(fragments)) || Field?.ReturnType.SchemaType.RequiresSelection != true)
                return null;
            // an empty selection set - {} or every field skipped - is an object with no fields
            selectionFields ??= [];
        }

        if (HasServices)
            AddServicesAndFieldSelection(compileContext, fragments, docParam, docVariables);

        // build a new {...} - returning a single object {}
        (nextFieldContext, selectionFields, _) = ProcessExtensionsSelection(nextFieldContext, selectionFields, null, argumentParam, contextChanged, replacer);
        Type anonType;
        var newExp =
            selectionFields.Count == 0
                ? ExpressionUtil.CreateEmptyObjectExpression(Schema, Name, out anonType)
                : ExpressionUtil.CreateNewExpressionWithInterfaceOrUnionCheck(Schema, Name, nextFieldContext, Field!.ReturnType, selectionFields, out anonType)!;

        if (needsServiceWrap || Field?.IsAsync == true)
        {
            nextFieldContext = Expression.Call(
                typeof(EnumerableExtensions),
                nameof(EnumerableExtensions.ProjectWithNullCheck),
                [selectionContext.Type, anonType],
                nextFieldContext,
                Expression.Lambda(newExp, (ParameterExpression)selectionContext)
            );
        }
        else
        {
            var isNullable = !nextFieldContext.Type.IsValueType || nextFieldContext.Type.IsNullableType();
            // pageInfo read off the Connection<T> built right here (new Connection<T>(...).PageInfo) is never null - Connection
            // creates it on demand. A null check would repeat the whole expression, and a LINQ provider like EF translates it
            // twice (e.g. an EXISTS subquery). Only for Connection: any other object's member can be null
            var connectionPageInfo =
                nextFieldContext
                    is MemberExpression
                    {
                        Expression: NewExpression or MemberInitExpression,
                        Member: { Name: nameof(Connection<object>.PageInfo), DeclaringType: { IsGenericType: true } declaringType }
                    }
                && declaringType.GetGenericTypeDefinition() == typeof(Connection<>);
            if (isNullable && !connectionPageInfo && nextFieldContext.NodeType != ExpressionType.MemberInit && nextFieldContext.NodeType != ExpressionType.New)
            {
                // make a null check from this new expression
                nextFieldContext = Expression.Condition(
                    Expression.MakeBinary(ExpressionType.Equal, nextFieldContext, Expression.Constant(null)),
                    Expression.Constant(null, anonType),
                    newExp!,
                    anonType
                );
            }
            else
            {
                nextFieldContext = newExp;
            }
        }

        return nextFieldContext;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected override void HandleBulkResolverForField(
        CompileContext compileContext,
        BaseGraphQLField field,
        IBulkFieldResolver bulkResolver,
        ParameterExpression? docParam,
        IArgumentsTracker? docVariables,
        ParameterReplacer replacer
    )
    {
        DefaultHandleBulkResolverForField(compileContext, field, bulkResolver, docParam, docVariables, replacer);
    }
}

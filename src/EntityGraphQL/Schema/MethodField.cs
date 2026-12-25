using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using EntityGraphQL.Compiler;
using EntityGraphQL.Compiler.Util;
using EntityGraphQL.Schema.Validators;
using Microsoft.Extensions.DependencyInjection;

namespace EntityGraphQL.Schema;

/// <summary>
/// Represents a GraphQL field backed by a method in dotnet. This is used for "controller" type fields. e.g. Mutations and Subscriptions.
/// This is not used for query fields.
///
/// The way we execute this field is different to a query field with is built inline to an expression.
///
/// A MethodField is the top level field in a mutation/subscription and maps to a dotnet method. The result is projected back into the query graph.
/// </summary>
public abstract class MethodField : BaseField
{
    public override GraphQLQueryFieldType FieldType { get; }
    protected MethodInfo Method { get; set; }
    public new bool IsAsync { get; protected set; }

    /// <summary>
    /// The instance the method is called on when the field was added from a delegate. Null for a method added from a
    /// class, which gets a new instance per request.
    /// </summary>
    internal object? Target { get; set; }

    public MethodField(
        ISchemaProvider schema,
        ISchemaType fromType,
        string methodName,
        GqlTypeInfo returnType,
        MethodInfo method,
        string description,
        RequiredAuthorization? requiredAuth,
        bool isAsync,
        SchemaBuilderOptions options
    )
        : base(schema, fromType, methodName, description, returnType)
    {
        Method = method;
        RequiredAuthorization = requiredAuth;
        IsAsync = isAsync;
        Dictionary<string, Type> flattenedTypes;
        foreach (var item in SchemaBuilder.GetGraphQlSchemaArgumentsFromMethod(schema, method, options, out flattenedTypes))
        {
            if (item.IsService)
                // services are not arguments in the schema
                // We do not add service to BaseField.Services as this MethodField is used for mutations/subscriptions
                // that make this method call then make a query on the result.
                // BaseField.Services are for fields in a query result
                // Services will be injected for us below in CallAsync
                continue;

            if (item.ShouldFlatten)
            {
                foreach (var f in item.FlattenArgs!)
                {
                    Arguments.Add(f.ArgName, f.ArgType!);
                }
            }
            else
                Arguments.Add(item.ArgName, item.ArgType!);
        }
        ExpressionArgumentType = LinqRuntimeTypeBuilder.For(schema).GetDynamicType(flattenedTypes, method.Name)!;
    }

    public virtual async Task<(object? data, IGraphQLValidator? methodValidator)> CallAsync(
        object? context,
        IReadOnlyDictionary<string, object?>? gqlRequestArgs,
        IServiceProvider? serviceProvider,
        ParameterExpression? variableParameter,
        IArgumentsTracker? docVariables,
        CompileContext compileContext
    )
    {
        if (context == null)
            return (null, null);

        // args in the mutation method - may be arguments in the graphql schema, services injected
        var allArgs = new List<object?>();
        var argsToValidate = new Dictionary<string, object>();
        object? argInstance = null;
        var validationErrors = new ArgumentValidationErrors();
        var setProperties = new List<string>();

        var graphQLArgumentsSet = new ArgumentsTracker();
        if (gqlRequestArgs != null)
            gqlRequestArgs = LiteralWithVariables.ResolveAll(gqlRequestArgs, variableParameter, docVariables);

        // we get the validator so we can get errors from it
        IGraphQLValidator? validator = serviceProvider?.GetService<IGraphQLValidator>();

        // add parameters and any DI services
        foreach (var p in Method.GetParameters())
        {
            if (p.GetCustomAttribute<GraphQLArgumentsAttribute>() != null || p.ParameterType.GetTypeInfo().GetCustomAttribute<GraphQLArgumentsAttribute>() != null)
            {
                // need to map GQL args to the GraphQLArguments object - p.ParameterType
                argInstance = ArgumentUtil.BuildArgumentsObject(
                    Schema,
                    Name,
                    this,
                    gqlRequestArgs ?? new Dictionary<string, object?>(),
                    Arguments.Values,
                    p.ParameterType,
                    variableParameter,
                    docVariables,
                    validationErrors
                )!;
                allArgs.Add(argInstance);
                graphQLArgumentsSet.MarkAsSet(p.Name!);
            }
            else if (gqlRequestArgs != null && Arguments.TryGetValue(p.Name!, out var argField))
            {
                var (isSet, value) = ArgumentUtil.BuildArgumentFromMember(Schema, gqlRequestArgs, argField.Name, argField.RawType, argField.DefaultValue, validationErrors);
                if (docVariables != null)
                {
                    if (value is Expression and not null)
                    {
                        isSet = docVariables.IsSet(((MemberExpression)value!).Member.Name);
                        value = Expression.Lambda((Expression)value, variableParameter!).Compile().DynamicInvoke(new[] { docVariables });
                    }
                }
                // this could be int to RequiredField<int>
                if (value != null && value.GetType() != argField.RawType)
                {
                    value = ExpressionUtil.ConvertObjectType(value, argField.RawType, Schema);
                }

                await argField.ValidateAsync(value, this, validationErrors);

                allArgs.Add(value!);
                argsToValidate.Add(p.Name!, value!);
                if (isSet)
                    graphQLArgumentsSet.MarkAsSet(p.Name!);
            }
            else if (p.ParameterType == context.GetType())
            {
                allArgs.Add(context);
            }
            else if (p.ParameterType == typeof(CancellationToken))
            {
                // the executing request's cancellation token is supplied by the engine, not the service provider
                allArgs.Add(compileContext.CancellationToken);
            }
            else if (typeof(IArgumentsTracker) == p.ParameterType)
            {
                // this tracker is populated per call above - it is supplied by the engine, not the service
                // provider. Must be checked before the DI branch or it is unreachable whenever a service
                // provider is present, and a DI-registered tracker would report nothing as set
                allArgs.Add(graphQLArgumentsSet);
            }
            else if (serviceProvider != null)
            {
                if (p.ParameterType == typeof(IGraphQLValidator) && validator != null)
                    allArgs.Add(validator);
                else
                {
                    var service =
                        serviceProvider.GetService(p.ParameterType)
                        ?? throw new EntityGraphQLException(GraphQLErrorCategory.ExecutionError, $"Service {p.ParameterType.Name} not found for dependency injection for mutation {Method.Name}");
                    allArgs.Add(service);
                }
            }
            else
            {
                argField = Arguments[p.Name!];
                if (argField.DefaultValue.IsSet)
                {
                    allArgs.Add(argField.DefaultValue.Value);
                }
            }
        }

        if (ArgumentValidators.Count > 0)
        {
            var validatorContext = new ArgumentValidatorContext(this, argInstance ?? argsToValidate, Method);
            foreach (var argValidator in ArgumentValidators)
            {
                // mutations/subscriptions execute in an async context - validators are genuinely awaited
                await argValidator(validatorContext);
            }
            ArgumentValidationErrors.AddRange(validationErrors, validatorContext.ErrorsWithExtensions);
        }

        if (validationErrors.Count > 0)
        {
            throw new EntityGraphQLException(GraphQLErrorCategory.DocumentError, ArgumentValidationErrors.ToErrors(validationErrors));
        }

        // we create an instance _per request_ injecting any parameters to the constructor
        // We kind of treat a mutation class like an asp.net controller
        // and we do not want to register them in the service provider to avoid the same issues controllers would have
        // with different lifetime objects
        object? instance =
            Target
            ?? (Method.IsStatic ? null
            : serviceProvider != null ? ActivatorUtilities.CreateInstance(serviceProvider, Method.DeclaringType!) : Activator.CreateInstance(Method.DeclaringType!));

        object? result;
        try
        {
            if (IsAsync)
            {
                result = await (dynamic?)Method.Invoke(instance, allArgs.Count > 0 ? allArgs.ToArray() : null);
            }
            else
            {
                result = Method.Invoke(instance, allArgs.ToArray());
            }

            return (result, validator);
        }
        catch (TargetInvocationException ex)
        {
            if (ex.InnerException != null)
                throw ex.InnerException;
            throw;
        }
    }

    public override (Expression? expression, ParameterExpression? argumentParam) GetExpression(
        Expression fieldExpression,
        Expression? fieldContext,
        BaseGraphQLField? fieldNode,
        ParameterExpression? schemaContext,
        CompileContext? compileContext,
        IReadOnlyDictionary<string, object?> args,
        ParameterExpression? docParam,
        IArgumentsTracker? docVariables,
        IEnumerable<GraphQLDirective> directives,
        bool contextChanged,
        bool withoutServiceFields,
        ParameterReplacer replacer
    )
    {
        var result = fieldExpression;

        if (schemaContext != null)
        {
            // remaining internal use until the 7.0 refactor threads the actual schema-context ParameterExpression through
#pragma warning disable CS0618
            result = replacer.ReplaceByType(result, schemaContext.Type, schemaContext);
#pragma warning restore CS0618
        }
        return (result, null);
    }
}

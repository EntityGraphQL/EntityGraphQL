using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using EntityGraphQL.Compiler.Util;
using EntityGraphQL.Schema;
using EntityGraphQL.Schema.Validators;

namespace EntityGraphQL.Compiler;

public static class GraphQLHelper
{
    public static Expression InjectServices(
        IServiceProvider? serviceProvider,
        IEnumerable<ParameterExpression> services,
        List<object?> allArgs,
        Expression expression,
        List<ParameterExpression> parameters,
        ParameterReplacer replacer,
        QueryRequestContext? requestContext = null,
        IFieldSelection? fieldSelection = null,
        IReadOnlyDictionary<ParameterExpression, IFieldSelection>? fieldSelections = null,
        CancellationToken cancellationToken = default
    )
    {
        foreach (var serviceParam in services)
        {
            // A bulk loader's IFieldSelection parameter travels in the field's service list, so it turns up
            // here when the field's own expression is built too. Only the bulk load can be told what will be
            // read off its result, so skip it where it is not part of the expression being built and say so
            // plainly where it is.
            if (serviceParam.Type == typeof(IFieldSelection) && fieldSelection == null && fieldSelections?.ContainsKey(serviceParam) != true)
            {
                if (!ParameterUsageChecker.Uses(expression, serviceParam))
                    continue;
                throw new EntityGraphQLException(
                    GraphQLErrorCategory.ExecutionError,
                    $"No field selection available for '{serviceParam.Name}'. {nameof(IFieldSelection)} tells a resolver what will be read off the object it returns, so it is only supplied to a field that has a selection set - not to one returning a scalar."
                );
            }

            var isEngineSupplied = serviceParam.Type == typeof(CancellationToken) || serviceParam.Type == typeof(QueryRequestContext) || serviceParam.Type == typeof(IFieldSelection);
            // Without a service provider regular services cannot be resolved - leave those parameters alone
            // (matching the behaviour when injection is skipped entirely). Engine-supplied values
            // (CancellationToken, QueryRequestContext) are still injected as they don't need the provider.
            if (serviceProvider == null && !isEngineSupplied)
                continue;

            // We create a new parameter so each time the expression is used the
            // serviceProvider.GetService is used and the rules registered with the service provider are used
            // e.g. a new instance or a singleton etc.
            var srvParam = Expression.Parameter(serviceParam.Type, $"exec_{serviceParam.Name}");
            expression = replacer.Replace(expression, serviceParam, srvParam);

            parameters.Add(srvParam);
            if (serviceParam.Type == typeof(CancellationToken))
            {
                allArgs.Add(cancellationToken);
            }
            // the executing request's context (user etc.) is supplied by the engine, not the service provider.
            // Used by e.g. the introspection fields to filter the schema to what the user can access
            else if (serviceParam.Type == typeof(QueryRequestContext))
            {
                allArgs.Add(requestContext ?? throw new EntityGraphQLException(GraphQLErrorCategory.ExecutionError, $"No request context available to inject for {serviceParam.Name}"));
            }
            // the fields the engine will read off what this resolver returns - supplied by the engine, which
            // is the only thing that knows them
            else if (serviceParam.Type == typeof(IFieldSelection))
            {
                allArgs.Add(fieldSelection ?? fieldSelections![serviceParam]);
            }
            else
            {
                var service =
                    serviceProvider!.GetService(serviceParam.Type)
                    ?? throw new EntityGraphQLException(GraphQLErrorCategory.ExecutionError, $"Service {serviceParam.Type.Name} not found in service provider");
                allArgs.Add(service);
            }
        }
        return expression;
    }

    public static Dictionary<string, Expression> ExpressionOnly(this Dictionary<IFieldKey, CompiledField> source)
    {
        return source.ToDictionary(i => i.Key.Name, i => i.Value.Expression);
    }

    public static void ValidateAndReplaceFieldArgs(
        IField field,
        ParameterExpression? argsParam,
        ParameterReplacer replacer,
        ref object? argumentValue,
        ref Expression result,
        HashSet<string> validationErrors,
        ParameterExpression? newArgParam
    )
    {
        // replace the arg param after extensions (don't rely on extensions to do this)
        if (argsParam != null && newArgParam != null && argsParam != newArgParam)
        {
            result = replacer.Replace(result, argsParam, newArgParam);
        }

        if (field.Validators.Count > 0)
        {
            var invokeContext = new ArgumentValidatorContext(field, argumentValue);
            foreach (var m in field.Validators)
            {
                // query fields validate their arguments during (synchronous) query compilation - an async
                // validator blocks here. Avoid real async work (I/O) in validators used on query fields
                m(invokeContext).GetAwaiter().GetResult();
                argumentValue = invokeContext.Arguments;
            }

            ArgumentValidationErrors.AddRange(validationErrors, invokeContext.ErrorsWithExtensions);
        }

        if (validationErrors.Count > 0)
        {
            throw new EntityGraphQLException(GraphQLErrorCategory.DocumentError, ArgumentValidationErrors.ToErrors(validationErrors));
        }
    }
}

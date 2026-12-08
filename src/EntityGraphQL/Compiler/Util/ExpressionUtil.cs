using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.RegularExpressions;
using EntityGraphQL.Compiler.EntityQuery;
using EntityGraphQL.Extensions;
using EntityGraphQL.Schema;

namespace EntityGraphQL.Compiler.Util;

public static partial class ExpressionUtil
{
    public static readonly Regex GuidRegex = GuidRegexImpl();

    /// <summary>
    /// Expression.Lambda(body, parameters), except that past 16 parameters, where it would emit a delegate type into
    /// a non-collectible assembly, the delegate type is built with the collectible types it references. Use where the
    /// lambda must keep its own parameters; otherwise LambdaOverArgsArray.
    /// </summary>
    internal static LambdaExpression Lambda(Expression body, IReadOnlyList<ParameterExpression> parameters)
    {
        if (parameters.Count > 16 && LinqRuntimeTypeBuilder.ForCollectible(parameters.Select(p => p.Type).Append(body.Type)) is { } types)
            return Expression.Lambda(types.GetDelegateType([.. parameters.Select(p => p.Type)], body.Type), body, parameters);
        return Expression.Lambda(body, parameters);
    }

    /// <summary>
    /// args => { p0 = (T0)args[0]; ...; return (object)body; }. Expression.Lambda without a delegate type emits a new
    /// delegate type once there are more than 16 parameters - each async or service field brings its own - and that
    /// type lives in a non-collectible assembly that can not reference the schema's collectible result types
    /// ("A non-collectible assembly may not reference a collectible assembly"). A null for a value type parameter is
    /// its default, as DynamicInvoke passed it.
    /// </summary>
    internal static Expression<Func<object?[], object?>> LambdaOverArgsArray(Expression body, IReadOnlyList<ParameterExpression> parameters)
    {
        var args = Expression.Parameter(typeof(object?[]), "args");
        var assignments = parameters.Select(
            (p, i) =>
            {
                // ArrayAccess, not ArrayIndex - ParameterReplacer.VisitBinary would swap the constant index for a typed null
                Expression arg = Expression.ArrayAccess(args, Expression.Constant(i));
                Expression value = Expression.Convert(arg, p.Type);
                if (p.Type.IsValueType && Nullable.GetUnderlyingType(p.Type) == null)
                    value = Expression.Condition(Expression.Equal(arg, Expression.Constant(null)), Expression.Default(p.Type), value);
                return (Expression)Expression.Assign(p, value);
            }
        );
        return Expression.Lambda<Func<object?[], object?>>(Expression.Block(parameters, assignments.Append(Expression.Convert(body, typeof(object)))), args);
    }

    /// <summary>
    /// List of methods that take a list and return a single item. We need to handle these differently as we need to
    /// add a Select() before the method call to optimize EF queries.
    ///
    /// Any other method we wouldn't specifically know how to handle
    /// </summary>
    internal static readonly HashSet<Tuple<Type, string>> ListToSingleMethods =
    [
        Tuple.Create(typeof(Enumerable), nameof(Enumerable.First)),
        Tuple.Create(typeof(Enumerable), nameof(Enumerable.FirstOrDefault)),
        Tuple.Create(typeof(Enumerable), nameof(Enumerable.Last)),
        Tuple.Create(typeof(Enumerable), nameof(Enumerable.LastOrDefault)),
        Tuple.Create(typeof(Enumerable), nameof(Enumerable.Single)),
        Tuple.Create(typeof(Enumerable), nameof(Enumerable.SingleOrDefault)),
        Tuple.Create(typeof(Queryable), nameof(Queryable.First)),
        Tuple.Create(typeof(Queryable), nameof(Queryable.FirstOrDefault)),
        Tuple.Create(typeof(Queryable), nameof(Queryable.Last)),
        Tuple.Create(typeof(Queryable), nameof(Queryable.LastOrDefault)),
        Tuple.Create(typeof(Queryable), nameof(Queryable.Single)),
        Tuple.Create(typeof(Queryable), nameof(Queryable.SingleOrDefault)),
    ];

    public static Expression MakeCallOnQueryable(string methodName, Type[] genericTypes, params Expression[] parameters)
    {
        var type = parameters.First().Type.IsGenericTypeQueryable() ? typeof(Queryable) : typeof(Enumerable);
        try
        {
            return Expression.Call(type, methodName, genericTypes, parameters);
        }
        catch (InvalidOperationException ex)
        {
            throw new EntityGraphQLException(GraphQLErrorCategory.DocumentError, $"Could not find extension method {methodName} on types {type}", null, null, ex);
        }
    }

    public static Expression MakeCallOnEnumerable(string methodName, Type[] genericTypes, params Expression[] parameters)
    {
        try
        {
            return Expression.Call(typeof(Enumerable), methodName, genericTypes, parameters);
        }
        catch (InvalidOperationException ex)
        {
            throw new EntityGraphQLException(GraphQLErrorCategory.DocumentError, $"Could not find extension method {methodName} on types {typeof(Enumerable)}", null, null, ex);
        }
    }

    public static MemberExpression CheckAndGetMemberExpression<TBaseType, TReturn>(Expression<Func<TBaseType, TReturn>> fieldSelection)
    {
        var exp = fieldSelection.Body;
        if (exp.NodeType == ExpressionType.Convert)
            exp = ((UnaryExpression)exp).Operand;

        if (exp.NodeType != ExpressionType.MemberAccess)
            throw new ArgumentException("fieldSelection should be a property or field accessor expression only. E.g (t) => t.MyField", nameof(fieldSelection));
        return (MemberExpression)exp;
    }

    /// <summary>
    /// Convert an object or list value with a custom converter only if <paramref name="toType"/> is a scalar - a
    /// JSON scalar's value, say. One for an input type is still built field by field, whatever converters it has.
    /// </summary>
    internal static bool TryConvertCustomScalar(ISchemaProvider schema, object value, Type toType, out object? result)
    {
        result = null;
        var type = Nullable.GetUnderlyingType(toType) ?? toType;
        return schema.TryGetSchemaType(type, true, out var schemaType, null) && schemaType!.IsScalar && schema.TryConvertCustom(value, type, out result);
    }

    /// <summary>
    /// GraphQL input coercion: a single value for a list type is a list of one. Not a value that is already a list,
    /// nor for a dictionary type (a property bag, not a list of pairs) or a list-typed scalar (its converter decides).
    /// </summary>
    internal static bool IsSingleValueForList(ISchemaProvider? schema, object value, Type toType) =>
        toType.IsEnumerableOrArray()
        && !toType.IsDictionary()
        && IsSingleInputValue(value)
        && (schema == null || !schema.TryGetSchemaType(toType, true, out var schemaType, null) || !schemaType!.IsScalar);

    /// <summary>
    /// True for a value that is not itself a list - an object, a dictionary or a scalar. A JSON null is not a value.
    /// </summary>
    private static bool IsSingleInputValue(object value) =>
        value switch
        {
            JsonElement json => json.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null or JsonValueKind.Undefined),
            string => true,
            _ when value.GetType().IsDictionary() => true,
            IEnumerable => false,
            _ => true,
        };

    public static object? ConvertObjectType(object? value, Type toType, ISchemaProvider? schema)
    {
        if (value == null)
        {
            if (toType == typeof(EntityQueryType))
            {
                // we don't want a null value. We want an empty EntityQueryType
                var entityQuery = Activator.CreateInstance(toType);
                return entityQuery;
            }

            return null;
        }

        var fromType = value.GetType();

        // a T is already a T? - boxed, there is no difference to make
        if (fromType == toType || fromType == Nullable.GetUnderlyingType(toType))
            return value;

        // Input coercion: a single value for a list type is a list of one (GraphQL spec, List input coercion) - built
        // as any list is, so an array is an array
        if (IsSingleValueForList(schema, value, toType))
            return ConvertObjectType(new List<object?> { value }, toType, schema);

        // Default JSON deserializer will deserialize child objects in QueryVariables as this JSON type
        if (typeof(JsonElement).IsAssignableFrom(fromType))
        {
            var jsonEle = (JsonElement)value;

            // unless a custom scalar's converter says what an object or list is - its value can be any JSON.
            // Other values still reach converters as the string below.
            if (jsonEle.ValueKind is JsonValueKind.Object or JsonValueKind.Array && schema != null && TryConvertCustomScalar(schema, value, toType, out var custom))
                return custom;

            if (jsonEle.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (jsonEle.ValueKind == JsonValueKind.Object)
            {
                value = Activator.CreateInstance(toType);
                var propSet = value is IArgumentsTracker propertySet ? propertySet : null;
                foreach (var item in jsonEle.EnumerateObject())
                {
                    var prop = toType.GetProperties().FirstOrDefault(p => p.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase));
                    if (prop != null)
                    {
                        prop.SetValue(value, ConvertObjectType(item.Value, prop.PropertyType, schema));
                        propSet?.MarkAsSet(item.Name);
                    }
                    else
                    {
                        var field = toType.GetFields().FirstOrDefault(p => p.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase));
                        field?.SetValue(value, ConvertObjectType(item.Value, field.FieldType, schema));
                        propSet?.MarkAsSet(item.Name);
                    }
                }
                return value;
            }
            if (jsonEle.ValueKind == JsonValueKind.Array)
            {
                var eleType = toType.GetEnumerableOrArrayType()!;
                var list =
                    (IList?)Activator.CreateInstance(typeof(List<>).MakeGenericType(eleType))
                    ?? throw new EntityGraphQLException(GraphQLErrorCategory.ExecutionError, $"Could not create list of type {eleType}");
                foreach (var item in jsonEle.EnumerateArray())
                    list.Add(ConvertObjectType(item, eleType, schema));
                return list;
            }
            value = jsonEle.ToString();
            fromType = value.GetType();

            if (value == null)
                return null;
        }

        // custom type converters: (from,to) -> to-only -> from-only
        if (schema != null && schema.TryConvertCustom(value, toType, out var converted))
        {
            return converted;
        }

        if (toType != typeof(string) && fromType == typeof(string))
        {
            if (toType == typeof(double) || toType == typeof(double?))
                return double.Parse((string)value, CultureInfo.InvariantCulture);
            if (toType == typeof(decimal) || toType == typeof(decimal?))
                return decimal.Parse((string)value, CultureInfo.InvariantCulture);
            if (toType == typeof(float) || toType == typeof(float?))
                return float.Parse((string)value, CultureInfo.InvariantCulture);
            if (toType == typeof(int) || toType == typeof(int?))
                return int.Parse((string)value, CultureInfo.InvariantCulture);
            if (toType == typeof(uint) || toType == typeof(uint?))
                return uint.Parse((string)value, CultureInfo.InvariantCulture);
            if (toType == typeof(short) || toType == typeof(short?))
                return short.Parse((string)value, CultureInfo.InvariantCulture);
            if (toType == typeof(DateTime) || toType == typeof(DateTime?))
                return DateTime.Parse((string)value, CultureInfo.InvariantCulture);
            if (toType == typeof(DateTimeOffset) || toType == typeof(DateTimeOffset?))
                return DateTimeOffset.Parse((string)value, CultureInfo.InvariantCulture);
            if (toType == typeof(TimeSpan) || toType == typeof(TimeSpan?))
                return TimeSpan.Parse((string)value, CultureInfo.InvariantCulture);
            if (toType == typeof(DateOnly) || toType == typeof(DateOnly?))
                return DateOnly.Parse((string)value, CultureInfo.InvariantCulture);
            if (toType == typeof(TimeOnly) || toType == typeof(TimeOnly?))
                return TimeOnly.Parse((string)value, CultureInfo.InvariantCulture);
        }
        else if (toType != typeof(long) && fromType == typeof(long))
        {
            if (toType == typeof(DateTime) || toType == typeof(DateTime?))
                return new DateTime((long)value);
            if (toType == typeof(DateTimeOffset) || toType == typeof(DateTimeOffset?))
                return new DateTimeOffset((long)value, TimeSpan.Zero);
            if (toType == typeof(TimeSpan) || toType == typeof(TimeSpan?))
                return new TimeSpan((long)value);
            if (toType == typeof(DateOnly) || toType == typeof(DateOnly?))
                return DateOnly.FromDateTime(new DateTime((long)value));
            if (toType == typeof(TimeOnly) || toType == typeof(TimeOnly?))
                return TimeOnly.FromTimeSpan(new TimeSpan((long)value));
        }

        var argumentNonNullType = toType.IsNullableType() ? Nullable.GetUnderlyingType(toType)! : toType;
        var valueNonNullType = fromType.IsNullableType() ? Nullable.GetUnderlyingType(fromType)! : fromType;
        if (argumentNonNullType.IsEnum)
        {
            return valueNonNullType == typeof(string) ? Enum.Parse(argumentNonNullType, (string)value) : Enum.ToObject(argumentNonNullType, value);
        }
        if (fromType.IsDictionary())
        {
            var interfaceType = fromType.GetInterfaces().First(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDictionary<,>));
            // handle dictionary of dictionary representing the objects
            if (interfaceType.GetGenericArguments()[0] != typeof(string))
                throw new EntityGraphQLException(GraphQLErrorCategory.ExecutionError, $"Dictionary key type must be string. Got {fromType.GetGenericArguments()[0]}");

            var newValue = Activator.CreateInstance(toType);
            var prop = newValue is IArgumentsTracker p ? p : null;
            foreach (string key in ((IDictionary<string, object>)value).Keys)
            {
                var toProp = toType.GetProperties().FirstOrDefault(p => p.Name.Equals(key, StringComparison.OrdinalIgnoreCase));
                if (toProp != null)
                {
                    toProp.SetValue(newValue, ConvertObjectType(((IDictionary)value)[key], toProp.PropertyType, schema));
                    prop?.MarkAsSet(toProp.Name);
                }
                else
                {
                    var toField = toType.GetFields().FirstOrDefault(p => p.Name.Equals(key, StringComparison.OrdinalIgnoreCase));
                    if (toField is not null)
                    {
                        toField.SetValue(newValue, ConvertObjectType(((IDictionary)value)[key], toField.FieldType, schema));
                        prop?.MarkAsSet(toField.Name);
                    }
                }
            }
            return newValue;
        }
        if (toType.IsEnumerableOrArray())
        {
            var eleType = toType.GetEnumerableOrArrayType()!;
            var list =
                (IList?)Activator.CreateInstance(typeof(List<>).MakeGenericType(eleType))
                ?? throw new EntityGraphQLException(GraphQLErrorCategory.ExecutionError, $"Could not create list of type {eleType}");
            foreach (var item in (IEnumerable)value)
                list.Add(ConvertObjectType(item, eleType, schema));
            if (toType.IsArray)
            {
                // if toType is array [] we can't use a List<>
                var result = Expression.Lambda(Expression.Call(typeof(Enumerable), "ToArray", [eleType], Expression.Constant(list))).Compile().DynamicInvoke();
                return result;
            }
            return list;
        }
        if (
            (argumentNonNullType == typeof(Guid) || argumentNonNullType == typeof(Guid?) || argumentNonNullType == typeof(RequiredField<Guid>) || argumentNonNullType == typeof(RequiredField<Guid?>))
            && fromType == typeof(string)
            && GuidRegex.IsMatch(value.ToString()!)
        )
        {
            return Guid.Parse(value!.ToString()!);
        }
        if (toType.IsGenericType && toType.GetGenericTypeDefinition() == typeof(RequiredField<>))
        {
            if (fromType == toType.GetGenericArguments()[0])
                return Activator.CreateInstance(toType, value);
            else if (toType.IsGenericType && toType.GetGenericTypeDefinition() == typeof(RequiredField<>))
                return Activator.CreateInstance(toType, ConvertObjectType(value, toType.GetGenericArguments()[0], schema));
        }
        if (argumentNonNullType.IsClass && typeof(string) != argumentNonNullType && !fromType.IsEnumerableOrArray())
        {
            return ConvertObjectType(schema, value, toType, fromType);
        }
        if (argumentNonNullType != valueNonNullType)
        {
            var implicitCastOperator = argumentNonNullType.GetMethod("op_Implicit", [valueNonNullType]);
            if (implicitCastOperator != null)
            {
                return implicitCastOperator.Invoke(null, [value]);
            }

            if (argumentNonNullType == typeof(decimal) && NumberConversion.TryToDecimal(value!) is { } asDecimal)
                return asDecimal;
            var newVal = Convert.ChangeType(value, argumentNonNullType, CultureInfo.InvariantCulture);
            return newVal;
        }

        return value;
    }

    private static object? ConvertObjectType(ISchemaProvider? schema, object? value, Type toType, Type valueObjType)
    {
        var newValue = Activator.CreateInstance(toType);
        foreach (var toField in toType.GetFields())
        {
            var fromProp = valueObjType.GetProperties().FirstOrDefault(p => p.Name.Equals(toField.Name, StringComparison.OrdinalIgnoreCase));
            if (fromProp != null)
                toField.SetValue(newValue, ConvertObjectType(fromProp.GetValue(value), toField.FieldType, schema));
            else
            {
                var fromField = valueObjType.GetFields().FirstOrDefault(p => p.Name.Equals(toField.Name, StringComparison.OrdinalIgnoreCase));
                if (fromField != null)
                    toField.SetValue(newValue, ConvertObjectType(fromField.GetValue(value), toField.FieldType, schema));
            }
        }
        foreach (var toProperty in toType.GetProperties())
        {
            var fromProp = valueObjType.GetProperties().FirstOrDefault(p => p.Name.Equals(toProperty.Name, StringComparison.OrdinalIgnoreCase));
            if (fromProp != null)
                toProperty.SetValue(newValue, ConvertObjectType(fromProp.GetValue(value), toProperty.PropertyType, schema));
            else
            {
                var fromField = valueObjType.GetFields().FirstOrDefault(p => p.Name.Equals(toProperty.Name, StringComparison.OrdinalIgnoreCase));
                if (fromField != null)
                    toProperty.SetValue(newValue, ConvertObjectType(fromField.GetValue(value), toProperty.PropertyType, schema));
            }
        }

        // An object built in code - an anonymous object, say - sets the members it has, in the order it declares
        // them (an anonymous object's is the order written), as a dictionary or JSON object does. One that tracks
        // what was set passes that on - only what it was given, in the order it was given
        if (newValue is IArgumentsTracker tracker)
        {
            var toNames = toType.GetFields().Select(f => f.Name).Concat(toType.GetProperties().Select(p => p.Name)).ToList();
            var fromMembers = valueObjType.GetProperties().Select(p => p.Name).Concat(valueObjType.GetFields().Select(f => f.Name));
            var fromNames = value switch
            {
                ArgumentsTracker fromTracker => fromTracker.GetSetPropertiesInOrder(),
                IArgumentsTracker fromTracker => fromMembers.Where(fromTracker.IsSet),
                _ => fromMembers,
            };
            foreach (var fromName in fromNames)
            {
                var toName = toNames.Find(n => n.Equals(fromName, StringComparison.OrdinalIgnoreCase));
                if (toName != null)
                    tracker.MarkAsSet(toName);
            }
        }

        // Handle converting a string to EntityQueryType
        if (schema != null && toType == typeof(EntityQueryType))
        {
            if (value != null && !string.IsNullOrWhiteSpace((string)value))
            {
                // Defer compilation unless a CompileContext-aware overload is used
                var textProp = toType.GetProperty(nameof(EntityQueryType.Text));
                textProp?.SetValue(newValue, (string)value);
            }
        }
        return newValue;
    }

    public static Dictionary<string, ArgType> ObjectToDictionaryArgs(ISchemaProvider schema, object argTypes)
    {
        var args = argTypes
            .GetType()
            .GetProperties()
            .Where(p => !GraphQLIgnoreAttribute.ShouldIgnoreMemberFromInput(p))
            .ToDictionary(
                k => schema.SchemaFieldNamer(k.Name),
                p =>
                {
                    var value = p.GetValue(argTypes);
                    return ArgType.FromProperty(schema, p, new DefaultArgValue(value != null, value));
                }
            );
        argTypes
            .GetType()
            .GetFields()
            .Where(p => !GraphQLIgnoreAttribute.ShouldIgnoreMemberFromInput(p))
            .ToList()
            .ForEach(p =>
            {
                var value = p.GetValue(argTypes);
                args.Add(schema.SchemaFieldNamer(p.Name), ArgType.FromField(schema, p, new DefaultArgValue(value != null, value)));
            });
        return args;
    }

    [Obsolete("Pass the schema, whose types the merged one is built with: MergeTypes(schema, type1, type2)")]
    public static Type MergeTypes(Type? type1, Type type2) => MergeTypes(LinqRuntimeTypeBuilder.Shared, type1, type2);

    public static Type MergeTypes(ISchemaProvider schema, Type? type1, Type type2) => MergeTypes(LinqRuntimeTypeBuilder.For(schema), type1, type2);

    private static Type MergeTypes(LinqRuntimeTypeBuilder types, Type? type1, Type type2)
    {
        if (type1 == null)
            return type2;

        ArgumentNullException.ThrowIfNull(type2, nameof(type2));

        var fields = type1.GetFields().ToDictionary(f => f.Name, f => f.FieldType);
        type1.GetProperties().ToList().ForEach(f => fields.Add(f.Name, f.PropertyType));
        type2.GetFields().ToList().ForEach(f => fields.Add(f.Name, f.FieldType));
        type2.GetProperties().ToList().ForEach(f => fields.Add(f.Name, f.PropertyType));

        var newType = types.GetDynamicType(fields, "mergedArgs");
        return newType;
    }

    /// <summary>
    /// If the combineExpression is a First()/etc. with a filter, pull the filter back to a Where() in the collection field expression
    /// </summary>
    /// <param name="collectionSelectionNode"></param>
    /// <param name="combineExpression"></param>
    public static (string? capMethod, GraphQLListSelectionField listSelection) UpdateCollectionNodeFieldExpression(GraphQLListSelectionField collectionSelectionNode, Expression combineExpression)
    {
        string? capMethod = null;
        GraphQLListSelectionField listSelection = new(collectionSelectionNode, null);
        if (combineExpression.NodeType == ExpressionType.Call)
        {
            // In the case of a First() we need to insert that select before the first
            // This is all to have 1 nice expression that can work with ORMs (like EF)
            // E.g  we want db => db.Entity.Select(e => new {name = e.Name, ...}).First(filter)
            // we dot not want db => new {name = db.Entity.First(filter).Name, ...})

            var call = (MethodCallExpression)combineExpression;
            if (ListToSingleMethods.Contains(Tuple.Create(call.Method.DeclaringType!, call.Method.Name)))
            {
                // Get the expression that we can add the Select() too
                var listExpression = listSelection.ListExpression;
                if (call.Arguments.Count == 2)
                {
                    // this is a ctx.Something.First(f => ...)
                    // move the filter to a Where call so we can use .Select() to get the fields requested
                    var filter = call.Arguments.ElementAt(1);
                    var isQueryable = listExpression.Type.IsGenericTypeQueryable();
                    listExpression = isQueryable
                        ? MakeCallOnQueryable(nameof(Queryable.Where), [combineExpression.Type], listExpression, filter)
                        : MakeCallOnEnumerable(nameof(Enumerable.Where), [combineExpression.Type], listExpression, filter);
                    // update our new listSelection with the filter shifted to the Where() call
                    capMethod = call.Method.Name;
                    listSelection.ListExpression = listExpression;
                }
            }
        }
        return (capMethod, listSelection);
    }

    /// <summary>
    /// Tries to take 2 expressions returned from FindIEnumerable and join them together. I.e. If we Split list.First() with FindIEnumerable, we can join it back together with newList.First()
    /// </summary>
    /// <param name="baseExp"></param>
    /// <param name="nextExp"></param>
    /// <returns></returns>
    public static Expression CombineExpressions(Expression baseExp, Expression nextExp, ParameterReplacer replacer)
    {
        switch (nextExp.NodeType)
        {
            case ExpressionType.Call:
            {
                var mc = (MethodCallExpression)nextExp;
                if (mc.Object == null && baseExp.Type.IsGenericType)
                {
                    var args = new List<Expression> { baseExp };
                    var type = baseExp.Type.GetGenericArguments().First();
                    var newParam = Expression.Parameter(type, $"p_{type.Name}");
                    foreach (var item in mc.Arguments.Skip(1))
                    {
                        var exp = item;
                        if (exp.NodeType == ExpressionType.Quote)
                        {
                            exp = ((UnaryExpression)item).Operand;
                        }
                        var lambda = (LambdaExpression)exp;
                        exp = replacer.Replace(lambda, lambda.Parameters.First(), newParam);
                        args.Add(exp);
                    }
                    var call = MakeCallOnQueryable(mc.Method.Name, baseExp.Type.GetGenericArguments().ToArray(), args.ToArray());
                    return call;
                }
                return Expression.Call(baseExp, mc.Method, mc.Arguments);
            }
            default:
                throw new EntityGraphQLException(GraphQLErrorCategory.ExecutionError, $"Could not join expressions '{baseExp.NodeType} and '{nextExp.NodeType}'");
        }
    }

    /// <summary>
    /// Navigates back through an expression to see if there was a point where we had a IEnumerable object so we can "edit" it (so a .Select() etc.)
    /// </summary>
    /// <param name="baseExpression"></param>
    /// <returns></returns>
    public static Tuple<Expression?, Expression?> FindEnumerable(Expression baseExpression) => FindEnumerable(baseExpression, false);

    /// <summary>
    /// As <see cref="FindEnumerable(Expression)"/> for an expression known to be one item, though its type may be
    /// enumerable - a property bag (Dictionary&lt;string, object&gt;) from First() - so the search starts past it.
    /// </summary>
    internal static Tuple<Expression?, Expression?> FindEnumerableFromSingle(Expression singleExpression) => FindEnumerable(singleExpression, true);

    private static Tuple<Expression?, Expression?> FindEnumerable(Expression baseExpression, bool baseIsSingle)
    {
        var exp = baseExpression;
        Expression? endExpression = null;
        while (exp != null && ((baseIsSingle && exp == baseExpression) || !exp.Type.IsEnumerableOrArray()))
        {
            switch (exp.NodeType)
            {
                case ExpressionType.Call:
                {
                    endExpression = exp;
                    var mc = (MethodCallExpression)exp;
                    if (ListToSingleMethods.Contains(Tuple.Create(mc.Method.DeclaringType!, mc.Method.Name)))
                    {
                        exp = mc.Arguments.First();
                    }
                    else
                    {
                        exp = null;
                    }
                    break;
                }
                default:
                    exp = null;
                    break;
            }
        }
        return Tuple.Create(exp, endExpression);
    }

    private static Type? RootType(CompiledField field, bool withoutServiceFields)
    {
        if (withoutServiceFields && field.Field.FromType?.TypeDotnet != null)
        {
            return field.Field.FromType?.TypeDotnet;
        }

        return ExpressionRootType(field.Expression);
    }

    private static Type? ExpressionRootType(Expression expression)
    {
        return expression switch
        {
            MemberExpression me => me.Expression?.Type,
            ConditionalExpression ce => ExpressionRootType(ce.Test),
            BinaryExpression be => ExpressionRootType(be.Left),
            _ => null,
        };
    }

    /// <summary>
    /// Makes a selection from a IEnumerable context
    /// </summary>
    /// <param name="possibleNextContextTypes">The dynamic types produced when this field was compiled in the
    /// first pass (from the compile context - per-request state that must not live on the shared field node)</param>
    /// <summary>
    /// Rebind a bulk resolver's key selector parameter onto <paramref name="newContext"/>. The selector is
    /// built with its own ParameterExpression - often the same name and type as the field's, but not the same
    /// object - so a simple member selector can be left unbound after the extracted fields are replaced,
    /// failing at compile with "variable 'row' ... referenced from scope '' but it is not defined". Only
    /// rebinds while the context is still the entity (or a subtype): once it is a first-pass dynamic type the
    /// members no longer line up and the mapped fields are already correct.
    /// </summary>
    internal static Expression RebindBulkKeySelectorParameter(
        Expression selection,
        LambdaExpression keySelector,
        Expression newContext,
        ParameterReplacer replacer,
        List<Type>? possibleNextContextTypes
    )
    {
        if (keySelector.Parameters.Count == 0)
            return selection;
        var keyParam = keySelector.Parameters[0];
        if (newContext.Type != keyParam.Type && !keyParam.Type.IsAssignableFrom(newContext.Type))
            return selection;
        return replacer.Replace(selection, keyParam, newContext, false, possibleNextContextTypes);
    }

    public static (Expression expression, List<Type>? dynamicTypes) MakeSelectWithDynamicType(
        GraphQLListSelectionField field,
        ParameterExpression currentContextParam,
        Expression baseExp,
        IDictionary<IFieldKey, CompiledField> fieldExpressions,
        List<Type>? possibleNextContextTypes,
        bool nullCheck,
        bool isAsync,
        bool finalExecution
    )
    {
        var types = LinqRuntimeTypeBuilder.For(field.Schema);
        // fallback to parent return type for mutations
        var gqlType = field.Field?.ReturnType.SchemaType.GqlType ?? field.ParentNode?.Field?.ReturnType.SchemaType.GqlType;
        if (gqlType == GqlTypes.Union || gqlType == GqlTypes.Interface)
        {
            // get a list of distinct types asked for in the query (fragments for interfaces)
            List<Type> validTypes;
            if (finalExecution)
            {
                validTypes = fieldExpressions.Values.Select(i => RootType(i, true)).Where(i => i != null && currentContextParam.Type.IsAssignableFrom(i)).Distinct().Cast<Type>().ToList();
            }
            else
            {
                validTypes = [currentContextParam.Type];
                if (possibleNextContextTypes?.Count > 0)
                    validTypes.AddRange(possibleNextContextTypes);
            }

            var fieldsOnBaseType = fieldExpressions
                .Values.Where(i => CheckFieldType(currentContextParam, i, finalExecution))
                .ToLookup(i => i.Field.Name, i => i.Expression)
                .ToDictionary(i => i.Key, i => i.Last());

            // make a query that checks type of object and returns the valid properties for that specific type
            var (previous, allNonBaseDynamicTypes) = BuildTypeChecks(
                types,
                field.Name,
                currentContextParam,
                type =>
                    fieldExpressions
                        .Values.Where(i =>
                        {
                            var rt = RootType(i, finalExecution);
                            return rt == null || rt!.IsAssignableFrom(type) || typeof(ISchemaType).IsAssignableFrom(rt);
                        })
                        .ToLookup(i => i.Field.Name, i => i.Expression)
                        .ToDictionary(i => i.Key, i => i.Last()),
                out var baseDynamicType,
                fieldsOnBaseType,
                validTypes
            );

            var selector = Expression.Lambda(previous!, currentContextParam);
            var isQueryable = baseExp.Type.IsGenericTypeQueryable();

            Expression call;
            if (nullCheck || isAsync)
                call = Expression.Call(
                    isQueryable ? typeof(QueryableExtensions) : typeof(EnumerableExtensions),
                    isQueryable ? nameof(QueryableExtensions.SelectWithNullCheck) : nameof(EnumerableExtensions.SelectWithNullCheck),
                    [currentContextParam.Type, baseDynamicType],
                    baseExp,
                    selector
                );
            else
                call = isQueryable
                    ? MakeCallOnQueryable(nameof(Enumerable.Select), [currentContextParam.Type, baseDynamicType], baseExp, selector)
                    : MakeCallOnEnumerable(nameof(Queryable.Select), [currentContextParam.Type, baseDynamicType], baseExp, selector);
            return (call, allNonBaseDynamicTypes);
        }
        else
        {
            var memberExpressions = fieldExpressions.ToDictionary(i => i.Key.Name, i => i.Value.Expression);
            // nothing selected ({}) is an object with no fields
            var memberInit = CreateNewExpression(types, field.Name, memberExpressions, out Type dynamicType) ?? CreateEmptyObjectExpression(types, field.Name, out dynamicType);
            var selector = Expression.Lambda(memberInit, currentContextParam);
            var isQueryable = baseExp.Type.IsGenericTypeQueryable();

            Expression call;
            if (nullCheck || isAsync)
                call = Expression.Call(
                    isQueryable ? typeof(QueryableExtensions) : typeof(EnumerableExtensions),
                    isQueryable ? nameof(QueryableExtensions.SelectWithNullCheck) : nameof(EnumerableExtensions.SelectWithNullCheck),
                    [currentContextParam.Type, dynamicType],
                    baseExp,
                    selector
                );
            else
                call = isQueryable
                    ? MakeCallOnQueryable(nameof(Enumerable.Select), [currentContextParam.Type, dynamicType], baseExp, selector)
                    : MakeCallOnEnumerable(nameof(Queryable.Select), [currentContextParam.Type, dynamicType], baseExp, selector);
            return (call, new List<Type> { dynamicType });
        }
    }

    private static bool CheckFieldType(ParameterExpression currentContextParam, CompiledField i, bool withoutServiceFields)
    {
        var rt = RootType(i, withoutServiceFields);
        return rt != null && (rt == currentContextParam.Type || typeof(ISchemaType).IsAssignableFrom(rt));
    }

    public static Expression? CreateNewExpression(IDictionary<string, Expression> fieldExpressionsByName, Type type, bool includeProperties = false)
    {
        var bindings = type.GetFields().Select(p => Expression.Bind(p, fieldExpressionsByName[p.Name])).OfType<MemberBinding>().ToList();
        if (includeProperties)
            bindings.AddRange(type.GetProperties().Select(p => Expression.Bind(p, fieldExpressionsByName[p.Name])).OfType<MemberBinding>());
        var constructor = type.GetConstructor(Type.EmptyTypes) ?? throw new EntityGraphQLException(GraphQLErrorCategory.ExecutionError, "Could not create dynamic type");
        var newExp = Expression.New(constructor);
        var mi = Expression.MemberInit(newExp, bindings);
        return mi;
    }

    /// <summary>
    /// new {} of a type with no fields - the result of an empty selection set, which the GraphQL spec allows since
    /// September 2026
    /// </summary>
    internal static MemberInitExpression CreateEmptyObjectExpression(ISchemaProvider schema, string fieldDescription, out Type dynamicType) =>
        CreateEmptyObjectExpression(LinqRuntimeTypeBuilder.For(schema), fieldDescription, out dynamicType);

    private static MemberInitExpression CreateEmptyObjectExpression(LinqRuntimeTypeBuilder types, string fieldDescription, out Type dynamicType)
    {
        dynamicType = types.GetDynamicType(new Dictionary<string, Type>(), fieldDescription);
        return Expression.MemberInit(Expression.New(dynamicType));
    }

    [Obsolete("Pass the schema, whose types the new one is built with: CreateNewExpression(schema, fieldDescription, fieldExpressionsByName, out dynamicType, parentType)")]
    public static Expression? CreateNewExpression(string fieldDescription, IDictionary<string, Expression> fieldExpressionsByName, out Type dynamicType, Type? parentType = null) =>
        CreateNewExpression(LinqRuntimeTypeBuilder.Shared, fieldDescription, fieldExpressionsByName, out dynamicType, parentType);

    public static Expression? CreateNewExpression(
        ISchemaProvider schema,
        string fieldDescription,
        IDictionary<string, Expression> fieldExpressionsByName,
        out Type dynamicType,
        Type? parentType = null
    ) => CreateNewExpression(LinqRuntimeTypeBuilder.For(schema), fieldDescription, fieldExpressionsByName, out dynamicType, parentType);

    private static MemberInitExpression? CreateNewExpression(
        LinqRuntimeTypeBuilder types,
        string fieldDescription,
        IDictionary<string, Expression> fieldExpressionsByName,
        out Type dynamicType,
        Type? parentType = null
    )
    {
        dynamicType = typeof(object);
        if (fieldExpressionsByName.Count == 0)
            return null;

        dynamicType = types.GetDynamicType(fieldExpressionsByName.ToDictionary(f => f.Key, f => f.Value.Type), fieldDescription, parentType: parentType);
        if (dynamicType == null)
            throw new EntityGraphQLException(GraphQLErrorCategory.ExecutionError, "Could not create dynamic type");

        var bindings = dynamicType.GetFields().Select(p => Expression.Bind(p, fieldExpressionsByName[p.Name])).OfType<MemberBinding>();
        var constructor = dynamicType.GetConstructor(Type.EmptyTypes) ?? throw new EntityGraphQLException(GraphQLErrorCategory.ExecutionError, "Could not create dynamic type");
        var newExp = Expression.New(constructor);
        var mi = Expression.MemberInit(newExp, bindings);
        return mi;
    }

    private static MemberInitExpression CreateNewExpression(LinqRuntimeTypeBuilder types, string fieldDescription, Dictionary<string, Expression> fieldExpressions)
    {
        var fieldExpressionsByName = new Dictionary<string, Expression>();
        foreach (var item in fieldExpressions)
        {
            // if there are duplicate fields (looking at you ApolloClient when using fragments) they override
            fieldExpressionsByName[item.Key] = item.Value;
        }
        var dynamicType = types.GetDynamicType(fieldExpressionsByName.ToDictionary(f => f.Key, f => f.Value.Type), fieldDescription);

        var bindings = dynamicType.GetFields().Select(p => Expression.Bind(p, fieldExpressionsByName[p.Name])).OfType<MemberBinding>();
        var constructor = dynamicType.GetConstructor(Type.EmptyTypes) ?? throw new EntityGraphQLException(GraphQLErrorCategory.ExecutionError, "Could not create dynamic type");
        var newExp = Expression.New(constructor);
        var mi = Expression.MemberInit(newExp, bindings);
        return mi;
    }

    [Obsolete("Pass the schema, whose types the new ones are built with: CreateNewExpressionWithInterfaceOrUnionCheck(schema, name, nextFieldContext, returnType, selectionFields, out anonType)")]
    public static Expression? CreateNewExpressionWithInterfaceOrUnionCheck(
        string name,
        Expression nextFieldContext,
        GqlTypeInfo? returnType,
        Dictionary<IFieldKey, CompiledField> selectionFields,
        out Type anonType
    ) => CreateNewExpressionWithInterfaceOrUnionCheck(LinqRuntimeTypeBuilder.Shared, name, nextFieldContext, returnType, selectionFields, out anonType);

    public static Expression? CreateNewExpressionWithInterfaceOrUnionCheck(
        ISchemaProvider schema,
        string name,
        Expression nextFieldContext,
        GqlTypeInfo? returnType,
        Dictionary<IFieldKey, CompiledField> selectionFields,
        out Type anonType
    ) => CreateNewExpressionWithInterfaceOrUnionCheck(LinqRuntimeTypeBuilder.For(schema), name, nextFieldContext, returnType, selectionFields, out anonType);

    private static Expression? CreateNewExpressionWithInterfaceOrUnionCheck(
        LinqRuntimeTypeBuilder types,
        string name,
        Expression nextFieldContext,
        GqlTypeInfo? returnType,
        Dictionary<IFieldKey, CompiledField> selectionFields,
        out Type anonType
    )
    {
        if (returnType == null || (returnType.SchemaType.GqlType != GqlTypes.Union && returnType.SchemaType.GqlType != GqlTypes.Interface))
            return CreateNewExpression(types, name, selectionFields.ExpressionOnly(), out anonType);

        // Figure out the types we need to select and the fields they each have
        var baseFields = returnType.SchemaType.GetFields().Select(f => f.Name).ToList();
        var fieldsOnBaseType = selectionFields.Values.Where(i => i.Field.FromType == returnType.SchemaType).ToLookup(i => i.Field.Name, i => i.Expression).ToDictionary(i => i.Key, i => i.Last());

        var validTypes = selectionFields.Keys.Select(v => v.FromType!.TypeDotnet).Distinct().ToList();
        var (expression, _) = BuildTypeChecks(
            types,
            name,
            nextFieldContext,
            type =>
                selectionFields
                    .Values.Where(i => i.Field.FromType?.TypeDotnet != null && i.Field.FromType.TypeDotnet.IsAssignableFrom(type))
                    .ToLookup(i => i.Field.Name, i => i.Expression)
                    .ToDictionary(i => i.Key, i => i.Last()),
            out anonType,
            fieldsOnBaseType,
            validTypes
        );
        return expression;
    }

    private static (Expression, List<Type>) BuildTypeChecks(
        LinqRuntimeTypeBuilder types,
        string name,
        Expression nextFieldContext,
        Func<Type, IDictionary<string, Expression>> getFieldsOnType,
        out Type anonType,
        Dictionary<string, Expression> fieldsOnBaseType,
        List<Type> validTypes
    )
    {
        anonType =
            types.GetDynamicType(fieldsOnBaseType.ToDictionary(x => x.Key, x => x.Value.Type), name + "baseDynamicType")
            ?? throw new EntityGraphQLException(GraphQLErrorCategory.ExecutionError, "Could not create dynamic type");
        // loop through possible types and create the TypeIs check
        var previous = CreateNewExpression(fieldsOnBaseType, anonType) ?? Expression.Constant(null, anonType);
        var allNonBaseDynamicTypes = new List<Type>();
        foreach (var type in validTypes)
        {
            if (type == nextFieldContext.Type)
                continue;

            var fieldsOnType = getFieldsOnType(type);
            var memberInit = CreateNewExpression(types, name, fieldsOnType, out Type dynamicType, parentType: anonType);
            if (memberInit == null)
                continue;

            allNonBaseDynamicTypes.Add(dynamicType);

            previous = Expression.Condition(test: Expression.TypeIs(nextFieldContext, type), ifTrue: memberInit, ifFalse: previous, type: anonType);
        }
        return (previous, allNonBaseDynamicTypes);
    }

    public static Expression BuildEntityQueryExpression(ISchemaProvider schemaProvider, Type queryType, string query, EqlCompileContext compileContext, ParameterExpression? contextParam) =>
        BuildEntityQueryExpression(schemaProvider, queryType, query, compileContext, contextParam, null);

    /// <param name="querySchemaType">The schema type the query is over, where queryType can not say which - several schema types sharing one dotnet type.</param>
    internal static Expression BuildEntityQueryExpression(
        ISchemaProvider schemaProvider,
        Type queryType,
        string query,
        EqlCompileContext compileContext,
        ParameterExpression? contextParam,
        ISchemaType? querySchemaType
    )
    {
        contextParam ??= Expression.Parameter(queryType, $"q_{queryType.Name}");
        if (querySchemaType != null)
            compileContext.RecordSchemaType(contextParam, querySchemaType, isList: false);
        Expression expression = EntityQueryCompiler
            .CompileWith(query, contextParam, schemaProvider, new QueryRequestContext(null, null), compileContext, schemaProvider.MethodProvider)
            .ExpressionResult;
        expression = Expression.Lambda(expression, contextParam);
        return expression;
    }

    [GeneratedRegex(@"^[0-9A-F]{8}[-]?([0-9A-F]{4}[-]?){3}[0-9A-F]{12}$", RegexOptions.IgnoreCase, "en-AU")]
    private static partial Regex GuidRegexImpl();
}

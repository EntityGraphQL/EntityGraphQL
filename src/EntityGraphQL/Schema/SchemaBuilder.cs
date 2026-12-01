using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using EntityGraphQL.Compiler.Util;
using EntityGraphQL.Extensions;
using Humanizer;
using Microsoft.Extensions.Logging;
using Nullability;

namespace EntityGraphQL.Schema;

/// <summary>
/// A simple schema provider to automatically create a query schema based on an object.
/// Commonly used with a DbContext.
/// </summary>
public static class SchemaBuilder
{
    /// <summary>
    /// Apply any options not passed via the constructor
    /// </summary>
    private static SchemaProvider<TContext> ApplyOptions<TContext>(SchemaProvider<TContext> schema, SchemaProviderOptions options)
    {
        schema.AllowedExceptions.AddRange(options.AllowedExceptions);
        return schema;
    }

    /// <summary>
    /// Create a new SchemaProvider&lt;TContext&gt; with the query context of type TContext and using the SchemaProviderOptions supplied or the default if null.
    /// Note the schema is empty, you need to add types and fields.
    /// </summary>
    /// <typeparam name="TContext">Query context type</typeparam>
    /// <param name="options">SchemaProviderOptions to configure the options of the schema provider created</param>
    /// <param name="logger">A logger to use in the schema</param>
    /// <returns></returns>
    public static SchemaProvider<TContext> Create<TContext>(SchemaProviderOptions? options = null, ILogger<SchemaProvider<TContext>>? logger = null)
    {
        options ??= new SchemaProviderOptions();
        var schema = new SchemaProvider<TContext>(options.AuthorizationService, options.FieldNamer, logger, options.IntrospectionEnabled, options.IsDevelopment);
        return ApplyOptions(schema, options);
    }

    /// <summary>
    /// Given the type TContextType recursively create a query schema based on the public properties of the object.
    /// </summary>
    /// <param name="reflectionOptions">SchemaBuilderOptions to configure the rules for auto creating the schema types and fields</param>
    /// <param name="logger">A logger to use in the schema</param>
    /// <typeparam name="TContextType"></typeparam>
    /// <returns></returns>
    public static SchemaProvider<TContextType> FromObject<TContextType>(SchemaBuilderOptions? reflectionOptions = null, ILogger<SchemaProvider<TContextType>>? logger = null)
    {
        reflectionOptions ??= new SchemaBuilderOptions();
        var schemaOptions = new SchemaProviderOptions();

        var schema = new SchemaProvider<TContextType>(schemaOptions.AuthorizationService, schemaOptions.FieldNamer, logger, schemaOptions.IntrospectionEnabled, schemaOptions.IsDevelopment);
        schema = ApplyOptions(schema, schemaOptions);
        return FromObject(schema, reflectionOptions);
    }

    /// <summary>
    /// Given the type TContextType recursively create a query schema based on the public properties of the object.
    /// </summary>
    /// <param name="schemaOptions">Options to create the SchemaProvider.</param>
    /// <param name="builderOptions">SchemaBuilderOptions to configure the rules for auto creating the schema types and fields</param>
    /// <param name="logger">A logger to use in the schema</param>
    /// <typeparam name="TContextType"></typeparam>
    /// <returns></returns>
    public static SchemaProvider<TContextType> FromObject<TContextType>(
        SchemaProviderOptions? schemaOptions,
        SchemaBuilderOptions? builderOptions = null,
        ILogger<SchemaProvider<TContextType>>? logger = null
    )
    {
        builderOptions ??= new SchemaBuilderOptions();
        schemaOptions ??= new SchemaProviderOptions();

        var schema = new SchemaProvider<TContextType>(schemaOptions.AuthorizationService, schemaOptions.FieldNamer, logger, schemaOptions.IntrospectionEnabled, schemaOptions.IsDevelopment);
        builderOptions.PreBuildSchemaFromContext?.Invoke(schema);
        schema = ApplyOptions(schema, schemaOptions);
        return FromObject(schema, builderOptions);
    }

    /// <summary>
    /// Given the type TContextType recursively create a query schema based on the public properties of the object. Schema is added into the provider schema
    /// </summary>
    /// <param name="schema">Schema to add types to.</param>
    /// <param name="options">SchemaBuilderOptions to configure the rules for auto creating the schema types and fields</param>
    /// <typeparam name="TContextType"></typeparam>
    /// <returns></returns>
    internal static SchemaProvider<TContextType> FromObject<TContextType>(SchemaProvider<TContextType> schema, SchemaBuilderOptions options)
    {
        var contextType = typeof(TContextType);
        var rootFields = GetFieldsFromObject(contextType, schema.Query(), schema, options, false);
        foreach (var f in rootFields)
        {
            schema.Query().AddField(f);
        }
        LinkTypesToRegisteredInterfaces(schema);
        return schema;
    }

    /// <summary>
    /// An abstract base class referenced by a context property is added to the schema as an interface even
    /// without AutoCreateInterfaceTypes (that option controls creating interface types for bases NOT otherwise
    /// in the schema). The implementing types must be linked to it or inline fragments on the interface
    /// (e.g. `... on Cat { lives }`) silently mis-project. Run after all types are added so property order
    /// on the context does not matter.
    /// </summary>
    private static void LinkTypesToRegisteredInterfaces<TContextType>(SchemaProvider<TContextType> schema)
    {
        foreach (var schemaType in schema.GetNonContextTypes().Where(t => t.GqlType == GqlTypes.QueryObject).ToList())
        {
            // base class chain + declared interfaces
            var candidates = new List<Type>();
            for (var baseType = schemaType.TypeDotnet.BaseType; baseType != null && baseType != typeof(object); baseType = baseType.BaseType)
                candidates.Add(baseType);
            candidates.AddRange(schemaType.TypeDotnet.GetInterfaces());

            foreach (var candidate in candidates)
            {
                if (!schema.HasType(candidate))
                    continue;
                var baseSchemaType = schema.GetSchemaType(candidate, false, null);
                if (baseSchemaType.IsInterface && !schemaType.BaseTypesReadOnly.Contains(baseSchemaType))
                    schemaType.Implements(baseSchemaType.Name);
            }
        }
    }

    private static Field? MakeFieldWithIdArgumentIfExists(ISchemaProvider schema, ISchemaType schemaType, Type contextType, Field fieldProp, SchemaBuilderOptions options)
    {
        if (fieldProp.ResolveExpression == null)
            throw new ArgumentException($"Field '{fieldProp.Name}' does not have a resolve function. This is required for AutoCreateIdArguments to work.");
        // A list, by its type info too: a property bag is enumerable, but one is not a list.
        if (!fieldProp.ResolveExpression.Type.IsEnumerableOrArray() || !fieldProp.ReturnType.IsList)
            return null;
        var returnSchemaType = fieldProp.ReturnType.SchemaType;
        var idFieldDef = returnSchemaType.GetFields().FirstOrDefault(f => f.Name == "id");
        if (idFieldDef == null)
            return null;

        if (idFieldDef.ResolveExpression == null)
            throw new ArgumentException($"Field '{idFieldDef.Name}' does not have a resolve function. This is required for AutoCreateIdArguments to work.");
        // An id typed object - a property bag's, read without a cast - gives the argument no type, and
        // would compare boxed values by reference.
        if (idFieldDef.ResolveExpression.Type == typeof(object))
            return null;

        // We need to build an anonymous type with id = RequiredField<idFieldDef.Resolve.Type>()
        // Resulting lambda is (a, p) => a.Where(b => b.Id == p.Id).First()
        // This allows us to "insert" .Select() (and .Include()) before the .First()
        var requiredFieldType = typeof(RequiredField<>).MakeGenericType(idFieldDef.ResolveExpression.Type);
        var fieldNameAndType = new Dictionary<string, Type> { { "id", requiredFieldType } };
        var argTypes = LinqRuntimeTypeBuilder.For(schema).GetDynamicType(fieldNameAndType, fieldProp.Name);
        var argTypesValue = Activator.CreateInstance(argTypes);
        var argTypeParam = Expression.Parameter(argTypes, $"args_{argTypes.Name}");
        Type arrayContextType = returnSchemaType.TypeDotnet;
        var arrayContextParam = Expression.Parameter(arrayContextType, $"arrcxt_{arrayContextType.Name}");
        // The type's Id member, where it has one of the argument's type - which EF translates whatever the id
        // field does to it (p => Encode(p.Id)). Exactly Id first: there may be an ID or a redeclared Id too, and a
        // case-insensitive lookup of one would throw. Else the id field's own expression - an id remapped to
        // another type (p => p.ExternalId), or a property bag's, read from the bag - when nothing in it would be
        // left unbound here: no services, no arguments.
        var idMembers = arrayContextType.GetMember("Id", MemberTypes.Property | MemberTypes.Field, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        var idMember = idMembers.FirstOrDefault(m => m.Name == "Id" && m.DeclaringType == arrayContextType) ?? idMembers.FirstOrDefault(m => m.Name == "Id") ?? idMembers.FirstOrDefault();
        var idMemberType = idMember switch
        {
            PropertyInfo property => property.PropertyType,
            FieldInfo field => field.FieldType,
            _ => null,
        };
        Expression ctxId;
        if (idMember != null && idMemberType == idFieldDef.ResolveExpression.Type)
            ctxId = Expression.MakeMemberAccess(arrayContextParam, idMember);
        else if (idFieldDef.FieldParam != null && idFieldDef.Services.Count == 0 && idFieldDef.ArgumentsParameter == null)
            ctxId = new ParameterReplacer().Replace(idFieldDef.ResolveExpression, idFieldDef.FieldParam, arrayContextParam);
        else
            return null;
        Expression argId = Expression.PropertyOrField(argTypeParam, "id");
        argId = Expression.Property(argId, "Value"); // call RequiredField<>.Value to get the real type without a convert
        var idBody = Expression.MakeBinary(ExpressionType.Equal, ctxId, argId);
        var idLambda = Expression.Lambda(idBody, new[] { arrayContextParam });
        Expression body = ExpressionUtil.MakeCallOnQueryable(nameof(Queryable.Where), [arrayContextType], fieldProp.ResolveExpression, idLambda);

        body = ExpressionUtil.MakeCallOnQueryable(nameof(Queryable.FirstOrDefault), [arrayContextType], body);
        var contextParam = Expression.Parameter(contextType, $"cxt_{contextType.Name}");
        var lambdaParams = new[] { contextParam, argTypeParam };
        body = new ParameterReplacer().Replace(body, fieldProp.FieldParam!, contextParam);
        var selectionExpression = Expression.Lambda(body, lambdaParams);
        var name = fieldProp.Name.Singularize();
        if (name == null || name == fieldProp.Name)
        {
            // If we can't singularize it (or it returns the same name) just use the name plus something as GraphQL doesn't support field overloads
            name = $"{fieldProp.Name}ById";
        }
        var f = new Field(
            schema,
            schemaType,
            name,
            selectionExpression,
            $"Return a {fieldProp.ReturnType.SchemaType.Name} by its Id",
            argTypesValue,
            new GqlTypeInfo(fieldProp.ReturnType.SchemaTypeGetter, selectionExpression.Body.Type)
            {
                // one item, even of a type that is enumerable (a property bag)
                IsList = GqlTypeInfo.IsListOf(selectionExpression.Body.Type, returnSchemaType.TypeDotnet),
            },
            fieldProp.RequiredAuthorization
        );
        options.OnFieldCreated?.Invoke(f);
        return f;
    }

    public static List<BaseField> GetFieldsFromObject(Type type, ISchemaType fromType, ISchemaProvider schema, SchemaBuilderOptions options, bool isInputType) =>
        GetFieldsFromObject(type, fromType, schema, options, isInputType, null);

    /// <param name="knownMember">A member of this type whose schema type is known, rather than looked up by its
    /// dotnet type - which can not say which for schema types sharing one, as property bags do. This type's
    /// own member only, not those of types built along the way.</param>
    internal static List<BaseField> GetFieldsFromObject(
        Type type,
        ISchemaType fromType,
        ISchemaProvider schema,
        SchemaBuilderOptions options,
        bool isInputType,
        (string Name, ISchemaType SchemaType)? knownMember
    )
    {
        var fields = new List<BaseField>();
        // cache fields/properties
        var param = Expression.Parameter(type, $"p_{type.Name}");
        if (type.IsArray || type.IsEnumerableOrArray())
            return fields;

        foreach (var prop in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            var f = ProcessFieldOrPropertyIntoField(fromType, prop, param, schema, options, isInputType, knownMember)?.ToList();
            if (f != null)
                fields.AddRange(f);
        }
        foreach (var prop in type.GetFields(BindingFlags.Instance | BindingFlags.Public))
        {
            var f = ProcessFieldOrPropertyIntoField(fromType, prop, param, schema, options, isInputType, knownMember)?.ToList();
            if (f != null)
                fields.AddRange(f);
        }
        foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.Static))
        {
            var attribute = method.GetCustomAttribute<GraphQLFieldAttribute>();
            if (attribute == null)
                continue;

            var f = ProcessMethodIntoField(fromType, method, param, schema, options, isInputType);

            if (f != null)
                fields.Add(f);
        }
        return fields;
    }

    internal static BaseField? ProcessMethodIntoField(
        ISchemaType fromType,
        MethodInfo method,
        ParameterExpression param,
        ISchemaProvider schema,
        SchemaBuilderOptions options,
        bool isInputType,
        Expression? callInstance = null
    )
    {
        if (!ShouldIncludeMember(method, options, isInputType))
            return null;

        // A [GraphQLField] method returning Expression<Func<TContext, ...>> is an expression factory -
        // invoke it once at schema build time and register the expression like AddField().Resolve(), so it
        // composes into the database-bound pass (no services) or gets the standard service two-pass handling
        // (extra expression params = services).
        if (typeof(LambdaExpression).IsAssignableFrom(method.ReturnType))
            return ProcessExpressionMethodIntoField(fromType, method, param, schema, options, callInstance);

        (string name, string description) = GetNameAndDescription(method, schema);

        options ??= new SchemaBuilderOptions();
        var requiredClaims = schema.AuthorizationService.GetRequiredAuthFromMember(method);

        LambdaExpression? le = null;
        // Fields for the schema (no services to [GraphQLArguments] that get expanded)
        Dictionary<string, ArgType>? fieldSchemaArgs = null;
        Dictionary<string, ParameterExpression> fieldServices = [];
        Dictionary<string, Type> typesFlattenToSchema = [];
        Type? fieldArgType = null;

        if (method.GetParameters().Length > 0)
        {
            // This needs args, services and the [GraphQLArguments] types (not the expanded ones on the schema)
            var argsForCallExpression = new Dictionary<string, Expression>();
            // Arg type for the created type that holds all the method args
            // this is current how query field args work. They expect 1 type that has all the schema args as props
            var fieldDotnetArgtypes = new Dictionary<string, Type>();
            fieldSchemaArgs = [];
            // typesFlattenToSchema is the dotnet types that were flattened to the GQL schema args from [GraphQLArguments]
            var argumentsFromMethod = GetGraphQlSchemaArgumentsFromMethod(schema, method, options, out typesFlattenToSchema);
            // figure out the arg type
            foreach (var item in argumentsFromMethod)
            {
                if (item.IsService)
                    continue;
                if (item.ShouldFlatten)
                {
                    foreach (var arg in item.FlattenArgs!)
                    {
                        fieldSchemaArgs.Add(arg.ArgName, arg.ArgType!);
                        fieldDotnetArgtypes.Add(arg.ArgName, arg.ArgType!.RawType);
                    }
                }
                else
                {
                    fieldSchemaArgs.Add(item.ArgName, item.ArgType!);
                    fieldDotnetArgtypes.Add(item.ArgName, item.ArgType!.RawType);
                }
            }
            // an IArgumentsTracker parameter is the field's own args object - build that object deriving from
            // ArgumentsTracker so ArgumentUtil marks each supplied argument as it fills it in. The tracker is
            // engine-supplied like CancellationToken, so it must not become a DI service (which would also push
            // an otherwise service-free field onto the services pass)
            var wantsArgumentsTracker = argumentsFromMethod.Any(a => a.IsService && a.ServiceType == typeof(IArgumentsTracker));
            fieldArgType = LinqRuntimeTypeBuilder.For(schema).GetDynamicType(fieldDotnetArgtypes, method.Name, wantsArgumentsTracker ? typeof(ArgumentsTracker) : null)!;
            var argTypeParam = Expression.Parameter(fieldArgType, $"args_{fieldArgType.Name}");
            // build argument expressions for the call
            foreach (var item in argumentsFromMethod)
            {
                if (item.IsService && item.ServiceType == param.Type)
                {
                    // a parameter of the field's context type binds to the field context itself (e.g. the query
                    // context for root fields added via AddFieldsFrom) - not a DI service. Keeping the field
                    // service-free means it executes on the database-bound pass and the DI-registered instance
                    // (which may differ from the executing context) is never resolved
                    argsForCallExpression.Add(item.ArgName, param);
                }
                else if (item.IsService && item.ServiceType == typeof(IArgumentsTracker))
                {
                    argsForCallExpression.Add(item.ArgName, argTypeParam);
                }
                else if (item.IsService)
                {
                    // A parameter of a schema entity type (that is not the field's context) is almost always a
                    // mistyped context parameter - classifying it as a DI service would silently resolve (or fail)
                    // at query time. Fail at schema build instead. The query context type is excluded (a DbContext
                    // is a legitimate service) and [GraphQLService] on the parameter opts out for the rare case
                    // where an entity type really is a DI service.
                    if (!item.IsExplicitService && item.ServiceType != schema.QueryContextType && schema.HasType(item.ServiceType!))
                    {
                        var serviceSchemaType = schema.GetSchemaType(item.ServiceType!, false, null);
                        if (serviceSchemaType.GqlType == GqlTypes.QueryObject || serviceSchemaType.GqlType == GqlTypes.Interface)
                            throw new EntityGraphQLSchemaException(
                                $"Method '{method.Name}': parameter '{item.ArgName}' of type '{item.ServiceType!.Name}' is a schema entity type, not a service. "
                                    + $"Did you mean the field's context type '{param.Type.Name}'? If it really is a service, mark the parameter with [GraphQLService]."
                            );
                    }
                    fieldServices.Add(item.ArgName, Expression.Parameter(item.ServiceType!, item.ArgName));
                    argsForCallExpression.Add(item.ArgName, fieldServices[item.ArgName]!);
                }
                else if (item.ShouldFlatten)
                {
                    // need to create expression new ArgType { Prop1 = args.Prop1, Prop2 = args.Prop2 }
                    var propExpressions = new Dictionary<string, Expression>();
                    foreach (var arg in item.FlattenArgs!)
                    {
                        propExpressions.Add(arg.ArgType!.DotnetName, Expression.PropertyOrField(argTypeParam!, arg.ArgName));
                    }
                    var newExpArg =
                        ExpressionUtil.CreateNewExpression(propExpressions, item.FlattenType!, true)
                        ?? throw new EntityGraphQLSchemaException($"Could not create expression for argument {item.ArgName} of type {item.ArgType!.RawType.Name}");
                    argsForCallExpression.Add(item.ArgName, newExpArg);
                }
                else
                {
                    argsForCallExpression.Add(item.ArgName, Expression.PropertyOrField(argTypeParam!, item.ArgName));
                }
            }

            var call = Expression.Call(method.IsStatic ? null : callInstance ?? param, method, argsForCallExpression.Values);
            le = ExpressionUtil.Lambda(call, [param, argTypeParam, .. fieldServices.Values]);
        }
        else
        {
            var call = Expression.Call(method.IsStatic ? null : callInstance ?? param, method);
            le = Expression.Lambda(call, param);
        }

        var returnType = GetReturnType(le.ReturnType, out bool isAsyncFromReturn);
        var baseReturnType = GetBaseReturnType(schema, returnType, options);
        if (options.IgnoreTypes.Contains(baseReturnType))
            return null;

        var schemaType = CacheType(baseReturnType, schema, options, false);
        var nullabilityInfo = method.GetNullabilityInfo();
        var returnTypeInfo = MakeGraphQlType(schema, isInputType, returnType, schemaType, name, fromType, nullabilityInfo);

        var field = new Field(schema, fromType, name, le, description, fieldSchemaArgs, returnTypeInfo, requiredClaims);

        // Set IsAsync for async methods so the field execution handles the Task<> properly
        if (isAsyncFromReturn)
        {
            field.IsAsync = true;
        }

        options.OnFieldCreated?.Invoke(field);

        if (fieldServices.Count > 0)
        {
            field.Services = fieldServices.Values.ToList();
            field.ExpressionArgumentType = fieldArgType;
        }

        field.ApplyAttributes(method.GetCustomAttributes());

        return field;
    }

    /// <summary>
    /// Build a field from a [GraphQLField] method that returns a LambdaExpression. The method is a factory
    /// invoked once at schema build time; the returned expression's first parameter must be the field's
    /// context type, any further parameters are services (mirrors .Resolve&lt;TService&gt;()).
    /// </summary>
    private static Field? ProcessExpressionMethodIntoField(
        ISchemaType fromType,
        MethodInfo method,
        ParameterExpression param,
        ISchemaProvider schema,
        SchemaBuilderOptions options,
        Expression? callInstance
    )
    {
        if (method.GetParameters().Length > 0)
            throw new EntityGraphQLSchemaException(
                $"[GraphQLField] method '{method.Name}' returns an expression so it must not take parameters. GraphQL arguments/services belong on the returned expression's parameters."
            );

        object? instance = null;
        if (!method.IsStatic)
        {
            instance = (callInstance as ConstantExpression)?.Value;
            if (instance == null)
                throw new EntityGraphQLSchemaException(
                    $"[GraphQLField] instance method '{method.Name}' returning an expression requires an instance - use a static method or add the fields via AddFieldsFrom<T>()."
                );
        }

        var lambda =
            (LambdaExpression?)method.Invoke(instance, null)
            ?? throw new EntityGraphQLSchemaException($"[GraphQLField] method '{method.Name}' returned a null expression.");

        if (lambda.Parameters.Count == 0 || !lambda.Parameters[0].Type.IsAssignableFrom(param.Type))
            throw new EntityGraphQLSchemaException(
                $"[GraphQLField] method '{method.Name}': the returned expression's first parameter must be the context type '{param.Type.Name}'."
            );
        var services = lambda.Parameters.Skip(1).ToList();

        (string name, string description) = GetNameAndDescription(method, schema);
        var requiredClaims = schema.AuthorizationService.GetRequiredAuthFromMember(method);

        var returnType = GetReturnType(lambda.ReturnType, out _);
        var baseReturnType = GetBaseReturnType(schema, returnType, options);
        if (options.IgnoreTypes.Contains(baseReturnType))
            return null;
        var schemaType = CacheType(baseReturnType, schema, options, false);
        var returnTypeInfo = MakeGraphQlType(schema, false, returnType, schemaType, name, fromType);

        var field = new Field(schema, fromType, name, null, description, null, returnTypeInfo, requiredClaims);
        field.SetExpressionResolve(lambda, services);
        options.OnFieldCreated?.Invoke(field);
        field.ApplyAttributes(method.GetCustomAttributes());
        return field;
    }

    /// <summary>
    /// EF Core's own DbContext members - Database, Model, ChangeTracker, ContextId - are its machinery,
    /// not data. Matched by where they are declared, so a property of the same name on an entity is
    /// still a field, and by type name, so EntityGraphQL needs no reference to EF.
    /// </summary>
    private static bool IsDeclaredOnDbContext(MemberInfo member) => member.DeclaringType?.FullName == "Microsoft.EntityFrameworkCore.DbContext";

    private static bool ShouldIncludeMember(MemberInfo prop, SchemaBuilderOptions options, bool isInputType)
    {
        if (IsDeclaredOnDbContext(prop) || options.IgnoreProps.Contains(prop.Name) || GraphQLIgnoreAttribute.ShouldIgnoreMemberFromQuery(prop))
            return false;

        if (isInputType && GraphQLIgnoreAttribute.ShouldIgnoreMemberFromInput(prop))
            return false;

        if (prop is PropertyInfo propertyInfo && propertyInfo.GetIndexParameters().Length > 0)
        {
            return false;
        }

        foreach (var attribute in prop.GetCustomAttributes())
        {
            if (options.IgnoreAttributes.Contains(attribute.GetType()))
                return false;
        }

        return true;
    }

    private static IEnumerable<Field>? ProcessFieldOrPropertyIntoField(
        ISchemaType fromType,
        MemberInfo prop,
        ParameterExpression param,
        ISchemaProvider schema,
        SchemaBuilderOptions options,
        bool isInputType,
        (string Name, ISchemaType SchemaType)? knownMember
    )
    {
        if (!ShouldIncludeMember(prop, options, isInputType))
            yield break;

        (string name, string description) = GetNameAndDescription(prop, schema, fromType);

        LambdaExpression? le = null;
        le = prop.MemberType switch
        {
            MemberTypes.Property => Expression.Lambda(Expression.Property(param, prop.Name), param),
            MemberTypes.Field => Expression.Lambda(Expression.Field(param, prop.Name), param),
            _ => throw new NotImplementedException($"{nameof(ProcessFieldOrPropertyIntoField)} unknown MemberType: {prop.MemberType}"),
        };
        var requiredClaims = schema.AuthorizationService.GetRequiredAuthFromMember(prop);

        // A known schema type for the member - taken before GetBaseReturnType, which would make a dictionary
        // into its key/value pairs, and a property bag is a dictionary.
        var knownSchemaType = knownMember?.Name == prop.Name ? knownMember.Value.SchemaType : null;
        var baseReturnType = knownSchemaType?.TypeDotnet ?? GetBaseReturnType(schema, le.ReturnType, options);

        if (options.IgnoreTypes.Contains(baseReturnType))
            yield break;

        var schemaType = knownSchemaType ?? CacheType(baseReturnType, schema, options, isInputType);

        var nullabilityInfo = prop.GetNullabilityInfo();
        // see if there is a direct type mapping from the expression return to to something.
        // otherwise build the type info
        var customMapping = schema.GetCustomTypeMapping(le.ReturnType);
        var returnTypeInfo =
            customMapping
            ?? (
                knownSchemaType != null
                    ? GqlTypeInfo.ForSchemaType(knownSchemaType, le.Body.Type, nullabilityInfo)
                    : new GqlTypeInfo(() => schemaType ?? schema.GetSchemaType(baseReturnType, isInputType, null), le.Body.Type, nullabilityInfo)
            );
        var field = new Field(schema, fromType, name, le, description, null, returnTypeInfo, requiredClaims);
        options.OnFieldCreated?.Invoke(field);

        if (options.AutoCreateFieldWithIdArguments && (!schema.HasType(prop.DeclaringType!) || schema.GetSchemaType(prop.DeclaringType!, isInputType, null).GqlType != GqlTypes.InputObject))
        {
            // add non-plural field with argument of ID
            var idArgField = MakeFieldWithIdArgumentIfExists(schema, fromType, prop.ReflectedType!, field, options);
            if (idArgField != null)
            {
                yield return idArgField;
            }
        }

        field.ApplyAttributes(prop.GetCustomAttributes());

        yield return field;
    }

    private static Type GetBaseReturnType(ISchemaProvider schema, Type returnType, SchemaBuilderOptions options)
    {
        // get the object type returned (ignoring list etc) so we know the context to find fields etc
        var returnsTask = returnType.GetCustomAttribute<AsyncStateMachineAttribute>() != null || returnType.IsAsyncGenericType();
        if (returnsTask || returnType.IsAsyncGenericType())
        {
            returnType = returnType.GetGenericArguments()[0];
        }
        if (returnType.IsDictionary())
        {
            // check for dictionaries
            if (options.AutoCreateNewComplexTypes)
            {
                Type[] genericTypeArguments = returnType.GenericTypeArguments;
                returnType = typeof(KeyValuePair<,>).MakeGenericType(genericTypeArguments);
                if (!schema.HasType(returnType))
                    schema.AddScalarType(
                        returnType,
                        $"{genericTypeArguments[0].Name}{genericTypeArguments[1].Name}KeyValuePair",
                        $"Key value pair of {genericTypeArguments[0].Name} & {genericTypeArguments[1].Name}"
                    );
            }
        }
        else
            returnType = returnType.IsEnumerableOrArray() ? returnType.GetEnumerableOrArrayType()! : returnType.GetNonNullableType()!;

        Type baseReturnType = returnType;
        // A list of lists. Not a list of dictionaries: a property bag (Dictionary<string, object>) is the base
        // type itself, not its key/value pairs.
        if (baseReturnType.IsEnumerableOrArray() && !baseReturnType.IsDictionary())
            baseReturnType = baseReturnType.GetEnumerableOrArrayType()!;
        // a list of a nullable value type (List<double?>, int?[]) is a list of its scalar; the schema types are
        // registered by the underlying type, so Nullable<T> itself is never found
        return baseReturnType.GetNonNullableType();
    }

    internal static (string name, string description) GetNameAndDescription(MemberInfo prop, ISchemaProvider schema, ISchemaType? fromType = null)
    {
        var namer = fromType?.Name.StartsWith("__", StringComparison.InvariantCulture) == true ? SchemaProviderOptions.DefaultFieldNamer : schema.SchemaFieldNamer;
        var name = namer(prop.Name);
        var description = string.Empty;
        var descAttribute = prop.GetCustomAttribute<DescriptionAttribute>(false);
        if (descAttribute != null)
        {
            description = descAttribute.Description;
        }

        var attribute = prop.GetCustomAttribute<GraphQLFieldAttribute>();
        if (attribute != null)
        {
            if (!string.IsNullOrEmpty(attribute.Name))
                name = attribute.Name;

            if (!string.IsNullOrEmpty(attribute.Description))
                description = attribute.Description;
        }
        return (name, description);
    }

    internal static ISchemaType? CacheType(Type propType, ISchemaProvider schema, SchemaBuilderOptions options, bool isInputType)
    {
        if (!schema.HasType(propType))
        {
            var typeInfo = propType;
            string description = string.Empty;
            var d = typeInfo.GetCustomAttribute<DescriptionAttribute>(false);
            if (d != null)
            {
                description = d.Description;
            }

            var typeName = BuildTypeName(propType);

            if ((options.AutoCreateNewComplexTypes && typeInfo.IsClass) || ((typeInfo.IsInterface || typeInfo.IsAbstract) && options.AutoCreateInterfaceTypes))
            {
                var fieldCount = typeInfo.GetProperties().Length + typeInfo.GetFields().Length;

                // add type before we recurse more that may also add the type
                // dynamically call generic method
                // hate this, but want to build the types with the right generics so you can extend them later.
                // this is not the fastest, but only done on schema creation
                var addMethod = (isInputType, typeInfo.IsInterface, typeInfo.IsAbstract, fieldCount) switch
                {
                    (true, _, _, _) => nameof(ISchemaProvider.AddInputType),
                    (_, true, _, > 0) => nameof(ISchemaProvider.AddInterface),
                    (_, _, true, > 0) => nameof(ISchemaProvider.AddInterface),
                    (_, true, _, _) => nameof(ISchemaProvider.AddUnion),
                    (_, _, true, _) => nameof(ISchemaProvider.AddUnion),
                    _ => nameof(ISchemaProvider.AddType),
                };

                var method = schema.GetType().GetMethod(addMethod, [typeof(string), typeof(string)]) ?? throw new EntityGraphQLSchemaException($"Could not find {addMethod} method on schema");
                method = method.MakeGenericMethod(propType);
                var typeAdded = (ISchemaType)method.Invoke(schema, new object[] { typeName, description })!;
                typeAdded.RequiredAuthorization = schema.AuthorizationService.GetRequiredAuthFromType(propType);

                var fields = GetFieldsFromObject(propType, typeAdded, schema, options, isInputType);
                typeAdded.AddFields(fields);

                if (options.AutoCreateInterfaceTypes && !typeAdded.IsInput)
                {
                    typeAdded.ImplementAllBaseTypes(true, true);
                }
                return typeAdded;
            }
            else if (options.AutoCreateEnumTypes && typeInfo.IsEnum && !schema.HasType(typeName))
            {
                return schema.AddEnum(propType.Name, propType, description);
            }
            else if (options.AutoCreateEnumTypes && propType.IsNullableType() && Nullable.GetUnderlyingType(propType)!.IsEnum && !schema.HasType(Nullable.GetUnderlyingType(propType)!.Name))
            {
                Type type = Nullable.GetUnderlyingType(propType)!;
                return schema.AddEnum(type.Name, type, description);
            }
        }
        if (schema.TryGetSchemaType(propType, isInputType, out var schemaType, null))
        {
            return schemaType;
        }
        return null;
    }

    internal static string BuildTypeName(Type propType)
    {
        return propType.IsGenericType ? $"{propType.Name[..propType.Name.IndexOf('`')]}{string.Join("", propType.GetGenericArguments().Select(BuildTypeName))}" : propType.Name;
    }

    public static GqlTypeInfo MakeGraphQlType(
        ISchemaProvider schema,
        bool isInputType,
        Type returnType,
        ISchemaType? returnSchemaType,
        string fieldName,
        ISchemaType fromType,
        NullabilityInfo? nullabilityInfo = null
    )
    {
        // A custom mapping (AddTypeMapping<NpgsqlPolygon>("[Point!]!")) describes the whole GraphQL type of the
        // dotnet type, including whether it is a list and what is nullable. Those come from the mapping string,
        // not from the dotnet type, so returning the mapping's own GqlTypeInfo is the only way to keep them - a
        // GqlTypeInfo built here would find the right schema type (TryGetSchemaType falls back to the mappings)
        // but recompute IsList/TypeNotNullable from the dotnet type and render 'Point' instead of '[Point!]!'.
        var customMapping = schema.GetCustomTypeMapping(returnType);
        if (customMapping != null)
            return customMapping;

        if (returnSchemaType != null)
            return GqlTypeInfo.ForSchemaType(returnSchemaType, returnType, nullabilityInfo);

        // we need to look it up by the dotnet type
        return new GqlTypeInfo(
            () =>
            {
                var getType = returnType.IsEnumerableOrArray() || returnType.IsNullableType() ? returnType.GetNonNullableOrEnumerableType() : returnType;
                if (schema.TryGetSchemaType(getType, isInputType, out var schemaType, null))
                    return schemaType!;
                throw new EntityGraphQLSchemaException(
                    $"No schema type found for dotnet type '{getType.Name}'. Make sure you add it or add a type mapping. Lookup failed for field '{fieldName}' on type '{fromType.Name}'"
                );
            },
            returnType,
            nullabilityInfo
        );
    }

    public static IEnumerable<FieldArgInfo> GetGraphQlSchemaArgumentsFromMethod(
        ISchemaProvider schema,
        MethodInfo method,
        SchemaBuilderOptions options,
        out Dictionary<string, Type> flattenArgumentTypes
    )
    {
        flattenArgumentTypes = [];
        var arguments = new List<FieldArgInfo>();
        foreach (var item in method.GetParameters())
        {
            if (GraphQLIgnoreAttribute.ShouldIgnoreMemberFromInput(item))
                continue;

            var inputType = item.ParameterType.IsEnumerableOrArray() ? item.ParameterType.GetEnumerableOrArrayType()! : item.ParameterType;
            if (inputType.IsNullableType())
                inputType = inputType.GetGenericArguments()[0];

            if (inputType == schema.QueryContextType)
            {
                arguments.Add(new FieldArgInfo(item.Name!, item.ParameterType));
                continue;
            }

            // primitive types are arguments or types already known in the schema
            var shouldBeAddedAsArg =
                item.ParameterType.IsPrimitive || (schema.HasType(inputType) && (schema.Type(inputType).IsInput || schema.Type(inputType).IsScalar || schema.Type(inputType).IsEnum));

            // if hasServices then we expect attributes
            var argumentsAttr = item.GetCustomAttribute<GraphQLArgumentsAttribute>() ?? item.ParameterType.GetTypeInfo().GetCustomAttribute<GraphQLArgumentsAttribute>();
            var inlineArgumentAttr = item.GetCustomAttribute<GraphQLInputTypeAttribute>() ?? item.ParameterType.GetTypeInfo().GetCustomAttribute<GraphQLInputTypeAttribute>();
            if (!shouldBeAddedAsArg && argumentsAttr == null && inlineArgumentAttr == null)
            {
                arguments.Add(new FieldArgInfo(item.Name!, item.ParameterType, isExplicitService: item.GetCustomAttribute<GraphQLServiceAttribute>() != null));
                continue;
            }

            if (argumentsAttr != null)
            {
                arguments.Add(new FieldArgInfo(item.Name!, item.ParameterType, FlattenArguments(item.ParameterType, schema, options)));
                flattenArgumentTypes.Add(item.Name!, item.ParameterType);
            }
            else
            {
                arguments.Add(
                    new FieldArgInfo(
                        schema.SchemaFieldNamer(item.Name!),
                        ArgType.FromParameter(schema, item, new DefaultArgValue(item.HasDefaultValue, item.HasDefaultValue ? item.DefaultValue : null))
                    )
                );

                if (!schema.HasType(inputType) && options.AutoCreateInputTypes)
                {
                    // use input type as it has resolved to a non list/nullable type
                    CacheType(inputType, schema, options, true);
                }
            }
        }
        return arguments;
    }

    private static IEnumerable<FieldArgInfo> FlattenArguments(Type argType, ISchemaProvider schema, SchemaBuilderOptions options)
    {
        foreach (var item in argType.GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (GraphQLIgnoreAttribute.ShouldIgnoreMemberFromInput(item))
                continue;

            yield return new FieldArgInfo(schema.SchemaFieldNamer(item.Name), ArgType.FromProperty(schema, item, new DefaultArgValue(false, null)));
            var inputType =
                item.PropertyType.IsEnumerableOrArray() ? item.PropertyType.GetEnumerableOrArrayType()!
                : item.PropertyType.IsNullableType() ? item.PropertyType.GetGenericArguments()[0]
                : item.PropertyType;
            if (!schema.HasType(inputType) && options.AutoCreateInputTypes)
            {
                CacheType(inputType, schema, options, true);
            }
        }
        foreach (var item in argType.GetFields(BindingFlags.Instance | BindingFlags.Public))
        {
            if (GraphQLIgnoreAttribute.ShouldIgnoreMemberFromInput(item))
                continue;
            yield return new FieldArgInfo(schema.SchemaFieldNamer(item.Name), ArgType.FromField(schema, item, new DefaultArgValue(false, null)));
            var inputType =
                item.FieldType.IsEnumerableOrArray() ? item.FieldType.GetEnumerableOrArrayType()!
                : item.FieldType.IsNullableType() ? item.FieldType.GetGenericArguments()[0]
                : item.FieldType;
            if (!schema.HasType(inputType) && options.AutoCreateInputTypes)
            {
                CacheType(inputType, schema, options, true);
            }
        }
    }

    public static Type GetReturnType(Type returnType, out bool isAsync)
    {
        isAsync = false;
        // For async-returning shapes, extract underlying T for schema building and mark as async
        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            isAsync = true;
            returnType = returnType.GetGenericArguments()[0];
        }
        else if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(ValueTask<>))
        {
            isAsync = true;
            returnType = returnType.GetGenericArguments()[0];
        }
        else if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>))
        {
            isAsync = true;
            var t = returnType.GetGenericArguments()[0];
            returnType = typeof(IEnumerable<>).MakeGenericType(t);
        }

        return returnType;
    }
}

public class FieldArgInfo
{
    public FieldArgInfo(string argName, Type flattenType, IEnumerable<FieldArgInfo> flattedArgs)
    {
        ArgName = argName;
        FlattenType = flattenType;
        FlattenArgs = flattedArgs;
    }

    public FieldArgInfo(string argName, ArgType argType)
    {
        ArgName = argName;
        ArgType = argType;
    }

    public FieldArgInfo(string argName, Type serviceType, bool isExplicitService = false)
    {
        ArgName = argName;
        ServiceType = serviceType;
        IsExplicitService = isExplicitService;
    }

    /// <summary>
    /// The parameter was explicitly marked as a service with [GraphQLService], bypassing the
    /// schema-entity-type-as-service check.
    /// </summary>
    public bool IsExplicitService { get; }

    public string ArgName { get; }
    public Type? FlattenType { get; }
    public ArgType? ArgType { get; }

    /// <summary>
    /// This argument is a service
    /// </summary>
    public bool IsService => ServiceType != null;
    public Type? ServiceType { get; }

    /// <summary>
    /// This argument should be flatten in the GraphQL schema. But not in the method call
    /// </summary>
    public bool ShouldFlatten => FlattenArgs != null;
    public IEnumerable<FieldArgInfo>? FlattenArgs { get; }
}

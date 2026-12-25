using System.Collections;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;

namespace EntityGraphQL.Schema.Validators;

public class DataAnnotationsValidator : IArgumentValidator
{
    /// <summary>
    /// The key in an error's extensions that holds the schema names of the arguments or input fields that are not valid
    /// </summary>
    public const string MemberNamesKey = "memberNames";

    public Task ValidateAsync(ArgumentValidatorContext context)
    {
        // as object: a method call with a dynamic argument has the runtime binder import the argument's type - a
        // schema's generated type - into its static symbol table for overload resolution, keeping the schema's types
        // loaded forever. Reading members of a dynamic (as the field extensions do with their arguments) has not
        // been seen to hold them - the unload tests cover filter and paging - so those are left as they are.
        ValidateObjectRecursive(context, (object?)context.Arguments);
        ValidateMethodArguments(context);

        return Task.CompletedTask;
    }

    /// <summary>
    /// Validate the arguments against the validation attributes in the specified method
    /// </summary>
    /// <param name="context"></param>
    private static void ValidateMethodArguments(ArgumentValidatorContext context)
    {
        if (context.Method != null && context.Arguments is IDictionary<string, object> asDict)
        {
            var methodParams = context.Method.GetParameters();
            foreach (var arg in context.Field.Arguments)
            {
                // find the arg in the method params
                var param = methodParams.FirstOrDefault(p => p.Name == arg.Key);
                if (param == null)
                    continue;

                asDict.TryGetValue(arg.Key, out var value);
                if (value != null)
                {
                    var customAttributes = param.GetCustomAttributes(typeof(ValidationAttribute), true).OfType<ValidationAttribute>();
                    if (customAttributes.Any())
                    {
                        var results = new List<ValidationResult>();
                        if (!Validator.TryValidateValue(value, new ValidationContext(value), results, customAttributes))
                        {
                            results.ForEach(result =>
                            {
                                if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
                                {
                                    context.AddError(result.ErrorMessage, MemberExtensions([arg.Value.Name]));
                                }
                            });
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Validate the values of the object recursively against the validation attributes on the object itself
    /// </summary>
    /// <param name="context"></param>
    /// <param name="obj"></param>
    private static void ValidateObjectRecursive(ArgumentValidatorContext context, object? obj)
    {
        if (obj == null)
            return;

        if (obj is IEnumerable asEnumerable && obj is not string)
        {
            foreach (var enumObj in asEnumerable)
            {
                ValidateObjectRecursive(context, enumObj);
            }
        }
        else
        {
            var results = new List<ValidationResult>();

            // A schema's generated argument types (collectible) have no validation attributes, properties or
            // IValidatableObject, so nothing to validate on the object itself - and Validator caches every type it
            // sees in static stores, which would keep the schema's types loaded forever
            if (!obj.GetType().IsCollectible && !Validator.TryValidateObject(obj, new ValidationContext(obj), results, true))
            {
                results.ForEach(result =>
                {
                    if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
                    {
                        // empty when the error is about the object as a whole
                        var memberNames = result.MemberNames.Where(name => !string.IsNullOrEmpty(name)).Select(name => MemberSchemaName(context, obj, name)).ToList();
                        if (memberNames.Count > 0)
                            context.AddError(result.ErrorMessage, MemberExtensions(memberNames));
                        else
                            context.AddError(result.ErrorMessage);
                    }
                });
            }

            if (obj is string || obj.GetType().IsValueType)
                return;

            var properties = obj!.GetType().GetProperties().Where(prop => prop.CanRead && prop.GetIndexParameters().Length == 0).ToList();

            foreach (var property in properties)
            {
                var value = property.GetValue(obj, null);

                if (property.PropertyType == typeof(string) || property.PropertyType.IsValueType)
                {
                    continue;
                }

                if (property.PropertyType.GetGenericArguments().Length > 0 && property.PropertyType.GetGenericTypeDefinition() == typeof(RequiredField<>))
                {
                    if (value == null)
                    {
                        context.AddError($"missing required argument '{SchemaName(context, property.Name)}'", MemberExtensions([MemberSchemaName(context, obj, property.Name)]));
                    }
                    continue;
                }

                if (property.PropertyType == typeof(EntityQueryType))
                {
                    continue;
                }

                if (value == null)
                {
                    continue;
                }

                ValidateObjectRecursive(context, value);
            }
        }
    }

    internal static Dictionary<string, object> MemberExtensions(IEnumerable<string> memberNames) => new() { [MemberNamesKey] = memberNames.Distinct().ToList() };

    /// <summary>
    /// The schema name of a member of obj, which is either the field's arguments object or an input object somewhere in it.
    /// An input object's members are looked up on its own schema type, as they can share a dotnet name with an argument.
    /// </summary>
    private static string MemberSchemaName(ArgumentValidatorContext context, object obj, string memberName)
    {
        var schema = context.Field.Schema;
        if (schema.TryGetSchemaType(obj.GetType(), true, out var schemaType, null) && schemaType!.IsInput)
        {
            foreach (var field in schemaType.GetFields())
            {
                if (field.ResolveExpression is MemberExpression { Member: var member } && member.Name == memberName && member.DeclaringType!.IsInstanceOfType(obj))
                    return field.Name;
            }
        }
        return ReferenceEquals(obj, (object?)context.Arguments) ? SchemaName(context, memberName) : schema.SchemaFieldNamer(memberName);
    }

    /// <summary>
    /// The name a CLR member is exposed as in the schema. A field argument carries its dotnet name so it can be
    /// matched exactly; members of a nested input object are not arguments, so fall back to the schema's namer.
    /// </summary>
    private static string SchemaName(ArgumentValidatorContext context, string memberName)
    {
        foreach (var arg in context.Field.Arguments.Values)
        {
            if (arg.DotnetName == memberName)
                return arg.Name;
        }
        return context.Field.Schema.SchemaFieldNamer(memberName);
    }
}

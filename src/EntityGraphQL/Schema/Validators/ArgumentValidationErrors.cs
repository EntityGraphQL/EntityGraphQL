using System.Collections.Generic;
using System.Linq;

namespace EntityGraphQL.Schema.Validators;

/// <summary>
/// The messages collected while validating a field's arguments, with the extensions each was added with. It is a set of
/// messages as the public validation methods take a HashSet&lt;string&gt; - a plain set passed to them collects the
/// messages only.
/// </summary>
internal sealed class ArgumentValidationErrors : HashSet<string>
{
    private readonly Dictionary<string, List<Dictionary<string, object>>> extensionsByMessage = [];

    public static void Add(HashSet<string> errors, GraphQLError error)
    {
        errors.Add(error.Message);
        if (errors is ArgumentValidationErrors withExtensions && error.Extensions?.Count > 0)
            withExtensions.AddExtensions(error.Message, error.Extensions);
    }

    public static void AddRange(HashSet<string> errors, IEnumerable<GraphQLError> toAdd)
    {
        foreach (var error in toAdd)
            Add(errors, error);
    }

    public static IReadOnlyList<GraphQLError> ToErrors(HashSet<string> errors)
    {
        var extensions = (errors as ArgumentValidationErrors)?.extensionsByMessage;
        return errors
            .SelectMany(message =>
                extensions != null && extensions.TryGetValue(message, out var all) ? all.Select(e => new GraphQLError(message, e)) : [new GraphQLError(message, (IDictionary<string, object>?)null)]
            )
            .ToList();
    }

    private void AddExtensions(string message, Dictionary<string, object> extensions)
    {
        if (!extensionsByMessage.TryGetValue(message, out var existing))
            extensionsByMessage[message] = existing = [];

        // the same argument can be validated more than once, e.g. an input object on its own and as part of the arguments
        if (existing.Any(e => GraphQLError.ExtensionsEqual(e, extensions)))
            return;

        // Members that fail with the same message have always been reported as one error, so it names all of them
        if (TryGetOnlyMemberNames(extensions, out var names))
        {
            for (var i = 0; i < existing.Count; i++)
            {
                if (TryGetOnlyMemberNames(existing[i], out var existingNames))
                {
                    existing[i] = DataAnnotationsValidator.MemberExtensions(existingNames.Union(names));
                    return;
                }
            }
        }
        existing.Add(extensions);
    }

    private static bool TryGetOnlyMemberNames(Dictionary<string, object> extensions, out IEnumerable<string> names)
    {
        names = extensions.Count == 1 && extensions.TryGetValue(DataAnnotationsValidator.MemberNamesKey, out var value) && value is IEnumerable<string> list ? list : [];
        return names.Any();
    }
}

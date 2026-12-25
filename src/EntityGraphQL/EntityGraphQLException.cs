using System;
using System.Collections.Generic;
using System.Linq;

namespace EntityGraphQL;

/// <summary>
/// Represents errors that occur during the execution of a GraphQL query.
/// Available for users to throw and add additional metadata.
/// </summary>
public class EntityGraphQLException : Exception
{
    private readonly IReadOnlyList<GraphQLError>? errors;

    public HashSet<string> Messages { get; }

    /// <summary>
    /// Extensions shared by all the errors in this exception
    /// </summary>
    public Dictionary<string, object> Extensions { get; } = new();

    /// <summary>
    /// Each error with its own extensions, which include the shared Extensions of this exception
    /// </summary>
    public IReadOnlyList<GraphQLError> Errors =>
        errors == null
            ? Messages.Select(m => new GraphQLError(m, Extensions.Count > 0 ? Extensions : null)).ToList()
            : errors.Select(e => new GraphQLError(e.Message, MergeWithShared(e.Extensions))).ToList();

    public GraphQLErrorCategory Category { get; }
    public List<string> Path { get; set; } = new();
    public GraphQLSourceLocation? Location { get; }

    public EntityGraphQLException(string message, IDictionary<string, object>? extensions = null, Exception? innerException = null, GraphQLSourceLocation? location = null)
        : this(GraphQLErrorCategory.ExecutionError, [message], extensions, null, innerException, location) { }

    public EntityGraphQLException(
        GraphQLErrorCategory category,
        string message,
        IDictionary<string, object>? extensions = null,
        IEnumerable<string>? path = null,
        Exception? innerException = null,
        GraphQLSourceLocation? location = null
    )
        : this(category, [message], extensions, path, innerException, location) { }

    public EntityGraphQLException(
        GraphQLErrorCategory category,
        IEnumerable<string> messages,
        IDictionary<string, object>? extensions = null,
        IEnumerable<string>? path = null,
        Exception? innerException = null,
        GraphQLSourceLocation? location = null
    )
        : base(messages.First(), innerException)
    {
        Category = category;
        Messages = messages.ToHashSet();
        Location = location;
        if (path != null)
            Path = path.ToList();
        if (extensions != null)
            Extensions = new Dictionary<string, object>(extensions.ToDictionary(kv => kv.Key, kv => kv.Value));
    }

    /// <summary>
    /// Create an exception from errors that each have their own message and extensions. Path and location are those of the
    /// exception, not of the errors.
    /// </summary>
    public EntityGraphQLException(
        GraphQLErrorCategory category,
        IReadOnlyList<GraphQLError> errors,
        IDictionary<string, object>? extensions = null,
        IEnumerable<string>? path = null,
        Exception? innerException = null,
        GraphQLSourceLocation? location = null
    )
        : this(category, errors.Select(e => e.Message), extensions, path, innerException, location)
    {
        this.errors = errors;
    }

    private Dictionary<string, object>? MergeWithShared(Dictionary<string, object>? errorExtensions)
    {
        if (Extensions.Count == 0)
            return errorExtensions;

        var merged = new Dictionary<string, object>(Extensions);
        foreach (var (key, value) in errorExtensions ?? [])
            merged[key] = value;
        return merged;
    }
}

public enum GraphQLErrorCategory
{
    /// <summary>
    /// Document parsing/validation - should return 200
    /// </summary>
    DocumentError,

    /// <summary>
    /// Field execution errors - should return 200
    /// </summary>
    ExecutionError,
}

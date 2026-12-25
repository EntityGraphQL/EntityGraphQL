using System.Collections.Generic;
using System.Reflection;

namespace EntityGraphQL.Schema;

public class ArgumentValidatorContext
{
    private readonly List<string> errors = [];
    private readonly List<GraphQLError> errorsWithExtensions = [];

    public ArgumentValidatorContext(IField field, object? argumentValues, MethodInfo? method = null)
    {
        Field = field;
        Arguments = argumentValues;
        Method = method;
    }

    /// <summary>
    /// The value of the argments for the field.
    /// </summary>
    public dynamic? Arguments { get; set; }

    /// <summary>
    /// The method (mutation) about to be called
    /// </summary>
    public MethodInfo? Method { get; }

    /// <summary>
    /// Information about the field as defined in the schema.
    /// </summary>
    public IField Field { get; }

    /// <summary>
    /// List of error messages that will be added to the result
    /// </summary>
    public IReadOnlyList<string> Errors => errors;

    /// <summary>
    /// The same errors as Errors, with the extensions they were added with
    /// </summary>
    internal IReadOnlyList<GraphQLError> ErrorsWithExtensions => errorsWithExtensions;

    /// <summary>
    /// Add an error message to the result. This will prevent execution of the query
    /// </summary>
    /// <param name="error"></param>
    public void AddError(string error) => Add(error, null);

    /// <summary>
    /// Add an error message to the result with custom data about it, returned in the "extensions" of that error. This will
    /// prevent execution of the query
    /// </summary>
    /// <param name="error"></param>
    /// <param name="extensions"></param>
    public void AddError(string error, Dictionary<string, object> extensions) => Add(error, extensions);

    private void Add(string error, Dictionary<string, object>? extensions)
    {
        var message = $"Field '{Field.Name}' - {error}";
        errors.Add(message);
        errorsWithExtensions.Add(new GraphQLError(message, extensions));
    }
}

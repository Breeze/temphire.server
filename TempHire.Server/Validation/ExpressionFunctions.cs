using IdeaBlade.Validation;
using IdeaBlade.Validation.Expressions;

namespace TempHire.Server.Validation;

/// <summary>
/// Helper functions TempHire's validation expressions can call by name, to keep the rules readable.
/// The clients register the same functions in their <c>expressionScope</c> (Angular:
/// <c>app.config.ts</c>, React: <c>app-services.tsx</c>); a rule that calls one of them must get
/// the same answer on both sides.
/// </summary>
public static class ExpressionFunctions
{
    public static ValidationBuilder AddTempHireExpressionFunctions(this ValidationBuilder validation) =>
        validation.AddExpressionFunction("isUnique", (Func<object?, ExpressionFunction?, bool>)IsUnique);

    /// <summary>
    /// <c>isUnique(items, selector?)</c>: whether no two items, or no two values the selector picks
    /// from them, are the same: every value's first position (<c>indexOf</c>) is its own, as on the
    /// client.  Values are compared as JavaScript's <c>===</c> does.
    /// <para>
    /// "No two of a resource's addresses have the same type" (ADDRESS_TYPES_DIFFERENT) becomes
    /// <c>isUnique(store('Address').filter(a => a.staffingResourceId === model.id), a => a.addressTypeId)</c>
    /// instead of a <c>map(...).every((type, i, types) => types.indexOf(type) === i)</c> the reader
    /// has to puzzle out.  Uniqueness within a collection is a common kind of rule, but the library
    /// has no function for it (its <c>unique</c> validator compares a property with every entity of
    /// the type in the store); this shows how an app adds its own.
    /// </para>
    /// </summary>
    public static bool IsUnique(object? items, ExpressionFunction? selector)
    {
        var values = JsRuntime.ToList(items)
            .Select((item, index) => selector is null ? item : selector(item, (double)index))
            .ToList();
        return values.Index().All(v => IndexOf(values, v.Item) == v.Index);
    }

    // JavaScript's Array.prototype.indexOf: the first position of a value equal to it by ===.
    private static int IndexOf(List<object?> values, object? value) =>
        values.FindIndex(other => JsRuntime.StrictEquals(other, value));
}

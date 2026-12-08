using System.Collections.Immutable;
using System.Security.Claims;
using Microsoft.Extensions.Caching.Memory;

namespace TempHire.Server.Mcp;

/// <summary>
/// Whom the user picked or confirmed for a name in <c>choose_staffing_resource</c>, so they aren't
/// asked again for the same name while the change goes on.
///
/// <para>
/// A change usually takes two messages: "Update Li's address", the user picks Nancy Lynn Davolio,
/// Quinn asks for the new address, the user gives it.  The second answer comes without the tool
/// calls of the first, so the model calls <c>choose_staffing_resource</c> again, and the system
/// prompt asks it to pass the full name it wrote.  It doesn't always: it passed "Li" again, and the
/// user had to pick Nancy a second time.  Remembering the user's own answer here doesn't depend on
/// what the model passes.
/// </para>
/// <para>
/// Per user and company, per name as given, for <see cref="Lifetime"/> after the user's answer.
/// Forgotten once a change is saved (<see cref="ForgetAll"/>), so a later "Update Li's phone number" asks
/// again, and when the user cancels the question.  In memory, so in one server: with several, a
/// user may be asked again, which is the behaviour without this, not a wrong person.
/// </para>
/// </summary>
public sealed class ChosenPeople(IMemoryCache cache)
{
    /// <summary>As long as an answer to a tool's question counts (<see cref="McpUserInput"/>).</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    private readonly IMemoryCache _cache = cache;
    private readonly Lock _lock = new();

    /// <summary>The person the user chose for <paramref name="name"/>, if they did so recently.</summary>
    public Guid? Recall(ClaimsPrincipal user, Guid? tenantId, string name) =>
        _cache.TryGetValue(Key(user, tenantId), out ImmutableDictionary<string, Guid> chosen)
        && chosen.TryGetValue(name, out var id)
            ? id
            : null;

    public void Remember(ClaimsPrincipal user, Guid? tenantId, string name, Guid id) =>
        Update(user, tenantId, chosen => chosen.SetItem(name, id));

    public void Forget(ClaimsPrincipal user, Guid? tenantId, string name) =>
        Update(user, tenantId, chosen => chosen.Remove(name));

    /// <summary>Forgets every choice of the user's: a change was saved.</summary>
    public void ForgetAll(ClaimsPrincipal user, Guid? tenantId) => _cache.Remove(Key(user, tenantId));

    private void Update(ClaimsPrincipal user, Guid? tenantId, Func<ImmutableDictionary<string, Guid>, ImmutableDictionary<string, Guid>> change)
    {
        var key = Key(user, tenantId);
        lock (_lock)
        {
            var chosen = _cache.TryGetValue(key, out ImmutableDictionary<string, Guid> current)
                ? current
                : ImmutableDictionary.Create<string, Guid>(StringComparer.OrdinalIgnoreCase);
            _cache.Set(key, change(chosen), Lifetime);
        }
    }

    private static (string, string, Guid?) Key(ClaimsPrincipal user, Guid? tenantId) =>
        (nameof(ChosenPeople), user?.FindFirst("sub")?.Value ?? user?.Identity?.Name ?? "", tenantId);
}

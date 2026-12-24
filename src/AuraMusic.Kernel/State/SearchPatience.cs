namespace AuraMusic.Kernel.State;

/// <summary>
/// How long a listener searches for a phone that shares before giving up: with nobody around, the radios are not kept
/// busy all day in a pocket. A phone found starts the count again.
/// </summary>
public sealed class SearchPatience(TimeProvider time)
{
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(10);

    long? searchingSince;

    /// <summary>Told the current state now and then; true once the search has lasted <see cref="Limit"/> in a row.</summary>
    public bool HasRunOut(AuraState state)
    {
        if (state is not Searching)
        {
            searchingSince = null;
            return false;
        }

        searchingSince ??= time.GetTimestamp();
        return time.GetElapsedTime(searchingSince.Value) >= Limit;
    }
}

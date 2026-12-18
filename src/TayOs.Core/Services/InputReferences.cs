namespace TayOs.Services;

/// <summary>
/// Checks that generated output refers only to the inputs a job sent, before anything is saved. Digests that cite their
/// inputs (the Messages digest, and later the News digest) share it, so a reply can never point at an invented item or
/// another owner's item. References are compared ordinally; a null or empty reference never matches.
/// </summary>
public static class InputReferences
{
    /// <summary>
    /// True when the references name each of <paramref name="expected"/> exactly once and nothing else, so no input is
    /// missing, repeated or invented.
    /// </summary>
    public static bool CoverExactly(IEnumerable<string?> references, IEnumerable<string> expected)
    {
        var remaining = new HashSet<string>(expected, StringComparer.Ordinal);
        foreach (var reference in references)
        {
            if (reference is not { Length: > 0 } || !remaining.Remove(reference))
            {
                return false;
            }
        }

        return remaining.Count == 0;
    }

    /// <summary>
    /// True when every reference names one of <paramref name="allowed"/>. References may repeat and need not cover every
    /// input, as when several outputs cite the same input; an invented, empty or null reference still fails.
    /// </summary>
    public static bool AllWithin(IEnumerable<string?> references, IEnumerable<string> allowed)
    {
        var known = new HashSet<string>(allowed, StringComparer.Ordinal);
        return references.All(reference => reference is { Length: > 0 } && known.Contains(reference));
    }
}

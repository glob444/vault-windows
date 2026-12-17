using System.Globalization;

namespace Vault.Core;

/// <summary>
/// Swift's <c>localizedStandardCompare</c>: the order Finder (and File Explorer) shows names in.
/// Foundation implements it as a collation compare with the options case-insensitive, numeric,
/// width-insensitive and forced ordering. This uses the same Unicode collation (ICU, through .NET's
/// invariant <see cref="CompareInfo"/>) with the matching <see cref="CompareOptions"/>:
/// <list type="bullet">
/// <item>letters compare without regard to case or width, and accented letters sort beside their base letter;</item>
/// <item>a run of digits compares by its numeric value ("Delta 9" before "Delta 10");</item>
/// <item>forced ordering: names that collate equal ("alpha" and "Alpha", "a01" and "a1") are ordered
/// ordinally, so the result is 0 only for identical strings and a sort is the same on every run.</item>
/// </list>
/// The invariant (root) collation stands in for the user's locale, so a sort never depends on the PC's language.
/// </summary>
public static class NaturalOrder
{
    private const CompareOptions Options = CompareOptions.IgnoreCase | CompareOptions.IgnoreWidth | CompareOptions.NumericOrdering;

    /// <summary>Negative when <paramref name="a"/> sorts first, positive when <paramref name="b"/> does, 0 only when they are equal ordinally.</summary>
    public static int Compare(string a, string b)
    {
        var collated = CultureInfo.InvariantCulture.CompareInfo.Compare(a, b, Options);
        return collated != 0 ? Math.Sign(collated) : Math.Sign(string.CompareOrdinal(a, b));
    }

    /// <summary><see cref="Compare"/> as an <see cref="IComparer{T}"/>, e.g. for <c>OrderBy</c>.</summary>
    public static IComparer<string> Comparer { get; } = Comparer<string>.Create(Compare);
}

namespace TempHire.Server.FreeTextSearch;

/// <summary>
/// The words a keyword search looks for, from a text in plain words ("Who on our staff can speak
/// French?" becomes "speak", "french").  Not tied to an entity: every keyword search
/// (<see cref="StaffingResourceKeywordSearch"/>, and those of later workspaces) uses it, so they all
/// read a question the same way.
///
/// <para>
/// The text is broken into words; common words ("who", "can", "the") are left out, and each word
/// loses an ending such as -s, -ed or -ing, so that "speaks" and "speak" both find "speaks" and
/// "speaking".  Only letters and digits survive, so a word needs no escaping in a <c>LIKE</c> pattern.
/// </para>
/// </summary>
public static class SearchWords
{
    /// <summary>The most words a search looks for; a keyword search runs one query per word and table.</summary>
    public const int MaxWords = 8;

    /// <summary>
    /// The words to look for: letters and digits only, lowercase, without one-letter and common
    /// words, each cut to its stem, at most <see cref="MaxWords"/>.  None for a text of only common
    /// words ("who can"): looking for those would find nearly everything.
    /// </summary>
    public static IReadOnlyList<string> Of(string text)
    {
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        foreach (var c in text + " ")
        {
            if (char.IsLetterOrDigit(c))
            {
                current.Append(char.ToLowerInvariant(c));
            }
            else if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }

        return words
            .Where(w => w.Length > 1 && !CommonWords.Contains(w))
            .Select(Stem)
            .Distinct()
            .Take(MaxWords)
            .ToList();
    }

    /// <summary>
    /// The word without an ending that its other forms don't share: "speaks", "speaking" and
    /// "speaker" (not cut) all contain "speak".  Only when at least three letters are left.
    /// </summary>
    internal static string Stem(string word)
    {
        foreach (var ending in (ReadOnlySpan<string>)["ing", "ed", "es", "s"])
        {
            if (word.EndsWith(ending, StringComparison.Ordinal) && word.Length - ending.Length >= 3
                && !(ending == "s" && word.EndsWith("ss", StringComparison.Ordinal)))
            {
                return word[..^ending.Length];
            }
        }
        return word;
    }

    /// <summary>Words that say nothing about what is looked for: how a question is asked, not what it asks for.</summary>
    private static readonly HashSet<string> CommonWords =
    [
        "a", "about", "all", "an", "and", "any", "anybody", "anyone", "are", "as", "at", "be", "been", "but", "by",
        "can", "could", "did", "do", "does", "employee", "employees", "find", "for", "from", "has", "have", "he",
        "her", "him", "his", "how", "if", "in", "into", "is", "it", "its", "know", "knows", "list", "me", "my", "of",
        "on", "or", "our", "people", "person", "she", "show", "some", "somebody", "someone", "staff", "that", "the",
        "their", "them", "there", "these", "they", "this", "those", "to", "us", "was", "we", "were", "what", "when",
        "where", "which", "who", "whom", "whose", "why", "will", "with", "would", "you", "your"
    ];
}

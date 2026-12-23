namespace Cotabby.Core.Context;

/// <summary>Tells a screen that moved a little from one that shows something else.</summary>
public static class ScreenTextChange
{
    /// <summary>New character pairs that never count as a change, such as a caret position or a clock.</summary>
    private const int NoisePairs = 12;

    /// <summary>How many characters in a row are compared to tell the field's own text from another.</summary>
    private const int OwnLineRun = 3;

    /// <summary>
    /// True when little of <paramref name="after"/> is new since <paramref name="before"/>: at most
    /// a third of its character pairs, or a few. What the field itself holds is the writer's own
    /// text read back off the screen, so it is not new. Text that only went away is not either.
    /// </summary>
    public static bool IsSmall(string before, string after, string fieldText) => IsSmall(before, after, fieldText, out _);

    /// <param name="measure">How many pairs were new, and out of how many, for the log.</param>
    public static bool IsSmall(string before, string after, string fieldText, out string measure)
    {
        var known = Pairs(before);
        known.UnionWith(Pairs(fieldText));
        var ownText = Runs(fieldText, OwnLineRun);
        var now = new HashSet<string>();
        foreach (string line in after.Split('\n'))
        {
            if (!IsOwnLine(line, ownText)) now.UnionWith(Pairs(line));
        }
        int added = now.Count(pair => !known.Contains(pair));
        measure = $"{added} of {now.Count}";
        return added <= Math.Max(NoisePairs, now.Count / 3);
    }

    /// <summary>
    /// True for a line that is the field's text as recognition read it. Many characters of a long
    /// sentence come back wrong or missing, more so in Japanese, and would each count as new. About
    /// four in ten runs of three characters still match then, where another text shares one in seven.
    /// </summary>
    private static bool IsOwnLine(string line, HashSet<string> ownText)
    {
        var runs = Runs(line, OwnLineRun);
        return runs.Count > 0 && runs.Count(ownText.Contains) * 4 >= runs.Count;
    }

    private static HashSet<string> Pairs(string text) => Runs(text, 2);

    // Spaces and line breaks move with every recognition, so runs go across them.
    private static HashSet<string> Runs(string text, int length)
    {
        string solid = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        var runs = new HashSet<string>();
        for (int i = 0; i + length <= solid.Length; i++) runs.Add(solid.Substring(i, length));
        return runs;
    }
}

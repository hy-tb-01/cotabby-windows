namespace Cotabby.Core.Context;

/// <summary>Tells a screen that moved a little from one that shows something else.</summary>
public static class ScreenTextChange
{
    /// <summary>New character pairs that never count as a change, such as a caret position or a clock.</summary>
    private const int NoisePairs = 12;

    /// <summary>
    /// True when little of <paramref name="after"/> is new since <paramref name="before"/>: at most
    /// a third of its character pairs, or a few. Pairs the field itself holds are the writer's own
    /// typing read back off the screen, so they are not new. Text that only went away is not either.
    /// </summary>
    public static bool IsSmall(string before, string after, string fieldText)
    {
        var known = Pairs(before);
        known.UnionWith(Pairs(fieldText));
        var now = Pairs(after);
        int added = now.Count(pair => !known.Contains(pair));
        return added <= Math.Max(NoisePairs, now.Count / 3);
    }

    // Spaces and line breaks move with every recognition, so pairs run across them.
    private static HashSet<(char, char)> Pairs(string text)
    {
        var pairs = new HashSet<(char, char)>();
        char previous = '\0';
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c)) continue;
            if (previous != '\0') pairs.Add((previous, c));
            previous = c;
        }
        return pairs;
    }
}

namespace FireUpdater.Upgrading;

internal enum ProblemKind
{
    /// <summary>The upgrade cannot work until this is fixed in the original.</summary>
    Blocks,

    /// <summary>The upgrade works once the user has answered.</summary>
    NeedsAnswer,

    /// <summary>The upgrade fixes this by itself.</summary>
    Automatic,

    /// <summary>Does not stop the upgrade, but the user should know.</summary>
    Attention,
}

/// <param name="Items">The objects or rows concerned.</param>
/// <param name="Advice">What to do about it.</param>
internal sealed record Problem(ProblemKind Kind, string Title, List<string> Items, string Advice)
{
    /// <summary>Which question to ask, for <see cref="ProblemKind.NeedsAnswer"/>.</summary>
    public CharsetQuestion? Question { get; init; }

    /// <summary>Goes away with <see cref="UpgradeOptions.EmptyLibraryColumns"/>.</summary>
    public bool CanEmptyColumns { get; init; }
}

/// <summary>Text was stored without its character set, and only a person can tell which reading is right.</summary>
internal sealed record CharsetQuestion(bool AboutNames, string Suggestion, List<MalformedText> Samples)
{
    /// <summary>Where the text is, each once.</summary>
    public List<string> Columns => Samples.Select(sample => sample.Where).Distinct().ToList();

    public string Preview(MalformedText sample, string charset) => TextRepair.Preview(TextRepair.ForCharset(charset)!, sample.Bytes).ReplaceLineEndings(" ");
}

namespace PremiereCalendar.Models;

public sealed record RottenTomatoesScores(
    int? CriticScore,
    int? AudienceScore)
{
    public static RottenTomatoesScores Empty { get; } = new(null, null);

    /// <summary>The search found no page for the title. Unlike a page without scores, this withdraws nothing.</summary>
    public static RottenTomatoesScores NoPage { get; } = new(null, null) { NotFound = true };

    public bool NotFound { get; init; }

    public bool HasAnyScore => CriticScore is not null || AudienceScore is not null;
}

using System.Text.Json.Serialization;

namespace PremiereCalendar.Models;

public sealed record OmdbItem
{
    // Set when a saved answer stands in for a new lookup: when OMDb really gave it.
    [JsonIgnore]
    public DateTimeOffset? SavedAtUtc { get; init; }

    [JsonPropertyName("Response")]
    public string? Response { get; init; }

    [JsonPropertyName("Error")]
    public string? Error { get; init; }

    [JsonPropertyName("Released")]
    public string? Released { get; init; }

    [JsonPropertyName("imdbRating")]
    public string? ImdbRating { get; init; }

    [JsonPropertyName("imdbVotes")]
    public string? ImdbVotes { get; init; }

    [JsonPropertyName("Metascore")]
    public string? Metascore { get; init; }

    [JsonPropertyName("Plot")]
    public string? Plot { get; init; }

    [JsonPropertyName("Ratings")]
    public List<OmdbRating> Ratings { get; init; } = [];

    [JsonPropertyName("Poster")]
    public string? Poster { get; init; }
}

public sealed record OmdbRating
{
    [JsonPropertyName("Source")]
    public string? Source { get; init; }

    [JsonPropertyName("Value")]
    public string? Value { get; init; }
}

public sealed record ExternalRatings(
    double? ImdbScore,
    int? RottenTomatoesScore,
    string? PosterUrl = null,
    int? ImdbVoteCount = null,
    int? MetacriticScore = null,
    string? Plot = null,
    int? RottenTomatoesAudienceScore = null)
{
    public DateTimeOffset? AnsweredUtc { get; init; }

    // A score read from Rotten Tomatoes just now beats the one in a saved OMDb answer.
    public int? CriticBeside(int? direct) => AnsweredUtc is null ? RottenTomatoesScore ?? direct : direct ?? RottenTomatoesScore;
}

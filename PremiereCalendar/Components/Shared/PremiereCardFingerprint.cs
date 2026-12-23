using System.Text;
using PremiereCalendar.Models;

namespace PremiereCalendar.Components.Shared;

internal static class PremiereCardFingerprint
{
    public static string MergeContributionTitle(PremiereMergeContribution contribution)
    {
        var ids = new[]
            {
                contribution.TmdbId is > 0 ? $"TMDb {contribution.TmdbId}" : null,
                !string.IsNullOrWhiteSpace(contribution.ImdbId) ? $"IMDb {contribution.ImdbId}" : null,
                contribution.TvdbId is > 0 ? $"TVDB {contribution.TvdbId}" : null,
                !string.IsNullOrWhiteSpace(contribution.ExternalProviderId) ? $"Provider {contribution.ExternalProviderId}" : null
            }
            .Where(value => !string.IsNullOrWhiteSpace(value));
        var idText = string.Join(", ", ids);
        return string.IsNullOrWhiteSpace(idText)
            ? contribution.Reason
            : $"{contribution.Reason} ({idText})";
    }

    public static void AppendItem(ref HashCode hash, PremiereItem item)
    {
        var sink = new HashSink(hash);
        AppendDisplayedFields(item, ref sink);
        hash = sink.Hash;
    }

    public static void AppendItem(StringBuilder builder, PremiereItem item)
    {
        var sink = new StringSink(builder);
        AppendDisplayedFields(item, ref sink);
    }

    private static void AppendDisplayedFields<TSink>(PremiereItem item, ref TSink sink)
        where TSink : struct, IFingerprintSink
    {
        sink.Add(item.CanonicalId);
        sink.Add(item.Type);
        sink.Add(item.MediaType);
        sink.Add(item.TmdbId);
        sink.Add(item.TvdbId is > 0);
        sink.Add(item.VerificationState);
        sink.Add(item.VerificationNote);
        sink.Add(item.ExternalUrl);
        sink.Add(item.Title);
        sink.Add(item.PremiereDate);
        sink.Add(item.SeasonNumber);
        sink.Add(item.EpisodeNumber);
        sink.Add(item.EpisodeTitle);
        sink.Add(item.PosterUrl);
        sink.Add(item.ImageSource);
        sink.Add(item.Overview);
        sink.Add(item.OriginalLanguage);
        sink.Add(item.RuntimeMinutes);
        sink.Add(item.TmdbScore);
        sink.Add(item.TmdbVoteCount);
        sink.Add(item.ImdbScore);
        sink.Add(item.ImdbVoteCount);
        sink.Add(item.RottenTomatoesScore);
        sink.Add(item.RottenTomatoesAudienceScore);
        sink.Add(item.MetacriticScore);
        sink.Add(item.TvmazeRating);
        sink.Add(item.TrailerUrl);
        sink.Add(item.TmdbUrl);
        sink.Add(item.ImdbUrl);
        sink.Add(item.TvmazeUrl);
        sink.Add(item.OfficialSiteUrl);
        sink.Add(item.EpisodeSource);
        sink.AddValues(item.OriginCountries);
        sink.AddValues(item.SourceNames);
        sink.AddValues(item.Genres);
        sink.Add(item.DateSemantics?.SourceKind);
        sink.Add(item.DateSemantics?.Confidence);
        sink.Add(item.DateSemantics?.Reason);
        sink.AddMergeContributions(item.MergeContributions);
        sink.AddMissingDataIssues(item.MissingDataIssues);
    }

    private interface IFingerprintSink
    {
        void Add<T>(T value);
        void AddValues(IReadOnlyList<string> values);
        void AddMergeContributions(IReadOnlyList<PremiereMergeContribution> contributions);
        void AddMissingDataIssues(IReadOnlyList<PremiereMissingDataIssue> issues);
    }

    private struct HashSink(HashCode hash) : IFingerprintSink
    {
        public HashCode Hash = hash;

        public void Add<T>(T value)
        {
            Hash.Add(value);
        }

        public void AddValues(IReadOnlyList<string> values)
        {
            Hash.Add(values.Count);
            foreach (var value in values)
            {
                Hash.Add(value, StringComparer.Ordinal);
            }
        }

        public void AddMergeContributions(IReadOnlyList<PremiereMergeContribution> contributions)
        {
            Hash.Add(contributions.Count);
            foreach (var contribution in contributions)
            {
                Hash.Add(contribution.Source, StringComparer.Ordinal);
                Hash.Add(contribution.MatchMethod, StringComparer.Ordinal);
                Hash.Add(MergeContributionTitle(contribution), StringComparer.Ordinal);
            }
        }

        public void AddMissingDataIssues(IReadOnlyList<PremiereMissingDataIssue> issues)
        {
            Hash.Add(issues.Count);
            foreach (var issue in issues)
            {
                Hash.Add(issue.Message, StringComparer.Ordinal);
            }
        }
    }

    private readonly struct StringSink(StringBuilder builder) : IFingerprintSink
    {
        public void Add<T>(T value)
        {
            builder.Append(value);
            builder.Append('\u001f');
        }

        public void AddValues(IReadOnlyList<string> values)
        {
            foreach (var value in values)
            {
                builder.Append(value);
                builder.Append('\u001e');
            }

            builder.Append('\u001f');
        }

        public void AddMergeContributions(IReadOnlyList<PremiereMergeContribution> contributions)
        {
            foreach (var contribution in contributions)
            {
                builder.Append(contribution.Source);
                builder.Append('\u001d');
                builder.Append(contribution.MatchMethod);
                builder.Append('\u001d');
                builder.Append(MergeContributionTitle(contribution));
                builder.Append('\u001e');
            }

            builder.Append('\u001f');
        }

        public void AddMissingDataIssues(IReadOnlyList<PremiereMissingDataIssue> issues)
        {
            foreach (var issue in issues)
            {
                builder.Append(issue.Message);
                builder.Append('\u001e');
            }

            builder.Append('\u001f');
        }
    }
}

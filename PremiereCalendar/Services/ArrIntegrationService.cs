using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using PremiereCalendar.Models;

namespace PremiereCalendar.Services;

public sealed class ArrIntegrationService : IArrIntegrationService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;
    private readonly IIntegrationSettingsStore _settingsStore;
    private readonly ILogger<ArrIntegrationService> _logger;
    private readonly ArrLibraryCache _library;

    public ArrIntegrationService(
        HttpClient httpClient,
        IIntegrationSettingsStore settingsStore,
        ILogger<ArrIntegrationService> logger,
        ArrLibraryCache? library = null)
    {
        _library = library ?? new ArrLibraryCache(TimeProvider.System);
        _httpClient = httpClient;
        _settingsStore = settingsStore;
        _logger = logger;
    }

    public async Task<ArrAddResult> AddAsync(PremiereItem item, CancellationToken cancellationToken = default)
    {
        var settings = await _settingsStore.GetAsync(cancellationToken);
        // An add is several requests, each with its own limit. Together they stop here.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(AddTimeLimit);
        var movie = item.MediaType == PremiereMediaType.Movie;
        try
        {
            return movie
                ? await AddMovieAsync(item, settings.Radarr, limit.Token)
                : await AddSeriesAsync(item, settings.Sonarr, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var (target, name) = movie ? (ArrIntegrationTarget.Radarr, "Radarr") : (ArrIntegrationTarget.Sonarr, "Sonarr");
            return new ArrAddResult(false, false, target, item.Title,
                $"{name} did not answer in time. Check in {name} whether {item.Title} was added.");
        }
        finally
        {
            _library.Expire(movie ? ArrIntegrationTarget.Radarr : ArrIntegrationTarget.Sonarr);
        }
    }

    public async Task<ArrTitles> GetTitlesAsync(ArrIntegrationTarget target, bool fresh)
    {
        var settings = await _settingsStore.GetAsync(CancellationToken.None);
        if (fresh) _library.Expire(target);
        return target == ArrIntegrationTarget.Radarr
            ? await TitlesAsync(target, settings.Radarr.Enabled, settings.Radarr.BaseUrl, settings.Radarr.ApiKey, "api/v3/movie")
            : await TitlesAsync(target, settings.Sonarr.Enabled, settings.Sonarr.BaseUrl, settings.Sonarr.ApiKey, "api/v3/series");
    }

    private Task<ArrTitles> TitlesAsync(ArrIntegrationTarget target, bool enabled, string baseUrl, string apiKey, string path)
    {
        if (!enabled || string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey))
        {
            return Task.FromResult(ArrTitles.Empty);
        }

        return _library.GetAsync(target, (baseUrl.Trim(), apiKey.Trim()), async () =>
        {
            try
            {
                var titles = await GetJsonAsync<List<ArrTitleDto>>(baseUrl, apiKey, path, CancellationToken.None) ?? [];
                return new ArrTitles(
                    titles.Select(title => title.TmdbId ?? 0),
                    titles.Select(title => title.TvdbId ?? 0),
                    titles.Select(title => title.ImdbId ?? ""));
            }
            catch (Exception ex)
            {
                // The marks are an extra: without them every card keeps its add button.
                _logger.LogWarning(ex, "The {Service} library could not be read.", target);
                return null;
            }
        });
    }

    internal TimeSpan AddTimeLimit { get; set; } = TimeSpan.FromSeconds(45);

    public async Task<ArrConnectionOptions> GetSonarrOptionsAsync(
        SonarrIntegrationSettings settings,
        CancellationToken cancellationToken = default)
    {
        return await LoadOptionsAsync("Sonarr", settings.BaseUrl, settings.ApiKey, cancellationToken);
    }

    public async Task<ArrConnectionOptions> GetRadarrOptionsAsync(
        RadarrIntegrationSettings settings,
        CancellationToken cancellationToken = default)
    {
        return await LoadOptionsAsync("Radarr", settings.BaseUrl, settings.ApiKey, cancellationToken);
    }

    private async Task<ArrConnectionOptions> LoadOptionsAsync(
        string serviceName,
        string baseUrl,
        string apiKey,
        CancellationToken cancellationToken)
    {
        EnsureConfigured(baseUrl, apiKey, serviceName);

        try
        {
            var rootsTask = GetRootFoldersAsync(baseUrl, apiKey, cancellationToken);
            var profilesTask = GetQualityProfilesAsync(baseUrl, apiKey, cancellationToken);

            await Task.WhenAll(rootsTask, profilesTask);
            return new ArrConnectionOptions(await rootsTask, await profilesTask);
        }
        catch (Exception ex) when (IsRequestFailure(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to test the {Service} connection.", serviceName);
            throw new HttpRequestException(UserMessage(serviceName, ex), ex);
        }
    }

    // A cancellation that the caller did not ask for is the time limit of the HTTP client.
    private static bool IsRequestFailure(Exception ex, CancellationToken cancellationToken) =>
        ex is HttpRequestException or JsonException
        || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested;

    private static string UserMessage(string serviceName, Exception ex) => ex switch
    {
        ArrResponseException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } =>
            $"{serviceName} rejected the API key. Check it in Settings.",
        // An answer that is no JSON comes from something else at this address.
        ArrResponseException { StatusCode: HttpStatusCode.NotFound } or JsonException =>
            $"{serviceName} was not found at this address. Check the URL in Settings.",
        ArrResponseException { ValidationText: { } text } => text,
        ArrResponseException response => $"{serviceName} answered with an error ({(int)response.StatusCode!.Value}).",
        ArrRedirectException or InvalidOperationException => ex.Message,
        OperationCanceledException => $"{serviceName} did not answer in time. Try again.",
        _ => $"{serviceName} could not be reached. Check that it runs and that the URL in Settings is right."
    };

    private async Task<ArrAddResult> AddMovieAsync(
        PremiereItem item,
        RadarrIntegrationSettings settings,
        CancellationToken cancellationToken)
    {
        if (!settings.Enabled)
        {
            return new ArrAddResult(false, false, ArrIntegrationTarget.Radarr, item.Title, "Radarr is disabled.");
        }

        try
        {
            EnsureConfigured(settings.BaseUrl, settings.ApiKey, "Radarr");
            var existing = await GetJsonAsync<List<RadarrMovieLookupDto>>(
                settings.BaseUrl,
                settings.ApiKey,
                $"api/v3/movie?tmdbId={item.TmdbId}",
                cancellationToken) ?? [];

            if (existing.Any(movie => movie.TmdbId == item.TmdbId))
            {
                return new ArrAddResult(true, true, ArrIntegrationTarget.Radarr, item.Title, $"{item.Title} is already in Radarr.");
            }

            JsonNode? movie;
            try
            {
                movie = await GetJsonNodeAsync(
                    settings.BaseUrl,
                    settings.ApiKey,
                    $"api/v3/movie/lookup/tmdb?tmdbId={item.TmdbId}",
                    cancellationToken);
            }
            // The address just answered, so a 404 here is about the movie, not about the URL.
            catch (ArrResponseException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                movie = null;
            }

            if (movie is not JsonObject movieObject)
            {
                return new ArrAddResult(false, false, ArrIntegrationTarget.Radarr, item.Title, "Radarr could not find this TMDb movie.");
            }

            var rootFolderPath = await ResolveRootFolderPathAsync(
                settings.BaseUrl,
                settings.ApiKey,
                settings.RootFolderPath,
                "Radarr",
                cancellationToken);
            var qualityProfileId = await ResolveQualityProfileIdAsync(
                settings.BaseUrl,
                settings.ApiKey,
                settings.QualityProfileId,
                "Radarr",
                cancellationToken);

            movieObject["rootFolderPath"] = rootFolderPath;
            movieObject["qualityProfileId"] = qualityProfileId;
            movieObject["monitored"] = settings.Monitored;
            movieObject["minimumAvailability"] = string.IsNullOrWhiteSpace(settings.MinimumAvailability)
                ? "released"
                : settings.MinimumAvailability;
            movieObject["addOptions"] = new JsonObject
            {
                ["searchForMovie"] = settings.SearchOnAdd
            };
            await ApplyTagOnAddAsync(
                movieObject,
                settings.TagOnAdd,
                settings.BaseUrl,
                settings.ApiKey,
                "Radarr",
                cancellationToken);

            var created = await CreateAsync(
                settings.BaseUrl,
                settings.ApiKey,
                "api/v3/movie",
                movieObject,
                $"api/v3/movie?tmdbId={item.TmdbId}",
                "tmdbId",
                item.TmdbId,
                "Radarr",
                cancellationToken);

            var title = created?["title"]?.GetValue<string>() ?? item.Title;
            return new ArrAddResult(true, false, ArrIntegrationTarget.Radarr, title, $"{title} was added to Radarr.");
        }
        catch (Exception ex) when (ex is InvalidOperationException || IsRequestFailure(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to add TMDb movie {TmdbId} to Radarr.", item.TmdbId);
            return new ArrAddResult(false, false, ArrIntegrationTarget.Radarr, item.Title, UserMessage("Radarr", ex));
        }
    }

    private async Task<ArrAddResult> AddSeriesAsync(
        PremiereItem item,
        SonarrIntegrationSettings settings,
        CancellationToken cancellationToken)
    {
        if (!settings.Enabled)
        {
            return new ArrAddResult(false, false, ArrIntegrationTarget.Sonarr, item.Title, "Sonarr is disabled.");
        }

        if (item.TvdbId is not > 0)
        {
            return new ArrAddResult(false, false, ArrIntegrationTarget.Sonarr, item.Title, "Sonarr needs a TVDB ID for series adds. This item has no TVDB ID yet.");
        }

        try
        {
            EnsureConfigured(settings.BaseUrl, settings.ApiKey, "Sonarr");
            var existing = await GetJsonAsync<List<SonarrSeriesLookupDto>>(
                settings.BaseUrl,
                settings.ApiKey,
                $"api/v3/series?tvdbId={item.TvdbId.Value}",
                cancellationToken) ?? [];

            if (existing.Any(series => series.TvdbId == item.TvdbId.Value))
            {
                return new ArrAddResult(true, true, ArrIntegrationTarget.Sonarr, item.Title, $"{item.Title} is already in Sonarr.");
            }

            var lookup = await GetJsonAsync<List<JsonObject>>(
                settings.BaseUrl,
                settings.ApiKey,
                $"api/v3/series/lookup?term=tvdb:{item.TvdbId.Value}",
                cancellationToken) ?? [];

            // Only the series that was asked for: another search result would be added and downloaded in its place.
            var seriesObject = lookup.FirstOrDefault(series => series["tvdbId"] is JsonValue found
                && found.TryGetValue(out int tvdbId) && tvdbId == item.TvdbId.Value);
            if (seriesObject is null)
            {
                return new ArrAddResult(false, false, ArrIntegrationTarget.Sonarr, item.Title, "Sonarr could not find this TVDB series.");
            }

            var rootFolderPath = await ResolveRootFolderPathAsync(
                settings.BaseUrl,
                settings.ApiKey,
                settings.RootFolderPath,
                "Sonarr",
                cancellationToken);
            var qualityProfileId = await ResolveQualityProfileIdAsync(
                settings.BaseUrl,
                settings.ApiKey,
                settings.QualityProfileId,
                "Sonarr",
                cancellationToken);

            seriesObject["rootFolderPath"] = rootFolderPath;
            seriesObject["qualityProfileId"] = qualityProfileId;
            seriesObject["monitored"] = true;
            seriesObject["seasonFolder"] = settings.SeasonFolder;
            seriesObject["seriesType"] = string.IsNullOrWhiteSpace(settings.SeriesType)
                ? "standard"
                : settings.SeriesType;
            seriesObject["addOptions"] = new JsonObject
            {
                ["monitor"] = string.IsNullOrWhiteSpace(settings.Monitor) ? "all" : settings.Monitor,
                ["searchForMissingEpisodes"] = settings.SearchOnAdd,
                ["searchForCutoffUnmetEpisodes"] = false
            };
            await ApplyTagOnAddAsync(
                seriesObject,
                settings.TagOnAdd,
                settings.BaseUrl,
                settings.ApiKey,
                "Sonarr",
                cancellationToken);

            var created = await CreateAsync(
                settings.BaseUrl,
                settings.ApiKey,
                "api/v3/series",
                seriesObject,
                $"api/v3/series?tvdbId={item.TvdbId.Value}",
                "tvdbId",
                item.TvdbId.Value,
                "Sonarr",
                cancellationToken);

            var title = created?["title"]?.GetValue<string>() ?? item.Title;
            return new ArrAddResult(true, false, ArrIntegrationTarget.Sonarr, title, $"{title} was added to Sonarr.");
        }
        catch (Exception ex) when (ex is InvalidOperationException || IsRequestFailure(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Failed to add TVDB series {TvdbId} to Sonarr.", item.TvdbId);
            return new ArrAddResult(false, false, ArrIntegrationTarget.Sonarr, item.Title, UserMessage("Sonarr", ex));
        }
    }

    // When the add gets no clear answer the title may be there anyway, so look before saying that it failed.
    private async Task<JsonNode?> CreateAsync(
        string baseUrl,
        string apiKey,
        string path,
        JsonObject payload,
        string existingPath,
        string idName,
        int id,
        string serviceName,
        CancellationToken cancellationToken)
    {
        try
        {
            return await PostJsonNodeAsync(baseUrl, apiKey, path, payload, cancellationToken);
        }
        catch (Exception ex) when (IsRequestFailure(ex, cancellationToken) && IsUnclear(ex))
        {
            _logger.LogWarning(ex, "{Service} gave no clear answer to an add.", serviceName);
            var looked = false;
            try
            {
                var found = (await GetJsonAsync<List<JsonObject>>(baseUrl, apiKey, existingPath, cancellationToken))?
                    .FirstOrDefault(entry => TryGetInt(entry[idName], out var foundId) && foundId == id);
                if (found is not null) return found;
                looked = true;
            }
            catch (Exception again) when (IsRequestFailure(again, cancellationToken))
            {
                _logger.LogWarning(again, "{Service} could not be asked whether the add arrived.", serviceName);
            }

            // Radarr can save the movie and still answer 500. When it is not there, its own answer says more.
            if (looked && ex is ArrResponseException { StatusCode: HttpStatusCode.InternalServerError }) throw;
            throw new InvalidOperationException($"{serviceName} did not confirm the add. Look in {serviceName} before you add it again.");
        }
    }

    // A refusal is clear. A lost or unreadable answer, or a gateway that gave up, is not.
    private static bool IsUnclear(Exception ex) => ex switch
    {
        ArrRedirectException => false,
        ArrResponseException response => response.StatusCode
            is HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout,
        _ => true
    };

    private async Task<string> ResolveRootFolderPathAsync(
        string baseUrl,
        string apiKey,
        string configuredPath,
        string serviceName,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            return configuredPath.Trim();
        }

        var rootFolders = await GetRootFoldersAsync(baseUrl, apiKey, cancellationToken);
        return rootFolders.FirstOrDefault()?.Path
            ?? throw new InvalidOperationException($"{serviceName} has no root folder configured.");
    }

    private async Task<int> ResolveQualityProfileIdAsync(
        string baseUrl,
        string apiKey,
        int? configuredId,
        string serviceName,
        CancellationToken cancellationToken)
    {
        if (configuredId is > 0)
        {
            return configuredId.Value;
        }

        var profiles = await GetQualityProfilesAsync(baseUrl, apiKey, cancellationToken);
        return profiles.FirstOrDefault()?.Id
            ?? throw new InvalidOperationException($"{serviceName} has no quality profile configured.");
    }

    private async Task<IReadOnlyList<ArrRootFolder>> GetRootFoldersAsync(
        string baseUrl,
        string apiKey,
        CancellationToken cancellationToken)
    {
        var folders = await GetJsonAsync<List<ArrRootFolderDto>>(
            baseUrl,
            apiKey,
            "api/v3/rootfolder",
            cancellationToken) ?? [];

        return folders
            .Where(folder => !string.IsNullOrWhiteSpace(folder.Path))
            .Select(folder => new ArrRootFolder(folder.Id, folder.Path, folder.FreeSpace))
            .ToArray();
    }

    private async Task<IReadOnlyList<ArrOption>> GetQualityProfilesAsync(
        string baseUrl,
        string apiKey,
        CancellationToken cancellationToken)
    {
        var profiles = await GetJsonAsync<List<ArrQualityProfileDto>>(
            baseUrl,
            apiKey,
            "api/v3/qualityprofile",
            cancellationToken) ?? [];

        return profiles
            .Where(profile => !string.IsNullOrWhiteSpace(profile.Name))
            .Select(profile => new ArrOption(profile.Id, profile.Name))
            .ToArray();
    }

    private async Task ApplyTagOnAddAsync(
        JsonObject payload,
        string tagOnAdd,
        string baseUrl,
        string apiKey,
        string serviceName,
        CancellationToken cancellationToken)
    {
        var tagLabel = tagOnAdd.Trim();
        if (string.IsNullOrWhiteSpace(tagLabel))
        {
            return;
        }

        var tagId = await EnsureTagAsync(baseUrl, apiKey, serviceName, tagLabel, cancellationToken);
        AddTagId(payload, tagId);
    }

    private async Task<int> EnsureTagAsync(
        string baseUrl,
        string apiKey,
        string serviceName,
        string tagLabel,
        CancellationToken cancellationToken)
    {
        var tags = await GetJsonAsync<List<ArrTagDto>>(
            baseUrl,
            apiKey,
            "api/v3/tag",
            cancellationToken) ?? [];

        var existing = tags.FirstOrDefault(tag =>
            tag.Id > 0
            && string.Equals(tag.Label, tagLabel, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return existing.Id;
        }

        var created = await PostJsonNodeAsync(
            baseUrl,
            apiKey,
            "api/v3/tag",
            new JsonObject { ["label"] = tagLabel },
            cancellationToken);

        var createdId = created?["id"]?.GetValue<int>() ?? 0;
        if (createdId <= 0)
        {
            throw new InvalidOperationException($"{serviceName} did not return an ID for tag '{tagLabel}'.");
        }

        return createdId;
    }

    private static void AddTagId(JsonObject payload, int tagId)
    {
        if (tagId <= 0)
        {
            return;
        }

        if (payload["tags"] is not JsonArray tags)
        {
            tags = [];
            payload["tags"] = tags;
        }

        if (!tags.Any(tag => TryGetInt(tag, out var existingTagId) && existingTagId == tagId))
        {
            tags.Add(tagId);
        }
    }

    private static bool TryGetInt(JsonNode? node, out int value)
    {
        value = 0;
        return node is JsonValue jsonValue && jsonValue.TryGetValue(out value);
    }

    private async Task<T?> GetJsonAsync<T>(
        string baseUrl,
        string apiKey,
        string path,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, baseUrl, apiKey, path, payload: null, cancellationToken);
        await EnsureSuccessAsync(response, apiKey, cancellationToken);
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
    }

    private async Task<JsonNode?> GetJsonNodeAsync(
        string baseUrl,
        string apiKey,
        string path,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, baseUrl, apiKey, path, payload: null, cancellationToken);
        await EnsureSuccessAsync(response, apiKey, cancellationToken);
        return await response.Content.ReadFromJsonAsync<JsonNode>(JsonOptions, cancellationToken);
    }

    private async Task<JsonNode?> PostJsonNodeAsync(
        string baseUrl,
        string apiKey,
        string path,
        JsonNode payload,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, baseUrl, apiKey, path, payload, cancellationToken);
        await EnsureSuccessAsync(response, apiKey, cancellationToken);
        return await response.Content.ReadFromJsonAsync<JsonNode>(JsonOptions, cancellationToken);
    }

    /// <summary>Follows a redirect only on the same server, because every request carries the API key.</summary>
    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string baseUrl,
        string apiKey,
        string path,
        JsonNode? payload,
        CancellationToken cancellationToken)
    {
        EnsureConfigured(baseUrl, apiKey, "Integration");

        var target = new Uri(new Uri(NormalizeBaseUrl(baseUrl)), path);
        for (var redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(method, target);
            request.Headers.Add("X-Api-Key", apiKey.Trim());
            if (payload is not null) request.Content = JsonContent.Create(payload, options: JsonOptions);
            var response = await _httpClient.SendAsync(request, cancellationToken);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location) return response;

            var next = new Uri(target, location);
            // After 301 to 303 a POST would become a GET, which adds nothing and still looks like a success.
            var follow = redirects < 5 && IsSameServer(target, next) && (method == HttpMethod.Get || (int)response.StatusCode is 307 or 308);
            response.Dispose();
            if (!follow)
            {
                throw new ArrRedirectException(
                    $"The server sends requests on to {next.GetComponents(UriComponents.SchemeAndServer, UriFormat.Unescaped)}. The API key was not sent there. When that address is right, enter it as the URL.");
            }

            target = next;
        }
    }

    private static bool IsSameServer(Uri from, Uri to) =>
        string.Equals(from.Host, to.Host, StringComparison.OrdinalIgnoreCase)
        && (from.Scheme == to.Scheme && from.Port == to.Port || from.Scheme == Uri.UriSchemeHttp && to.Scheme == Uri.UriSchemeHttps);

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string apiKey, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        // The text goes to the log, and some servers repeat the request in their error page.
        var body = (await response.Content.ReadAsStringAsync(cancellationToken))
            .Replace(apiKey.Trim(), "***", StringComparison.Ordinal);
        var detail = string.IsNullOrWhiteSpace(body)
            ? response.ReasonPhrase
            : body.Length > 400
                ? body[..400]
                : body;

        throw new ArrResponseException(
            $"{(int)response.StatusCode} {response.ReasonPhrase}: {detail}",
            response.StatusCode,
            response.StatusCode == HttpStatusCode.BadRequest ? ValidationText(body) : null);
    }

    /// <summary>The errorMessage texts of a Sonarr or Radarr validation answer, or null.</summary>
    private static string? ValidationText(string body)
    {
        try
        {
            if (JsonNode.Parse(body) is not JsonArray errors) return null;

            var texts = errors
                .Select(error => error is JsonObject entry && entry["errorMessage"] is JsonValue value
                    && value.TryGetValue(out string? text) ? text?.Trim().TrimEnd('.') : null)
                .Where(text => !string.IsNullOrEmpty(text))
                .Distinct()
                .Select(text => $"{text}.")
                .ToArray();
            return texts.Length == 0 ? null : string.Join(" ", texts);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string NormalizeBaseUrl(string baseUrl)
    {
        var trimmed = baseUrl.Trim();
        return trimmed.EndsWith("/", StringComparison.Ordinal) ? trimmed : $"{trimmed}/";
    }

    private static void EnsureConfigured(string baseUrl, string apiKey, string serviceName)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException($"{serviceName} URL is missing.");
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException($"{serviceName} API key is missing.");
        }

        if (!Uri.TryCreate(NormalizeBaseUrl(baseUrl), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException($"{serviceName} URL must be an absolute http or https URL.");
        }
    }

    private sealed class ArrResponseException(string message, HttpStatusCode statusCode, string? validationText)
        : HttpRequestException(message, null, statusCode)
    {
        public string? ValidationText { get; } = validationText;
    }

    private sealed class ArrRedirectException(string message) : HttpRequestException(message);

    private sealed record ArrRootFolderDto(int Id, string Path, long? FreeSpace);

    private sealed record ArrQualityProfileDto(int Id, string Name);

    private sealed record ArrTagDto(int Id, string? Label);

    private sealed record RadarrMovieLookupDto(int Id, int TmdbId, string Title);

    private sealed record SonarrSeriesLookupDto(int Id, int TvdbId, string Title);

    private sealed record ArrTitleDto(int? TmdbId, int? TvdbId, string? ImdbId);
}

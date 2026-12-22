using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using PremiereCalendar.Components.Pages;
using PremiereCalendar.Models;
using PremiereCalendar.Services;
using SettingsPage = PremiereCalendar.Components.Pages.Settings;

namespace PremiereCalendar.ComponentTests;

/// <summary>
/// What happens when two actions on the settings overlap. One test for each row; "elsewhere" is another open page.
///
/// | State of this page                    | What happens then                     | Result                                              |
/// |---------------------------------------|---------------------------------------|-----------------------------------------------------|
/// | Unsaved changes                       | Save, after a save elsewhere          | Refused. Nothing changes, the page asks what to keep |
/// | Unsaved changes                       | Save, the other save was identical    | Saved                                               |
/// | Unsaved changes                       | Save, an earlier answer was lost      | Saved, no question about its own save               |
/// | Unsaved changes                       | Save, an earlier commit rolled back   | Saved                                               |
/// | Unsaved changes                       | Save, two saves elsewhere at once     | Refused, the page asks what to keep                 |
/// | Asks what to keep                     | Reload saved                          | Shows the stored values, own changes are gone       |
/// | Asks what to keep                     | Overwrite with mine                   | Everything on this page is stored                   |
/// | Asks what to keep                     | Overwrite after one more save elsewhere | Refused, asks again and names the new part        |
/// | Asks what to keep                     | Overwrite fails, then Save            | Save is still refused                               |
/// | Asks what to keep                     | Overwrite rolls back, then Overwrite  | Asks once more, then stores                         |
/// | Asks what to keep                     | Import                                | The backup is stored and shown                      |
/// | Unsaved changes                       | Connect SIMKL, after a save elsewhere | Refused, no code is requested                       |
/// | Save runs                             | Something is typed or cleared         | Stays an unsaved change                             |
/// | Save runs                             | Import                                | Runs after the save                                 |
/// | Save runs                             | SIMKL returns the token               | Stored after the save, no question                  |
/// | Save runs                             | Sonarr options arrive                 | The automatic choice stays an unsaved change        |
/// | Save runs                             | The page is closed                    | The save finishes                                   |
/// | Import runs                           | Something is typed                    | Dropped, never sent to the imported server          |
/// | Import runs                           | Save                                  | Does nothing, the form it was chosen on is gone     |
/// | Import runs                           | Only the calendar filters fail        | The settings are shown, a notice names the rest     |
/// | Import runs                           | The page is closed                    | The import finishes                                 |
/// | Code is requested                     | A field is changed                    | Stays an unsaved change. Secret fields are locked   |
/// | Code is requested                     | Connect SIMKL again (double click)    | One code                                            |
/// | Waits for SIMKL                       | Client ID changes elsewhere           | The token is not stored                             |
/// | Waits for SIMKL                       | Another part changes elsewhere        | The token is stored and survives "Overwrite"        |
/// | Waits for SIMKL                       | Reload saved                          | The token is stored and shown                       |
/// | Waits for SIMKL                       | Connect SIMKL again, that fails       | The shown code still works                          |
/// | Waits for SIMKL                       | Import                                | The code ends, the token of the backup stays        |
/// | Waits for SIMKL                       | Another client ID is saved or loaded  | The code ends                                       |
/// | SIMKL checks the code                 | A token is typed or cleared           | That change stays, a token typed earlier does not   |
/// | SIMKL checks the code                 | A token is typed and saved            | The token of SIMKL replaces it                      |
/// | Asks what to keep, token is stored    | Overwrite with mine                   | Runs after it, the click is not lost                |
/// | SIMKL checks the code                 | A second check                        | Waits, so the token is never lost                   |
/// | SIMKL returned the token              | The store fails                       | The token is kept and stored later                  |
/// | SIMKL returned the token              | Connect SIMKL again                   | The token is stored, no new code is shown           |
/// | SIMKL returned the token              | Another page saves at that moment     | Both are stored                                     |
/// | SIMKL checks the code                 | The page is closed                    | The token is stored                                 |
/// | Options load                          | The URL or key changes                | The options are not used                            |
/// | Options load                          | The form is replaced                  | The options are not used, the fields stay locked    |
/// | Nothing chosen yet                    | Options arrive                        | The automatic choice is an unsaved change           |
/// | Options load                          | The page is closed, the server fails  | Nothing, the session goes on                        |
/// | Options loaded                        | The URL changes                       | Options of the other server are not offered         |
/// | Any                                   | The SIMKL client ID changes           | The token of the old client is removed              |
/// </summary>
public sealed partial class SettingsPageTests
{
    private const string SaveSettings = "button[title='Save integration settings']";
    private const string SonarrUrl = "input[aria-label='Sonarr URL']";
    private const string SonarrTag = "input[aria-label='Sonarr tag on add']";
    private const string OmdbKey = "input[aria-label='OMDb API key']";
    private const string SimklToken = "input[aria-label='SIMKL access token']";
    private const string CheckCode = "button[aria-label='I authorized SIMKL - save token']";
    private const string Conflict = "[data-testid='settings-conflict']";

    private (FakeIntegrationSettingsStore Store, FakeSimklClient Simkl, FakeArrIntegrationService Arr) RegisterOverlap(bool withToken = false)
    {
        var settings = ConfiguredLibraryApps(4, 5);
        settings.Sources.Tmdb.BearerToken = "tmdb-token";
        settings.Sources.Omdb.ApiKey = "omdb-key";
        settings.Sources.Simkl = new SimklSourceSettings
        {
            Enabled = true, ClientId = "client-a", ClientSecret = "secret-a", AccessToken = withToken ? "old-token" : "", MinimumActivityCheckMinutes = 30
        };
        var store = new FakeIntegrationSettingsStore { Settings = settings };
        var simkl = new FakeSimklClient
        {
            PinCodeResult = new SimklPinCodeResult(true, "ABC123", "https://simkl.com/pin/ABC123", ExpiresInSeconds: 900, IntervalSeconds: 60),
            FirstCheck = new TaskCompletionSource<SimklPinStatusResult>()
        };
        var arr = new FakeArrIntegrationService();
        Services.AddSingleton<IIntegrationSettingsStore>(store);
        Services.AddSingleton<ISimklClient>(simkl);
        Services.AddSingleton<IArrIntegrationService>(arr);
        return (store, simkl, arr);
    }

    private static Task Click(IRenderedComponent<SettingsPage> page, string selector) => page.Find(selector).ClickAsync(new());

    private static Task ClickText(IRenderedComponent<SettingsPage> page, string text) =>
        page.FindAll("button").Single(button => button.TextContent.Trim() == text).ClickAsync(new());

    private static string Text(IRenderedComponent<SettingsPage> page, string selector) => page.Find(selector).TextContent;

    private static string? Value(IRenderedComponent<SettingsPage> page, string selector) => page.Find(selector).GetAttribute("value");

    private static bool HasUnsavedChanges(IRenderedComponent<SettingsPage> page) => page.FindAll(".settings-dirty.dirty").Count == 1;

    private static readonly SimklPinStatusResult Authorized = new(SimklPinStatus.Authorized, AccessToken: "new-token");

    private async Task<string> BackupOf(Action<IntegrationSettings> change)
    {
        var settings = ConfiguredLibraryApps(4, 5);
        change(settings);
        return await new SettingsBackupService(new FakeIntegrationSettingsStore { Settings = settings }, new InMemoryAppStateStore(), TimeProvider.System)
            .ExportAsync(includeSecrets: true, CancellationToken.None);
    }

    private async Task<(IRenderedComponent<SettingsPage> Page, FakeIntegrationSettingsStore Store)> PageThatAsksWhatToKeep()
    {
        var (store, _, _) = RegisterOverlap();
        var page = RenderSettings();
        page.Find(SonarrTag).Change("mine");
        page.Find(OmdbKey).Change("my-omdb-key");
        await store.ChangeElsewhereAsync(settings => settings.Radarr.TagOnAdd = "theirs");
        await Click(page, SaveSettings);
        return (page, store);
    }

    [Fact]
    public async Task Overlap_TwoOpenPages_TheSecondSaveIsRefusedAndNothingIsLost()
    {
        var (store, _, _) = RegisterOverlap();
        var first = RenderSettings();
        var second = RenderSettings();
        first.Find("input[aria-label='Radarr tag on add']").Change("theirs");
        await Click(first, SaveSettings);
        second.Find(SonarrTag).Change("mine");
        second.Find(OmdbKey).Change("my-omdb-key");
        await Click(second, SaveSettings);

        Assert.Contains("Radarr changed since this page loaded it", Text(second, Conflict));
        Assert.DoesNotContain("Sonarr", Text(second, Conflict));
        Assert.Contains("keys and other changes that were saved elsewhere since are lost", Text(second, Conflict));
        Assert.Equal(("import", "theirs", "omdb-key"), (store.Settings.Sonarr.TagOnAdd, store.Settings.Radarr.TagOnAdd, store.Settings.Sources.Omdb.ApiKey));
        Assert.True(HasUnsavedChanges(second));
        Assert.Equal("mine", Value(second, SonarrTag));
        Assert.Contains("New value", Text(second, "[data-testid='secret-status-OmdbApiKey']"));

        // The same button does not get around the question.
        await Click(second, SaveSettings);
        Assert.Equal("import", store.Settings.Sonarr.TagOnAdd);
    }

    [Fact]
    public async Task Overlap_AnIdenticalSaveElsewhereAsksNothing()
    {
        var (store, _, _) = RegisterOverlap();
        var page = RenderSettings();
        page.Find(SonarrTag).Change("mine");
        await store.ChangeElsewhereAsync(_ => { });
        await Click(page, SaveSettings);

        Assert.Empty(page.FindAll(Conflict));
        Assert.Equal("mine", store.Settings.Sonarr.TagOnAdd);
        Assert.False(HasUnsavedChanges(page));
    }

    [Fact]
    public async Task Overlap_ReloadSavedShowsWhatIsStored()
    {
        var (page, store) = await PageThatAsksWhatToKeep();
        await ClickText(page, "Reload saved");

        Assert.Empty(page.FindAll(Conflict));
        Assert.False(HasUnsavedChanges(page));
        Assert.Equal(("import", "theirs"), (Value(page, SonarrTag), Value(page, "input[aria-label='Radarr tag on add']")));
        Assert.Contains("Saved.", Text(page, "[data-testid='secret-status-OmdbApiKey']"));
        await Click(page, SaveSettings);
        Assert.Equal(("import", "theirs", "omdb-key"), (store.Settings.Sonarr.TagOnAdd, store.Settings.Radarr.TagOnAdd, store.Settings.Sources.Omdb.ApiKey));
    }

    [Fact]
    public async Task Overlap_OverwriteStoresEverythingOnThisPage()
    {
        var (page, store) = await PageThatAsksWhatToKeep();
        await ClickText(page, "Overwrite with mine");

        Assert.Empty(page.FindAll(Conflict));
        Assert.False(HasUnsavedChanges(page));
        Assert.Equal(("mine", "import", "my-omdb-key"), (store.Settings.Sonarr.TagOnAdd, store.Settings.Radarr.TagOnAdd, store.Settings.Sources.Omdb.ApiKey));
        Assert.Equal(("sonarr-key", "radarr-key"), (store.Settings.Sonarr.ApiKey, store.Settings.Radarr.ApiKey));
    }

    [Fact]
    public async Task Overlap_OverwriteOnlyReplacesTheVersionTheQuestionWasAbout()
    {
        var (page, store) = await PageThatAsksWhatToKeep();
        await store.ChangeElsewhereAsync(settings => settings.Sources.Trakt.ClientId = "their-trakt");
        await ClickText(page, "Overwrite with mine");

        Assert.Contains("Radarr, Trakt changed since this page loaded it", Text(page, Conflict));
        Assert.Equal(("import", "their-trakt"), (store.Settings.Sonarr.TagOnAdd, store.Settings.Sources.Trakt.ClientId));
    }

    [Fact]
    public async Task Overlap_AFailedOverwriteDoesNotLetTheNextSaveThrough()
    {
        var (page, store) = await PageThatAsksWhatToKeep();
        store.FailSave = true;
        await ClickText(page, "Overwrite with mine");
        store.FailSave = false;
        await Click(page, SaveSettings);

        Assert.Single(page.FindAll(Conflict));
        Assert.Equal(("import", "theirs"), (store.Settings.Sonarr.TagOnAdd, store.Settings.Radarr.TagOnAdd));
    }

    [Fact]
    public async Task Overlap_AnImportAnswersTheQuestion()
    {
        var (page, store) = await PageThatAsksWhatToKeep();
        page.Find("textarea[aria-label='Settings backup JSON']").Change(await BackupOf(settings => settings.Sonarr.TagOnAdd = "backup"));
        await ClickText(page, "Import");

        Assert.Empty(page.FindAll(Conflict));
        Assert.False(HasUnsavedChanges(page));
        Assert.Equal(("backup", "backup"), (Value(page, SonarrTag), store.Settings.Sonarr.TagOnAdd));
    }

    [Fact]
    public async Task Overlap_ASaveWhoseAnswerWasLostIsNotNamedAsAChange()
    {
        var (store, _, _) = RegisterOverlap();
        var page = RenderSettings();
        page.Find(SonarrTag).Change("mine");
        store.LoseNextAnswer = true;
        await Click(page, SaveSettings);
        Assert.Contains("Settings not saved", page.Markup);
        await Click(page, SaveSettings);

        Assert.Empty(page.FindAll(Conflict));
        Assert.False(HasUnsavedChanges(page));
    }

    [Fact]
    public async Task Overlap_ASaveThatWasRolledBackIsStoredTheNextTime()
    {
        var (store, _, _) = RegisterOverlap();
        var page = RenderSettings();
        page.Find(SonarrTag).Change("mine");
        store.RollBackNextSave = true;
        await Click(page, SaveSettings);
        Assert.Contains("Settings not saved", page.Markup);
        Assert.True(HasUnsavedChanges(page));
        await Click(page, SaveSettings);

        Assert.Empty(page.FindAll(Conflict));
        Assert.Equal("mine", store.Settings.Sonarr.TagOnAdd);
    }

    [Fact]
    public async Task Overlap_AnOverwriteThatWasRolledBackAsksOnceMore()
    {
        var (page, store) = await PageThatAsksWhatToKeep();
        store.RollBackNextSave = true;
        await ClickText(page, "Overwrite with mine");
        await ClickText(page, "Overwrite with mine");
        Assert.Contains("Radarr changed since this page loaded it", Text(page, Conflict));
        await ClickText(page, "Overwrite with mine");

        Assert.Empty(page.FindAll(Conflict));
        Assert.Equal(("mine", "import"), (store.Settings.Sonarr.TagOnAdd, store.Settings.Radarr.TagOnAdd));
    }

    [Fact]
    public async Task Overlap_TwoSavesElsewhereDuringOneSaveStillLeadToTheQuestion()
    {
        var (store, _, _) = RegisterOverlap();
        var page = RenderSettings();
        page.Find(SonarrTag).Change("mine");
        store.ChangesJustBeforeASave.Enqueue(settings => settings.Sonarr.TagOnAdd = "mine");
        store.ChangesJustBeforeASave.Enqueue(settings => settings.Radarr.TagOnAdd = "theirs");
        await Click(page, SaveSettings);

        Assert.Contains("Radarr changed since this page loaded it", Text(page, Conflict));
        Assert.Equal("theirs", store.Settings.Radarr.TagOnAdd);
    }

    [Fact]
    public async Task Overlap_AnImportThatOnlyMissesTheCalendarFiltersShowsTheNewSettings()
    {
        var (store, _, _) = RegisterOverlap();
        var page = RenderSettings();
        page.Find("textarea[aria-label='Settings backup JSON']").Change(await BackupOf(settings => settings.Sonarr.TagOnAdd = "backup"));
        _appStateStore.FailGroups = true;
        await ClickText(page, "Import");

        Assert.Equal(("backup", "backup"), (Value(page, SonarrTag), store.Settings.Sonarr.TagOnAdd));
        Assert.Contains("the saved calendar filters were not", Text(page, "[data-testid='api-key-notice']"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Overlap_ACodeStillWorksWhenConnectingAgainFails(bool saveFails)
    {
        var (store, simkl, _) = RegisterOverlap();
        var page = RenderSettings();
        await ClickText(page, "Connect SIMKL");
        store.FailSave = saveFails;
        simkl.PinCodeResult = new SimklPinCodeResult(false, Error: "SIMKL is down.");
        await ClickText(page, "Connect SIMKL");
        Assert.Contains("SIMKL PIN failed", page.Markup);
        store.FailSave = false;
        simkl.FirstCheck!.SetResult(Authorized);
        await Click(page, CheckCode);

        Assert.Equal("new-token", store.Settings.Sources.Simkl.AccessToken);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Overlap_AnImportEndsTheCodeOfBeforeIt(bool tokenArrivesDuringTheImport, bool showingItFails)
    {
        var (store, simkl, _) = RegisterOverlap();
        var page = RenderSettings();
        await ClickText(page, "Connect SIMKL");
        page.Find("textarea[aria-label='Settings backup JSON']").Change(await BackupOf(settings =>
            (settings.Sources.Simkl.ClientId, settings.Sources.Simkl.AccessToken) = ("client-a", "backup-token")));
        var check = Click(page, CheckCode);
        store.SaveGate = new TaskCompletionSource();
        var import = ClickText(page, "Import");
        if (tokenArrivesDuringTheImport) simkl.FirstCheck!.SetResult(Authorized);
        store.FailRead = showingItFails;
        store.SaveGate.SetResult();
        await import;
        store.FailRead = false;
        simkl.FirstCheck!.TrySetResult(Authorized);
        await check;

        Assert.Equal("backup-token", store.Settings.Sources.Simkl.AccessToken);
        Assert.DoesNotContain("ABC123", page.Markup);
        Assert.Contains("The import ended the SIMKL code.", page.Markup);
    }

    [Fact]
    public async Task Overlap_ClosingThePageDoesNotStopAnImport()
    {
        var (store, _, _) = RegisterOverlap();
        var page = RenderSettings();
        page.Find("textarea[aria-label='Settings backup JSON']").Change(await BackupOf(settings => settings.Sonarr.TagOnAdd = "backup"));
        store.SaveGate = new TaskCompletionSource();
        var import = ClickText(page, "Import");
        page.Instance.Dispose();
        store.SaveGate.SetResult();
        await import;

        Assert.Equal("backup", store.Settings.Sonarr.TagOnAdd);
    }

    [Fact]
    public async Task Overlap_LoadingAnotherClientIdEndsTheCodeOfTheOldOne()
    {
        var (store, _, _) = RegisterOverlap();
        var page = RenderSettings();
        await ClickText(page, "Connect SIMKL");
        await store.ChangeElsewhereAsync(settings => settings.Sources.Simkl.ClientId = "client-b");
        page.Find(SonarrTag).Change("mine");
        await Click(page, SaveSettings);
        Assert.Contains("ABC123", page.Markup);
        await ClickText(page, "Reload saved");

        Assert.DoesNotContain("ABC123", page.Markup);
    }

    [Fact]
    public async Task Overlap_SavingAnotherClientIdEndsTheCodeOfTheOldOne()
    {
        var (_, _, _) = RegisterOverlap();
        var page = RenderSettings();
        await ClickText(page, "Connect SIMKL");
        Assert.Contains("ABC123", page.Markup);
        page.Find("input[aria-label='SIMKL client ID']").Change("client-b");
        await Click(page, SaveSettings);

        Assert.DoesNotContain("ABC123", page.Markup);
    }

    [Fact]
    public async Task Overlap_AServerThatFailsAfterThePageWasClosedBreaksNothing()
    {
        var (_, _, arr) = RegisterOverlap();
        var page = RenderSettings();
        page.Find("select[aria-label='Sonarr quality profile']");
        arr.SonarrGate = new TaskCompletionSource();
        arr.BreakWhenCancelled = true;
        var load = ClickText(page, "Load Sonarr options");
        page.Instance.Dispose();
        await load;

        // An error that gets out of the page ends the session. The renderer keeps it; the click itself does not show it.
        Assert.False(Renderer.UnhandledException.IsCompleted);
    }

    [Fact]
    public async Task Overlap_ATokenAndASaveElsewhereAtTheSameMomentAreBothStored()
    {
        var (store, simkl, _) = RegisterOverlap();
        var page = RenderSettings();
        await ClickText(page, "Connect SIMKL");
        store.ChangesJustBeforeASave.Enqueue(settings => settings.Radarr.TagOnAdd = "theirs");
        simkl.FirstCheck!.SetResult(Authorized);
        await Click(page, CheckCode);

        Assert.Equal(("theirs", "new-token"), (store.Settings.Radarr.TagOnAdd, store.Settings.Sources.Simkl.AccessToken));
        Assert.DoesNotContain("SIMKL authorization failed", page.Markup);
    }

    [Fact]
    public async Task Overlap_ConnectAsksFirstWhenTheSettingsChangedElsewhere()
    {
        var (store, simkl, _) = RegisterOverlap();
        var page = RenderSettings();
        await store.ChangeElsewhereAsync(settings => settings.Sources.Simkl.ClientId = "client-b");
        await ClickText(page, "Connect SIMKL");

        Assert.Contains("SIMKL changed since this page loaded it", Text(page, Conflict));
        Assert.Equal(0, simkl.RequestPinCodeCallCount);
        Assert.Equal("client-b", store.Settings.Sources.Simkl.ClientId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Overlap_InputMadeDuringASaveStaysAnUnsavedChange(bool savedElsewhereToo)
    {
        var (store, _, _) = RegisterOverlap();
        var page = RenderSettings();
        page.Find(SonarrTag).Change("first");
        if (savedElsewhereToo) store.ChangesJustBeforeASave.Enqueue(settings => settings.Sonarr.TagOnAdd = "first");
        store.SaveGate = new TaskCompletionSource();
        var save = Click(page, SaveSettings);
        page.Find(SonarrTag).Change("second");
        Assert.True(page.Find(OmdbKey).HasAttribute("disabled"));
        store.SaveGate.SetResult();
        await save;

        Assert.Equal(("first", "second"), (store.Settings.Sonarr.TagOnAdd, Value(page, SonarrTag)));
        Assert.True(HasUnsavedChanges(page));
        await Click(page, SaveSettings);
        Assert.Equal("second", store.Settings.Sonarr.TagOnAdd);
        Assert.False(HasUnsavedChanges(page));
    }

    [Theory]
    [InlineData("typed-later", "typed-later")]
    [InlineData("typed-first", "typed-first")]
    [InlineData(null, "")]
    public void Overlap_AKeyChangedDuringASaveStaysAnUnsavedChange(string? later, string expected)
    {
        var form = new SettingsForm(ConfiguredLibraryApps(4, 5));
        form.TypeSecret(SecretField.OmdbApiKey, "typed-first");
        var save = form.BeginSave();
        if (later is null) form.ClearSecret(SecretField.OmdbApiKey);
        else form.TypeSecret(SecretField.OmdbApiKey, later);
        form.CompleteSave(save);

        Assert.Equal("typed-first", save.Values.Sources.Omdb.ApiKey);
        Assert.True(form.HasUnsavedChanges);
        Assert.Equal(expected, form.BeginSave().Values.Sources.Omdb.ApiKey);
    }

    [Fact]
    public async Task Overlap_AnImportWaitsForARunningSave()
    {
        var (store, _, _) = RegisterOverlap();
        var page = RenderSettings();
        page.Find("textarea[aria-label='Settings backup JSON']").Change(await BackupOf(settings => settings.Sonarr.TagOnAdd = "backup"));
        page.Find(SonarrTag).Change("mine");
        store.SaveGate = new TaskCompletionSource();
        var importButton = page.FindAll("button").Single(button => button.TextContent.Trim() == "Import");
        var save = Click(page, SaveSettings);
        var import = importButton.ClickAsync(new());
        store.SaveGate.SetResult();
        await Task.WhenAll(save, import);

        Assert.DoesNotContain("Import failed", page.Markup);
        Assert.Equal([("mine", ""), ("backup", "")], store.Saves);
        Assert.Equal("backup", Value(page, SonarrTag));
    }

    [Fact]
    public async Task Overlap_ATokenThatArrivesDuringASaveIsStoredAfterIt()
    {
        var (store, simkl, _) = RegisterOverlap();
        var page = RenderSettings();
        await ClickText(page, "Connect SIMKL");
        store.Saves.Clear();
        page.Find(SonarrTag).Change("mine");
        var check = Click(page, CheckCode);
        store.SaveGate = new TaskCompletionSource();
        var save = Click(page, SaveSettings);
        var saveMayFinish = store.SaveGate;
        store.SaveGate = null;
        simkl.FirstCheck!.SetResult(Authorized);
        // Everything the page can do now is done in order on its dispatcher, so after these turns the token waits or is stored.
        for (var turn = 0; turn < 20; turn++) await page.InvokeAsync(() => { });
        Assert.Empty(store.Saves);
        saveMayFinish.SetResult();
        await Task.WhenAll(check, save);

        Assert.Equal([("mine", ""), ("mine", "new-token")], store.Saves);
        Assert.Empty(page.FindAll(Conflict));
        Assert.False(HasUnsavedChanges(page));
        await Click(page, SaveSettings);
        Assert.Equal("new-token", store.Settings.Sources.Simkl.AccessToken);
    }

    [Fact]
    public async Task Overlap_OptionsThatArriveDuringASaveStayAnUnsavedChange()
    {
        var (store, _, arr) = RegisterOverlap();
        store.Settings.Sonarr.RootFolderPath = "";
        arr.SonarrGate = new TaskCompletionSource();
        arr.SonarrGate.SetException(new HttpRequestException("Sonarr starts."));
        var page = RenderSettings();
        arr.SonarrGate = new TaskCompletionSource();
        var load = ClickText(page, "Load Sonarr options");
        store.SaveGate = new TaskCompletionSource();
        var save = Click(page, SaveSettings);
        arr.SonarrGate.SetResult();
        await load;
        store.SaveGate.SetResult();
        await save;

        Assert.Equal(("", "/series"), (store.Settings.Sonarr.RootFolderPath, Value(page, "input[aria-label='Sonarr root folder path']")));
        Assert.True(HasUnsavedChanges(page));
    }

    [Fact]
    public async Task Overlap_ClosingThePageDoesNotStopASave()
    {
        var (store, _, _) = RegisterOverlap();
        var page = RenderSettings();
        page.Find(SonarrTag).Change("mine");
        store.SaveGate = new TaskCompletionSource();
        var save = Click(page, SaveSettings);
        page.Instance.Dispose();
        store.SaveGate.SetResult();
        await save;

        Assert.Equal("mine", store.Settings.Sonarr.TagOnAdd);
    }

    [Fact]
    public async Task Overlap_InputMadeDuringAnImportNeverReachesTheImportedServer()
    {
        var (store, _, _) = RegisterOverlap();
        var page = RenderSettings();
        page.Find("textarea[aria-label='Settings backup JSON']").Change(await BackupOf(settings =>
            (settings.Sonarr.BaseUrl, settings.Sonarr.ApiKey, settings.Sonarr.TagOnAdd) = ("http://other.test/", "other-key", "backup")));
        store.SaveGate = new TaskCompletionSource();
        var saveButton = page.Find(SaveSettings);
        var import = ClickText(page, "Import");
        page.Find(SonarrTag).Change("typed for the old server");
        Assert.True(saveButton.HasAttribute("disabled") || page.Find(SaveSettings).HasAttribute("disabled"));
        store.SaveGate.SetResult();
        await import;

        Assert.Equal("backup", Value(page, SonarrTag));
        Assert.False(HasUnsavedChanges(page));
        await Click(page, SaveSettings);
        Assert.Equal(("http://other.test/", "other-key", "backup"), (store.Settings.Sonarr.BaseUrl, store.Settings.Sonarr.ApiKey, store.Settings.Sonarr.TagOnAdd));
    }

    [Fact]
    public async Task Overlap_ASaveChosenDuringAnImportDoesNothing()
    {
        var (store, _, _) = RegisterOverlap();
        var page = RenderSettings();
        page.Find("textarea[aria-label='Settings backup JSON']").Change(await BackupOf(settings => settings.Sonarr.TagOnAdd = "backup"));
        store.SaveGate = new TaskCompletionSource();
        var saveButton = page.Find(SaveSettings);
        var import = ClickText(page, "Import");
        var save = saveButton.ClickAsync(new());
        store.SaveGate.SetResult();
        await Task.WhenAll(import, save);

        Assert.Contains("Backup imported", page.Markup);
        Assert.DoesNotContain("Settings saved", page.Markup);
        Assert.Equal("backup", store.Settings.Sonarr.TagOnAdd);
    }

    [Fact]
    public async Task Overlap_ADoubleClickOnConnectRequestsOneCode()
    {
        var (_, simkl, _) = RegisterOverlap();
        simkl.PinCodeGate = new TaskCompletionSource<SimklPinCodeResult>();
        var page = RenderSettings();
        await page.InvokeAsync(async () =>
        {
            var button = page.FindAll("button").Single(button => button.TextContent.Trim() == "Connect SIMKL");
            var clicks = new[] { button.ClickAsync(new()), button.ClickAsync(new()) };
            simkl.PinCodeGate.SetResult(simkl.PinCodeResult);
            await Task.WhenAll(clicks);
        });

        Assert.Equal(1, simkl.RequestPinCodeCallCount);
        Assert.Equal(["client-a"], simkl.UsedClientIds);
        Assert.Contains("ABC123", page.Markup);
    }

    [Fact]
    public async Task Overlap_InputMadeWhileACodeIsRequestedStaysAnUnsavedChange()
    {
        var (store, simkl, _) = RegisterOverlap();
        simkl.PinCodeGate = new TaskCompletionSource<SimklPinCodeResult>();
        var page = RenderSettings();
        var connect = ClickText(page, "Connect SIMKL");
        page.Find(SonarrTag).Change("mine");
        simkl.PinCodeGate.SetResult(simkl.PinCodeResult);
        await connect;

        Assert.True(HasUnsavedChanges(page));
        Assert.Equal("import", store.Settings.Sonarr.TagOnAdd);
        Assert.Equal("mine", Value(page, SonarrTag));
    }

    [Fact]
    public async Task Overlap_ATokenIsNotStoredWithAnotherClientId()
    {
        var (store, simkl, _) = RegisterOverlap();
        var page = RenderSettings();
        await ClickText(page, "Connect SIMKL");
        await store.ChangeElsewhereAsync(settings => settings.Sources.Simkl.ClientId = "client-b");
        simkl.FirstCheck!.SetResult(Authorized);
        await Click(page, CheckCode);

        Assert.Equal(["client-a", "client-a"], simkl.UsedClientIds);
        Assert.Equal("", store.Settings.Sources.Simkl.AccessToken);
        Assert.Contains("client ID was changed", page.Markup);
        Assert.Empty(page.FindAll("[data-testid='simkl-pin-panel']"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Overlap_ATokenOfThisPageIsNotBlamedOnAnotherPageAndSurvivesOverwrite(bool askedBefore)
    {
        var (store, simkl, _) = RegisterOverlap(withToken: true);
        var page = RenderSettings();
        await ClickText(page, "Reconnect SIMKL");
        await store.ChangeElsewhereAsync(settings => settings.Radarr.TagOnAdd = "theirs");
        page.Find(SonarrTag).Change("mine");
        if (askedBefore) await Click(page, SaveSettings);
        simkl.FirstCheck!.SetResult(Authorized);
        await Click(page, CheckCode);
        if (!askedBefore) await Click(page, SaveSettings);

        Assert.Contains("Not saved: Radarr changed since this page loaded it", Text(page, Conflict));
        await ClickText(page, "Overwrite with mine");
        Assert.Equal(("mine", "import", "new-token"), (store.Settings.Sonarr.TagOnAdd, store.Settings.Radarr.TagOnAdd, store.Settings.Sources.Simkl.AccessToken));
    }

    [Fact]
    public async Task Overlap_ATokenThatArrivesAfterAReloadIsShown()
    {
        var (store, simkl, _) = RegisterOverlap();
        var page = RenderSettings();
        await ClickText(page, "Connect SIMKL");
        await store.ChangeElsewhereAsync(settings => settings.Radarr.TagOnAdd = "theirs");
        await Click(page, SaveSettings);
        await ClickText(page, "Reload saved");
        simkl.FirstCheck!.SetResult(Authorized);
        await Click(page, CheckCode);
        await Click(page, SaveSettings);

        Assert.Contains("Connected", Text(page, "[data-testid='simkl-auth-status']"));
        Assert.Equal(("theirs", "new-token"), (store.Settings.Radarr.TagOnAdd, store.Settings.Sources.Simkl.AccessToken));
    }

    [Theory]
    [InlineData(false, "typed-token", "typed-token")]
    [InlineData(false, null, "")]
    [InlineData(true, "typed-token", "new-token")]
    public async Task Overlap_ATokenChangeStaysWhenItWasMadeAfterTheCheckStarted(bool beforeCheck, string? typed, string expected)
    {
        var (store, simkl, _) = RegisterOverlap(withToken: true);
        var page = RenderSettings();
        await ClickText(page, "Reconnect SIMKL");
        if (beforeCheck) await Change();
        var check = Click(page, CheckCode);
        if (!beforeCheck) await Change();
        simkl.FirstCheck!.SetResult(Authorized);
        await check;
        Assert.Equal("new-token", store.Settings.Sources.Simkl.AccessToken);
        await Click(page, SaveSettings);

        Assert.Equal(expected, store.Settings.Sources.Simkl.AccessToken);

        Task Change() => typed is null ? Click(page, "button[aria-label='Clear SIMKL access token']") : page.Find(SimklToken).ChangeAsync(new() { Value = typed });
    }

    [Fact]
    public async Task Overlap_ATokenOfSimklReplacesOneThatWasSavedDuringTheCheck()
    {
        var (store, simkl, _) = RegisterOverlap();
        var page = RenderSettings();
        await ClickText(page, "Connect SIMKL");
        var check = Click(page, CheckCode);
        page.Find(SimklToken).Change("typed-token");
        await Click(page, SaveSettings);
        Assert.Equal("typed-token", store.Settings.Sources.Simkl.AccessToken);
        simkl.FirstCheck!.SetResult(Authorized);
        await check;

        Assert.Equal("new-token", store.Settings.Sources.Simkl.AccessToken);
        Assert.False(HasUnsavedChanges(page));
    }

    [Fact]
    public async Task Overlap_AChoiceClickedWhileATokenIsStoredIsNotLost()
    {
        var (store, simkl, _) = RegisterOverlap();
        var page = RenderSettings();
        await ClickText(page, "Connect SIMKL");
        page.Find(SonarrTag).Change("mine");
        await store.ChangeElsewhereAsync(settings => settings.Radarr.TagOnAdd = "theirs");
        await Click(page, SaveSettings);
        var check = Click(page, CheckCode);
        store.SaveGate = new TaskCompletionSource();
        simkl.FirstCheck!.SetResult(Authorized);
        for (var turn = 0; turn < 20; turn++) await page.InvokeAsync(() => { });
        var overwrite = ClickText(page, "Overwrite with mine");
        store.SaveGate.SetResult();
        await Task.WhenAll(check, overwrite);

        Assert.Empty(page.FindAll(Conflict));
        Assert.Equal(("mine", "import", "new-token"), (store.Settings.Sonarr.TagOnAdd, store.Settings.Radarr.TagOnAdd, store.Settings.Sources.Simkl.AccessToken));
    }

    [Fact]
    public async Task Overlap_ACodeIsCheckedOnceAtATimeSoTheTokenIsNeverLost()
    {
        var (store, simkl, _) = RegisterOverlap();
        simkl.PinCodeResult = simkl.PinCodeResult with { IntervalSeconds = 1 };
        simkl.PinStatusResult = new SimklPinStatusResult(SimklPinStatus.Failed, Message: "The code is no longer valid.");
        var page = RenderSettings();
        await ClickText(page, "Connect SIMKL");
        var check = Click(page, CheckCode);
        await Task.Delay(TimeSpan.FromSeconds(1.5), Xunit.TestContext.Current.CancellationToken);
        Assert.Equal(1, simkl.CheckPinCodeCallCount);
        simkl.FirstCheck!.SetResult(Authorized);
        await check;

        Assert.Equal("new-token", store.Settings.Sources.Simkl.AccessToken);
        Assert.DoesNotContain("The code is no longer valid.", page.Markup);
        Assert.Equal(1, simkl.CheckPinCodeCallCount);
    }

    [Fact]
    public async Task Overlap_ATokenThatCouldNotBeStoredIsKeptAndStoredLater()
    {
        var (store, simkl, _) = RegisterOverlap();
        var page = RenderSettings();
        await ClickText(page, "Connect SIMKL");
        simkl.FirstCheck!.SetResult(Authorized);
        store.FailSave = true;
        await Click(page, CheckCode);
        Assert.Contains("SIMKL authorization failed", page.Markup);
        store.FailSave = false;
        await Click(page, CheckCode);

        Assert.Equal("new-token", store.Settings.Sources.Simkl.AccessToken);
        Assert.Equal(1, simkl.CheckPinCodeCallCount);
    }

    [Fact]
    public async Task Overlap_ConnectingAgainStoresTheTokenThatSimklGaveAlready()
    {
        var (store, simkl, _) = RegisterOverlap();
        var page = RenderSettings();
        await ClickText(page, "Connect SIMKL");
        simkl.FirstCheck!.SetResult(Authorized);
        store.FailSave = true;
        await Click(page, CheckCode);
        store.FailSave = false;
        simkl.PinCodeResult = simkl.PinCodeResult with { UserCode = "NEW456" };
        await ClickText(page, "Connect SIMKL");

        Assert.Equal("new-token", store.Settings.Sources.Simkl.AccessToken);
        Assert.DoesNotContain("NEW456", page.Markup);
    }

    [Fact]
    public async Task Overlap_ATokenIsStoredAfterThePageWasClosed()
    {
        var (store, simkl, _) = RegisterOverlap();
        var page = RenderSettings();
        await ClickText(page, "Connect SIMKL");
        var check = Click(page, CheckCode);
        page.Instance.Dispose();
        simkl.FirstCheck!.SetResult(Authorized);
        await check;

        Assert.Equal("new-token", store.Settings.Sources.Simkl.AccessToken);
    }

    [Theory]
    [InlineData(SonarrUrl, "http://other.test/")]
    [InlineData("input[aria-label='Sonarr API key']", "other-key")]
    public async Task Overlap_OptionsOfAnEarlierServerOrKeyAreNotUsed(string field, string value)
    {
        var (_, _, arr) = RegisterOverlap();
        var page = RenderSettings();
        page.Find("select[aria-label='Sonarr quality profile']");
        arr.SonarrGate = new TaskCompletionSource();
        var load = ClickText(page, "Load Sonarr options");
        // The answer fills in the first profile where none is chosen, so nothing can be chosen meanwhile.
        Assert.True(page.Find("select[aria-label='Sonarr quality profile']").HasAttribute("disabled"));
        page.Find(field).Change(value);
        arr.SonarrGate.SetResult();
        await load;

        Assert.Contains("Sonarr options not used", page.Markup);
    }

    [Fact]
    public async Task Overlap_OptionsOfAReplacedFormAreNotUsed()
    {
        var (page, store) = await PageThatAsksWhatToKeep();
        await store.ChangeElsewhereAsync(settings => settings.Sonarr.RootFolderPath = "");
        var arr = (FakeArrIntegrationService)Services.GetRequiredService<IArrIntegrationService>();
        await Click(page, SaveSettings);
        var old = arr.SonarrGate = new TaskCompletionSource();
        var load = ClickText(page, "Load Sonarr options");
        arr.SonarrGate = new TaskCompletionSource();
        arr.SonarrGate.SetException(new HttpRequestException("Sonarr is off."));
        await ClickText(page, "Reload saved");
        old.SetResult();
        await load;

        Assert.False(HasUnsavedChanges(page));
        Assert.Equal("", Value(page, "input[aria-label='Sonarr root folder path']") ?? "");
        Assert.DoesNotContain("Sonarr connected", page.Markup);
    }

    [Fact]
    public async Task Overlap_TheEndOfAnOldLoadDoesNotUnlockTheNewForm()
    {
        var (page, _) = await PageThatAsksWhatToKeep();
        var arr = (FakeArrIntegrationService)Services.GetRequiredService<IArrIntegrationService>();
        var old = arr.SonarrGate = new TaskCompletionSource();
        var load = ClickText(page, "Load Sonarr options");
        var current = arr.SonarrGate = new TaskCompletionSource();
        var reload = ClickText(page, "Reload saved");
        old.SetResult();
        await load;
        Assert.True(page.Find("input[aria-label='Sonarr root folder path']").HasAttribute("disabled"));
        current.SetResult();
        await reload;

        Assert.False(page.Find("input[aria-label='Sonarr root folder path']").HasAttribute("disabled"));
    }

    [Fact]
    public void Overlap_OptionsOfAnotherServerAreNotOffered()
    {
        RegisterOverlap();
        var page = RenderSettings();
        page.Find("select[aria-label='Sonarr quality profile']");
        page.Find(SonarrUrl).Change("http://other.test/");

        Assert.Empty(page.FindAll("select[aria-label='Sonarr quality profile']"));
        page.Find(SonarrUrl).Change("http://sonarr.test/");
        page.Find("select[aria-label='Sonarr quality profile']");
    }

    [Fact]
    public async Task Overlap_ANewSimklClientIdRemovesTheTokenOfTheOldOne()
    {
        var (store, _, _) = RegisterOverlap(withToken: true);
        var page = RenderSettings();
        page.Find("input[aria-label='SIMKL client ID']").Change("client-b");
        Assert.Contains("connect SIMKL again", Text(page, "[data-testid='secret-url-hint-SimklAccessToken']"));
        await Click(page, SaveSettings);

        Assert.Equal(("client-b", ""), (store.Settings.Sources.Simkl.ClientId, store.Settings.Sources.Simkl.AccessToken));
        Assert.Contains("Connect SIMKL again", Text(page, "[data-testid='api-key-notice']"));
    }

    [Fact]
    public void Overlap_AnAutomaticFirstChoiceIsAnUnsavedChange()
    {
        var (store, _, _) = RegisterOverlap();
        store.Settings.Sonarr.QualityProfileId = null;
        var page = RenderSettings();

        Assert.True(HasUnsavedChanges(page));
        Assert.Null(store.Settings.Sonarr.QualityProfileId);
    }
}

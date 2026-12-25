using PremiereCalendar.Components.Pages;
using PremiereCalendar.Models;

namespace PremiereCalendar.UnitTests;

public sealed class SettingsFormAddressTests
{
    private static readonly ArrConnectionOptions NewServer = new(
        [new ArrRootFolder(1, "/tv/", null)], [new ArrOption(7, "HD")]);

    private static SettingsForm Form() => new(new IntegrationSettings
    {
        Sonarr = new SonarrIntegrationSettings { BaseUrl = "http://old", RootFolderPath = "/old", QualityProfileId = 3 },
        Radarr = new RadarrIntegrationSettings { BaseUrl = "http://old", RootFolderPath = "/tv", QualityProfileId = 7 }
    });

    [Fact]
    public void ANewAddressReplacesChoicesThatItsServerDoesNotOffer()
    {
        var form = Form();
        form.Values.Sonarr.BaseUrl = "http://new";
        form.Values.Radarr.BaseUrl = "http://new";

        form.UseSonarrOptions(NewServer);
        form.UseRadarrOptions(NewServer);

        Assert.Equal(("/tv/", 7), (form.Values.Sonarr.RootFolderPath, form.Values.Sonarr.QualityProfileId));
        // Offered by the new server too, so it stays as written.
        Assert.Equal(("/tv", 7), (form.Values.Radarr.RootFolderPath, form.Values.Radarr.QualityProfileId));
    }

    [Fact]
    public void ANewAddressNeedsItsChoicesCheckedUntilItsServerWasAsked()
    {
        var form = Form();
        Assert.False(form.ChoicesNeedCheck);
        form.Values.Sonarr.BaseUrl = "http://new";
        Assert.True(form.ChoicesNeedCheck);

        form.UseSonarrOptions(NewServer);
        form.Values.Sonarr.RootFolderPath = "/typed";
        form.UseSonarrOptions(NewServer);

        Assert.False(form.ChoicesNeedCheck);
        Assert.Equal("/typed", form.Values.Sonarr.RootFolderPath);
    }

    [Fact]
    public void ATypedKeyIsTestedAndSavedWithoutInvisibleCharacters()
    {
        var form = Form();

        form.TypeSecret(SecretField.SonarrApiKey, "\uFEFFabc\u200B def\r\n");

        Assert.Equal("abcdef", form.EffectiveSecret(SecretField.SonarrApiKey));
    }

    [Fact]
    public void AKeyOfOnlyInvisibleCharactersKeepsTheStoredKey()
    {
        var form = new SettingsForm(new IntegrationSettings { Sonarr = new SonarrIntegrationSettings { ApiKey = "stored" } });

        form.TypeSecret(SecretField.SonarrApiKey, "\u200B\uFEFF");

        Assert.Equal("stored", form.EffectiveSecret(SecretField.SonarrApiKey));
        Assert.False(form.HasUnsavedChanges);
    }

    [Fact]
    public void TheSameAddressKeepsATypedFolderAndAnUnknownProfile()
    {
        var form = Form();

        form.UseSonarrOptions(NewServer);

        Assert.Equal(("/old", 3), (form.Values.Sonarr.RootFolderPath, form.Values.Sonarr.QualityProfileId));
        Assert.False(form.HasUnsavedChanges);
    }
}

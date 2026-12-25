using Deque.AxeCore.Playwright;
using Microsoft.Playwright;
using Microsoft.Playwright.Xunit;

namespace PremiereCalendar.BrowserTests;

/// <summary>
/// Opens every main screen on a portrait desktop and on an iPhone-size WebKit page, in both themes, and checks what a
/// visitor sees: readable contrast (axe cannot judge text on the card gradients), no sideways scrolling and no half-visible text line. The screenshots are kept in
/// artifacts/screenshots of the checkout for visual comparison.
/// </summary>
[Collection(BrowserAppCollection.Name)]
public sealed class ScreenAppearanceTests(BrowserAppFixture application, ITestOutputHelper output) : PlaywrightTest
{
    // A finger needs 44 by 44 pixels. The buttons of the bars look smaller, so this asks the page what a tap hits.
    private const string SmallTouchTargets = """
        (() => {
            const problems = [];
            window.scrollTo(0, 0);
            for (const element of document.querySelectorAll('.top-nav .nav-link, .settings-link, .theme-toggle, .calendar-command-actions .compact-command')) {
                const box = element.getBoundingClientRect();
                if (box.width === 0) continue;
                const [x, y] = [box.left + box.width / 2, box.top + box.height / 2];
                const missed = [[0, -21], [0, 21], [-21, 0], [21, 0]].filter(([dx, dy]) => !element.contains(document.elementFromPoint(x + dx, y + dy)));
                if (missed.length > 0) problems.push(`${element.getAttribute('aria-label') ?? element.textContent.trim()} misses ${JSON.stringify(missed)}`);
            }
            return problems;
        })()
        """;

    private const string SmallFieldLetters = """
        [...document.querySelectorAll('input:not([type=checkbox]):not([type=radio]):not([type=range]):not([type=hidden]), select, textarea')]
            .filter(field => field.getBoundingClientRect().width > 0 && parseFloat(getComputedStyle(field).fontSize) < 16)
            .map(field => `${field.getAttribute('aria-label') ?? field.outerHTML.slice(0, 80)} (${getComputedStyle(field).fontSize})`)
        """;

    [Fact]
    public async Task Main_screens_are_readable_and_fit_the_window()
    {
        // The variants are independent pages, so they run together: one after another they take two minutes.
        var problems = await Task.WhenAll(
            InspectScreensAsync("desktop", ColorScheme.Dark), InspectScreensAsync("desktop", ColorScheme.Light),
            InspectScreensAsync("phone", ColorScheme.Dark), InspectScreensAsync("phone", ColorScheme.Light),
            InspectScreensAsync("landscape", ColorScheme.Light));
        var all = problems.SelectMany(variant => variant).ToList();
        Assert.True(all.Count == 0, string.Join(Environment.NewLine, all));
    }

    [Fact]
    public async Task Settings_saved_on_another_page_are_not_replaced_without_asking()
    {
        List<string> problems = [.. await SaveOnTwoPagesAsync("desktop", ColorScheme.Dark), .. await SaveOnTwoPagesAsync("phone", ColorScheme.Light)];
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    private async Task<List<string>> SaveOnTwoPagesAsync(string device, ColorScheme theme)
    {
        const string sonarrTag = "input[aria-label='Sonarr tag on add']";
        const string radarrTag = "input[aria-label='Radarr tag on add']";
        await using var browser = await LaunchAsync(device);
        await using var context = await NewContextAsync(browser, device, theme);
        var mine = await OpenSettingsAsync();
        var theirs = await OpenSettingsAsync();
        await theirs.Locator(radarrTag).FillAsync($"theirs-{device}");
        await SaveAsync(theirs);
        await Expect(theirs.GetByText("Settings saved")).ToBeVisibleAsync();

        await mine.Locator(sonarrTag).FillAsync($"mine-{device}");
        await SaveAsync(mine);
        var question = mine.GetByTestId("settings-conflict");
        await Expect(question).ToContainTextAsync("Radarr changed since this page loaded it");
        await Expect(mine.Locator(sonarrTag)).ToHaveValueAsync($"mine-{device}");
        var problems = new List<string>();
        await InspectAsync(mine, device, theme, "settings-conflict", problems);

        await question.GetByRole(AriaRole.Button, new() { Name = "Reload saved" }).ClickAsync();
        await Expect(question).ToBeHiddenAsync();
        await Expect(mine.Locator(radarrTag)).ToHaveValueAsync($"theirs-{device}");
        await Expect(mine.Locator(sonarrTag)).Not.ToHaveValueAsync($"mine-{device}");
        await Expect(mine.GetByRole(AriaRole.Button, new() { Name = "Save settings" })).ToBeFocusedAsync();

        await mine.Locator(sonarrTag).FillAsync($"mine-{device}");
        await SaveAsync(mine);
        await Expect(mine.GetByText("Settings saved")).ToBeVisibleAsync();
        await theirs.ReloadAsync();
        await Expect(theirs.Locator(sonarrTag)).ToHaveValueAsync($"mine-{device}");
        return problems;

        static Task SaveAsync(IPage page) => page.GetByRole(AriaRole.Button, new() { Name = "Save settings" }).ClickAsync();

        async Task<IPage> OpenSettingsAsync()
        {
            var page = await context.NewPageAsync();
            page.SetDefaultTimeout(30_000);
            await page.GotoAsync($"{application.BaseUrl}/settings");
            await page.Locator("input[aria-label='This device name']").WaitForAsync();
            return page;
        }
    }

    private Task<IBrowser> LaunchAsync(string device) => (device == "desktop" ? Playwright.Chromium : Playwright.Webkit).LaunchAsync();

    private static Task<IBrowserContext> NewContextAsync(IBrowser browser, string device, ColorScheme theme)
    {
        var phone = device != "desktop";
        var (width, height) = device switch { "phone" => (440, 956), "landscape" => (956, 440), _ => (1080, 1920) };
        return browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = width, Height = height },
            DeviceScaleFactor = phone ? 3 : 1,
            HasTouch = phone,
            ColorScheme = theme,
            ReducedMotion = ReducedMotion.Reduce
        });
    }

    private async Task<List<string>> InspectScreensAsync(string device, ColorScheme theme)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await using var browser = await LaunchAsync(device);
        await using var context = await NewContextAsync(browser, device, theme);
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(30_000);
        var problems = new List<string>();

        foreach (var (name, route) in new[] { ("all", ""), ("series", "series"), ("movies", "movies"), ("settings", "settings"), ("about", "about") })
        {
            await page.GotoAsync($"{application.BaseUrl}/{route}");
            // The device name field only exists once the page is live; before that the finished page is replaced by "Loading settings..." for a moment.
            await page.Locator(name is "settings" ? "input[aria-label='This device name']" : name is "about" ? "h1" : "[data-testid='premiere-card']")
                .First.WaitForAsync(new() { Timeout = 30_000 });
            // The test catalog only has short descriptions; a real one is longer than the three lines a card shows.
            await page.EvaluateAsync("document.querySelectorAll('.card-description').forEach((element, index) => { if (index % 2 === 0) element.textContent = 'A long description that needs more room than a card has. '.repeat(12); })");
            await InspectAsync(page, device, theme, name, problems);
        }

        await page.GotoAsync(application.BaseUrl);
        await page.Locator("[data-testid='premiere-card']").First.WaitForAsync(new() { Timeout = 30_000 });
        await page.GetByRole(AriaRole.Button, new() { Name = "More tools and actions" }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Use comfortable cards" })).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Textbox, new() { Name = "Preset name" }).FillAsync("Weekend films");
        await page.Keyboard.PressAsync("Enter");
        await Expect(page.Locator(".preset-apply")).ToContainTextAsync("Weekend films");
        // iOS sends a click for a tap on plain text only with a pointer cursor, and More closes on that click.
        if (device == "phone" && await page.EvaluateAsync<string>("getComputedStyle(document.querySelector('.page')).cursor") != "pointer")
            problems.Add($"{device} {theme}: a tap beside More would not close it on iOS");
        await InspectAsync(page, device, theme, "actions", problems);
        await page.Keyboard.PressAsync("Escape");
        await page.Locator(".filter-open-button").ClickAsync();
        await Expect(page.Locator("[data-testid='filter-pane']")).ToBeVisibleAsync();
        await InspectAsync(page, device, theme, "filters", problems);
        await page.GotoAsync($"{application.BaseUrl}/movies?q=no-such-title");
        await Expect(page.Locator(".empty-day")).ToContainTextAsync("No premieres with these filters.", new() { Timeout = 30_000 });
        await InspectAsync(page, device, theme, "nothing-found", problems);

        output.WriteLine($"{device} {theme}: {clock.ElapsedMilliseconds} ms.");
        return problems;
    }

    private static async Task InspectAsync(IPage page, string device, ColorScheme theme, string screen, List<string> problems)
    {
        var folder = Path.Combine(BrowserAppFixture.FindRepositoryRoot(), "artifacts", "screenshots");
        Directory.CreateDirectory(folder);
        await page.ScreenshotAsync(new() { Path = Path.Combine(folder, $"{device}-{theme.ToString().ToLowerInvariant()}-{screen}.png") });

        if (await page.EvaluateAsync<bool>("document.documentElement.scrollWidth > document.documentElement.clientWidth + 1"))
            problems.Add($"{device} {theme} {screen}: the page scrolls sideways.");
        // Text that is cut off must end at the content edge: an overflowing line stays visible inside the padding.
        var clipped = await page.EvaluateAsync<int>("""
            [...document.querySelectorAll('.card-description')].filter(element =>
                element.scrollHeight > element.clientHeight + 1 && parseFloat(getComputedStyle(element).paddingBottom) > 0).length
            """);
        if (clipped > 0) problems.Add($"{device} {theme} {screen}: {clipped} descriptions show part of a cut-off line.");
        // iOS zooms in when a tapped field has letters below 16 pixels.
        if (device != "desktop")
            problems.AddRange((await page.EvaluateAsync<string[]>(SmallFieldLetters)).Select(field => $"{device} {theme} {screen}: iOS would zoom in on {field}"));
        if (device == "phone" && screen is ("all" or "settings"))
            problems.AddRange((await page.EvaluateAsync<string[]>(SmallTouchTargets)).Select(target => $"{device} {theme} {screen}: too small to tap: {target}"));
        // Every card uses the same markup, so the scan covers the first ones only; all of them take four times as long.
        await page.EvaluateAsync("document.querySelectorAll('[data-testid=\"premiere-card\"]').forEach((card, index) => card.toggleAttribute('data-scan-skipped', index >= 6))");
        var axe = await page.RunAxe(new Deque.AxeCore.Commons.AxeRunContext { Exclude = [new("[data-scan-skipped]")] },
            new Deque.AxeCore.Commons.AxeRunOptions { ResultTypes = new HashSet<Deque.AxeCore.Commons.ResultType> { Deque.AxeCore.Commons.ResultType.Violations } });
        problems.AddRange(axe.Violations.Where(violation => violation.Impact is "critical" or "serious")
            .SelectMany(violation => violation.Nodes.Select(node => $"{device} {theme} {screen}: {violation.Id}: {node.Target} {node.Html}")));
    }
}

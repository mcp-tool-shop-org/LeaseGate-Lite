using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace LeaseGateLite.Tests;

public sealed class AccessibilityXamlTests
{
    private static readonly XNamespace MauiNs = "http://schemas.microsoft.com/dotnet/2021/maui";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2009/xaml";

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LeaseGateLite.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate LeaseGateLite.slnx repository root.");
    }

    private static string ReadRepoFile(params string[] segments)
    {
        var path = Path.Combine(new[] { FindRepoRoot() }.Concat(segments).ToArray());
        return File.ReadAllText(path);
    }

    private static XDocument LoadRepoXml(params string[] segments)
    {
        var path = Path.Combine(new[] { FindRepoRoot() }.Concat(segments).ToArray());
        return XDocument.Load(path);
    }

    private static string? GetAttributeValue(XElement element, string localName)
    {
        return element.Attributes().FirstOrDefault(a => a.Name.LocalName == localName)?.Value;
    }

    private static double RelativeLuminance(string hex)
    {
        var cleaned = hex.TrimStart('#');
        var r = int.Parse(cleaned[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
        var g = int.Parse(cleaned[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
        var b = int.Parse(cleaned[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;

        static double Linearize(double channel) =>
            channel <= 0.03928 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);

        return 0.2126 * Linearize(r) + 0.7152 * Linearize(g) + 0.0722 * Linearize(b);
    }

    private static double ContrastRatio(string hexA, string hexB)
    {
        var l1 = RelativeLuminance(hexA);
        var l2 = RelativeLuminance(hexB);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static string GetColorToken(XDocument colorsDoc, string key)
    {
        var elem = colorsDoc.Descendants(MauiNs + "Color")
            .Single(c => c.Attribute(XamlNs + "Key")?.Value == key);
        return elem.Value.Trim();
    }

    [Fact]
    public void MainPage_InteractiveControls_HaveSemanticDescriptions()
    {
        var doc = LoadRepoXml("src", "LeaseGateLite.App", "MainPage.xaml");

        var controlTypes = new[] { "Slider", "Switch", "Picker", "Editor" };
        foreach (var controlType in controlTypes)
        {
            var elements = doc.Descendants(MauiNs + controlType).ToList();
            Assert.NotEmpty(elements);
            foreach (var element in elements)
            {
                var name = element.Attribute(XamlNs + "Name")?.Value ?? "<unnamed>";
                var desc = GetAttributeValue(element, "SemanticProperties.Description");
                Assert.False(string.IsNullOrWhiteSpace(desc), $"{controlType} '{name}' is missing SemanticProperties.Description");
            }
        }

        var helpButtons = doc.Descendants(MauiNs + "Button")
            .Where(b => string.Equals(b.Attribute("Text")?.Value, "?", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(6, helpButtons.Count);
        foreach (var helpButton in helpButtons)
        {
            var desc = GetAttributeValue(helpButton, "SemanticProperties.Description");
            Assert.False(string.IsNullOrWhiteSpace(desc), "Inline '?' help button is missing SemanticProperties.Description");
            Assert.Equal("44", helpButton.Attribute("MinimumWidthRequest")?.Value);
            Assert.Equal("44", helpButton.Attribute("MinimumHeightRequest")?.Value);
        }
    }

    [Fact]
    public void MainPage_HeadingsStatusDotRangeBarsReflowAndOfflineDecisions_MeetAccessibilityContracts()
    {
        var doc = LoadRepoXml("src", "LeaseGateLite.App", "MainPage.xaml");

        var headings = doc.Descendants(MauiNs + "Label")
            .Select(l => GetAttributeValue(l, "SemanticProperties.HeadingLevel"))
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .ToList();
        Assert.Contains("Level1", headings);
        Assert.Contains("Level2", headings);
        Assert.Contains("Level3", headings);

        var statusDot = doc.Descendants(MauiNs + "BoxView")
            .Single(b => b.Attribute(XamlNs + "Name")?.Value == "StatusDot");
        Assert.False(string.IsNullOrWhiteSpace(GetAttributeValue(statusDot, "SemanticProperties.Description")));

        // StatusHeatLabel must NOT declare a static SemanticProperties.Description that masks its dynamic Text
        var statusHeatLabel = doc.Descendants(MauiNs + "Label")
            .Single(l => l.Attribute(XamlNs + "Name")?.Value == "StatusHeatLabel");
        Assert.Null(GetAttributeValue(statusHeatLabel, "SemanticProperties.Description"));

        // Offline decision buttons must initialize disabled with explicit accessible names
        foreach (var name in new[] { "Decision1Button", "Decision2Button", "Decision3Button" })
        {
            var button = doc.Descendants(MauiNs + "Button")
                .Single(b => b.Attribute(XamlNs + "Name")?.Value == name);
            Assert.Equal("False", button.Attribute("IsEnabled")?.Value);
            Assert.False(string.IsNullOrWhiteSpace(GetAttributeValue(button, "SemanticProperties.Description")));
        }

        // Header must use wrapping FlexLayout and RecentAppsPicker must not hardcode WidthRequest="320"
        var wrappingHeaders = doc.Descendants(MauiNs + "FlexLayout")
            .Where(f => string.Equals(f.Attribute("Wrap")?.Value, "Wrap", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(wrappingHeaders);

        var recentAppsPicker = doc.Descendants(MauiNs + "Picker")
            .Single(p => p.Attribute(XamlNs + "Name")?.Value == "RecentAppsPicker");
        Assert.NotEqual("320", recentAppsPicker.Attribute("WidthRequest")?.Value);

        // ChecklistPanel must be named for single-column narrow reflow
        var checklistPanel = doc.Descendants(MauiNs + "Border")
            .SingleOrDefault(b => b.Attribute(XamlNs + "Name")?.Value == "ChecklistPanel");
        Assert.NotNull(checklistPanel);

        // Multi-button and multi-switch rows must use wrapping FlexLayout (never clipping HorizontalStackLayout)
        var stickyBar = doc.Descendants(MauiNs + "Border")
            .SingleOrDefault(b => b.Attribute(XamlNs + "Name")?.Value == "StickyPendingBar");
        Assert.NotNull(stickyBar);
        Assert.Contains(stickyBar!.Descendants(MauiNs + "FlexLayout"), f => string.Equals(f.Attribute("Wrap")?.Value, "Wrap", StringComparison.Ordinal));

        var firstRunGoalGrid = doc.Descendants(MauiNs + "Grid")
            .SingleOrDefault(g => g.Attribute(XamlNs + "Name")?.Value == "FirstRunGoalGrid");
        Assert.NotNull(firstRunGoalGrid);
        var liveMetricsGrid = doc.Descendants(MauiNs + "Grid")
            .SingleOrDefault(g => g.Attribute(XamlNs + "Name")?.Value == "LiveMetricsGrid");
        Assert.NotNull(liveMetricsGrid);

        var clippingRows = doc.Descendants(MauiNs + "HorizontalStackLayout")
            .Where(h => h.Descendants(MauiNs + "Button").Count() > 1 || h.Descendants(MauiNs + "Switch").Any())
            .ToList();
        Assert.Empty(clippingRows);

        var lowOpacityRangeBars = doc.Descendants(MauiNs + "BoxView")
            .Where(b => b.Attribute("Opacity")?.Value is { } opacity && double.TryParse(opacity, CultureInfo.InvariantCulture, out var parsed) && parsed < 1.0)
            .ToList();
        Assert.Empty(lowOpacityRangeBars);

        var dismissButton = doc.Descendants(MauiNs + "Button")
            .SingleOrDefault(b => b.Attribute(XamlNs + "Name")?.Value == "ApplyToastDismissButton");
        Assert.NotNull(dismissButton);
        Assert.False(string.IsNullOrWhiteSpace(GetAttributeValue(dismissButton!, "SemanticProperties.Description")));
    }

    [Fact]
    public void StylesAndColors_DefineWcagFocusContrastSplitSwitchStatesAndTouchTargets()
    {
        var stylesDoc = LoadRepoXml("src", "LeaseGateLite.App", "Resources", "Styles", "Styles.xaml");
        var colorsDoc = LoadRepoXml("src", "LeaseGateLite.App", "Resources", "Styles", "Colors.xaml");
        var colorsText = ReadRepoFile("src", "LeaseGateLite.App", "Resources", "Styles", "Colors.xaml");

        var requiredTokens = new[]
        {
            "#1E7E4A", "#9A6700", "#C9302C", "#6E6E6E",
            "#3CB371", "#E8B100", "#F07167", "#B0B0B0",
            "#6B7785", "#8B98A8", "#767676", "#8A8A8A",
            "#512BD4", "#AC99EA", "#A3A3A3",
            "#1A56DB", "#93C5FD", "#E8F0FE", "#1E3A5F"
        };
        foreach (var token in requiredTokens)
        {
            Assert.Contains(token, colorsText, StringComparison.OrdinalIgnoreCase);
        }

        // Verify WCAG 2.2 SC 1.4.11 (>= 3:1) contrast for focus rings and Switch Off thumbs against all card surfaces
        var focusLight = GetColorToken(colorsDoc, "FocusRingLight");
        var focusDark = GetColorToken(colorsDoc, "FocusRingDark");
        var switchOffLight = GetColorToken(colorsDoc, "SwitchOffThumbLight");
        var switchOffDark = GetColorToken(colorsDoc, "SwitchOffThumbDark");

        foreach (var lightSurface in new[] { "#FFFFFF", "#F6F8FA", "#F3F8FF", "#F7F9FC" })
        {
            Assert.True(ContrastRatio(focusLight, lightSurface) >= 3.0, $"FocusRingLight contrast on {lightSurface} must be >= 3:1");
            Assert.True(ContrastRatio(switchOffLight, lightSurface) >= 3.0, $"SwitchOffThumbLight contrast on {lightSurface} must be >= 3:1");
        }

        foreach (var darkSurface in new[] { "#1F1F1F", "#1E1E1E", "#1E2630", "#23272E" })
        {
            Assert.True(ContrastRatio(focusDark, darkSurface) >= 3.0, $"FocusRingDark contrast on {darkSurface} must be >= 3:1");
            Assert.True(ContrastRatio(switchOffDark, darkSurface) >= 3.0, $"SwitchOffThumbDark contrast on {darkSurface} must be >= 3:1");
        }

        var requiredFocusedTypes = new[] { "Button", "CheckBox", "Editor", "Entry", "Picker", "RadioButton", "Slider", "Switch" };
        foreach (var targetType in requiredFocusedTypes)
        {
            var style = stylesDoc.Descendants(MauiNs + "Style")
                .FirstOrDefault(s => s.Attribute("TargetType")?.Value == targetType && s.Attribute(XamlNs + "Key") is null);
            Assert.NotNull(style);
            var hasFocused = style!.Descendants(MauiNs + "VisualState")
                .Any(vs => vs.Attribute(XamlNs + "Name")?.Value == "Focused");
            Assert.True(hasFocused, $"Style for '{targetType}' is missing a Focused VisualState.");
        }

        // Switch must split CommonStates (Focused) from ToggleStates (On/Off) so toggling preserves keyboard focus
        var switchStyle = stylesDoc.Descendants(MauiNs + "Style")
            .First(s => s.Attribute("TargetType")?.Value == "Switch" && s.Attribute(XamlNs + "Key") is null);
        var switchGroups = switchStyle.Descendants(MauiNs + "VisualStateGroup").ToList();
        Assert.True(switchGroups.Count >= 2, "Switch must declare separate VisualStateGroups for CommonStates and ToggleStates.");

        var commonGroup = switchGroups.Single(g => g.Attribute(XamlNs + "Name")?.Value == "CommonStates");
        var toggleGroup = switchGroups.Single(g => g.Attribute(XamlNs + "Name")?.Value == "ToggleStates");
        Assert.Contains(commonGroup.Elements(MauiNs + "VisualState"), vs => vs.Attribute(XamlNs + "Name")?.Value == "Focused");
        Assert.DoesNotContain(commonGroup.Elements(MauiNs + "VisualState"), vs => vs.Attribute(XamlNs + "Name")?.Value is "On" or "Off");
        Assert.Contains(toggleGroup.Elements(MauiNs + "VisualState"), vs => vs.Attribute(XamlNs + "Name")?.Value == "On");
        Assert.Contains(toggleGroup.Elements(MauiNs + "VisualState"), vs => vs.Attribute(XamlNs + "Name")?.Value == "Off");

        foreach (var targetType in new[] { "Slider", "Switch" })
        {
            var style = stylesDoc.Descendants(MauiNs + "Style")
                .First(s => s.Attribute("TargetType")?.Value == targetType && s.Attribute(XamlNs + "Key") is null);
            var hasMinHeight = style.Elements(MauiNs + "Setter")
                .Any(s => s.Attribute("Property")?.Value == "MinimumHeightRequest" && s.Attribute("Value")?.Value == "44");
            Assert.True(hasMinHeight, $"Style for '{targetType}' is missing MinimumHeightRequest='44'.");
        }
    }

    [Fact]
    public void DesktopApps_EnforceAccessibilityFocusSafetyPollingAndAuthContracts()
    {
        var mainPage = string.Join(
            Environment.NewLine,
            ReadRepoFile("src", "LeaseGateLite.App", "MainPage.xaml.cs"),
            ReadRepoFile("src", "LeaseGateLite.App", "MainPage.ConfigAndPresets.cs"),
            ReadRepoFile("src", "LeaseGateLite.App", "MainPage.DiagnosticsAndAudit.cs"));
        var mauiProgram = ReadRepoFile("src", "LeaseGateLite.App", "MauiProgram.cs");
        var appCsproj = ReadRepoFile("src", "LeaseGateLite.App", "LeaseGateLite.App.csproj");
        var daemonProgram = ReadRepoFile("src", "LeaseGateLite.Daemon", "Program.cs");
        var tray = ReadRepoFile("src", "LeaseGateLite.Tray", "TrayApplicationContext.cs");

        // Accessibility announcements & focus restoration
        Assert.Contains("IAccessibilityAnnouncer", mainPage, StringComparison.Ordinal);
        Assert.Contains("SetStatusAndAnnounce", mainPage, StringComparison.Ordinal);
        Assert.Contains("CardHighlightLight", mainPage, StringComparison.Ordinal);
        Assert.Contains("CardHighlightDark", mainPage, StringComparison.Ordinal);
        Assert.Contains("FindFirstInteractiveControl", mainPage, StringComparison.Ordinal);
        Assert.DoesNotContain("FirstRunCompleteChip.Focus()", mainPage, StringComparison.Ordinal);
        Assert.Contains("RestoreFocusBeforeHidingApplyToast()", mainPage, StringComparison.Ordinal);

        // Verify OnApplyClicked, OnApplyAppProfileClicked, and OnStartOnLoginToggled announce updates
        Assert.Contains("SetStatusAndAnnounce(ConfigStatusLabel", mainPage, StringComparison.Ordinal);
        Assert.Contains("SetStatusAndAnnounce(ProfilesStatusLabel", mainPage, StringComparison.Ordinal);
        Assert.Contains("SetStatusAndAnnounce(StartOnLoginStatusLabel", mainPage, StringComparison.Ordinal);

        // Narrow reflow stacks ChecklistPanel above ControlScroll below 1080 and reflows 3-card grids
        Assert.Contains("Grid.SetRow(ChecklistPanel, 0)", mainPage, StringComparison.Ordinal);
        Assert.Contains("Grid.SetRow(ControlScroll, 1)", mainPage, StringComparison.Ordinal);
        Assert.Contains("ReflowThreeCardGrid(FirstRunGoalGrid", mainPage, StringComparison.Ordinal);
        Assert.Contains("ReflowThreeCardGrid(LiveMetricsGrid", mainPage, StringComparison.Ordinal);

        // App csproj pins win-x64 RID so Dependabot lockfile updates match CI restore
        Assert.Contains("<RuntimeIdentifier Condition=\"'$(RuntimeIdentifier)' == ''\">win-x64</RuntimeIdentifier>", appCsproj, StringComparison.Ordinal);

        // Daemon Program.cs propagates CLI router exit codes
        Assert.Contains("return cliOutcome.ExitCode;", daemonProgram, StringComparison.Ordinal);

        // Tray reuses shared DaemonApiClient from LeaseGateLite.Contracts
        Assert.Contains("new DaemonApiClient(", tray, StringComparison.Ordinal);

        // Shared SingleFlightPoller, parallel startup fetch, non-blocking toast, safe custom preset & fixed audit marker
        Assert.Contains("SingleFlightPoller", mainPage, StringComparison.Ordinal);
        Assert.DoesNotContain("Dispatcher.StartTimer", mainPage, StringComparison.Ordinal);
        Assert.Contains("Task.WhenAll(", mainPage, StringComparison.Ordinal);
        Assert.Contains("_ = ShowApplyToastAsync(", mainPage, StringComparison.Ordinal);
        Assert.Contains("CustomPresetCodec.TryDeserialize", mainPage, StringComparison.Ordinal);
        Assert.Contains("AuditHarnessHelpers.HasExpectedEventMarkers", mainPage, StringComparison.Ordinal);
        Assert.DoesNotContain("diagnostics exported", mainPage, StringComparison.Ordinal);

        // Event stream cursor advancement ordering
        var advanceIdx = mainPage.IndexOf("AdvanceLastEventId(", mainPage.IndexOf("RunEventStreamLoopAsync", StringComparison.Ordinal), StringComparison.Ordinal);
        var invokeIdx = mainPage.IndexOf("MainThread.BeginInvokeOnMainThread(", mainPage.IndexOf("RunEventStreamLoopAsync", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.True(advanceIdx > 0 && invokeIdx > advanceIdx, "Event stream loop must advance cursor synchronously before MainThread.BeginInvokeOnMainThread.");
        Assert.Contains("sw.ElapsedMilliseconds < 100", mainPage, StringComparison.Ordinal);

        // MauiProgram registers focus visuals, uses DaemonAuthHandler, and has no empty catch blocks
        Assert.Contains("AddHttpMessageHandler<DaemonAuthHandler>", mauiProgram, StringComparison.Ordinal);
        Assert.Contains("HighContrastFocusVisual", mauiProgram, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"catch\s*\{\s*\}"), mauiProgram);

        // TrayApplicationContext attaches DaemonAuthHandler, guards async menu actions, uses SingleFlightPoller
        Assert.Contains("new DaemonAuthHandler(", tray, StringComparison.Ordinal);
        Assert.Contains("SingleFlightPoller", tray, StringComparison.Ordinal);
        Assert.Contains("RunMenuActionAsync", tray, StringComparison.Ordinal);
        Assert.Contains("TrayTextFormatter.FormatTooltip", tray, StringComparison.Ordinal);
        Assert.Contains("using var launched = Process.Start(", tray, StringComparison.Ordinal);
    }

    [Fact]
    public void SiteAndWorkflows_EnforceThemeUpgradeSiteCheckAndReleasePipeline()
    {
        var css = ReadRepoFile("site", "src", "styles", "starlight-custom.css");
        Assert.DoesNotMatch(new Regex(@"(?m)^:root\s*\{"), css);
        Assert.Contains(":root:not([data-theme='light'])", css, StringComparison.Ordinal);
        Assert.Contains(":root[data-theme='light']", css, StringComparison.Ordinal);
        Assert.Contains("#d1fae5", css, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("#047857", css, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("#064e3b", css, StringComparison.OrdinalIgnoreCase);

        var packageJson = ReadRepoFile("site", "package.json");
        Assert.Contains("\"@mcptoolshop/site-theme\": \"^2.4.2\"", packageJson, StringComparison.Ordinal);
        Assert.Contains("\"check\": \"astro check\"", packageJson, StringComparison.Ordinal);
        Assert.Contains("\"@astrojs/check\"", packageJson, StringComparison.Ordinal);
        Assert.Contains("\"typescript\"", packageJson, StringComparison.Ordinal);
        Assert.Contains("\"domutils\": \">=4.1.0\"", packageJson, StringComparison.Ordinal);
        Assert.Contains("\"postcss-selector-parser\": \">=7.1.8\"", packageJson, StringComparison.Ordinal);

        var indexAstro = ReadRepoFile("site", "src", "pages", "index.astro");
        Assert.Contains("Escape", indexAstro, StringComparison.Ordinal);
        Assert.Contains("header details[open]", indexAstro, StringComparison.Ordinal);
        Assert.Contains("a[href^=\"#\"]", indexAstro, StringComparison.Ordinal);

        var checklist = ReadRepoFile("USABILITY_CHECKLIST.md");
        Assert.Contains("WCAG 2.2 AA", checklist, StringComparison.Ordinal);

        var astroConfig = ReadRepoFile("site", "astro.config.mjs");
        Assert.Contains("Search: './src/components/Search.astro'", astroConfig, StringComparison.Ordinal);
        Assert.Contains("MarkdownContent: './src/components/MarkdownContent.astro'", astroConfig, StringComparison.Ordinal);
        Assert.Contains("site-search button[data-open-modal]", ReadRepoFile("site", "src", "components", "Search.astro"), StringComparison.Ordinal);
        Assert.Contains("wrapAccessibleTablesHtml", ReadRepoFile("site", "src", "components", "MarkdownContent.astro"), StringComparison.Ordinal);

        var ciYml = ReadRepoFile(".github", "workflows", "ci.yml");
        Assert.Contains("site-check:", ciYml, StringComparison.Ordinal);
        Assert.Contains("npm audit --audit-level=moderate", ciYml, StringComparison.Ordinal);
        Assert.Contains("npm run check", ciYml, StringComparison.Ordinal);
        Assert.Contains("npm run build", ciYml, StringComparison.Ordinal);
        Assert.Contains("(ci|pages)\\.yml", ciYml, StringComparison.Ordinal);
        Assert.Contains("$BASE...$CURRENT_SHA", ciYml, StringComparison.Ordinal);
        Assert.Contains("Build & Test (.NET ${{ matrix.dotnet-version }})", ciYml, StringComparison.Ordinal);
        Assert.Contains("LeaseGateLite.Tray.csproj", ciYml, StringComparison.Ordinal);
        Assert.Contains("LeaseGateLite.App.csproj", ciYml, StringComparison.Ordinal);
        Assert.Contains("check-nuget-vulnerabilities.ps1", ciYml, StringComparison.Ordinal);

        var pagesYml = ReadRepoFile(".github", "workflows", "pages.yml");
        Assert.Contains("cancel-in-progress: false", pagesYml, StringComparison.Ordinal);
        Assert.Contains("timeout-minutes:", pagesYml, StringComparison.Ordinal);
        Assert.Contains("cache: 'npm'", pagesYml, StringComparison.Ordinal);
        Assert.Contains("npm audit --audit-level=moderate", pagesYml, StringComparison.Ordinal);

        var releaseYml = ReadRepoFile(".github", "workflows", "release.yml");
        Assert.Contains("actions/attest-build-provenance@", releaseYml, StringComparison.Ordinal);
        Assert.Contains("dry_run:", releaseYml, StringComparison.Ordinal);
        Assert.Contains("--draft", releaseYml, StringComparison.Ordinal);
        Assert.Contains("--draft=false", releaseYml, StringComparison.Ordinal);
    }
}

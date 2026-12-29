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
    public void MainPage_HeadingsStatusDotRangeBarsAndToast_MeetAccessibilityContracts()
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

        var statusHeatLabel = doc.Descendants(MauiNs + "Label")
            .SingleOrDefault(l => l.Attribute(XamlNs + "Name")?.Value == "StatusHeatLabel");
        Assert.NotNull(statusHeatLabel);

        var lowOpacityRangeBars = doc.Descendants(MauiNs + "BoxView")
            .Where(b => b.Attribute("Opacity")?.Value is { } opacity && double.TryParse(opacity, out var parsed) && parsed < 1.0)
            .ToList();
        Assert.Empty(lowOpacityRangeBars);

        var dismissButton = doc.Descendants(MauiNs + "Button")
            .SingleOrDefault(b => b.Attribute(XamlNs + "Name")?.Value == "ApplyToastDismissButton");
        Assert.NotNull(dismissButton);
        Assert.False(string.IsNullOrWhiteSpace(GetAttributeValue(dismissButton!, "SemanticProperties.Description")));
    }

    [Fact]
    public void StylesAndColors_DefineContrastTokensFocusedStatesAndTouchTargets()
    {
        var stylesDoc = LoadRepoXml("src", "LeaseGateLite.App", "Resources", "Styles", "Styles.xaml");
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
    public void MainPageCodeBehind_AnnouncesTransitionsAdvancesCursorAndUsesThemeHighlights()
    {
        var code = ReadRepoFile("src", "LeaseGateLite.App", "MainPage.xaml.cs");

        Assert.Contains("IAccessibilityAnnouncer", code, StringComparison.Ordinal);
        Assert.Contains(".Announce(", code, StringComparison.Ordinal);
        Assert.Contains("CardHighlightLight", code, StringComparison.Ordinal);
        Assert.Contains("CardHighlightDark", code, StringComparison.Ordinal);
        Assert.Contains("FindFirstInteractiveControl", code, StringComparison.Ordinal);

        var advanceIdx = code.IndexOf("AdvanceLastEventId(", code.IndexOf("RunEventStreamLoopAsync", StringComparison.Ordinal), StringComparison.Ordinal);
        var invokeIdx = code.IndexOf("MainThread.BeginInvokeOnMainThread(", code.IndexOf("RunEventStreamLoopAsync", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.True(advanceIdx > 0 && invokeIdx > advanceIdx, "Event stream loop must advance cursor synchronously before MainThread.BeginInvokeOnMainThread.");
        Assert.Contains("sw.ElapsedMilliseconds < 100", code, StringComparison.Ordinal);
    }

    [Fact]
    public void SiteAndChecklist_EnforceLightDarkTokensDismissScriptUpgradeAndWcagSection()
    {
        var css = ReadRepoFile("site", "src", "styles", "starlight-custom.css");
        Assert.DoesNotMatch(new Regex(@"(?m)^:root\s*\{"), css);
        Assert.Contains(":root:not([data-theme='light'])", css, StringComparison.Ordinal);
        Assert.Contains(":root[data-theme='light']", css, StringComparison.Ordinal);
        Assert.Contains("#d1fae5", css, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("#047857", css, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("#064e3b", css, StringComparison.OrdinalIgnoreCase);

        var packageJson = ReadRepoFile("site", "package.json");
        Assert.Contains("\"@mcptoolshop/site-theme\": \"^2.4.1\"", packageJson, StringComparison.Ordinal);
        Assert.Contains("\"domutils\": \">=4.1.0\"", packageJson, StringComparison.Ordinal);
        Assert.Contains("\"postcss-selector-parser\": \">=7.1.8\"", packageJson, StringComparison.Ordinal);

        var indexAstro = ReadRepoFile("site", "src", "pages", "index.astro");
        Assert.Contains("Escape", indexAstro, StringComparison.Ordinal);
        Assert.Contains("header details[open]", indexAstro, StringComparison.Ordinal);
        Assert.Contains("a[href^=\"#\"]", indexAstro, StringComparison.Ordinal);

        var checklist = ReadRepoFile("USABILITY_CHECKLIST.md");
        Assert.Contains("WCAG 2.2 AA", checklist, StringComparison.Ordinal);

        var ciYml = ReadRepoFile(".github", "workflows", "ci.yml");
        Assert.Contains("npm audit --audit-level=moderate --prefix site", ciYml, StringComparison.Ordinal);
        Assert.Contains("Build & Test (.NET ${{ matrix.dotnet-version }})", ciYml, StringComparison.Ordinal);
    }
}

using System.Reflection;
using OnlyWinget.Application.System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace OnlyWinget.Tests;

public sealed class TextResourcesTests
{
    [Fact]
    public void WinUiControlStrokeColorOverride_PreservesTheNativeColorType()
    {
        // WinUI consumes this key as a Color in control border gradient stops, including on theme changes.
        // A SolidColorBrush under the same key passes compilation but violates that runtime contract.
        var resources = XDocument.Load(Path.Combine(RepositoryRoot(), "src", "OnlyWinget", "App.xaml"));
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var overrides = resources.Descendants()
            .Where(element => (string?)element.Attribute(xaml + "Key") == "ControlStrokeColorDefault")
            .ToArray();

        Assert.NotEmpty(overrides);
        Assert.All(overrides, resource =>
        {
            Assert.Equal(presentation + "Color", resource.Name);
            Assert.Matches("^#[0-9A-Fa-f]{6}([0-9A-Fa-f]{2})?$", resource.Value.Trim());
        });
    }

    [Fact]
    public void StylesLookedUpFromCode_ExistInTheResources()
    {
        // PresentationValues.GetStyle throws on a missing key, and only when the page is shown.
        var uiDirectory = Path.Combine(RepositoryRoot(), "src", "OnlyWinget");
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var defined = Directory.EnumerateFiles(uiDirectory, "*.xaml", SearchOption.AllDirectories)
            .SelectMany(path => XDocument.Load(path).Descendants().Select(element => (string?)element.Attribute(xaml + "Key")))
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        var used = Directory.EnumerateFiles(uiDirectory, "*.cs", SearchOption.AllDirectories)
            .SelectMany(path => Regex.Matches(File.ReadAllText(path), "\"([A-Z][A-Za-z]+Style)\"").Select(match => match.Groups[1].Value))
            // Composed from a severity in PresentationValues and StatusBadgeControl.
            .Concat(new[] { "Success", "Caution", "Critical", "Attention" }.SelectMany(name => new[] { $"{name}StripStyle", $"{name}CaptionTextBlockStyle" }))
            .Concat(new[] { "Critical", "Attention", "Secondary" }.SelectMany(name => new[] { $"{name}BadgeStyle", $"{name}CaptionTextBlockStyle", $"{name}IconStyle" }))
            .Distinct().ToArray();

        Assert.Contains("CautionIconStyle", used);
        Assert.DoesNotContain(used, key => !defined.Contains(key));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("it")]
    public void LiteralUiResourceKeys_ResolveInBothLanguages(string language)
    {
        var root = RepositoryRoot();
        var uiDirectory = Path.Combine(root, "src", "OnlyWinget");
        var keys = Directory.EnumerateFiles(uiDirectory, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetExtension(path) is ".cs" or ".xaml")
            .SelectMany(path => Regex.Matches(File.ReadAllText(path), "TextResources\\.Get\\(\"([^\"\\r\\n]+)\"\\)|Localize Key=([^},]+)")
                .Select(match => match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value))
            .Distinct().ToArray();
        Assert.NotEmpty(keys);
        var originalCulture = TextResources.OverrideCulture;
        try
        {
            TextResources.OverrideCulture = CultureInfo.GetCultureInfo(language);
            foreach (var key in keys)
            {
                var translation = TextResources.Get(key);
                Assert.False(string.IsNullOrWhiteSpace(translation), $"Empty {language} translation: {key}");
                Assert.NotEqual(key, translation);
            }
            foreach (var level in Enum.GetValues<AppLogLevel>())
            {
                var key = $"Logs_Level_{level}";
                Assert.NotEqual(key, TextResources.Get(key));
            }
            foreach (var status in Enum.GetValues<PcNetworkStatus>())
            {
                var key = $"Dashboard_Network_{status}";
                Assert.NotEqual(key, TextResources.Get(key));
            }
            Assert.Contains("42", string.Format(TextResources.Get("Logs_Count"), 42));

            var sampleMetrics = new PcMetrics(12.5, 50.0, 8.0, 16.0, 40.0, 120.5, 200.0, new TimeSpan(2, 3, 4, 5), "Windows 11", PcNetworkStatus.ConnectedWifi);
            var diskFormatted = TextResources.FormatDisk(sampleMetrics);
            var uptimeFormatted = TextResources.FormatUptime(sampleMetrics.Uptime);
            var networkFormatted = TextResources.FormatNetworkStatus(sampleMetrics.NetworkStatus);
            if (language == "it")
            {
                Assert.Contains("GB liberi", diskFormatted);
                Assert.Equal("2g 3h 4m", uptimeFormatted);
                Assert.Equal("Connesso (Wi-Fi)", networkFormatted);
            }
            else
            {
                Assert.Contains("GB free", diskFormatted);
                Assert.Equal("2d 3h 4m", uptimeFormatted);
                Assert.Equal("Connected (Wi-Fi)", networkFormatted);
            }
        }
        finally { TextResources.OverrideCulture = originalCulture; }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("it")]
    public void TablesAndLists_HaveDistinctAccessibleNames(string language)
    {
        var uiDirectory = Path.Combine(RepositoryRoot(), "src", "OnlyWinget");
        var controls = Directory.EnumerateFiles(uiDirectory, "*.xaml", SearchOption.AllDirectories)
            .SelectMany(path => XDocument.Load(path).Descendants())
            .Where(element => element.Name.LocalName == "OnlyWingetTable"
                || (string?)element.Attribute("AutomationProperties.AutomationId") is "ActivityList" or "SourceList" or "PresetSelector")
            .ToArray();
        var originalCulture = TextResources.OverrideCulture;
        try
        {
            TextResources.OverrideCulture = CultureInfo.GetCultureInfo(language);
            var names = controls.Select(element =>
            {
                var match = Regex.Match((string?)element.Attribute("AutomationProperties.Name") ?? string.Empty, "Localize Key=([^},]+)");
                Assert.True(match.Success, $"No localized name: {element.Attribute("AutomationProperties.AutomationId")?.Value}");
                return TextResources.Get(match.Groups[1].Value);
            }).ToArray();

            Assert.Equal(8, names.Length);
            Assert.Distinct(names);
            foreach (var key in new[] { "Table_SelectRow", "Table_ResizeColumn", "Preset_PackageSelectionLabel" })
            {
                Assert.Contains("{0}", TextResources.Get(key));
            }
        }
        finally { TextResources.OverrideCulture = originalCulture; }
    }

    [Theory]
    [InlineData("en", "included", "every|all")]
    [InlineData("it", "inclusi", "tutti|ogni")]
    public void PresetUninstallTexts_MentionOnlyTheIncludedPackages(string language, string included, string everything)
    {
        var originalCulture = TextResources.OverrideCulture;
        try
        {
            TextResources.OverrideCulture = CultureInfo.GetCultureInfo(language);
            foreach (var key in new[] { "Dialog_UninstallPreset_Message", "Tooltip_Preset_Uninstall" })
            {
                Assert.Contains(included, TextResources.Get(key));
                Assert.DoesNotMatch($@"(?i)\b({everything})\b", TextResources.Get(key));
            }
        }
        finally { TextResources.OverrideCulture = originalCulture; }
    }

    [Fact]
    public void MaintainedDictionaries_HaveMatchingKeysAndValidFormats()
    {
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "OnlyWinget", "TextResources.cs"));
        var keys = Regex.Matches(source, "\\[\"([^\"]+)\"\\]\\s*=")
            .Select(match => match.Groups[1].Value).GroupBy(key => key).ToArray();
        Assert.All(keys, group => Assert.Equal(2, group.Count()));
        var originalCulture = TextResources.OverrideCulture;
        try
        {
            foreach (var language in new[] { "en", "it" })
            {
                TextResources.OverrideCulture = CultureInfo.GetCultureInfo(language);
                foreach (var key in keys)
                {
                    var translated = TextResources.Get(key.Key);
                    Assert.NotNull(CompositeFormat.Parse(translated));
                }
            }
        }
        finally { TextResources.OverrideCulture = originalCulture; }
    }

    private static string RepositoryRoot()
    {
        var configured = typeof(TextResourcesTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "RepositoryRoot")?.Value;
        if (configured is not null && File.Exists(Path.Combine(configured, "OnlyWinget.sln"))) return configured;

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OnlyWinget.sln"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository sources are required for resource verification.");
    }
}

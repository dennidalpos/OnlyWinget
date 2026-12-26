using System.Reflection;
using OnlyWinget.Application.Presentation;
using OnlyWinget.Application.System;
using OnlyWinget.Application.Winget;
using OnlyWinget.Presentation;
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
    [InlineData("en", "Failed: 2 (A.App, B.App) · Interrupted: 1 (C.App) · Not started: 3 · Succeeded: 4 · Skipped (already installed): 5")]
    [InlineData("it", "Non riusciti: 2 (A.App, B.App) · Interrotti: 1 (C.App) · Non avviati: 3 · Riusciti: 4 · Saltati (già installati): 5")]
    public void OperationSummary_StartsWithWhatNeedsAttention(string language, string expected)
    {
        var originalCulture = TextResources.OverrideCulture;
        try
        {
            TextResources.OverrideCulture = CultureInfo.GetCultureInfo(language);
            Assert.Equal(expected, OperationProgressFormatter.FormatSummary(
                new OperationSummary(4, 5, ["A.App", "B.App"], ["C.App"], 3), TextResources.Get));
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

    [Fact]
    public void ApplicationTexts_ExistInBothLanguagesWithTheSamePlaceholders()
    {
        var calls = SourceFiles("OnlyWinget.Application")
            .SelectMany(source => Regex.Matches(source, """(?:UserText|Localize)\(\s*"(?<key>\w+)",\s*(?:"(?<text>(?:[^"\\]|\\.)*)")?""")).ToArray();
        Assert.True(calls.Length > 150, $"Only {calls.Length} texts found.");

        var resources = ResourcesByLanguage(calls.Select(call => call.Groups["key"].Value));
        foreach (var call in calls)
        {
            var key = call.Groups["key"].Value;
            Assert.All(resources, texts => Assert.NotEqual(key, texts[key]));
            if (call.Groups["text"].Success)
            {
                Assert.Equal(Placeholders(call.Groups["text"].Value), Placeholders(resources[0][key]));
            }
        }
    }

    [Fact]
    public void ApplicationErrorsAndActivity_HaveNoFixedText()
    {
        // Errors, activity titles and messages, and the texts passed to the guarded operations on a line of their own.
        var fixedTexts = SourceFiles(Path.Combine("OnlyWinget.Application", "App"))
            .Select(source => Regex.Replace(source, """UserText\("\w+",\s*"[^"]+["]""", "UserText("))
            .SelectMany(source => Regex.Matches(source,
                """(?:Exception|Failure|Fail)\(\$?"[^"]+"|ActivitySeverity\.\w+,\s*\$?"[^"]+"|^ +(?:\}, )?\$?"[A-Z][a-z]+ [^"]+"[,)]""", RegexOptions.Multiline))
            .Select(match => match.Value.Trim())
            // The output of a skipped package: the logs keep it, the activity shows it translated.
            .Where(text => !text.StartsWith("$\"Package is already", StringComparison.Ordinal))
            .ToArray();
        Assert.Empty(fixedTexts);
    }

    [Fact]
    public void Dictionaries_UseTheSamePlaceholdersInBothLanguages()
    {
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "OnlyWinget", "TextResources.cs"));
        var keys = Regex.Matches(source, "\\[\"([^\"]+)\"\\]\\s*=").Select(match => match.Groups[1].Value).ToArray();
        var resources = ResourcesByLanguage(keys);
        Assert.All(keys, key => Assert.Equal(Placeholders(resources[0][key]), Placeholders(resources[1][key])));
    }

    [Fact]
    public void Xaml_HasNoFixedTextForTheUser()
    {
        // The product name, a separator, the names of the languages in their own language and plain digits.
        string[] allowed = ["OnlyWinget", "·", "English", "Italiano", "0", "1", "2", "3"];
        string[] attributes = ["Text", "Content", "Header", "Title", "Subtitle", "Message", "Label", "PlaceholderText", "Description",
            "OnContent", "OffContent", "PrimaryButtonText", "SecondaryButtonText", "CloseButtonText", "ToolTipService.ToolTip",
            "AutomationProperties.Name", "AutomationProperties.HelpText"];
        var fixedTexts = Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", "OnlyWinget"), "*.xaml", SearchOption.AllDirectories)
            .SelectMany(path => XDocument.Load(path).Descendants().Attributes()
                .Where(attribute => attributes.Contains(attribute.Name.LocalName) && attribute.Value.Length > 0 && !attribute.Value.StartsWith('{'))
                .Where(attribute => !allowed.Contains(attribute.Value))
                .Select(attribute => $"{Path.GetFileName(path)}: {attribute}"))
            .ToArray();
        Assert.Empty(fixedTexts);
    }

    [Theory]
    [InlineData(null, "it-CH", "it-CH")]
    [InlineData("it", "it-CH", "it-CH")]
    [InlineData("en", "en-GB", "en-GB")]
    [InlineData("it", "en-US", "it")]
    [InlineData("en", "it-IT", "en")]
    public void FormatCulture_FollowsTheChosenLanguage(string? language, string windows, string expected) =>
        WithCulture(language, windows, () => Assert.Equal(expected, TextResources.FormatCulture.Name));

    [Theory]
    [InlineData("it", "en-US", "8,5 GB / 16,0 GB (53%)")]
    [InlineData("en", "it-IT", "8.5 GB / 16.0 GB (53%)")]
    public void Metrics_UseTheDecimalSeparatorOfTheChosenLanguage(string language, string windows, string expected)
    {
        var metrics = new PcMetrics(12.5, 53.0, 8.5, 16.0, 40.0, 120.5, 200.0, TimeSpan.FromHours(1), "Windows 11", PcNetworkStatus.Connected);
        WithCulture(language, windows, () => Assert.Equal(expected, TextResources.FormatRam(metrics)));
    }

    [Theory]
    [InlineData("winget is not available on PATH.", "winget non è disponibile nel PATH.")]
    [InlineData("Installation failed: The operation timed out. (0x80240021)", "Installazione non riuscita: Il tempo per l’operazione è scaduto. (0x80240021)")]
    [InlineData("Uninstallation ended with result code 1.", "Disinstallazione terminata con codice risultato 1.")]
    [InlineData("Package is already present as Google.Chrome.EXE (Installed: 1.2).", "Il pacchetto è già presente come Google.Chrome.EXE (installata: 1.2).")]
    [InlineData("Unable to check installed package 'Git.Git' (0x8A15000F): winget failed.", "Impossibile controllare il pacchetto installato 'Git.Git' (0x8A15000F): winget non è riuscito.")]
    [InlineData("Windows Update timed out; cancellation was requested and the worker exited. Some updates were already processed; check Windows Update before retrying.",
        "Il tempo per Windows Update è scaduto; l’annullamento è stato richiesto e il processo di lavoro è terminato. Alcuni aggiornamenti sono già stati elaborati; controlla Windows Update prima di riprovare.")]
    [InlineData("Windows Update Agent could not clean up the native job. Its state is uncertain. Check Windows Update before retrying.",
        "Windows Update Agent non è riuscito a rilasciare l’operazione nativa. Lo stato è incerto. Controlla Windows Update prima di riprovare.")]
    [InlineData("Package id is required. (Parameter 'id')", "L’ID del pacchetto è obbligatorio. (Parametro 'id')")]
    [InlineData("Process execution timed out after 1800 seconds: winget", "Tempo scaduto per il processo dopo 1800 secondi: winget")]
    [InlineData("No applicable upgrade for {0} $1", "No applicable upgrade for {0} $1")]
    public void ServiceMessages_AreTranslatedAndKeepTheirDetails(string english, string italian)
    {
        WithCulture("it", "it-IT", () => Assert.Equal(italian, TextResources.TranslateMessage(english)));
        WithCulture("en", "it-IT", () => Assert.Equal(english, TextResources.TranslateMessage(english)));
    }

    [Fact]
    public void ServiceMessages_AreAllTranslated()
    {
        // These reach the logs or a developer only: OnlyWingetApplication shows its own text instead.
        string[] notShown = ["must specify a fully qualified directory path", "Unsupported source preferences schema", "Source preferences '",
            "The workspace changed in another instance."];
        const string literal = """\$?"(?<text>[A-Za-z](?:[^"\\]|\\.)* (?:[^"\\]|\\.)*)";?""";
        var messages = new[] { "OnlyWinget.Domain", "OnlyWinget.Application", "OnlyWinget.Infrastructure" }
            .SelectMany(SourceFiles)
            .SelectMany(source => Regex.Matches(source, $"(?:(?:Exception|WindowsUpdateError|Uncertain|InvalidOutput)\\(\\s*|ClassifiedWingetError\\(WingetErrorKind\\.\\w+, |WindowsUpdateInstallResult\\([^\"]*\"4\", |throw |error = |\\)\\] = ){literal}")
                // The messages of the PowerShell script are between single quotes.
                .Concat(Regex.Matches(source, @"(?:throw|error =|\$message \+=) '(?<text>[^']+)'")))
            .Select(match => match.Groups["text"].Value)
            .Where(text => !notShown.Any(text.StartsWith) && !text.Contains(notShown[0]))
            .Distinct().ToArray();
        Assert.True(messages.Length > 80, $"Only {messages.Length} messages found.");

        WithCulture("it", "it-IT", () => Assert.All(messages, message =>
        {
            var sample = Regex.Replace(message, @"\{action\}", "abort");
            sample = Regex.Replace(sample, @"\{[^}]*\}", "42");
            Assert.DoesNotMatch(@"(?i)\b(the|is|was|were|did|could|not|before|for|required|returned|failed)\b", TextResources.TranslateMessage(sample));
        }));
    }

    [Fact]
    public void MissingCapability_StaysUnavailableAndIsTranslated()
    {
        const string message = "winget is not available on PATH.";
        WithCulture("it", "it-IT", () =>
        {
            var state = FeatureState.Problem(message, isAvailable: false, message);
            Assert.Equal(FeatureStateKind.Unavailable, state?.Kind);
            Assert.Equal("winget non è disponibile nel PATH.", state?.Message);
            Assert.Equal("Impossibile caricare.", FeatureState.Problem("Impossibile caricare.", isAvailable: false, message)?.Message);
        });
    }

    private static void WithCulture(string? language, string windows, Action check)
    {
        var (originalOverride, originalCulture) = (TextResources.OverrideCulture, CultureInfo.CurrentCulture);
        try
        {
            TextResources.OverrideCulture = language is null ? null : CultureInfo.GetCultureInfo(language);
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(windows);
            check();
        }
        finally { (TextResources.OverrideCulture, CultureInfo.CurrentCulture) = (originalOverride, originalCulture); }
    }

    /// <summary>English first, then Italian.</summary>
    private static Dictionary<string, string>[] ResourcesByLanguage(IEnumerable<string> keys)
    {
        var distinct = keys.Distinct().ToArray();
        return new[] { "en", "it" }.Select(language =>
        {
            var texts = new Dictionary<string, string>();
            WithCulture(language, "it-IT", () => { foreach (var key in distinct) texts[key] = TextResources.Get(key); });
            return texts;
        }).ToArray();
    }

    private static string[] Placeholders(string text) =>
        Regex.Matches(text, @"\{\d[^}]*\}").Select(match => match.Value).Distinct().Order(StringComparer.Ordinal).ToArray();

    private static IEnumerable<string> SourceFiles(string folder) =>
        Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", folder), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Select(File.ReadAllText);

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

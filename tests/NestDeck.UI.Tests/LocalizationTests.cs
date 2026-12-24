using System.Collections;
using System.Globalization;
using System.Resources;
using System.Security;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Resources;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class LocalizationTests
{
    private CultureInfo _originalCulture = null!;

    [TestInitialize]
    public void Initialize()
    {
        _originalCulture = Strings.Culture;
    }

    [TestCleanup]
    public void Cleanup()
    {
        Strings.UseCulture(_originalCulture);
    }

    [DataTestMethod]
    [DataRow("zh-CN", "zh-Hans")]
    [DataRow("zh-TW", "zh-Hans")]
    [DataRow("zh-Hant-TW", "zh-Hans")]
    [DataRow("ZH_tw.UTF-8@legacy", "zh-Hans")]
    [DataRow("zh_CN.UTF-8", "zh-Hans")]
    [DataRow("en-GB", "en")]
    [DataRow("en-US", "en")]
    [DataRow("en_GB.UTF-8", "en")]
    [DataRow("fr-FR", "en")]
    [DataRow("de-DE", "en")]
    [DataRow("C.UTF-8", "en")]
    [DataRow("not-a-culture", "en")]
    [DataRow("", "en")]
    [DataRow(" \t ", "en")]
    [DataRow(null, "en")]
    public void ResolveSystemCulture_MapsSupportedAndFallbackLanguages(
        string? systemLanguage,
        string expectedCulture)
    {
        var culture = Localization.ResolveSystemCulture(systemLanguage);

        Assert.AreEqual(expectedCulture, culture.Name);
    }

    [DataTestMethod]
    [DataRow("en", "en")]
    [DataRow("zh-Hans", "zh-Hans")]
    public void ApplyPreference_FixedLanguageDoesNotReadSystemLanguage(
        string uiLanguage,
        string expectedCulture)
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));
        var systemLanguageRead = false;

        Localization.ApplyPreference(uiLanguage, () =>
        {
            systemLanguageRead = true;
            return "en-US";
        });

        Assert.AreEqual(expectedCulture, Strings.Culture.Name);
        Assert.IsFalse(systemLanguageRead);
    }

    [TestMethod]
    public void ApplyPreference_SystemLanguageReadsOnce()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        var readCount = 0;

        Localization.ApplyPreference("system", () =>
        {
            readCount++;
            return "zh-CN";
        });

        Assert.AreEqual(1, readCount);
        Assert.AreEqual("zh-Hans", Strings.Culture.Name);
    }

    [DataTestMethod]
    [DataRow(null)]
    [DataRow("EN")]
    [DataRow("zh-hans")]
    [DataRow("fr-FR")]
    public void ApplyPreference_UnsupportedLanguageIsRejected(
        string? uiLanguage)
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));

        Assert.ThrowsExactly<ArgumentException>(
            () => Localization.ApplyPreference(uiLanguage, () => "en-US"));

        Assert.AreEqual("zh-Hans", Strings.Culture.Name);
    }

    [TestMethod]
    public void ApplyPreference_SystemLanguageSecurityFailure_UsesEnglish()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));

        Localization.ApplyPreference(
            "system",
            () => throw new SecurityException("Unavailable"));

        Assert.AreEqual("en", Strings.Culture.Name);
    }

    [TestMethod]
    public void ApplyPreference_UnexpectedSystemLanguageFailure_Propagates()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));

        Assert.ThrowsExactly<InvalidOperationException>(
            () => Localization.ApplyPreference(
                "system",
                () => throw new InvalidOperationException("Unavailable")));

        Assert.AreEqual("zh-Hans", Strings.Culture.Name);
    }

    [TestMethod]
    public void UseCulture_NotifiesLocalizedBindingsAndViewModels()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        var text = LocalizedText.For("NavHosts");
        var viewModel = new LocalizedProbeViewModel();
        var textNotifications = 0;
        var viewModelNotifications = 0;
        text.PropertyChanged += (_, _) => textNotifications++;
        viewModel.PropertyChanged += (_, _) => viewModelNotifications++;

        Strings.UseCulture(CultureInfo.GetCultureInfo("zh-Hans"));

        Assert.AreEqual(
            Strings.Get(
                "NavHosts",
                CultureInfo.GetCultureInfo("zh-Hans")),
            text.Value);
        Assert.AreEqual(
            Strings.Get(
                "NavHosts",
                CultureInfo.GetCultureInfo("zh-Hans")),
            viewModel.Value);
        Assert.IsGreaterThan(0, textNotifications);
        Assert.IsGreaterThan(0, viewModelNotifications);
    }

    [TestMethod]
    public void ReadLinuxSystemLanguage_UsesLcAllFirstWithoutNormalizing()
    {
        var requestedVariables = new List<string>();

        var language = Localization.ReadLinuxSystemLanguage(name =>
        {
            requestedVariables.Add(name);
            return "  zh_TW.UTF-8@legacy  ";
        });

        Assert.AreEqual("  zh_TW.UTF-8@legacy  ", language);
        CollectionAssert.AreEqual(new[] { "LC_ALL" }, requestedVariables);
    }

    [TestMethod]
    public void ReadLinuxSystemLanguage_SkipsBlankLcAllAndUsesLcMessages()
    {
        var requestedVariables = new List<string>();

        var language = Localization.ReadLinuxSystemLanguage(name =>
        {
            requestedVariables.Add(name);
            return name switch
            {
                "LC_ALL" => " ",
                "LC_MESSAGES" => "en_GB.UTF-8",
                "LANG" => "fr_FR.UTF-8",
                _ => null
            };
        });

        Assert.AreEqual("en_GB.UTF-8", language);
        CollectionAssert.AreEqual(
            new[] { "LC_ALL", "LC_MESSAGES" },
            requestedVariables);
    }

    [TestMethod]
    public void ReadLinuxSystemLanguage_FallsBackToLang()
    {
        var requestedVariables = new List<string>();

        var language = Localization.ReadLinuxSystemLanguage(name =>
        {
            requestedVariables.Add(name);
            return name switch
            {
                "LC_ALL" => "",
                "LC_MESSAGES" => "\t",
                "LANG" => "zh_CN.UTF-8",
                _ => null
            };
        });

        Assert.AreEqual("zh_CN.UTF-8", language);
        CollectionAssert.AreEqual(
            new[] { "LC_ALL", "LC_MESSAGES", "LANG" },
            requestedVariables);
    }

    [TestMethod]
    public void ReadLinuxSystemLanguage_ReturnsNullWhenAllValuesAreUnavailable()
    {
        var requestedVariables = new List<string>();

        var language = Localization.ReadLinuxSystemLanguage(name =>
        {
            requestedVariables.Add(name);
            return name == "LC_ALL" ? " " : null;
        });

        Assert.IsNull(language);
        CollectionAssert.AreEqual(
            new[] { "LC_ALL", "LC_MESSAGES", "LANG" },
            requestedVariables);
    }

    [TestMethod]
    public void ResourceSets_HaveMatchingExplicitKeysValuesAndFormatIndexes()
    {
        var manager = new ResourceManager(typeof(Strings));
        using var englishSet = manager.GetResourceSet(
            CultureInfo.InvariantCulture,
            createIfNotExists: true,
            tryParents: false);
        using var chineseSet = manager.GetResourceSet(
            CultureInfo.GetCultureInfo("zh-Hans"),
            createIfNotExists: true,
            tryParents: false);
        var english = ReadResourceSet(englishSet, "invariant");
        var chinese = ReadResourceSet(chineseSet, "zh-Hans");

        CollectionAssert.AreEquivalent(
            english.Keys.ToArray(),
            chinese.Keys.ToArray(),
            "Explicit English and zh-Hans resource keys differ.");
        Assert.IsTrue(
            english.Any(pair => !string.Equals(
                pair.Value,
                chinese[pair.Key],
                StringComparison.Ordinal)),
            "The loaded zh-Hans resource set contains no translated values. " +
            "Parent fallback may be hiding missing translations.");

        foreach (var (key, englishValue) in english)
        {
            AssertResourceText(key, englishValue, "English");
            Assert.IsTrue(
                chinese.ContainsKey(key),
                $"zh-Hans resource '{key}' is missing.");
            var chineseValue = chinese[key];
            AssertResourceText(key, chineseValue, "zh-Hans");

            var englishFormat = CompositeFormat.Parse(englishValue);
            var chineseFormat = CompositeFormat.Parse(chineseValue);
            var englishIndexes = GetParameterIndexes(englishFormat);
            var chineseIndexes = GetParameterIndexes(chineseFormat);

            CollectionAssert.AreEquivalent(
                englishIndexes,
                chineseIndexes,
                $"Placeholder indexes differ for resource '{key}'.");
        }
    }

    private static Dictionary<string, string> ReadResourceSet(
        ResourceSet? resourceSet,
        string cultureName)
    {
        Assert.IsNotNull(
            resourceSet,
            $"No explicit resource set was loaded for '{cultureName}'.");

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in resourceSet!)
        {
            Assert.IsInstanceOfType<string>(
                entry.Key,
                $"Resource key in '{cultureName}' is not a string.");
            Assert.IsInstanceOfType<string>(
                entry.Value,
                $"Resource value in '{cultureName}' is not a string.");

            var key = (string)entry.Key;
            Assert.IsFalse(
                string.IsNullOrWhiteSpace(key),
                $"Resource key in '{cultureName}' is empty.");
            Assert.IsTrue(
                values.TryAdd(key, (string)entry.Value),
                $"Resource key '{key}' is duplicated in '{cultureName}'.");
        }

        Assert.IsTrue(
            values.Count > 0,
            $"Explicit resource set '{cultureName}' is empty.");
        return values;
    }

    private static void AssertResourceText(
        string key,
        string value,
        string cultureName)
    {
        Assert.IsFalse(
            string.IsNullOrWhiteSpace(value),
            $"{cultureName} resource '{key}' is empty.");
        Assert.IsFalse(
            value.Contains('\u00B7'),
            $"{cultureName} resource '{key}' contains U+00B7.");
        Assert.IsFalse(
            value.Contains('\uFF1A'),
            $"{cultureName} resource '{key}' contains U+FF1A.");
    }

    private static int[] GetParameterIndexes(CompositeFormat format)
    {
        var indexes = new SortedSet<int>();
        var arguments = Enumerable
            .Range(0, format.MinimumArgumentCount)
            .Select(index => (object)new IndexProbe(index))
            .ToArray();
        _ = string.Format(
            new ProbeFormatProvider(indexes),
            format.Format,
            arguments);
        return indexes.ToArray();
    }

    private sealed record IndexProbe(int Index);

    private sealed class LocalizedProbeViewModel
        : NestDeck.LocalizedObservableObject
    {
        public string Value => Strings.Get("NavHosts");
    }

    private sealed class ProbeFormatProvider(SortedSet<int> indexes)
        : IFormatProvider, ICustomFormatter
    {
        public object? GetFormat(Type? formatType)
        {
            return formatType == typeof(ICustomFormatter) ? this : null;
        }

        public string Format(
            string? format,
            object? arg,
            IFormatProvider? formatProvider)
        {
            if (arg is IndexProbe probe)
            {
                indexes.Add(probe.Index);
            }

            return string.Empty;
        }
    }
}

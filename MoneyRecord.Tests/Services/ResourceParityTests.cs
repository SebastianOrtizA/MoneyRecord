using AwesomeAssertions;
using MoneyRecord.Models;
using MoneyRecord.Services;
using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using Xunit;

namespace MoneyRecord.Tests.Services;

/// <summary>Every English string has a translation in every language of <see cref="AppLanguage.All"/>, with the same format placeholders, and vice versa.</summary>
public partial class ResourceParityTests
{
    private static readonly ResourceManager Resources =
        new("MoneyRecord.Resources.Strings.AppResources", typeof(LocalizationService).Assembly);

    private static Dictionary<string, string> Load(CultureInfo culture)
    {
        // tryParents: false, so a missing translated key isn't filled in from English
        var set = Resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false)
                  ?? throw new InvalidOperationException($"No resources for '{culture.Name}'.");
        return set.Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => e.Value as string ?? string.Empty);
    }

    private static readonly Dictionary<string, string> English = Load(CultureInfo.InvariantCulture);

    /// <summary>Every translated language's code (English is the neutral resource).</summary>
    public static IEnumerable<object[]> Languages =>
        AppLanguage.All.Where(l => l.Code != "en").Select(l => new object[] { l.Code });

    private static Dictionary<string, string> Translation(string code) => Load(new CultureInfo(code));

    [Theory]
    [MemberData(nameof(Languages))]
    public void EveryEnglishKeyIsTranslated(string code)
    {
        English.Keys.Except(Translation(code).Keys).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void TranslationsHaveNoExtraKeys(string code)
    {
        Translation(code).Keys.Except(English.Keys).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void TranslationsAreNotEmpty(string code)
    {
        Translation(code).Where(e => string.IsNullOrWhiteSpace(e.Value)).Select(e => e.Key).Should().BeEmpty();
    }

    /// <summary>A UTF-8 file read as Windows-1252 and saved again shows "Ã¼" for "ü": a lead-byte letter followed by a continuation byte shown as a symbol.</summary>
    [GeneratedRegex("[\\u00C2\\u00C3\\u00D0\\u00D1\\u00E0-\\u00E2][\\u0080-\\u00BF\\u0152-\\u0192\\u02C6-\\u02DC\\u2013-\\u203A\\u20AC\\u2122]")]
    private static partial Regex DoubleEncoded();

    [Theory]
    [MemberData(nameof(Languages))]
    public void TranslationsAreNotDoubleEncoded(string code)
    {
        Translation(code).Where(e => DoubleEncoded().IsMatch(e.Value)).Select(e => e.Key).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void TranslationsUseTheSamePlaceholders(string code)
    {
        var translation = Translation(code);
        var mismatched = English.Keys.Intersect(translation.Keys)
            .Where(key => !Placeholders(English[key]).SetEquals(Placeholders(translation[key])))
            .ToList();

        mismatched.Should().BeEmpty();
    }

    private static HashSet<string> Placeholders(string text) =>
        PlaceholderRegex().Matches(text).Select(m => m.Groups[1].Value).ToHashSet();

    // {0}, {1:N2}, {2,10} → "0", "1", "2"
    [GeneratedRegex(@"\{(\d+)(?:[,:][^}]*)?\}")]
    private static partial Regex PlaceholderRegex();
}

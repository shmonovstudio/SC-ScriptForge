using System.Globalization;

namespace SC.ScriptForge.Services;

/// <summary>
/// Interface language of the whole application: navigation, dialogs, library cards, parameter captions and script reports.
/// Storage keys stay stable; only displayed text changes. Strings are written inline as <c>L("Русский", "English")</c>.
/// </summary>
public static class LibraryLocalization
{
    public const string EnvironmentVariable = "SC_SCRIPTFORGE_LANGUAGE";
    private static string _language = "ru";
    public static string Language
    {
        get => _language;
        set
        {
            var normalized = Normalize(value);
            if (normalized == _language) return;
            _language = normalized;
            Changed?.Invoke();
        }
    }
    /// <summary>Raised after <see cref="Language"/> changes.</summary>
    public static event Action? Changed;
    public static string Normalize(string? language) => language?.StartsWith("en", StringComparison.OrdinalIgnoreCase) == true ? "en" : "ru";
    /// <summary>Language for a first start without saved preferences: Russian for a Russian-language Windows, English otherwise.</summary>
    public static string SystemDefault => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName is "ru" or "be" or "uk" or "kk" ? "ru" : "en";
    public static bool IsEnglish => Language == "en";
    public static CultureInfo Culture => CultureInfo.GetCultureInfo(IsEnglish ? "en-US" : "ru-RU");
    public static string Text(string russian, string english, string? language = null) => Normalize(language ?? Language) == "en" ? english : russian;
    /// <summary>Picks the string for the current interface language.</summary>
    public static string L(string russian, string english) => IsEnglish ? english : russian;
}

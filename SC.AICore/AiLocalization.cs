namespace ShmonovStudio.AI;

/// <summary>Language of SC AI Core status and error messages ("ru" or "en"). The host application keeps it in sync with its interface language.</summary>
public static class AiLocalization
{
    private static volatile bool _english;
    public static string Language
    {
        get => _english ? "en" : "ru";
        set => _english = value?.StartsWith("en", StringComparison.OrdinalIgnoreCase) == true;
    }
    public static string L(string russian, string english) => _english ? english : russian;
}

using System.Text;

namespace ShmonovStudio.AI;

/// <summary>
/// Распознаёт зациклившийся ответ модели: конец потока повторяется с коротким периодом.
/// Цифры и пробелы нормализуются, поэтому ловится и счёт «1, 2, 3, …», и повтор одинаковых строк.
/// </summary>
public static class RepetitionGuard
{
    private const int Window = 600, MaximumPeriod = 150;

    public static bool IsLooping(StringBuilder text)
    {
        if (text.Length < Window) return false;
        var normalized = new StringBuilder(Window * 2);
        bool space = false, digit = false;
        for (var i = Math.Max(0, text.Length - Window * 4); i < text.Length; i++)
        {
            var c = text[i];
            // В сыром JSON переводы строк приходят как \n, \r, \t.
            if (c == '\\' && i + 1 < text.Length && text[i + 1] is 'n' or 'r' or 't') { i++; c = ' '; }
            // А is one letter, not "\u" plus digits that would normalise into a fake repeating pattern.
            else if (c == '\\' && i + 5 < text.Length && text[i + 1] == 'u' && int.TryParse(text.ToString(i + 2, 4), System.Globalization.NumberStyles.HexNumber, null, out var code)) { i += 5; c = (char)code; }
            if (char.IsDigit(c)) { if (!digit) normalized.Append('0'); digit = true; space = false; continue; }
            digit = false;
            if (char.IsWhiteSpace(c)) { if (!space) normalized.Append(' '); space = true; continue; }
            space = false; normalized.Append(c);
        }
        if (normalized.Length < Window) return false;
        var tail = normalized.ToString(normalized.Length - Window, Window);
        for (var period = 1; period <= MaximumPeriod; period++)
        {
            var repeats = true;
            for (var i = period; i < tail.Length && repeats; i++) repeats = tail[i] == tail[i - period];
            if (repeats) return true;
        }
        return false;
    }
}

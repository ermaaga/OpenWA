using System.Globalization;
using System.Text.RegularExpressions;

namespace OpenWA.Agent.Infrastructure.Reminders;

/// <param name="Repeat">null, "daily" or "weekly:N" (N = DayOfWeek, Sunday = 0).</param>
public sealed record ReminderRequest(string Text, DateTimeOffset DueAt, string? Repeat);

/// <summary>
/// Understands the common ways of asking for a reminder in Italian, without the model:
/// "tra 5 minuti", "tra mezz'ora", "domani alle 9", "stasera alle 8", "lunedì alle 10:30",
/// "ogni giorno alle 8", "ogni lunedì alle 9". Anything else goes to the model, whose answer is checked.
/// </summary>
public static partial class ReminderParser
{
    public static readonly TimeZoneInfo Rome = FindRome();
    public static readonly TimeSpan MaxAhead = TimeSpan.FromDays(366);
    private static readonly TimeOnly DefaultTime = new(9, 0);

    private static TimeZoneInfo FindRome()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Europe/Rome"); }
        catch (Exception) { return TimeZoneInfo.Local; }
    }

    private static readonly string[] DayNames = ["domenica", "lunedì", "martedì", "mercoledì", "giovedì", "venerdì", "sabato"];

    [GeneratedRegex(@"\b(?:ricordami|ricordarmi|ricordare|ricordi|ricordamelo|avvisami|avvisarmi|svegliami|promemoria)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TriggerRx();

    [GeneratedRegex(@"\b(?:tra|fra)\s+(?:(?<n>\d{1,4}|un|uno|una|un'|due|tre|quattro|cinque|sei|sette|otto|nove|dieci|quindici|venti|trenta|quaranta|quarantacinque|cinquanta)\s*(?<u>minuti|minuto|min|ore|ora|giorni|giorno|settimane|settimana)|(?<half>mezz'?\s?ora|mezzora)|(?<quarter>un\s+quarto\s+d'?\s?ora))\b", RegexOptions.IgnoreCase)]
    private static partial Regex RelativeRx();

    [GeneratedRegex(@"\b(?:ogni\s+(?<every>giorno|mattina|sera|lunedì|lunedi|martedì|martedi|mercoledì|mercoledi|giovedì|giovedi|venerdì|venerdi|sabato|domenica)|tutti\s+i\s+(?<all>giorni|lunedì|lunedi|martedì|martedi|mercoledì|mercoledi|giovedì|giovedi|venerdì|venerdi|sabati)|tutte\s+le\s+(?<allf>domeniche|mattine|sere))\b", RegexOptions.IgnoreCase)]
    private static partial Regex RepeatRx();

    [GeneratedRegex(@"\b(?<day>oggi|stasera|stamattina|stanotte|domani|dopodomani|lunedì|lunedi|martedì|martedi|mercoledì|mercoledi|giovedì|giovedi|venerdì|venerdi|sabato|domenica)\b(?:\s+(?<part>mattina|pomeriggio|sera))?", RegexOptions.IgnoreCase)]
    private static partial Regex DayRx();

    [GeneratedRegex(@"\b(?:alle|all'|per\s+le|verso\s+le)\s*(?<h>\d{1,2})(?:[:.](?<m>\d{2}))?(?:\s+(?:del|di)\s+(?<part>mattina|pomeriggio|sera))?\b|\ba\s+(?<noon>mezzogiorno|mezzanotte)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TimeRx();

    public static bool LooksLikeReminder(string text) => TriggerRx().IsMatch(text);

    /// <summary>The reminder asked for, or null if the text has no trigger word or no time this parser understands.</summary>
    public static ReminderRequest? Parse(string text, DateTimeOffset now)
    {
        var trigger = TriggerRx().Match(text);
        if (!trigger.Success) return null;
        var rest = text[(trigger.Index + trigger.Length)..];
        var spans = new List<Match>();

        DateTimeOffset? due = null;
        string? repeat = null;

        var rel = RelativeRx().Match(rest);
        if (rel.Success)
        {
            spans.Add(rel);
            due = now + RelativeSpan(rel);
        }
        else
        {
            var rep = RepeatRx().Match(rest);
            var day = DayRx().Match(rest);
            var time = TimeRx().Match(rest);
            if (rep.Success) spans.Add(rep);
            if (day.Success && !rep.Success) spans.Add(day);
            if (time.Success) spans.Add(time);
            if (!rep.Success && !day.Success && !time.Success) return null;

            var part = time.Groups["part"].Success ? time.Groups["part"].Value : day.Groups["part"].Value;
            var dayWord = day.Success ? day.Groups["day"].Value.ToLowerInvariant() : null;
            if (rep.Success)
            {
                var w = (rep.Groups["every"].Success ? rep.Groups["every"].Value
                    : rep.Groups["all"].Success ? rep.Groups["all"].Value : rep.Groups["allf"].Value).ToLowerInvariant();
                if (w is "sera" or "sere") part = "sera";
                var tod = TimeOfDay(time, part, w is "mattina" or "mattine" ? new TimeOnly(8, 0) : w is "sera" or "sere" ? new TimeOnly(20, 0) : DefaultTime);
                if (tod is null) return null;
                var dow = DayOfWeekOf(w);
                repeat = dow is null ? "daily" : $"weekly:{(int)dow.Value}";
                due = Next(repeat, tod.Value, now);
            }
            else
            {
                if (dayWord is "stasera" or "stanotte") part = "sera";
                var fallback = dayWord switch { "stasera" => new TimeOnly(20, 0), "stamattina" => new TimeOnly(9, 0), _ => DefaultTime };
                var tod = TimeOfDay(time, part, fallback);
                if (tod is null) return null;
                due = dayWord switch
                {
                    null => NextDaily(tod.Value, now),
                    "oggi" or "stasera" or "stamattina" or "stanotte" => At(LocalDate(now), tod.Value),
                    "domani" => At(LocalDate(now).AddDays(1), tod.Value),
                    "dopodomani" => At(LocalDate(now).AddDays(2), tod.Value),
                    _ => NextWeekday(DayOfWeekOf(dayWord)!.Value, tod.Value, now),
                };
            }
        }

        var reminderText = CleanText(rest, spans);
        if (reminderText is null || due is null || due <= now || due > now + MaxAhead) return null;
        return new ReminderRequest(reminderText, due.Value, repeat);
    }

    private static TimeSpan RelativeSpan(Match m)
    {
        if (m.Groups["half"].Success) return TimeSpan.FromMinutes(30);
        if (m.Groups["quarter"].Success) return TimeSpan.FromMinutes(15);
        var n = m.Groups["n"].Value.ToLowerInvariant() switch
        {
            "un" or "uno" or "una" or "un'" => 1, "due" => 2, "tre" => 3, "quattro" => 4, "cinque" => 5, "sei" => 6, "sette" => 7,
            "otto" => 8, "nove" => 9, "dieci" => 10, "quindici" => 15, "venti" => 20, "trenta" => 30, "quaranta" => 40,
            "quarantacinque" => 45, "cinquanta" => 50, var d => int.Parse(d, CultureInfo.InvariantCulture),
        };
        return m.Groups["u"].Value.ToLowerInvariant() switch
        {
            "minuti" or "minuto" or "min" => TimeSpan.FromMinutes(n),
            "ore" or "ora" => TimeSpan.FromHours(n),
            "giorni" or "giorno" => TimeSpan.FromDays(n),
            _ => TimeSpan.FromDays(7 * n),
        };
    }

    private static TimeOnly? TimeOfDay(Match time, string? part, TimeOnly fallback)
    {
        if (!time.Success) return fallback;
        if (time.Groups["noon"].Success) return time.Groups["noon"].Value.Equals("mezzogiorno", StringComparison.OrdinalIgnoreCase) ? new TimeOnly(12, 0) : new TimeOnly(0, 0);
        var h = int.Parse(time.Groups["h"].Value, CultureInfo.InvariantCulture);
        var m = time.Groups["m"].Success ? int.Parse(time.Groups["m"].Value, CultureInfo.InvariantCulture) : 0;
        if (h > 23 || m > 59) return null;
        if (part is "pomeriggio" or "sera" && h < 12) h += 12;
        return new TimeOnly(h, m);
    }

    private static DayOfWeek? DayOfWeekOf(string w)
    {
        w = w.Replace("ì", "i").TrimEnd('s').ToLowerInvariant();
        if (w.StartsWith("domenic")) return DayOfWeek.Sunday;
        if (w.StartsWith("sabat")) return DayOfWeek.Saturday;
        for (var i = 1; i <= 5; i++)
            if (w == DayNames[i].Replace("ì", "i")) return (DayOfWeek)i;
        return null;
    }

    private static string? CleanText(string rest, List<Match> spans)
    {
        var s = rest;
        foreach (var m in spans.OrderByDescending(m => m.Index))
            s = s.Remove(m.Index, m.Length).Insert(m.Index, " ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        s = Regex.Replace(s, @"^(?:[,:;.\-]\s*)*(?:(?:che|di|de|a|ad|per|mi|me|lo|la)\b[\s,]*)*", "", RegexOptions.IgnoreCase).Trim();
        s = s.TrimEnd('?', '!', '.', ',', ' ').Trim();
        if (s.Length == 0) return null;
        return char.ToUpperInvariant(s[0]) + s[1..];
    }

    // ------------------------------------------------------------------ calendar in Europe/Rome

    public static DateOnly LocalDate(DateTimeOffset t) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(t, Rome).DateTime);

    /// <summary>The instant of a wall-clock time in Rome (a time skipped by the summer change moves one hour on).</summary>
    public static DateTimeOffset At(DateOnly date, TimeOnly time)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        if (Rome.IsInvalidTime(local)) local = local.AddHours(1);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, Rome), TimeSpan.Zero);
    }

    private static DateTimeOffset NextDaily(TimeOnly tod, DateTimeOffset after)
    {
        var d = LocalDate(after);
        var t = At(d, tod);
        return t > after ? t : At(d.AddDays(1), tod);
    }

    private static DateTimeOffset NextWeekday(DayOfWeek dow, TimeOnly tod, DateTimeOffset after)
    {
        var d = LocalDate(after);
        for (var i = 0; i <= 7; i++)
        {
            var day = d.AddDays(i);
            if (day.DayOfWeek == dow && At(day, tod) > after) return At(day, tod);
        }
        return At(d.AddDays(7), tod);
    }

    /// <summary>The first time of a repeating reminder after the given instant, at the same wall-clock time.</summary>
    public static DateTimeOffset Next(string repeat, TimeOnly tod, DateTimeOffset after) =>
        repeat.StartsWith("weekly:", StringComparison.Ordinal)
            ? NextWeekday((DayOfWeek)int.Parse(repeat[7..], CultureInfo.InvariantCulture), tod, after)
            : NextDaily(tod, after);

    /// <summary>After a repeating reminder was sent: its next time, keeping the wall-clock time of the previous one.</summary>
    public static DateTimeOffset NextAfterSent(string repeat, DateTimeOffset previousDue, DateTimeOffset now)
    {
        var tod = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(previousDue, Rome).DateTime);
        return Next(repeat, tod, now > previousDue ? now : previousDue);
    }

    public static bool IsValidRepeat(string? repeat) =>
        repeat is null or "daily" || repeat is not null && Regex.IsMatch(repeat, "^weekly:[0-6]$");

    // ------------------------------------------------------------------ wording

    /// <summary>"oggi alle 23:35", "domani alle 09:00", "venerdì 18/12 alle 10:30", "ogni lunedì alle 08:00".</summary>
    public static string Describe(DateTimeOffset due, string? repeat, DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(due, Rome);
        var hm = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (repeat == "daily") return $"ogni giorno alle {hm}";
        if (repeat?.StartsWith("weekly:", StringComparison.Ordinal) == true)
            return $"ogni {DayNames[int.Parse(repeat[7..], CultureInfo.InvariantCulture)]} alle {hm}";
        var days = LocalDate(due).DayNumber - LocalDate(now).DayNumber;
        return days switch
        {
            0 => $"oggi alle {hm}",
            1 => $"domani alle {hm}",
            2 => $"dopodomani alle {hm}",
            < 7 and > 0 => $"{DayNames[(int)local.DayOfWeek]} alle {hm}",
            _ => $"{DayNames[(int)local.DayOfWeek]} {local:dd/MM/yyyy} alle {hm}",
        };
    }

    /// <summary>"lunedì 14/12/2026 10:30": the current time given to the model so it can work out dates.</summary>
    /// <summary>"Che ore sono?", "che giorno è oggi?": answered by the code, the light model copies old answers.</summary>
    public static string? ClockAnswer(string text, DateTimeOffset now)
    {
        var m = ClockRx().Match(text.Trim());
        if (!m.Success) return null;
        var local = TimeZoneInfo.ConvertTime(now, Rome);
        var date = $"{DayNames[(int)local.DayOfWeek]} {local.Day} {MonthNames[local.Month - 1]} {local.Year}";
        return m.Groups["time"].Success ? $"🕒 Sono le {local:HH:mm} di {date}." : $"📅 Oggi è {date}.";
    }

    private static readonly string[] MonthNames =
        ["gennaio", "febbraio", "marzo", "aprile", "maggio", "giugno", "luglio", "agosto", "settembre", "ottobre", "novembre", "dicembre"];

    [System.Text.RegularExpressions.GeneratedRegex(
        @"^(?:(?<time>che\s+or[ae]\s+(?:sono|è|e')|che\s+ore\s+abbiamo|ora\s+esatta)|(?:che\s+giorno\s+(?:è|e'|siamo)|che\s+data\s+(?:è|e'|abbiamo)|quanti\s+ne\s+abbiamo)(?:\s+oggi)?)\s*\??\s*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex ClockRx();

    public static string NowForModel(DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(now, Rome);
        return $"{DayNames[(int)local.DayOfWeek]} {local:yyyy-MM-dd HH:mm}";
    }

    /// <summary>Checks the model's answer: local "yyyy-MM-ddTHH:mm" in Rome, in the future and within a year.</summary>
    public static ReminderRequest? FromModel(string? text, string? when, string? repeat, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(when)) return null;
        if (!IsValidRepeat(repeat)) repeat = null;
        if (!DateTime.TryParseExact(when.Trim(), ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd HH:mm"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) return null;
        var due = At(DateOnly.FromDateTime(local), TimeOnly.FromDateTime(local));
        if (repeat is not null && due <= now) due = Next(repeat, TimeOnly.FromDateTime(local), now);
        if (due <= now || due > now + MaxAhead) return null;
        var t = text.Trim();
        if (t.Length > 300) t = t[..300];
        return new ReminderRequest(char.ToUpperInvariant(t[0]) + t[1..], due, repeat);
    }
}

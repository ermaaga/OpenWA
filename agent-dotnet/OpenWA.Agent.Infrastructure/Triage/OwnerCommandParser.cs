using System.Text.RegularExpressions;
using OpenWA.Agent.Infrastructure.Commands;

namespace OpenWA.Agent.Infrastructure.Triage;

public enum OwnerAction
{
    /// <summary>Free text the parser does not recognise: the LLM interprets it.</summary>
    Unknown,
    Issue,
    Reply,
    Ignore,
    List,
    Help,
    /// <summary>Move the latest messages of a request into a new one. Text: how many (optional).</summary>
    Split,
    /// <summary>List the requests archived automatically (noise / spam).</summary>
    Discarded,
    /// <summary>Reopen a closed request (e.g. one archived automatically by mistake).</summary>
    Reopen,
    /// <summary>A fixed command on the phone (see <see cref="OwnerCommand.System"/>), picked by the model.</summary>
    System,
    /// <summary>A free request that needs reasoning: it goes to Claude.</summary>
    Claude,
    /// <summary>Which project a request is about: "sì" (the software named is ours), "no", or a name. Also "X repo owner/name".</summary>
    Project,
    /// <summary>List of the projects.</summary>
    Projects,
    /// <summary>Put a number (or the contact of a request) in the blacklist.</summary>
    Blacklist,
    /// <summary>Take a number (or the contact of a request) out of the blacklist.</summary>
    Unblacklist,
    /// <summary>List of the blacklisted numbers.</summary>
    BlacklistList,
    /// <summary>A reminder the regex parser did not understand; the model's date is in <see cref="OwnerCommand.Reminder"/>.</summary>
    Remind,
}

/// <param name="Code">Request code (#12) written in the message or found in the quoted summary.</param>
/// <param name="Text">Issue: words after the keyword (may start with a repository name). Reply: the text to send.</param>
/// <param name="System">For <see cref="OwnerAction.System"/>: the command, already checked against the fixed list.</param>
/// <param name="Reminder">For <see cref="OwnerAction.Remind"/>: the reminder, already checked (null if the date was not valid).</param>
public sealed record OwnerCommand(OwnerAction Action, int? Code, string? Text, SystemCommand? System = null,
    OpenWA.Agent.Infrastructure.Reminders.ReminderRequest? Reminder = null);

/// <summary>Recognises the owner's short commands, e.g. "#12 issue", "#12 rispondi: ok", "#12 ignora".</summary>
public static partial class OwnerCommandParser
{
    [GeneratedRegex(@"#\s?(\d{1,6})\b")]
    private static partial Regex CodeRx();

    [GeneratedRegex(@"^(?:aperte|lista|elenco|elenca|richieste)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ListRx();

    [GeneratedRegex(@"^(?:aiuto|help|comandi|\?)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex HelpRx();

    [GeneratedRegex(@"^(?:crea\s+(?:una\s+|la\s+)?)?(?:issue|sviluppo|ticket)\b[\s:.\-–]*(.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex IssueRx();

    [GeneratedRegex(@"^(?:rispondi|rispondigli|rispondile|scrivi|scrivigli|scrivile)\b[\s:.\-–]*(.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ReplyRx();

    [GeneratedRegex(@"^(?:dividi|separa|dividila|separala)\b\D*(\d{1,3})?", RegexOptions.IgnoreCase)]
    private static partial Regex SplitRx();

    [GeneratedRegex(@"^(?:scartate|scartati|scartate\?|archiviate|spam)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex DiscardedRx();

    [GeneratedRegex(@"^(?:riapri|riaprila|ripristina)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ReopenRx();

    [GeneratedRegex(@"^(?:ignora|chiudi|archivia|lascia\s+stare)\b", RegexOptions.IgnoreCase)]
    private static partial Regex IgnoreRx();

    [GeneratedRegex(@"^(?:(?:la\s+)?(?:blacklist|black\s+list|lista\s+nera)|(?:numeri\s+)?bloccati)\s*\??\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex BlacklistListRx();

    [GeneratedRegex(@"^(?:(?:togli|toglilo|toglila|rimuovi|levalo|levala)\s+(?:dalla\s+)?(?:blacklist|black\s+list|lista\s+nera)|sblocca(?:lo|la)?)\b[\s:,.-]*(.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex UnblacklistRx();

    [GeneratedRegex(@"^(?:(?:metti(?:lo|la)?|aggiungi(?:lo|la)?)\s+(?:in|nella)\s+(?:blacklist|black\s+list|lista\s+nera)|blacklist|black\s+list|blocca(?:lo|la)?)\b[\s:,.-]*(.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex BlacklistRx();

    /// <summary>A phone number in the text, as digits with the country code ("333 123 4567" -> "393331234567"), or null.</summary>
    public static string? PhoneNumber(string? text)
    {
        var digits = new string((text ?? string.Empty).Where(char.IsDigit).ToArray());
        if (digits.StartsWith("00", StringComparison.Ordinal)) digits = digits[2..];
        if (digits.Length == 10 && digits[0] == '3') digits = "39" + digits;   // Italian mobile without prefix
        return digits.Length is >= 9 and <= 15 ? digits : null;
    }

    [GeneratedRegex(@"^(?:i\s+)?(?:miei\s+|nostri\s+)?progetti\s*\??\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ProjectsRx();

    [GeneratedRegex(@"^progetto\b[\s:.\-–]*(.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ProjectRx();

    private static int Words(string s) => s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    public static OwnerCommand Parse(string text, string? quotedBody)
    {
        text = (text ?? string.Empty).Trim();
        int? code = null;
        var rest = text;

        var m = CodeRx().Match(text);
        if (m.Success)
        {
            code = int.Parse(m.Groups[1].Value);
            rest = (text[..m.Index] + " " + text[(m.Index + m.Length)..]).Trim();
        }
        else if (!string.IsNullOrEmpty(quotedBody) && CodeRx().Match(quotedBody) is { Success: true } q)
        {
            code = int.Parse(q.Groups[1].Value);
        }

        // "blacklist" alone lists; with a request ("#12 blacklist", or quoting its summary) it blocks that contact.
        if (code is null && BlacklistListRx().IsMatch(rest)) return new(OwnerAction.BlacklistList, code, null);
        if (UnblacklistRx().Match(text.Trim()) is { Success: true } ub) return new(OwnerAction.Unblacklist, code, PhoneNumber(ub.Groups[1].Value));
        if (BlacklistRx().Match(text.Trim()) is { Success: true } bl) return new(OwnerAction.Blacklist, code, PhoneNumber(bl.Groups[1].Value));
        if (UnblacklistRx().Match(rest) is { Success: true }) return new(OwnerAction.Unblacklist, code, null);
        if (BlacklistRx().Match(rest) is { Success: true }) return new(OwnerAction.Blacklist, code, null);
        if (ListRx().IsMatch(rest)) return new(OwnerAction.List, code, null);
        if (HelpRx().IsMatch(rest)) return new(OwnerAction.Help, code, null);
        if (DiscardedRx().IsMatch(rest)) return new(OwnerAction.Discarded, code, null);
        if (ReopenRx().IsMatch(rest)) return new(OwnerAction.Reopen, code, null);
        // Words that start a sentence too ("ignora quello che ho detto", "scrivi una poesia"): without a request
        // (#code or quoted summary), a long phrase is free text for the assistant, not a request command.
        if (code is null && Words(rest) > 3 && (IssueRx().IsMatch(rest) || ReplyRx().IsMatch(rest) || SplitRx().IsMatch(rest) || IgnoreRx().IsMatch(rest)))
            return new(OwnerAction.Unknown, code, rest);
        if (IssueRx().Match(rest) is { Success: true } issue) return new(OwnerAction.Issue, code, issue.Groups[1].Value.Trim());
        if (ReplyRx().Match(rest) is { Success: true } reply) return new(OwnerAction.Reply, code, reply.Groups[1].Value.Trim());
        if (SplitRx().Match(rest) is { Success: true } split)
            return new(OwnerAction.Split, code, split.Groups[1].Success ? split.Groups[1].Value : null);
        if (IgnoreRx().IsMatch(rest)) return new(OwnerAction.Ignore, code, null);
        if (ProjectsRx().IsMatch(rest)) return new(OwnerAction.Projects, code, null);
        if (ProjectRx().Match(rest) is { Success: true } project) return new(OwnerAction.Project, code, project.Groups[1].Value.Trim().TrimEnd('.', '!'));
        return new(OwnerAction.Unknown, code, rest);
    }

    /// <summary>
    /// Splits the words after "issue" into repository and note. The first word is the repository
    /// only if it names an allowed one (short name or "owner/repo"); otherwise everything is the note.
    /// </summary>
    public static (string? Repo, string Note) SplitRepo(string? text, IReadOnlyDictionary<string, string> repos)
    {
        text = (text ?? string.Empty).Trim();
        if (text.Length == 0) return (null, string.Empty);
        var first = text.Split((char[])[' ', '\n', ':', ','], 2)[0].Trim().TrimEnd('.');
        var rest = text.Length > first.Length ? text[first.Length..].TrimStart(' ', ':', ',', '-', '\n').Trim() : string.Empty;
        foreach (var (shortName, fullName) in repos)
        {
            if (first.Equals(shortName, StringComparison.OrdinalIgnoreCase) || first.Equals(fullName, StringComparison.OrdinalIgnoreCase))
            {
                return (fullName, rest);
            }
        }
        return (null, text);
    }

    /// <summary>Digits of a WhatsApp id ("393331234567@c.us" -> "393331234567").</summary>
    public static string Digits(string? id) =>
        new((id ?? string.Empty).Split('@')[0].Where(char.IsDigit).ToArray());

    /// <summary>True if the chat id belongs to the owner. "1234567890" also matches "391234567890" (Italian prefix).</summary>
    public static bool IsOwner(string? chatId, string? owner)
    {
        var a = Digits(chatId);
        var b = Digits(owner);
        if (a.Length == 0 || b.Length == 0) return false;
        if (chatId!.Contains("@g.us")) return false;
        return a == b || (b.Length == 10 && a == "39" + b);
    }
}

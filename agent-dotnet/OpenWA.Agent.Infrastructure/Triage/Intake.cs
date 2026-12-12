using System.Text.RegularExpressions;
using OpenWA.Agent.Infrastructure.Storage;

namespace OpenWA.Agent.Infrastructure.Triage;

/// <summary>What the model understood of a contact's conversation (checked by <see cref="Intake"/> before use).</summary>
/// <param name="Kind">development | request | noise | spam</param>
/// <param name="Clear">The model understands what the person wants.</param>
/// <param name="AboutSoftware">It is about a software, app, site or management system.</param>
/// <param name="Project">One of our projects, only if the conversation clearly refers to it.</param>
/// <param name="Software">The software as the person calls it, if named.</param>
/// <param name="Urgency">alta | media | bassa</param>
/// <param name="Question">A question to understand what is needed, when not clear.</param>
public sealed record IntakeAssessment(string Kind, bool Clear, bool AboutSoftware, string? Project, string? Software, string? Urgency,
    string? Question);

public abstract record IntakeDecision
{
    /// <summary>Spam or noise: archived, the person gets no answer.</summary>
    public sealed record Discard(string Kind) : IntakeDecision;

    /// <summary>One more question to the person (at most <see cref="Intake.MaxQuestions"/> per request).</summary>
    public sealed record Ask(string Question, bool AboutSoftware) : IntakeDecision;

    /// <summary>Enough is known: the person is acknowledged and the owner gets the summary.</summary>
    public sealed record Ready(string Reason) : IntakeDecision;
}

/// <summary>
/// The intake of a contact's request: discard spam and noise, ask at most two questions to understand
/// what it is about and which software, then hand an organised summary to the owner. The decisions are
/// plain code over the model's answer, so the model can never make the agent ask more, or say more.
/// </summary>
public static partial class Intake
{
    public const int MaxQuestions = 2;
    /// <summary>The person may still be typing: the conversation is assessed after this quiet time.</summary>
    public static readonly TimeSpan QuietBeforeAssess = TimeSpan.FromSeconds(20);
    /// <summary>A question not answered within this time: the owner gets the summary with what is known.</summary>
    public static readonly TimeSpan AnswerWait = TimeSpan.FromMinutes(30);
    /// <summary>A conversation older than this gets no questions: the person has moved on.</summary>
    public static readonly TimeSpan MaxAgeForQuestions = TimeSpan.FromHours(2);

    public const string SoftwareQuestion = "Grazie! Di quale software stiamo parlando?";
    public const string GenericQuestion = "Grazie! Puoi spiegarmi meglio di cosa hai bisogno?";

    /// <summary>Our project the request is about, and how it was found; (null, null) if not known.</summary>
    public static (string? Project, string? Source) ResolveProject(IntakeAssessment a, IReadOnlyList<Project> contactProjects,
        Func<string, Project?> find)
    {
        if (a.Project is { Length: > 0 } named && find(named) is { Ours: true } p) return (p.Name, "dal messaggio");
        if (a.Software is { Length: > 0 } sw && find(sw) is { Ours: true } p2) return (p2.Name, "dal messaggio");
        // A contact who only ever asked about one project: that one, unless the person names another software.
        if (contactProjects.Count == 1 && string.IsNullOrWhiteSpace(a.Software)) return (contactProjects[0].Name, "cliente di questo progetto");
        return (null, null);
    }

    public static IntakeDecision Decide(IntakeAssessment a, TriageRequest r, string? project, IReadOnlyList<Project> allProjects,
        IReadOnlyList<Project> contactProjects)
    {
        // Spam and noise only on the first round: an "ok" answering our question is part of the request.
        if (r.QuestionsAsked == 0 && a.Kind is TriageKind.Spam or TriageKind.Noise) return new IntakeDecision.Discard(a.Kind);
        if (r.QuestionsAsked >= MaxQuestions) return new IntakeDecision.Ready("domande esaurite");
        if (!a.Clear) return new IntakeDecision.Ask(SafeQuestion(a.Question, r, allProjects, contactProjects), false);
        if (a.AboutSoftware && project is null && string.IsNullOrWhiteSpace(a.Software) && !r.AskedSoftware)
            return new IntakeDecision.Ask(SoftwareQuestion, true);
        return new IntakeDecision.Ready("richiesta chiara");
    }

    [GeneratedRegex(@"https?://|www\.|@|\d{5,}", RegexOptions.IgnoreCase)]
    private static partial Regex UnsafeRx();

    /// <summary>
    /// The model's question, if it is short, a single question, with no links or numbers, not already asked,
    /// and names no project other than those the person already asked about; otherwise a generic one.
    /// </summary>
    public static string SafeQuestion(string? question, TriageRequest r, IReadOnlyList<Project> allProjects, IReadOnlyList<Project> contactProjects)
    {
        var fallback = r.Questions.Any(q => q.Text == GenericQuestion) ? SoftwareQuestion : GenericQuestion;
        var q = (question ?? string.Empty).Trim().Trim('"', '«', '»').Trim();
        if (q.Length is < 8 or > 220 || !q.EndsWith('?') || q.Count(c => c == '?') > 2 || q.Contains('\n') || UnsafeRx().IsMatch(q))
            return fallback;
        var allowed = contactProjects.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var p in allProjects)
        {
            if (p.Name.Length >= 3 && !allowed.Contains(p.Name) &&
                Regex.IsMatch(q, $@"\b{Regex.Escape(p.Name)}\b", RegexOptions.IgnoreCase))
                return fallback;
        }
        if (r.Questions.Any(x => string.Equals(x.Text, q, StringComparison.OrdinalIgnoreCase))) return fallback;
        return q;
    }

    /// <summary>The conversation as the model and the owner read it: the person's messages and our questions, in order.</summary>
    public static string Conversation(TriageRequest r) =>
        string.Join("\n", r.Messages.Select(m => (m.At, Line: $"[Contatto {m.At:HH:mm}] {m.Text}"))
            .Concat(r.Questions.Select(q => (q.At, Line: $"[Noi {q.At:HH:mm}] {q.Text}")))
            .OrderBy(x => x.At).Select(x => x.Line));
}

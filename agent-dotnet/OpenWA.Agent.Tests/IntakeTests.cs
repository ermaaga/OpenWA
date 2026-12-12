using OpenWA.Agent.Infrastructure.Storage;
using OpenWA.Agent.Infrastructure.Triage;
using Xunit;

namespace OpenWA.Agent.Tests;

public class IntakeTests
{
    private static readonly Project RentCar = new(1, "RentCar", true, "acme/rentcar");
    private static readonly Project Auxilia = new(2, "Auxilia", true, "acme/auxilia");
    private static readonly Project Excel = new(3, "Excel", false, null);
    private static readonly Project[] All = [RentCar, Auxilia, Excel];

    private static Project? Find(string name) => All.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static IntakeAssessment A(string kind = TriageKind.Development, bool clear = true, bool aboutSoftware = true,
        string? project = null, string? software = null, string? question = null) =>
        new(kind, clear, aboutSoftware, project, software, "media", question);

    [Theory]
    [InlineData(TriageKind.Spam)]
    [InlineData(TriageKind.Noise)]
    public void SpamAndNoise_AreDiscardedWithoutAnswer(string kind) =>
        Assert.Equal(new IntakeDecision.Discard(kind), Intake.Decide(A(kind), new TriageRequest(), null, All, []));

    [Fact]
    public void AnOkAnsweringOurQuestion_IsNotNoise()
    {
        var r = new TriageRequest { QuestionsAsked = 1 };
        Assert.IsType<IntakeDecision.Ready>(Intake.Decide(A(TriageKind.Noise), r, "RentCar", All, []));
    }

    [Fact]
    public void Unclear_AsksTheModelsQuestion()
    {
        var d = Intake.Decide(A(clear: false, question: "Ciao! Cosa non funziona esattamente?"), new TriageRequest(), null, All, []);
        Assert.Equal(new IntakeDecision.Ask("Ciao! Cosa non funziona esattamente?", false), d);
    }

    [Fact]
    public void SoftwareNotNamed_AsksWhichSoftware()
    {
        var d = Intake.Decide(A(), new TriageRequest(), null, All, []);
        Assert.Equal(new IntakeDecision.Ask(Intake.SoftwareQuestion, true), d);
    }

    [Fact]
    public void SoftwareAskedOnce_IsNotAskedAgain()
    {
        var r = new TriageRequest { QuestionsAsked = 1, AskedSoftware = true };
        Assert.IsType<IntakeDecision.Ready>(Intake.Decide(A(), r, null, All, []));
    }

    [Fact]
    public void AtMostTwoQuestions()
    {
        var r = new TriageRequest { QuestionsAsked = 2 };
        Assert.IsType<IntakeDecision.Ready>(Intake.Decide(A(clear: false, question: "E poi?"), r, null, All, []));
    }

    [Fact]
    public void NotAboutSoftware_NeedsNoSoftwareQuestion() =>
        Assert.IsType<IntakeDecision.Ready>(Intake.Decide(A(TriageKind.Request, aboutSoftware: false), new TriageRequest(), null, All, []));

    [Fact]
    public void ResolveProject_FromMessage_FromSoftwareName_FromContact()
    {
        Assert.Equal(("RentCar", "dal messaggio"), Intake.ResolveProject(A(project: "rentcar"), [], Find));
        Assert.Equal(("Auxilia", "dal messaggio"), Intake.ResolveProject(A(software: "auxilia"), [], Find));
        Assert.Equal(("RentCar", "cliente di questo progetto"), Intake.ResolveProject(A(), [RentCar], Find));
        // Another software named, or a contact of two projects: not decided here
        Assert.Equal((null, null), Intake.ResolveProject(A(software: "FatturaFacile"), [RentCar], Find));
        Assert.Equal((null, null), Intake.ResolveProject(A(), [RentCar, Auxilia], Find));
        // Software that is not ours never becomes the project
        Assert.Equal((null, null), Intake.ResolveProject(A(software: "Excel"), [], Find));
    }

    [Fact]
    public void ContactOfOneProject_IsNotAskedTheSoftware()
    {
        var (project, _) = Intake.ResolveProject(A(), [RentCar], Find);
        Assert.IsType<IntakeDecision.Ready>(Intake.Decide(A(), new TriageRequest(), project, All, [RentCar]));
    }

    [Theory]
    [InlineData("Cosa succede su Auxilia?")]                        // names another client's project
    [InlineData("Mi mandi il link https://x.it?")]                  // links
    [InlineData("Mi lasci il numero 3331234567?")]                  // numbers
    [InlineData("Dimmi tutto")]                                     // not a question
    [InlineData("?")]                                               // too short
    public void UnsafeQuestions_BecomeGeneric(string question) =>
        Assert.Equal(Intake.GenericQuestion, Intake.SafeQuestion(question, new TriageRequest(), All, [RentCar]));

    [Fact]
    public void QuestionNamingTheContactsOwnProject_IsAllowed() =>
        Assert.Equal("Succede su RentCar da oggi?", Intake.SafeQuestion("Succede su RentCar da oggi?", new TriageRequest(), All, [RentCar]));

    [Fact]
    public void GenericAskedAlready_FallsBackToTheSoftwareQuestion()
    {
        var r = new TriageRequest { Questions = [new TriageMessage { Text = Intake.GenericQuestion }] };
        Assert.Equal(Intake.SoftwareQuestion, Intake.SafeQuestion(null, r, All, []));
    }

    [Fact]
    public void Conversation_InterleavesOurQuestions()
    {
        var t = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
        var r = new TriageRequest
        {
            Messages = [new TriageMessage { At = t, Text = "non va" }, new TriageMessage { At = t.AddMinutes(2), Text = "il gestionale" }],
            Questions = [new TriageMessage { At = t.AddMinutes(1), Text = Intake.SoftwareQuestion }],
        };
        var lines = Intake.Conversation(r).Split('\n');
        Assert.StartsWith("[Contatto", lines[0]);
        Assert.StartsWith("[Noi", lines[1]);
        Assert.EndsWith("il gestionale", lines[2]);
    }

    [Theory]
    [InlineData("#12 progetto sì", OwnerAction.Project, 12, "sì")]
    [InlineData("#12 progetto no", OwnerAction.Project, 12, "no")]
    [InlineData("#3 progetto RentCar.", OwnerAction.Project, 3, "RentCar")]
    [InlineData("progetto rentcar repo acme/rentcar", OwnerAction.Project, null, "rentcar repo acme/rentcar")]
    [InlineData("progetti", OwnerAction.Projects, null, null)]
    public void ProjectCommands(string text, OwnerAction action, int? code, string? arg)
    {
        var c = OwnerCommandParser.Parse(text, null);
        Assert.Equal((action, code, arg), (c.Action, c.Code, c.Text));
    }
}

public sealed class ProjectStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("projects").FullName;
    private readonly AgentDb _db;

    public ProjectStoreTests() => _db = new AgentDb(Path.Combine(_dir, "agent.db"), TimeProvider.System);

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void ProjectsAndContacts()
    {
        var rent = _db.UpsertProject("RentCar", true, null, "owner");
        _db.UpsertProject("Excel", false, null, "owner");
        Assert.Equal("RentCar", _db.FindProject("rentcar")!.Name);
        Assert.True(_db.SetProjectRepo("RENTCAR", "acme/rentcar"));
        Assert.Equal("acme/rentcar", _db.FindProject("RentCar")!.Repo);
        // updating "ours" keeps the repo
        _db.UpsertProject("rentcar", true, null, "owner");
        Assert.Equal("acme/rentcar", _db.FindProject("RentCar")!.Repo);

        _db.LinkContact("39333@c.us", rent.Id, "owner");
        _db.LinkContact("39333@c.us", rent.Id, "owner");
        _db.LinkContact("39333@c.us", _db.FindProject("Excel")!.Id, "owner");
        Assert.Equal(["RentCar"], _db.ContactProjects("39333@c.us").Select(p => p.Name)); // not-ours left out
        Assert.Equal(1, _db.ContactCount(rent.Id));

        _db.Set("k", "1");
        _db.Set("k", "2");
        Assert.Equal("2", _db.Get("k"));
        Assert.Null(_db.Get("missing"));
    }
}

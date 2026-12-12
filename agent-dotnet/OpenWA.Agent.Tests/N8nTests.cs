using System.Text.Json;
using OpenWA.Agent.Infrastructure.N8n;
using OpenWA.Agent.Infrastructure.Storage;
using Xunit;

namespace OpenWA.Agent.Tests;

public class N8nBridgeTests
{
    private const string N8n = "http://127.0.0.1:5678";
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void Notify_TextOnly()
    {
        var (r, e) = N8nBridge.ParseNotify(J("""{"text":"Post pubblicato","source":"instagram"}"""), N8n);
        Assert.Null(e);
        Assert.Equal(("Post pubblicato", "instagram", (string?)null), (r!.Text, r.Source, r.Callback));
    }

    [Fact]
    public void Notify_Question()
    {
        var (r, e) = N8nBridge.ParseNotify(J("""{"text":"Pubblico?","question":{"id":"v1","options":["Pubblica","Scarta"],"callback":"http://127.0.0.1:5678/webhook/n8n-risposta"}}"""), N8n);
        Assert.Null(e);
        Assert.Equal(["Pubblica", "Scarta"], r!.Options!);
        Assert.Equal("v1", r.QuestionId);
    }

    [Theory]
    [InlineData("""{"source":"x"}""")]                                                                    // no text
    [InlineData("""{"text":"x","question":{"options":["a"]}}""")]                                         // no callback
    [InlineData("""{"text":"x","question":{"callback":"https://evil.example/webhook/x"}}""")]             // not n8n
    [InlineData("""{"text":"x","question":{"callback":"http://127.0.0.1:8090/claude/hook"}}""")]          // the agent itself
    [InlineData("""{"text":"x","question":{"callback":"http://127.0.0.1:5678/rest/workflows"}}""")]       // n8n, not a webhook
    [InlineData("""{"text":"x","question":{"callback":"http://u:p@127.0.0.1:5678/webhook/x"}}""")]        // credentials in the URL
    [InlineData("""{"text":"x","question":{"callback":"http://127.0.0.1:5678/webhook/a","options":["1","2","3","4","5","6","7"]}}""")]
    public void Notify_Rejected(string json) => Assert.NotNull(N8nBridge.ParseNotify(J(json), N8n).Error);

    [Theory]
    [InlineData("pubblica", "Pubblica")]
    [InlineData("PUBBLICA!", "Pubblica")]
    [InlineData("pub", "Pubblica")]
    [InlineData("s", null)]          // too short
    [InlineData("forse", null)]
    public void Options(string answer, string? expected) =>
        Assert.Equal(expected, N8nBridge.MatchOption(answer, ["Pubblica", "Scarta", "Sposta"]));

    [Theory]
    [InlineData("si", "sì")]
    [InlineData("Sì", "sì")]
    [InlineData("SI!", "sì")]
    [InlineData("no", "no")]
    public void Accents_AreIgnored(string answer, string expected) => Assert.Equal(expected, N8nBridge.MatchOption(answer, ["sì", "no"]));

    [Fact]
    public void ExactOnly_RefusesPrefixes()
    {
        Assert.Null(N8nBridge.MatchOption("pub", ["Pubblica", "Scarta"], exactOnly: true));
        Assert.Equal("Pubblica", N8nBridge.MatchOption("pubblica", ["Pubblica", "Scarta"], exactOnly: true));
    }

    [Fact]
    public void FreeAnswer_WhenNoOptions() => Assert.Equal("domani alle 9", N8nBridge.MatchOption(" domani alle 9 ", null));

    [Theory]
    [InlineData("flussi", N8nBridge.Command.List, null, null)]
    [InlineData("n8n?", N8nBridge.Command.List, null, null)]
    [InlineData("flusso eco ciao a tutti", N8nBridge.Command.Run, "eco", "ciao a tutti")]
    [InlineData("Flusso Report: settimana", N8nBridge.Command.Run, "report", "settimana")]
    [InlineData("n8n prova", N8nBridge.Command.Run, "prova", "")]
    [InlineData("il flusso di lavoro", N8nBridge.Command.None, null, null)]
    public void Commands(string text, N8nBridge.Command cmd, string? name, string? arg) =>
        Assert.Equal((cmd, name, arg), N8nBridge.ParseCommand(text));

    [Theory]
    [InlineData("""{"text":"fatto"}""", "fatto")]
    [InlineData("""[{"reply":"ok"}]""", "ok")]
    [InlineData("""{"message":"Workflow was started"}""", "Workflow was started")]
    [InlineData("""{"other":1}""", null)]
    [InlineData("testo semplice", "testo semplice")]
    [InlineData("<html>x</html>", null)]
    [InlineData("", null)]
    public void Replies(string body, string? expected) => Assert.Equal(expected, N8nBridge.ReplyText(body));
}

public sealed class N8nQuestionStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("n8nq").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void AskAnswerOnce()
    {
        var db = new AgentDb(Path.Combine(_dir, "agent.db"), TimeProvider.System);
        var code = db.AddN8nQuestion("instagram", "v1", "Pubblico?", ["Pubblica", "Scarta"], "http://127.0.0.1:5678/webhook/x");
        var q = db.GetN8nQuestion(code)!;
        Assert.Equal(("open", "v1"), (q.Status, q.Qid));
        Assert.Equal(["Pubblica", "Scarta"], q.Options!);
        Assert.True(db.AnswerN8nQuestion(code, "Pubblica"));
        Assert.False(db.AnswerN8nQuestion(code, "Scarta"));
        db.ReopenN8nQuestion(code);
        Assert.Equal([code], db.OpenN8nQuestions());
        Assert.Equal(0, db.ExpireN8nQuestions(TimeSpan.FromDays(7)));
        Assert.Equal(1, db.ExpireN8nQuestions(TimeSpan.Zero - TimeSpan.FromSeconds(1)));
    }
}

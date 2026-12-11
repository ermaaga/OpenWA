using OpenWA.Agent.Infrastructure.Reminders;
using OpenWA.Agent.Infrastructure.Storage;
using Xunit;

namespace OpenWA.Agent.Tests;

public class ReminderParserTests
{
    // Friday 11/12/2026 23:06 in Rome (UTC+1)
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 22, 6, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("Ok perfetto, mi puoi ricordare tra 5 minuti che devo bere acqua ?", "Devo bere acqua", "2026-12-11T22:11:00Z", null)]
    [InlineData("ricordami tra mezz'ora di girare l'arrosto", "Girare l'arrosto", "2026-12-11T22:36:00Z", null)]
    [InlineData("ricordami tra 2 ore che arriva il corriere", "Arriva il corriere", "2026-12-12T00:06:00Z", null)]
    [InlineData("Ricordami domani alle 9 di pagare la bolletta", "Pagare la bolletta", "2026-12-12T08:00:00Z", null)]
    [InlineData("ricordami stasera alle 11:30 di chiudere la finestra", "Chiudere la finestra", "2026-12-11T22:30:00Z", null)]
    [InlineData("ricordami alle 8 di correre", "Correre", "2026-12-12T07:00:00Z", null)]
    [InlineData("ricordami venerdì alle 10 la riunione", "Riunione", "2026-12-18T09:00:00Z", null)]
    [InlineData("ricordami ogni lunedì alle 8 di portare fuori la carta", "Portare fuori la carta", "2026-12-14T07:00:00Z", "weekly:1")]
    [InlineData("ricordami ogni giorno alle 7:30 di prendere la pastiglia", "Prendere la pastiglia", "2026-12-12T06:30:00Z", "daily")]
    [InlineData("avvisami domani alle 3 del pomeriggio per la chiamata con Luca", "Chiamata con Luca", "2026-12-12T14:00:00Z", null)]
    public void Parse_UnderstandsCommonPhrasing(string text, string expectedText, string expectedUtc, string? repeat)
    {
        var r = ReminderParser.Parse(text, Now);
        Assert.NotNull(r);
        Assert.Equal(expectedText, r.Text);
        Assert.Equal(DateTimeOffset.Parse(expectedUtc), r.DueAt);
        Assert.Equal(repeat, r.Repeat);
    }

    [Theory]
    [InlineData("ricordami di comprare il latte")]          // no time: the model decides
    [InlineData("domani alle 9 c'è la riunione")]           // no trigger word: not a reminder
    [InlineData("ricordami tra 5 minuti")]                  // nothing to remember
    [InlineData("ricordami alle 25 di dormire")]            // impossible time
    public void Parse_LeavesTheRestToTheModel(string text) => Assert.Null(ReminderParser.Parse(text, Now));

    [Fact]
    public void RepeatingReminder_KeepsTheWallClockAcrossTheSummerChange()
    {
        // 27/03/2027 08:00 CET = 07:00Z; Italy moves to summer time on Sunday 28/03.
        var sent = new DateTimeOffset(2027, 3, 27, 7, 0, 0, TimeSpan.Zero);
        var next = ReminderParser.NextAfterSent("daily", sent, sent.AddSeconds(5));
        Assert.Equal(new DateTimeOffset(2027, 3, 28, 6, 0, 0, TimeSpan.Zero), next); // 08:00 CEST
    }

    [Fact]
    public void RepeatingReminder_MissedWhileOff_SkipsToTheNextOne()
    {
        var due = new DateTimeOffset(2026, 12, 14, 7, 0, 0, TimeSpan.Zero);     // Monday 08:00
        var next = ReminderParser.NextAfterSent("weekly:1", due, due.AddDays(2)); // agent back on Wednesday
        Assert.Equal(new DateTimeOffset(2026, 12, 21, 7, 0, 0, TimeSpan.Zero), next);
    }

    [Fact]
    public void FromModel_ChecksTheDate()
    {
        var ok = ReminderParser.FromModel("chiamare Marco", "2026-12-15T18:00", null, Now);
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 17, 0, 0, TimeSpan.Zero), ok!.DueAt);
        Assert.Equal("Chiamare Marco", ok.Text);
        Assert.Null(ReminderParser.FromModel("ieri", "2026-12-10T10:00", null, Now));
        Assert.Null(ReminderParser.FromModel("troppo lontano", "2028-12-10T10:00", null, Now));
        Assert.Null(ReminderParser.FromModel("x", "domani", null, Now));
        Assert.Null(ReminderParser.FromModel("rm -rf", "2026-12-15T18:00", "every second", Now)!.Repeat);
    }

    [Fact]
    public void Describe_SaysTheDayInWords()
    {
        Assert.Equal("oggi alle 23:11", ReminderParser.Describe(Now.AddMinutes(5), null, Now));
        Assert.Equal("domani alle 09:00", ReminderParser.Describe(new DateTimeOffset(2026, 12, 12, 8, 0, 0, TimeSpan.Zero), null, Now));
        Assert.Equal("ogni lunedì alle 08:00", ReminderParser.Describe(new DateTimeOffset(2026, 12, 14, 7, 0, 0, TimeSpan.Zero), "weekly:1", Now));
    }
}

public sealed class AgentDbTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("agentdb").FullName;
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 11, 22, 0, 0, TimeSpan.Zero));
    private readonly AgentDb _db;

    public AgentDbTests() => _db = new AgentDb(Path.Combine(_dir, "agent.db"), _clock);

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void Enqueue_IgnoresTheSameMessageTwice()
    {
        Assert.True(_db.Enqueue("bot", "a@c.us", "M1", false, "{}"));
        Assert.False(_db.Enqueue("bot", "a@c.us", "M1", false, "{}"));
        Assert.True(_db.Enqueue("bot", "a@c.us", null, false, "{}"));
        Assert.True(_db.Enqueue("bot", "a@c.us", null, false, "{}"));
    }

    [Fact]
    public void Claim_TakesTheOwnerFirst_ThenInOrder()
    {
        _db.Enqueue("bot", "a@c.us", "1", false, "{}");
        _db.Enqueue("bot", "b@c.us", "2", false, "{}");
        _db.Enqueue("bot", "owner@c.us", "3", true, "{}");
        Assert.Equal("3", _db.Claim()!.MessageId);
        Assert.Equal("1", _db.Claim()!.MessageId);
        Assert.Equal("2", _db.Claim()!.MessageId);
        Assert.Null(_db.Claim());
    }

    [Fact]
    public void InterruptedMessage_IsTakenUpAgainAfterARestart()
    {
        _db.Enqueue("bot", "owner@c.us", "1", true, """{"body":"stato"}""");
        var item = _db.Claim()!;
        Assert.Null(_db.Claim());

        var restarted = new AgentDb(Path.Combine(_dir, "agent.db"), _clock);
        var (requeued, expired, _) = restarted.Recover(TimeSpan.FromHours(1));
        Assert.Equal((1, 0), (requeued, expired));
        var again = restarted.Claim()!;
        Assert.Equal(item.Id, again.Id);
        Assert.Equal(2, again.Attempts);
    }

    [Fact]
    public void OldMessage_IsNotRunAfterALongStop()
    {
        _db.Enqueue("bot", "owner@c.us", "1", true, "{}");
        _clock.Advance(TimeSpan.FromHours(2));
        var (_, expired, items) = _db.Recover(TimeSpan.FromHours(1));
        Assert.Equal(1, expired);
        Assert.True(items[0].IsOwner);
        Assert.Null(_db.Claim());
    }

    [Fact]
    public void FailingMessage_IsRetriedThenGivenUp()
    {
        _db.Enqueue("bot", "a@c.us", "1", false, "{}");
        for (var i = 1; i < AgentDb.MaxAttempts; i++)
            Assert.False(_db.Fail(_db.Claim()!.Id, "boom"));
        Assert.True(_db.Fail(_db.Claim()!.Id, "boom"));
        Assert.Null(_db.Claim());
    }

    [Fact]
    public void Purge_ForgetsHandledMessages()
    {
        _db.Enqueue("bot", "a@c.us", "1", false, "{}");
        _db.Complete(_db.Claim()!.Id);
        _db.Enqueue("bot", "a@c.us", "2", false, "{}");
        _clock.Advance(TimeSpan.FromDays(3));
        Assert.Equal(1, _db.Purge(TimeSpan.FromDays(2)));
        Assert.Equal(1, _db.PendingCount());
    }

    [Fact]
    public void Reminders_DueSentRepeatedAndCancelled()
    {
        var once = _db.AddReminder("bot", "owner@c.us", "Bere acqua", _clock.GetUtcNow().AddMinutes(5), null, false);
        var daily = _db.AddReminder("bot", "owner@c.us", "Pastiglia", _clock.GetUtcNow().AddMinutes(10), "daily", true);
        Assert.Empty(_db.DueReminders());

        _clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal([once, daily], _db.DueReminders().Select(r => r.Id));
        _db.MarkSent(once, null);
        _db.MarkSent(daily, _clock.GetUtcNow().AddDays(1));
        Assert.Empty(_db.DueReminders());
        Assert.Equal([daily], _db.ActiveReminders("owner@c.us").Select(r => r.Id));
        Assert.NotNull(_db.LastSent("owner@c.us", TimeSpan.FromHours(1)));
        Assert.Null(_db.LastSent("someone-else@c.us", TimeSpan.FromHours(1)));

        Assert.False(_db.Cancel(daily, "someone-else@c.us"));
        Assert.True(_db.Cancel(daily, "owner@c.us"));
        Assert.Empty(_db.ActiveReminders("owner@c.us"));
    }

    [Fact]
    public void Snooze_ReactivatesASingleReminder_AndCopiesARepeatingOne()
    {
        var once = _db.AddReminder("bot", "o@c.us", "Acqua", _clock.GetUtcNow(), null, false);
        _db.MarkSent(once, null);
        Assert.Equal(once, _db.Snooze(_db.GetReminder(once)!, _clock.GetUtcNow().AddMinutes(10)));
        Assert.Equal("active", _db.GetReminder(once)!.Status);

        var daily = _db.AddReminder("bot", "o@c.us", "Pastiglia", _clock.GetUtcNow(), "daily", false);
        var copy = _db.Snooze(_db.GetReminder(daily)!, _clock.GetUtcNow().AddMinutes(10));
        Assert.NotEqual(daily, copy);
        Assert.Null(_db.GetReminder(copy)!.Repeat);
    }
}

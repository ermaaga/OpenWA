using OpenWA.Agent.Core;
using OpenWA.Agent.Infrastructure.Media;
using Xunit;

namespace OpenWA.Agent.Tests;

public class MediaTests
{
    [Theory]
    [InlineData(" Riavvia n8n.\n", "Riavvia n8n.")]
    [InlineData("[BLANK_AUDIO]\n", null)]
    [InlineData(" (musica) Ciao,\n come va?", "Ciao, come va?")]
    public void CleanTranscript_DropsWhisperMarkers(string raw, string? expected) =>
        Assert.Equal(expected, MediaService.CleanTranscript(raw));

    [Fact]
    public void SpokenText_RemovesEmojiAndSaysSymbols()
    {
        var s = MediaService.SpokenText("🔋 Batteria 75% (in carica)\n🌡️ CPU 29 °C");
        Assert.Equal("Batteria 75 per cento (in carica). CPU 29 gradi", s);
        Assert.Equal(string.Empty, MediaService.SpokenText("✅ 👍"));
    }

    [Theory]
    [InlineData("voice", null, true)]
    [InlineData("audio", null, true)]
    [InlineData("unknown", "audio/ogg; codecs=opus", true)]
    [InlineData("text", null, false)]
    public void IsVoice(string type, string? mime, bool expected) =>
        Assert.Equal(expected, MediaService.IsVoice(new WebhookPayload { Type = type, Media = mime is null ? null : new WebhookMedia { Mimetype = mime } }));

    [Theory]
    [InlineData(4, 328)]
    [InlineData(1, 256)]
    [InlineData(20, 1128)]
    public void AudioContext_FitsShortNotes(int seconds, int expected) =>
        Assert.Equal(expected, MediaService.AudioContext(44 + seconds * 32000L));

    [Fact]
    public void AudioContext_LongNotesUseTheFullWindow() => Assert.Null(MediaService.AudioContext(44 + 26 * 32000L));

    [Fact]
    public void Videos_AreRecognised()
    {
        Assert.True(MediaService.IsVideo(new WebhookPayload { Type = "video" }));
        Assert.True(MediaService.IsVideo(new WebhookPayload { Type = "unknown", Media = new WebhookMedia { Mimetype = "video/mp4" } }));
        Assert.False(MediaService.IsVideo(new WebhookPayload { Type = "image" }));
    }

    [Fact]
    public void Stickers_AreNotImages()
    {
        Assert.True(MediaService.IsImage(new WebhookPayload { Type = "image" }));
        Assert.False(MediaService.IsImage(new WebhookPayload { Type = "sticker", Media = new WebhookMedia { Mimetype = "image/webp" } }));
    }
}

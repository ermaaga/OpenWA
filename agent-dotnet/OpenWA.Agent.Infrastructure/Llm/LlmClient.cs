using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using OpenWA.Agent.Core;

namespace OpenWA.Agent.Infrastructure.Llm;

/// <summary>
/// The text model (OpenAI-compatible endpoint) for routing, classification and summaries. On NVIDIA the model's
/// "thinking" is switched off: for these short JSON answers it adds 3-60 seconds and nothing useful.
/// </summary>
public sealed partial class LlmClient
{
    private readonly AgentOptions _o;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(120) };

    public LlmClient(IOptions<AgentOptions> options) => _o = options.Value;

    public async Task<string> CompleteAsync(string system, string user, CancellationToken ct, int maxTokens = 1500)
    {
        var body = new Dictionary<string, object?>
        {
            ["model"] = _o.ModelId,
            ["messages"] = new object[] { new { role = "system", content = system }, new { role = "user", content = user } },
            ["max_tokens"] = maxTokens,
            ["temperature"] = 0.2,
        };
        if (_o.LlmProvider.Equals("NVIDIA", StringComparison.OrdinalIgnoreCase))
            body["chat_template_kwargs"] = new { enable_thinking = false };

        using var req = new HttpRequestMessage(HttpMethod.Post, _o.LlmEndpoint.TrimEnd('/') + "/chat/completions")
        {
            Content = JsonContent.Create(body),
        };
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _o.ApiKey);
        using var res = await _http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new HttpRequestException($"modello: HTTP {(int)res.StatusCode} {text[..Math.Min(text.Length, 200)]}");
        using var doc = JsonDocument.Parse(text);
        var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").TryGetProperty("content", out var c) &&
                      c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
        return ThinkRx().Replace(content, string.Empty).Trim();
    }

    [GeneratedRegex(@"<think>.*?</think>", RegexOptions.Singleline)]
    private static partial Regex ThinkRx();
}

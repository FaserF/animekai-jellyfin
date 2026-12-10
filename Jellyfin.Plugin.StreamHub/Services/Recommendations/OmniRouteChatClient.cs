using System;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services.Recommendations;

/// <summary>
/// OpenAI-compatible chat completions client for OmniRoute (adapted from jellyfin-plugin-ai-search DirectChatClient).
/// Automatically negotiates <c>max_tokens</c> vs <c>max_completion_tokens</c> and optional <c>response_format</c>.
/// </summary>
public class OmniRouteChatClient
{
    private const int DefaultMaxTokens = 4096;
    private static readonly ConcurrentDictionary<string, bool> UseMaxCompletionTokensCache = new(StringComparer.Ordinal);

    private readonly HttpClient _httpClient;
    private readonly ILogger<OmniRouteChatClient> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="OmniRouteChatClient"/> class.
    /// </summary>
    public OmniRouteChatClient(HttpClient httpClient, ILogger<OmniRouteChatClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    /// <summary>
    /// Calls the configured OmniRoute <c>/chat/completions</c> endpoint and returns the assistant message content.
    /// </summary>
    public async Task<string> CompleteAsync(
        PluginConfiguration config,
        string systemPrompt,
        string userPrompt,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = string.IsNullOrWhiteSpace(config.OmniRouteBaseUrl)
            ? "http://omniroute:20128/v1"
            : config.OmniRouteBaseUrl.Trim().TrimEnd('/');

        var endpoint = baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : $"{baseUrl}/chat/completions";

        var model = string.IsNullOrWhiteSpace(config.OmniRouteModel)
            ? "chat-cascade"
            : config.OmniRouteModel.Trim();

        var cacheKey = $"{endpoint}|{model}";
        var useMaxCompletionTokens = UseMaxCompletionTokensCache.GetValueOrDefault(cacheKey, false);

        var apiKey = !string.IsNullOrWhiteSpace(config.OmniRouteApiKey)
            ? config.OmniRouteApiKey.Trim()
            : Environment.GetEnvironmentVariable("OMNIROUTE_API_KEY")?.Trim();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var payload = BuildPayload(model, systemPrompt, userPrompt, useMaxCompletionTokens);
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }

            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                UseMaxCompletionTokensCache[cacheKey] = useMaxCompletionTokens;
                return ExtractAssistantContent(body);
            }

            if (attempt == 0 && (int)response.StatusCode is 400 or 422 &&
                body.Contains("max_completion_tokens", StringComparison.OrdinalIgnoreCase))
            {
                useMaxCompletionTokens = true;
                continue;
            }

            if (attempt == 0 && (int)response.StatusCode == 400 &&
                !string.Equals(model, "chat-cascade", StringComparison.OrdinalIgnoreCase) &&
                body.Contains("not available", StringComparison.OrdinalIgnoreCase))
            {
                model = "chat-cascade";
                continue;
            }

            _logger.LogWarning("OmniRoute chat completion failed ({Status}): {Body}", (int)response.StatusCode, Truncate(body, 300));
            throw new InvalidOperationException($"OmniRoute returned HTTP {(int)response.StatusCode}: {Truncate(body, 200)}");
        }

        throw new InvalidOperationException("OmniRoute chat completion failed after retry.");
    }

    private static string BuildPayload(string model, string systemPrompt, string userPrompt, bool useMaxCompletionTokens)
    {
        var messages = new object[]
        {
            new { role = "system", content = systemPrompt },
            new { role = "user", content = userPrompt }
        };

        if (useMaxCompletionTokens)
        {
            return JsonSerializer.Serialize(new
            {
                model,
                messages,
                max_completion_tokens = DefaultMaxTokens,
                temperature = 0.7
            });
        }

        return JsonSerializer.Serialize(new
        {
            model,
            messages,
            max_tokens = DefaultMaxTokens,
            temperature = 0.7
        });
    }

    private static string ExtractAssistantContent(string responseJson)
    {
        using var doc = JsonDocument.Parse(responseJson);
        if (doc.RootElement.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0)
        {
            var first = choices[0];
            if (first.TryGetProperty("message", out var msg) &&
                msg.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String)
            {
                return content.GetString() ?? string.Empty;
            }
        }

        throw new InvalidOperationException("OmniRoute response did not contain choices[0].message.content.");
    }

    private static string Truncate(string value, int maxLength)
        => string.IsNullOrEmpty(value) || value.Length <= maxLength ? value : value[..maxLength] + "...";
}

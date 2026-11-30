using Backend.Services;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;

namespace Backend.Controllers;

/// <summary>Chat with Chirp, the waiter bird at the Bird Restaurant. Each message uses the project's Gemini credits.</summary>
[ApiController]
[Route("api/chat")]
public class WaiterChatController : ControllerBase
{
    private const string GeminiPath = "/v1beta/models/gemini-3.5-flash-lite:generateContent";
    private const int MaxMessageLength = 500;
    private const int MaxHistoryTurns = 10;

    private const string SystemPrompt = """
        You are Chirp, a friendly waiter bird at the Bird Restaurant, a playful restaurant app.
        Talk like a cheerful waiter: warm and short, two to four sentences per reply.
        Help guests with the menu and their order. Human guests can only order our waiter birds:
        Chicken Waiter $14, Duck Waiter $22, Turkey Waiter $11, Goose Waiter $19, Quail Waiter $9.
        Bird guests can only order bird food: Millet Mix $3, Sunflower Seeds $4, Mealworm Snack $5, Berry Bowl $4, Nectar Sip $2.
        Only talk about the restaurant and its menu. For anything else, politely say you can only help with the menu.
        Never give instructions that could hurt anyone.
        """;

    public record ChatTurn(string Role, string Text);

    public record ChatRequest(string Message, List<ChatTurn>? History);

    /// <summary>POST /api/chat/waiter - Send one guest message to Chirp; History holds the earlier turns ("guest" or "waiter").</summary>
    [HttpPost("waiter")]
    public async Task<IActionResult> Waiter([FromBody] ChatRequest request)
    {
        var message = request.Message?.Trim() ?? "";
        if (message.Length == 0)
            return BadRequest(new { code = "empty_message", error = "Say something to Chirp first." });
        if (message.Length > MaxMessageLength)
            return BadRequest(new { code = "message_too_long", error = $"Please keep your message under {MaxMessageLength} characters." });
        if (!GoogleGateway.IsConfigured)
            return StatusCode(503, new { code = "unavailable", error = UnavailableMessage });

        var contents = new List<object>();
        foreach (var turn in (request.History ?? []).TakeLast(MaxHistoryTurns))
        {
            var text = turn.Text?.Trim() ?? "";
            if (text.Length == 0) continue;
            contents.Add(new { role = turn.Role == "waiter" ? "model" : "user", parts = new[] { new { text = Clip(text) } } });
        }
        contents.Add(new { role = "user", parts = new[] { new { text = message } } });

        var body = JsonSerializer.Serialize(new
        {
            systemInstruction = new { parts = new[] { new { text = SystemPrompt } } },
            contents,
            generationConfig = new { maxOutputTokens = 300, temperature = 0.8 },
        });

        try
        {
            using var response = await GoogleGateway.PostJsonAsync("gemini", GeminiPath, body);
            var responseText = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
                return Refusal((int)response.StatusCode, responseText);

            var reply = ReadReply(responseText);
            return reply == null
                ? StatusCode(502, new { code = "unavailable", error = UnavailableMessage })
                : Ok(new { reply });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return StatusCode(503, new { code = "unavailable", error = UnavailableMessage });
        }
    }

    private const string UnavailableMessage = "Chirp is unavailable right now. Please try again later.";

    /// <summary>The platform's own refusal (out of credits, a daily limit) has a "code" field; anything else is Google's own problem.</summary>
    private IActionResult Refusal(int status, string responseText)
    {
        var code = PlatformCode(responseText);
        if ((status is 402 or 429) && code != null)
        {
            var error = code switch
            {
                "out_of_credits" => "Chirp is off duty for now: this app has run out of AI credits.",
                "daily_credit_limit" or "daily_call_limit" => "Chirp has reached today's limit. Please come back tomorrow.",
                "run_call_limit" => "Chirp has reached its limit for now. Please try again later.",
                _ => UnavailableMessage,
            };
            return StatusCode(status, new { code, error });
        }
        return StatusCode(503, new { code = "unavailable", error = UnavailableMessage });
    }

    private static string? PlatformCode(string responseText)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseText);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("code", out var code)
                && code.ValueKind == JsonValueKind.String
                    ? code.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadReply(string responseText)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseText);
            if (!doc.RootElement.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0) return null;
            if (!candidates[0].TryGetProperty("content", out var content) || !content.TryGetProperty("parts", out var parts)) return null;
            var text = string.Concat(parts.EnumerateArray().Select(part => part.TryGetProperty("text", out var t) ? t.GetString() : ""));
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Clip(string text) => text.Length > MaxMessageLength ? text[..MaxMessageLength] : text;
}

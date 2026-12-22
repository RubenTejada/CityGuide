using System.Net.Http.Json;
using System.Text.Json;

namespace CityGuide.Agent;

/// <summary>
/// Claude API enrichment client (forced tool call). Fallback provider — the
/// agent prefers AzureOpenAiClient when an Azure OpenAI endpoint is configured.
/// </summary>
public class ClaudeClient(HttpClient http, string apiKey, string model) : IEnrichmentClient
{
    public async Task<Enrichment> EnrichAsync(DiscoveredPlace place, string? categoryPrompt = null)
    {
        JsonElement arguments = await CallToolAsync(
            EnrichmentPrompt.ToolName, EnrichmentPrompt.ToolDescription, EnrichmentPrompt.Schema,
            EnrichmentPrompt.UserMessage(place, categoryPrompt));
        return EnrichmentPrompt.Parse(arguments);
    }

    public async Task<Dictionary<int, string>> ClassifyEventsAsync(
        IReadOnlyList<ScrapedEvent> events, bool screen = false)
    {
        JsonElement arguments = await CallToolAsync(
            EventCategories.ToolName, EventCategories.ToolDescription, EventCategories.Schema(screen),
            EventCategories.UserMessage(events, screen), temperature: 0);
        return EventCategories.Parse(arguments, events.Count, screen);
    }

    public async Task<Dictionary<int, string>> ClassifyCuisinesAsync(IReadOnlyList<CuisineCandidate> places)
    {
        JsonElement arguments = await CallToolAsync(
            PlaceCuisines.ToolName, PlaceCuisines.ToolDescription, PlaceCuisines.Schema,
            PlaceCuisines.UserMessage(places), temperature: 0);
        return PlaceCuisines.Parse(arguments, places.Count);
    }

    public async Task<StructuredMenu?> StructureMenuAsync(
        string placeName, string cityName, string menuText)
    {
        JsonElement arguments = await CallToolAsync(
            MenuPrompt.ToolName, MenuPrompt.ToolDescription, MenuPrompt.Schema,
            MenuPrompt.UserMessage(placeName, cityName, menuText),
            temperature: 0, maxTokens: MenuPrompt.MaxAnswerTokens);
        return MenuPrompt.Parse(arguments);
    }

    public async Task<IReadOnlyList<AgendaEvent>> ReadAgendaAsync(
        string placeName, string cityName, string pageUrl, string pageText)
    {
        JsonElement arguments = await CallToolAsync(
            EventAgendaPrompt.ToolName, EventAgendaPrompt.ToolDescription, EventAgendaPrompt.Schema,
            EventAgendaPrompt.UserMessage(placeName, cityName, pageUrl, pageText), temperature: 0);
        return EventAgendaPrompt.Parse(arguments, pageText);
    }

    public async Task<IReadOnlyList<TicketEvent>> ReadTicketPageAsync(
        string sourceName, string pageUrl, string pageText)
    {
        JsonElement arguments = await CallToolAsync(
            TicketPagePrompt.ToolName, TicketPagePrompt.ToolDescription, TicketPagePrompt.Schema,
            TicketPagePrompt.UserMessage(sourceName, pageUrl, pageText), temperature: 0);
        return TicketPagePrompt.Parse(arguments, pageText);
    }

    public async Task<IReadOnlyList<FeedEvent>> ReadFeedEventsAsync(
        string placeName, string cityName, IReadOnlyList<InstagramPost> posts)
    {
        JsonElement arguments = await CallToolAsync(
            InstagramEventPrompt.ToolName, InstagramEventPrompt.ToolDescription,
            InstagramEventPrompt.Schema,
            Content(InstagramEventPrompt.UserMessage(placeName, cityName, posts)), temperature: 0);
        return InstagramEventPrompt.Parse(arguments, posts);
    }

    public async Task<Dictionary<int, Dictionary<string, string>>> TranslateAsync(
        IReadOnlyList<TranslationRequest> entries)
    {
        JsonElement arguments = await CallToolAsync(
            Translation.ToolName, Translation.ToolDescription, Translation.Schema,
            Translation.UserMessage(entries), temperature: 0, maxTokens: Translation.MaxAnswerTokens);
        return Translation.Parse(arguments, entries);
    }

    public async Task<ArticlePlan?> PlanArticleAsync(ArticleBrief brief)
    {
        JsonElement arguments = await CallToolAsync(
            ArticlePlanPrompt.ToolName, ArticlePlanPrompt.ToolDescription, ArticlePlanPrompt.Schema(brief),
            ArticlePlanPrompt.UserMessage(brief), temperature: 0.7);
        return ArticlePlanPrompt.Parse(arguments, brief);
    }

    public async Task<ArticleDraft?> WriteArticleAsync(
        string cityName, ArticlePlan plan, IReadOnlyList<Headline> headlines,
        IReadOnlyList<ArticleCandidate> candidates)
    {
        JsonElement arguments = await CallToolAsync(
            ArticleWritePrompt.ToolName, ArticleWritePrompt.ToolDescription, ArticleWritePrompt.Schema,
            ArticleWritePrompt.UserMessage(cityName, plan, headlines, candidates),
            temperature: 0.8, maxTokens: ArticleWritePrompt.MaxAnswerTokens);
        return ArticleWritePrompt.Parse(arguments, candidates.Count);
    }

    public async Task<Dictionary<int, ImageFocus>> LocateSubjectsAsync(IReadOnlyList<string> imageUrls)
    {
        JsonElement arguments = await CallToolAsync(
            ImageFocusPrompt.ToolName, ImageFocusPrompt.ToolDescription, ImageFocusPrompt.Schema,
            Content(ImageFocusPrompt.UserMessage(imageUrls)), temperature: 0);
        return ImageFocusPrompt.Parse(arguments, imageUrls.Count);
    }

    /// <summary>One forced tool call, returning its input. <paramref name="temperature"/>
    /// is 0 where the answer is a label, so two runs agree, and 1 for the descriptions.</summary>
    private async Task<JsonElement> CallToolAsync(
        string toolName, string toolDescription, object schema, object userContent,
        double temperature = 1, int maxTokens = 2048)
    {
        var payload = new
        {
            model,
            temperature,
            // Room for the batched event classification; a description never nears it.
            // A translation batch does, and asks for its own.
            max_tokens = maxTokens,
            tools = new object[]
            {
                new
                {
                    name = toolName,
                    description = toolDescription,
                    input_schema = schema,
                },
            },
            tool_choice = new { type = "tool", name = toolName },
            messages = new object[]
            {
                new { role = "user", content = userContent },
            },
        };

        var request = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
        {
            Content = JsonContent.Create(payload),
        };
        request.Headers.Add("x-api-key", apiKey);
        request.Headers.Add("anthropic-version", "2023-06-01");

        HttpResponseMessage response = await http.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Claude API failed ({(int)response.StatusCode}): {await response.Content.ReadAsStringAsync()}");
        }

        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (JsonElement block in doc.RootElement.GetProperty("content").EnumerateArray())
        {
            if (block.GetProperty("type").GetString() != "tool_use")
            {
                continue;
            }

            return block.GetProperty("input").Clone();
        }

        throw new InvalidOperationException("Claude response contained no tool_use block.");
    }

    /// <summary>A multimodal user message in the shape the Messages API takes: text
    /// blocks as they are, an image as the address the model fetches it from — or, for
    /// a data address, which the Messages API does not fetch, as the bytes it carries.</summary>
    private static object[] Content(IReadOnlyList<PromptPart> parts) =>
    [
        .. parts.Select(part => part.Text is not null
            ? new { type = "text", text = part.Text }
            : part.ImageUrl!.StartsWith("data:", StringComparison.Ordinal)
                ? (object)new
                {
                    type = "image",
                    source = new
                    {
                        type = "base64",
                        media_type = part.ImageUrl[5..part.ImageUrl.IndexOf(';')],
                        data = part.ImageUrl[(part.ImageUrl.IndexOf(',') + 1)..],
                    },
                }
                : new { type = "image", source = new { type = "url", url = part.ImageUrl } }),
    ];
}

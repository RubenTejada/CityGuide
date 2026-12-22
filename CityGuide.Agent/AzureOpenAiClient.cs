using System.Net.Http.Json;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;

namespace CityGuide.Agent;

/// <summary>
/// Azure OpenAI enrichment client (chat completions with a forced function
/// call). Authenticates without keys: the Azure CLI login — "az login" in
/// development, the azure/login step on the GitHub runner — and a managed
/// identity where there is no CLI. Requires the "Cognitive Services OpenAI User"
/// role on the Azure OpenAI account. An explicit ApiKey in config takes
/// precedence when set.
/// </summary>
/// <remarks>
/// Not DefaultAzureCredential: it asks for a managed identity before the CLI, and a
/// GitHub runner is an Azure VM whose metadata endpoint answers the probe with
/// nothing usable. That answer is a failure, not an absence, so the chain stopped
/// there ("ManagedIdentityCredential authentication failed: Value cannot be null.
/// (Parameter 'bytes')") and every model call of the pass failed, on and off,
/// while the CLI login that would have worked sat unused.
/// </remarks>
public class AzureOpenAiClient(HttpClient http, AzureOpenAiConfig config) : IEnrichmentClient
{
    private static readonly string[] Scopes = ["https://cognitiveservices.azure.com/.default"];

    private readonly TokenCredential _credential =
        new ChainedTokenCredential(new AzureCliCredential(), new ManagedIdentityCredential());
    private AccessToken _token;

    private async Task<string> GetTokenAsync()
    {
        if (_token.Token is null || _token.ExpiresOn <= DateTimeOffset.UtcNow.AddMinutes(2))
        {
            _token = await _credential.GetTokenAsync(new TokenRequestContext(Scopes), CancellationToken.None);
        }

        return _token.Token;
    }

    public async Task<Enrichment> EnrichAsync(DiscoveredPlace place, string? categoryPrompt = null)
    {
        JsonElement? arguments = await CallToolAsync(
            EnrichmentPrompt.ToolName, EnrichmentPrompt.ToolDescription, EnrichmentPrompt.Schema,
            EnrichmentPrompt.UserMessage(place, categoryPrompt), place.Name);
        // The content filter occasionally trips on nightlife venues; create the
        // draft without a description rather than losing the place.
        return arguments is null
            ? new Enrichment("", [], "", "", "", "", "")
            : EnrichmentPrompt.Parse(arguments.Value);
    }

    public async Task<Dictionary<int, string>> ClassifyEventsAsync(
        IReadOnlyList<ScrapedEvent> events, bool screen = false)
    {
        JsonElement? arguments = await CallToolAsync(
            EventCategories.ToolName, EventCategories.ToolDescription, EventCategories.Schema(screen),
            EventCategories.UserMessage(events, screen), "cartelera", temperature: 0);
        return arguments is null ? [] : EventCategories.Parse(arguments.Value, events.Count, screen);
    }

    public async Task<Dictionary<int, string>> ClassifyCuisinesAsync(IReadOnlyList<CuisineCandidate> places)
    {
        JsonElement? arguments = await CallToolAsync(
            PlaceCuisines.ToolName, PlaceCuisines.ToolDescription, PlaceCuisines.Schema,
            PlaceCuisines.UserMessage(places), "cocinas", temperature: 0);
        return arguments is null ? [] : PlaceCuisines.Parse(arguments.Value, places.Count);
    }

    public async Task<StructuredMenu?> StructureMenuAsync(
        string placeName, string cityName, string menuText)
    {
        JsonElement? arguments = await CallToolAsync(
            MenuPrompt.ToolName, MenuPrompt.ToolDescription, MenuPrompt.Schema,
            MenuPrompt.UserMessage(placeName, cityName, menuText), placeName,
            temperature: 0, maxTokens: MenuPrompt.MaxAnswerTokens);
        return arguments is null ? null : MenuPrompt.Parse(arguments.Value);
    }

    public async Task<IReadOnlyList<AgendaEvent>> ReadAgendaAsync(
        string placeName, string cityName, string pageUrl, string pageText)
    {
        JsonElement? arguments = await CallToolAsync(
            EventAgendaPrompt.ToolName, EventAgendaPrompt.ToolDescription, EventAgendaPrompt.Schema,
            EventAgendaPrompt.UserMessage(placeName, cityName, pageUrl, pageText), placeName,
            temperature: 0);
        return arguments is null ? [] : EventAgendaPrompt.Parse(arguments.Value, pageText);
    }

    public async Task<IReadOnlyList<TicketEvent>> ReadTicketPageAsync(
        string sourceName, string pageUrl, string pageText)
    {
        JsonElement? arguments = await CallToolAsync(
            TicketPagePrompt.ToolName, TicketPagePrompt.ToolDescription, TicketPagePrompt.Schema,
            TicketPagePrompt.UserMessage(sourceName, pageUrl, pageText), sourceName,
            temperature: 0);
        return arguments is null ? [] : TicketPagePrompt.Parse(arguments.Value, pageText);
    }

    public async Task<IReadOnlyList<FeedEvent>> ReadFeedEventsAsync(
        string placeName, string cityName, IReadOnlyList<InstagramPost> posts)
    {
        JsonElement? arguments = await CallToolAsync(
            InstagramEventPrompt.ToolName, InstagramEventPrompt.ToolDescription,
            InstagramEventPrompt.Schema,
            Content(InstagramEventPrompt.UserMessage(placeName, cityName, posts)), placeName,
            temperature: 0);
        return arguments is null ? [] : InstagramEventPrompt.Parse(arguments.Value, posts);
    }

    public async Task<Dictionary<int, Dictionary<string, string>>> TranslateAsync(
        IReadOnlyList<TranslationRequest> entries)
    {
        JsonElement? arguments = await CallToolAsync(
            Translation.ToolName, Translation.ToolDescription, Translation.Schema,
            Translation.UserMessage(entries), entries[0].Name,
            temperature: 0, maxTokens: Translation.MaxAnswerTokens);
        return arguments is null ? [] : Translation.Parse(arguments.Value, entries);
    }

    public async Task<ArticlePlan?> PlanArticleAsync(ArticleBrief brief)
    {
        JsonElement? arguments = await CallToolAsync(
            ArticlePlanPrompt.ToolName, ArticlePlanPrompt.ToolDescription, ArticlePlanPrompt.Schema(brief),
            ArticlePlanPrompt.UserMessage(brief), brief.CityName, temperature: 0.7);
        return arguments is null ? null : ArticlePlanPrompt.Parse(arguments.Value, brief);
    }

    public async Task<ArticleDraft?> WriteArticleAsync(
        string cityName, ArticlePlan plan, IReadOnlyList<Headline> headlines,
        IReadOnlyList<ArticleCandidate> candidates)
    {
        JsonElement? arguments = await CallToolAsync(
            ArticleWritePrompt.ToolName, ArticleWritePrompt.ToolDescription, ArticleWritePrompt.Schema,
            ArticleWritePrompt.UserMessage(cityName, plan, headlines, candidates), plan.Topic,
            temperature: 0.8, maxTokens: ArticleWritePrompt.MaxAnswerTokens);
        return arguments is null ? null : ArticleWritePrompt.Parse(arguments.Value, candidates.Count);
    }

    public async Task<Dictionary<int, ImageFocus>> LocateSubjectsAsync(IReadOnlyList<string> imageUrls)
    {
        JsonElement? arguments = await CallToolAsync(
            ImageFocusPrompt.ToolName, ImageFocusPrompt.ToolDescription, ImageFocusPrompt.Schema,
            Content(ImageFocusPrompt.UserMessage(imageUrls)), "fotos", temperature: 0);
        return arguments is null ? [] : ImageFocusPrompt.Parse(arguments.Value, imageUrls.Count);
    }

    /// <summary>
    /// One forced function call, returning its arguments — null when Azure's
    /// content filter refused the request, which callers answer with an empty
    /// result instead of losing the whole item. <paramref name="temperature"/> is 1
    /// for the descriptions (they read better with some variety) and 0 where the
    /// answer is a label, so two runs over the same events agree.
    /// </summary>
    private async Task<JsonElement?> CallToolAsync(
        string toolName, string toolDescription, object schema, object userContent, string subject,
        double temperature = 1, int maxTokens = 2048)
    {
        var payload = new
        {
            temperature,
            // Room for the batched event classification; a description never nears it.
            // A translation batch does, and asks for its own.
            max_tokens = maxTokens,
            tools = new object[]
            {
                new
                {
                    type = "function",
                    function = new
                    {
                        name = toolName,
                        description = toolDescription,
                        parameters = schema,
                    },
                },
            },
            tool_choice = new { type = "function", function = new { name = toolName } },
            messages = new object[]
            {
                new { role = "user", content = userContent },
            },
        };

        string url = $"{config.Endpoint.TrimEnd('/')}/openai/deployments/{config.Deployment}"
            + $"/chat/completions?api-version={config.ApiVersion}";

        // Over-quota deployments stall or 429 for up to a minute; retry with
        // backoff instead of failing the item.
        HttpResponseMessage? response = null;
        for (int attempt = 1; ; attempt++)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(payload) };
            if (!string.IsNullOrEmpty(config.ApiKey))
            {
                request.Headers.Add("api-key", config.ApiKey);
            }
            else
            {
                request.Headers.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await GetTokenAsync());
            }

            try
            {
                response = await http.SendAsync(request);
                if (response.IsSuccessStatusCode)
                {
                    break;
                }

                string body = await response.Content.ReadAsStringAsync();
                if (body.Contains("content_filter", StringComparison.Ordinal))
                {
                    Console.Error.WriteLine($"    (content filter en '{subject}')");
                    return null;
                }

                bool retryable = (int)response.StatusCode is 429 or >= 500;
                if (!retryable || attempt == 3)
                {
                    throw new InvalidOperationException(
                        $"Azure OpenAI failed ({(int)response.StatusCode}): {body}");
                }

                TimeSpan delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(30 * attempt);
                await Task.Delay(delay);
            }
            catch (TaskCanceledException) when (attempt < 3)
            {
                await Task.Delay(TimeSpan.FromSeconds(30 * attempt));
            }
        }

        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement message = doc.RootElement.GetProperty("choices")[0].GetProperty("message");
        if (message.TryGetProperty("tool_calls", out JsonElement toolCalls)
            && toolCalls.ValueKind == JsonValueKind.Array && toolCalls.GetArrayLength() > 0)
        {
            string arguments = toolCalls[0].GetProperty("function").GetProperty("arguments").GetString() ?? "{}";
            using JsonDocument args = JsonDocument.Parse(arguments);
            return args.RootElement.Clone();
        }

        throw new InvalidOperationException("Azure OpenAI response contained no tool call.");
    }

    /// <summary>A multimodal user message in the shape chat completions takes: text
    /// parts as they are, an image as the address the model fetches it from.</summary>
    private static object[] Content(IReadOnlyList<PromptPart> parts) =>
    [
        .. parts.Select(part => part.Text is not null
            ? new { type = "text", text = part.Text }
            : (object)new { type = "image_url", image_url = new { url = part.ImageUrl } }),
    ];
}

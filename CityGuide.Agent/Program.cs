using CityGuide.Agent;
using Microsoft.Extensions.Configuration;

AgentConfig config = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json")
    .AddUserSecrets<AgentConfig>(optional: true)
    .AddEnvironmentVariables()
    .Build()
    .Get<AgentConfig>() ?? new AgentConfig();

if (string.IsNullOrEmpty(config.Umbraco.ClientSecret))
{
    Console.Error.WriteLine("""
        Missing configuration. Set via user-secrets or environment variables:
          dotnet user-secrets set "Umbraco:ClientId" "umbraco-back-office-<api-user-name>"
          dotnet user-secrets set "Umbraco:ClientSecret" "<api-user-secret>"
        The Umbraco API user is created in the backoffice: Users → API Users → Create.
        Optional, needed only for the Google-discovery Runs:
          dotnet user-secrets set "Google:ApiKey" "<google-places-api-key>"
        The enrichment model is Azure OpenAI (AzureOpenAI:Endpoint in appsettings.json,
        keyless auth via "az login" locally / managed identity in Azure), with
        Anthropic:ApiKey as fallback provider.
        """);
    return 1;
}

// --section limits the run to one part of the site ("--section eventos",
// "--section restaurantes", repeatable or comma-separated). A slug matches when
// it is any segment of a Run's ParentPath, so both a category ("tiendas") and a
// subcategory ("farmacias") work; "cines" and "eventos" select those syncs.
// Without it every run and sync executes, as before.
//
// A selector may also name several segments in a row
// ("santiago/empresas-y-servicios"), which is the only way to say one section of
// one city: the city slug and the section slug are each a segment, so naming both
// separately selects every section of that city *and* that section in every city,
// and paying for Santo Domingo's queries is exactly what a run scoped to a new
// city is trying to avoid.
var sections = new List<string[]>(
    args.SkipWhile(a => a != "--section").Skip(1).Take(1)
        .SelectMany(a => a.Split(',', StringSplitOptions.RemoveEmptyEntries))
        .Select(a => a.Trim().Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries)));
bool SectionSelected(string path)
{
    if (sections.Count == 0)
    {
        return true;
    }

    string[] segments = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
    // A path shorter than the selector cannot contain it — the site root ("/") and the
    // city above a "city/section" selector both have to answer no, not throw.
    return sections.Any(selector => segments.Length >= selector.Length && Enumerable
        .Range(0, segments.Length - selector.Length + 1)
        .Any(start => selector
            .Select((segment, i) => segments[start + i].Equals(segment, StringComparison.OrdinalIgnoreCase))
            .All(match => match)));
}
if (sections.Count > 0)
{
    Console.WriteLine($"Secciones seleccionadas: {string.Join(", ", sections.Select(s => string.Join('/', s)))}");
}

// --query narrows discovery to the searches whose text contains one of the given
// fragments ("--query "sports bar,vista""), on top of --section. A section is asked
// through dozens of queries and a paid pass repeats every one of them whose cooldown
// has run out — hundreds of new places and their model calls — when all a themed
// article needs is the two or three searches written for it. A fragment that matches
// nothing is a typo, and stops the run before it spends anything.
string[] queryFragments =
[
    .. args.SkipWhile(a => a != "--query").Skip(1).Take(1)
        .SelectMany(a => a.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)),
];
bool QuerySelected(RunConfig run) =>
    queryFragments.Length == 0
    || queryFragments.Any(f => run.Query.Contains(f, StringComparison.OrdinalIgnoreCase));
if (args.Contains("--query"))
{
    List<RunConfig> selectedRuns =
        [.. config.Runs.Where(r => SectionSelected(r.ParentPath) && QuerySelected(r))];
    if (queryFragments.Length == 0 || selectedRuns.Count == 0)
    {
        Console.Error.WriteLine(
            "--query no coincide con ninguna búsqueda de las secciones seleccionadas. Ejemplo: "
            + "dotnet run -- --paid --section santiago --query \"sports bar,vista panorámica\"");
        return 1;
    }

    Console.WriteLine($"Búsquedas seleccionadas ({selectedRuns.Count}):");
    foreach (RunConfig selected in selectedRuns)
    {
        Console.WriteLine($"  {selected.Query} -> {selected.ParentPath}");
    }
}

// The agent publishes what it writes ("Umbraco:PublishImmediately"), and at the end of
// the pass it also releases the drafts earlier passes left behind, under the sections it
// covered (every Run's parent path, or only the selected ones with --section). --publish
// forces that sweep when the agent is configured to draft instead.
bool publishSections = config.Umbraco.PublishImmediately || args.Contains("--publish");

// Everything the agent talks to is free except two: Google Places, billed per request
// on the priciest SKU because its answers carry a rating, and the enrichment model,
// billed per token. Neither is used unless the run asks for it with --paid. What is
// left needs no permission to spend: the cinema catalogue (Caribbean, TMDb, OMDb and
// the trailer search), the event portals, the plaza links and the publishing sweep.
// Both are turned off by emptying their credentials, which is a state the agent
// already knows how to run in — discovery skips itself, the backfill does not start,
// and every Google lookup answers "nothing found" without leaving the process.
bool paid = args.Contains("--paid");
if (!paid)
{
    config.Google.ApiKey = "";
    config.AzureOpenAI.Endpoint = "";
    config.Anthropic.ApiKey = "";
    Console.WriteLine(
        "Modo gratuito: sin Google ni modelo de enriquecimiento. Corren los cines, los "
        + "eventos, el enlace de plazas y la publicación. --paid hace el pase completo.");
}

// Every external request goes through the throttler: minimum interval + jitter
// per host, so no portal or API ever sees a burst. Slow but never blocked.
using var http = new HttpClient(new ThrottlingHandler(
    TimeSpan.FromSeconds(config.Throttle.SecondsBetweenRequests),
    new Uri(config.Umbraco.BaseUrl).Host))
{
    // Azure OpenAI stalls requests well past the 100s default when the
    // deployment is over its tokens-per-minute quota; give them room.
    Timeout = TimeSpan.FromMinutes(5),
};
var google = new GooglePlacesClient(http, config.Google.ApiKey);
var umbraco = new UmbracoClient(http, config.Umbraco);

// Enrichment (the only LLM step): prefer Azure OpenAI, fall back to Anthropic.
IEnrichmentClient? enricher = !string.IsNullOrEmpty(config.AzureOpenAI.Endpoint)
    ? new AzureOpenAiClient(http, config.AzureOpenAI)
    : !string.IsNullOrEmpty(config.Anthropic.ApiKey)
        ? new ClaudeClient(http, config.Anthropic.ApiKey, config.Anthropic.Model)
        : null;
Console.WriteLine($"Enrichment model: {enricher switch
{
    AzureOpenAiClient => $"Azure OpenAI ({config.AzureOpenAI.Deployment})",
    ClaudeClient => $"Anthropic ({config.Anthropic.Model})",
    _ => "none",
}}");

bool discoveryEnabled = !string.IsNullOrEmpty(config.Google.ApiKey) && enricher is not null;
if (!discoveryEnabled && config.Runs.Count > 0)
{
    Console.WriteLine(paid
        ? "Google key or enrichment model not configured — skipping discovery runs."
        : "Descubrimiento de lugares omitido (modo gratuito).");
}

// The main image of a place, from the cheapest source that has one: Wikimedia for a
// landmark, the site's own og:image for a business, Google last (see PlacePhotos).
// Shared by every caller that needs one — creating a place, completing a place the CMS
// already has, the backfill and the event venues — so a photo failure is reported the
// same way everywhere and never blocks the write it was meant to illustrate.
var web = new WebFiles(http);
var photos = new PlacePhotos(google, new FreePhotos(web), umbraco);

Task<Guid?> UploadPhotoAsync(DiscoveredPlace place, string routePath, GeoArea? cityArea) =>
    photos.UploadAsync(place.Name, () => Task.FromResult(place.Photo), routePath, place.Types,
        place.Website, routePath.Trim('/').Split('/').FirstOrDefault()?.Replace('-', ' '), cityArea);

// Per-city agent config from the CMS ("Agente" tab on the city node), cached per city slug.
var cityConfigs = new Dictionary<string, UmbracoClient.CityAgentConfig?>(StringComparer.OrdinalIgnoreCase);
async Task<UmbracoClient.CityAgentConfig?> CityConfigAsync(string citySlug)
{
    if (!cityConfigs.TryGetValue(citySlug, out UmbracoClient.CityAgentConfig? cached))
    {
        cached = await umbraco.GetCityAgentConfigAsync($"/{citySlug}");
        cityConfigs[citySlug] = cached;
    }

    return cached;
}

// The cities each sync covers on this pass: every configured city whose section
// --section selected (the city slug is a segment of the path, so "--section santiago"
// is also how one city is run on its own). One scrape cache for the whole pass: the
// national portals are listed by every city and their feed is the same, only the
// rectangle that filters it differs.
List<EventsCityConfig> eventCities =
    [.. config.Events.Cities.Where(c => SectionSelected($"{c.CityPath}/eventos"))];
var eventScrapes = new EventSync.ScrapeCache();
EventSync EventSyncOf(EventsCityConfig city) =>
    new(http, umbraco, config.Events, city, eventScrapes, photos, google, enricher);

// Diagnostic: scrape the configured event sources and print what each yields, plus
// whether the city filter would keep it. Reads the city node and Google; writes nothing.
if (args.Contains("--scrape-events"))
{
    foreach (EventsCityConfig city in eventCities)
    {
        await EventSyncOf(city).ReportSourcesAsync();
    }

    return 0;
}

// Diagnostic: what the places of a city announce on their own Instagram. Reads the
// CMS and Meta's business discovery, writes nothing and spends nothing — not one
// Google request and not one model token. It is the measurement the Instagram pass
// has to rest on: how many of those accounts are businesses (Meta refuses to describe
// a personal one), and how much of what a bar announces is written in the caption
// rather than drawn inside the flyer.
if (args.Contains("--scrape-instagram"))
{
    int instagramAccounts =
        int.TryParse(args.SkipWhile(a => a != "--scrape-instagram").Skip(1).FirstOrDefault(), out int askedFeeds)
            ? askedFeeds
            : config.Events.Venues.MaxPlaces;
    foreach (EventsCityConfig city in eventCities)
    {
        await new InstagramEvents(new MetaClient(http, config.Social), umbraco, city)
            .ReportAsync(instagramAccounts);
    }

    return 0;
}

// Maintenance pass: send to the recycle bin the events imported from a portal the
// sync no longer scrapes ("--purge-event-source TicketExpress"). Plan until --apply.
if (args.Contains("--purge-event-source"))
{
    string? source = args.SkipWhile(a => a != "--purge-event-source").Skip(1).FirstOrDefault();
    if (string.IsNullOrWhiteSpace(source) || source.StartsWith("--", StringComparison.Ordinal))
    {
        Console.Error.WriteLine(
            "--purge-event-source requiere el nombre de la fuente, tal como aparece en "
            + "Events:Sources. Ejemplo: dotnet run -- --purge-event-source TicketExpress");
        return 1;
    }

    foreach (EventsCityConfig city in eventCities)
    {
        await EventSyncOf(city).PurgeSourceAsync(source, args.Contains("--apply"));
    }

    return 0;
}

// The events a city's own places announce on their own sites. It is what fills the
// section of a town no ticket portal lists: Juan Dolio has no box office, so every
// portal answers about it with Santo Domingo, while its bars announce live music one
// night a week on their own pages. Not one Google request; the model reads the agenda
// page, which is why it needs --paid. Most of what it finds is weekly and is stored
// with its "recurrence", so the sync moves it forward instead of deleting it and the
// pass does not have to run again. Nothing is written without --apply.
if (args.Contains("--venue-events"))
{
    if (enricher is null)
    {
        Console.Error.WriteLine(
            "--venue-events necesita el modelo de enriquecimiento, que se factura por "
            + "token: la agenda de un local es prosa, no datos. Añade --paid para ejecutarlo.");
        return 1;
    }

    int venuePlaces =
        int.TryParse(args.SkipWhile(a => a != "--venue-events").Skip(1).FirstOrDefault(), out int askedVenues)
            ? askedVenues
            : config.Events.Venues.MaxPlaces;
    var agendas = new EventSources(web, config.Events.Venues.MaxTextCharacters);
    foreach (EventsCityConfig city in eventCities)
    {
        await new VenueEvents(agendas, umbraco, enricher, city, config.Events.Venues)
            .RunAsync(args.Contains("--apply"), venuePlaces);
    }

    return 0;
}

// The events a city's own places announce on their own Instagram. It is the same gap
// --venue-events answers, one step further down: in a beach town most bars have no site
// at all, and what they do have is a feed whose handle the CMS already stores as the
// place's "website". Not one Google request; the model reads the captions *and* the
// flyers — half of what a bar announces is drawn inside the picture and written nowhere
// — which is why it needs --paid. Nothing is written without --apply, and that matters
// here more than anywhere: what is read off a flyer is a transcription no code can
// check, so the plan prints the publication behind every event.
if (args.Contains("--instagram-events"))
{
    if (enricher is null)
    {
        Console.Error.WriteLine(
            "--instagram-events necesita el modelo de enriquecimiento, que se factura por "
            + "token: lo que anuncia un bar está en la prosa del pie de foto y dentro del "
            + "flyer. Añade --paid para ejecutarlo.");
        return 1;
    }

    int instagramFeeds =
        int.TryParse(args.SkipWhile(a => a != "--instagram-events").Skip(1).FirstOrDefault(), out int askedAccounts)
            ? askedAccounts
            : config.Events.Venues.MaxPlaces;
    foreach (EventsCityConfig city in eventCities)
    {
        await new InstagramEvents(new MetaClient(http, config.Social), umbraco, city)
            .RunAsync(args.Contains("--apply"), instagramFeeds, enricher);
    }

    return 0;
}

// Un evento suelto, escrito a mano. Es lo que ningún pase alcanza: el flyer que un local
// reparte por WhatsApp o cuelga en la puerta, la historia de Instagram que caduca en un
// día, el cartel que alguien fotografía. No está en un portal de boletas, el local no
// tiene sitio propio y su publicación puede haber desaparecido antes de que el pase de
// Instagram la lea. Lo que ve una persona se escribe por el mismo camino que lo que leen
// los pases (EventWriter): bajo la sección de eventos de la ciudad del lugar, con su
// dirección, sus coordenadas y su foto, y con la misma clave de duplicados, de modo que
// si el pase de Instagram encuentra después el mismo anuncio no lo publica dos veces.
// El día es una fecha ("2026-09-12") o el día en que se repite cada semana
// ("miércoles"), que es como se anuncia media agenda de un pueblo de playa: se guarda
// entonces con su "recurrence" y el sync lo mueve al siguiente en vez de borrarlo.
// La fuente es "agent:flyer", así que "--purge-event-source flyer" deshace lo escrito
// así. Plan hasta --apply.
if (args.Contains("--add-event"))
{
    string? OptionValue(string flag) =>
        args.SkipWhile(a => a != flag).Skip(1).FirstOrDefault() is { } value
            && !value.StartsWith("--", StringComparison.Ordinal)
                ? value
                : null;

    string[] added = [.. args.SkipWhile(a => a != "--add-event").Skip(1).Take(3)];
    DayOfWeek? weekday = added.Length == 3 ? EventRecurrence.WeekdayOf(added[2]) : null;
    DateOnly date = default;
    bool onADate = added.Length == 3 && DateOnly.TryParseExact(added[2], "yyyy-MM-dd", out date);
    if (added.Length < 3 || added.Any(a => a.StartsWith("--", StringComparison.Ordinal))
        || (weekday is null && !onADate))
    {
        Console.Error.WriteLine(
            "--add-event necesita la ruta del lugar, el nombre del evento y cuándo es: una "
            + "fecha (2026-09-12) o el día que se repite cada semana (miércoles). Ejemplo: "
            + "dotnet run -- --add-event "
            + "/juan-dolio-y-guayacanes/restaurantes/comida-rapida/365-sports-bar "
            + "\"Karaoke Party\" miércoles --time 18:00 --category Música");
        return 1;
    }

    // La categoría es un valor del vocabulario y no texto libre: el filtro de eventos
    // lista los que existen, así que uno nuevo partiría el desplegable en vez de agrupar.
    string? addedCategory = OptionValue("--category");
    if (addedCategory is not null && !EventCategories.Options.Contains(addedCategory))
    {
        Console.Error.WriteLine(
            $"Categoría desconocida: {addedCategory}. Las que existen: "
            + $"{string.Join(", ", EventCategories.Options)}.");
        return 1;
    }

    string venuePath = $"/{added[0].Trim('/')}/";
    if ((await umbraco.GetPublishedPlacesAsync()).FirstOrDefault(p =>
            p.Path.Equals(venuePath, StringComparison.OrdinalIgnoreCase)) is not { } venue)
    {
        Console.Error.WriteLine($"No hay ningún lugar publicado en {venuePath}.");
        return 1;
    }

    if (config.Events.Cities.FirstOrDefault(c =>
            venuePath.StartsWith($"{c.CityPath.TrimEnd('/')}/", StringComparison.OrdinalIgnoreCase))
        is not { } addedCity)
    {
        Console.Error.WriteLine($"{venuePath} no pertenece a ninguna ciudad de Events:Cities.");
        return 1;
    }

    bool applyAdded = args.Contains("--apply");
    Console.WriteLine(applyAdded
        ? $"\n== Evento a mano en {addedCity.CityPath}/eventos"
        : $"\n== Evento a mano en {addedCity.CityPath}/eventos "
          + "(simulación; agrega --apply para aplicarla)");
    Console.WriteLine($"  {venue.Name} — {venue.Path}");

    var addedEvents = new EventWriter(umbraco, addedCity, "flyer");
    if (!await addedEvents.OpenAsync())
    {
        return 1;
    }

    EventOutcome outcome = await addedEvents.AddAsync(
        new AgendaEvent(
            added[1],
            weekday is null ? date : null,
            weekday,
            TimeOnly.TryParse(OptionValue("--time"), out TimeOnly addedTime) ? addedTime : null,
            OptionValue("--description"),
            addedCategory),
        venue,
        OptionValue("--website") ?? venue.Website ?? "",
        applyAdded);

    return outcome == EventOutcome.Failed ? 1 : 0;
}

// Maintenance pass: recategorize the events the agent already created — the sync
// left them without a category until it learned to ask for one, and a startup of
// the CMS stamped every category-less event as "Gastronomía". Prints the plan and
// changes nothing without --apply.
if (args.Contains("--recategorize-events"))
{
    // The category comes from the model and from nothing else, so this pass has no
    // free half to run: say so instead of reporting a pass that classified nothing.
    if (enricher is null)
    {
        Console.Error.WriteLine(
            "--recategorize-events necesita el modelo de enriquecimiento, que se factura "
            + "por token. Añade --paid para ejecutarlo.");
        return 1;
    }

    foreach (EventsCityConfig city in eventCities)
    {
        await EventSyncOf(city).RecategorizeAsync(args.Contains("--apply"));
    }

    return 0;
}

// Maintenance pass: file the restaurants stuck in "Otros" under the cuisine they
// actually serve. Google types most restaurants as nothing more than "restaurant", so
// the cuisine map had no answer for them and the fallback subcategory grew larger than
// every cuisine put together. The name and the description already in the CMS say what
// is cooked there; nothing here touches Google. Prints the plan and moves nothing
// without --apply.
if (args.Contains("--recategorize-places"))
{
    // The cuisine comes from the model and from nothing else, so this pass has no free
    // half to run: say so instead of reporting a pass that classified nothing.
    if (enricher is null)
    {
        Console.Error.WriteLine(
            "--recategorize-places necesita el modelo de enriquecimiento, que se factura "
            + "por token. Añade --paid para ejecutarlo.");
        return 1;
    }

    // The categories the cuisine map governs: the ones an AutoCategorize run writes
    // into, one per city, narrowed like every other pass by --section.
    List<string> cuisineCategories =
        [.. config.Runs
            .Where(r => r.AutoCategorize && SectionSelected(r.ParentPath))
            .Select(r => r.ParentPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    await new RestaurantCuisines(umbraco, enricher).RunAsync(args.Contains("--apply"), cuisineCategories);
    return 0;
}

// Maintenance pass: fill the English side of the portal from the Spanish one. It writes
// only what is missing, so the first pass covers the whole site and every one after it
// only picks up what a discovery run has since created. Nothing here touches Google —
// the words are already in the CMS — and most of the text is answered by a table rather
// than by the model. Prints the plan and changes nothing without --apply.
if (args.Contains("--translate"))
{
    if (enricher is null)
    {
        Console.Error.WriteLine(
            "--translate necesita el modelo de enriquecimiento, que se factura por token. "
            + "Añade --paid para ejecutarlo.");
        return 1;
    }

    await new TranslateSync(umbraco, enricher).RunAsync(args.Contains("--apply"), SectionSelected);
    return 0;
}

// Las facilidades de los lugares que ya existen, leídas de lo que Google afirma de ellos
// (terraza, música en vivo, deportes en pantalla, grupos, mascotas, brunch…). El modelo
// solo las adivina al crear el lugar y casi siempre se queda corto. Cada lugar es una
// consulta del nivel más caro de Google ($25 por 1.000), así que el pase pide --paid, va
// de los más conocidos a los menos, se limita con "--facilities <n>" y no vuelve a
// preguntar por un lugar ya preguntado salvo con --force. Plan hasta --apply.
if (args.Contains("--facilities"))
{
    if (string.IsNullOrEmpty(config.Google.ApiKey))
    {
        Console.Error.WriteLine(
            "--facilities consulta Google Places, que se factura por lugar. "
            + "Añade --paid para ejecutarlo.");
        return 1;
    }

    int facilityPlaces =
        int.TryParse(args.SkipWhile(a => a != "--facilities").Skip(1).FirstOrDefault(), out int askedPlaces)
            ? askedPlaces
            : config.Google.MaxFacilityPlaces;
    await new PlaceFacilities(google, umbraco)
        .RunAsync(args.Contains("--apply"), SectionSelected, facilityPlaces, args.Contains("--force"));
    return 0;
}

// Una facilidad puesta a mano en varios lugares a la vez, para lo que Google no afirma
// en ningún campo y solo sabe quien ha estado: la vista, lo fotogénico. Es la etiqueta
// que agrupa los lugares de un artículo temático. No cuesta nada y solo añade. Plan
// hasta --apply.
// "--remove-facility" es lo contrario, con los mismos argumentos: quita la que se puso
// en el lugar equivocado.
if (args.Contains("--add-facility") || args.Contains("--remove-facility"))
{
    bool removing = args.Contains("--remove-facility");
    string facilityFlag = removing ? "--remove-facility" : "--add-facility";
    string[] tagged = [.. args.SkipWhile(a => a != facilityFlag).Skip(1).Take(2)];
    if (tagged.Length < 2 || tagged.Any(a => a.StartsWith("--", StringComparison.Ordinal)))
    {
        Console.Error.WriteLine(
            $"{facilityFlag} necesita la facilidad y las rutas de los lugares separadas por "
            + $"comas. Ejemplo: dotnet run -- {facilityFlag} \"Vistas Panorámicas\" "
            + "/santiago/restaurantes/criolla/camp-david-ranch,/santiago/bares-y-clubes/otro");
        return 1;
    }

    if (!Facilities.All.Contains(tagged[0]))
    {
        Console.Error.WriteLine(
            $"Facilidad desconocida: {tagged[0]}. Las que existen: {string.Join(", ", Facilities.All)}.");
        return 1;
    }

    List<UmbracoClient.PublishedPlace> published = await umbraco.GetPublishedPlacesAsync();
    var targets = new List<UmbracoClient.PublishedPlace>();
    foreach (string asked in tagged[1].Split(',', StringSplitOptions.RemoveEmptyEntries))
    {
        string path = $"/{asked.Trim().Trim('/')}/";
        if (published.FirstOrDefault(p => p.Path.Equals(path, StringComparison.OrdinalIgnoreCase))
            is not { } target)
        {
            Console.Error.WriteLine($"No hay ningún lugar publicado en {path}.");
            return 1;
        }

        targets.Add(target);
    }

    bool applyFacility = args.Contains("--apply");
    Console.WriteLine($"\n== {(removing ? "Quitar " : "")}{tagged[0]}"
        + (applyFacility ? "" : " (simulación; agrega --apply para aplicarla)"));
    foreach (UmbracoClient.PublishedPlace target in targets)
    {
        if (!applyFacility)
        {
            Console.WriteLine($"  {target.Name} — {target.Path}");
            continue;
        }

        if (removing)
        {
            bool removed = await umbraco.RemoveFacilityAsync(target.Id, tagged[0]);
            Console.WriteLine($"  {target.Name}: {(removed ? "quitada" : "no la tenía")}");
            continue;
        }

        string[] added = await umbraco.AddFacilitiesAsync(target.Id, [tagged[0]], stamp: false);
        Console.WriteLine($"  {target.Name}: {(added.Length == 0 ? "ya la tenía" : "añadida")}");
    }

    return 0;
}

// Un artículo escrito fuera del agente, publicado bajo los artículos de una ciudad.
// Redactar una guía ("Los restaurantes con las mejores vistas de Santiago") pide saber
// cosas que no están en el CMS ni en Google, así que el texto llega hecho, en un archivo
// Markdown con encabezado (ArticleFile), y el agente solo lo escribe por el mismo camino
// que todo lo demás. "--en" trae la versión inglesa; sin ella el artículo queda en
// español hasta el pase --translate. Un artículo con el mismo título se actualiza en vez
// de duplicarse. No cuesta nada. Plan hasta --apply.
if (args.Contains("--add-article"))
{
    string[] given = [.. args.SkipWhile(a => a != "--add-article").Skip(1).Take(2)];
    string? englishPath = args.SkipWhile(a => a != "--en").Skip(1).FirstOrDefault();
    if (given.Length < 2 || given.Any(a => a.StartsWith("--", StringComparison.Ordinal))
        || (args.Contains("--en") && englishPath is null))
    {
        Console.Error.WriteLine(
            "--add-article necesita la ciudad y el archivo del artículo. Ejemplo: "
            + "dotnet run -- --add-article /santiago articulo.md --en articulo.en.md");
        return 1;
    }

    ArticleFile spanish;
    ArticleFile? english;
    try
    {
        spanish = ArticleFile.Parse(await File.ReadAllTextAsync(given[1]));
        english = englishPath is null ? null : ArticleFile.Parse(await File.ReadAllTextAsync(englishPath));
    }
    catch (Exception ex) when (ex is FormatException or IOException)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }

    try
    {
        await new ArticleWriter(umbraco).WriteAsync(
            given[0], spanish, english, args.Contains("--apply"));
    }
    catch (ArgumentException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }

    return 0;
}

// Maintenance pass: the photo gallery of the places a section leads with. Google names
// a place's photos for free and bills only the download, so this is the one pass whose
// cost is exactly the pictures it brings home — it covers the best-rated places of the
// selected sections, as many as "--gallery <n>" says, and prints the bill before
// spending it. Nothing is downloaded without --apply.
if (args.Contains("--gallery"))
{
    if (string.IsNullOrEmpty(config.Google.ApiKey))
    {
        Console.Error.WriteLine(
            "--gallery descarga fotos de Google, que se facturan por imagen. "
            + "Añade --paid para ejecutarlo.");
        return 1;
    }

    int galleryPlaces =
        int.TryParse(args.SkipWhile(a => a != "--gallery").Skip(1).FirstOrDefault(), out int asked)
            ? asked
            : config.Google.MaxGalleryPlaces;
    await new PlaceGalleries(
            google, umbraco, config.Google.GalleryPhotos, config.Google.GalleryMinReviews)
        .RunAsync(args.Contains("--apply"), SectionSelected, galleryPlaces);
    return 0;
}

// Maintenance pass: the menu of the places a section leads with, read from their own
// site — Google's Places API states no menu, only the address of the site, so this is
// the one source there is. No Google request either way; a scanned carta costs nothing
// at all, and one written out in text costs the model call that structures it, which is
// why that half only runs with --paid. Intended with "--section restaurantes"; without
// it every place with a website is walked. Nothing is written without --apply.
if (args.Contains("--menus"))
{
    int menuPlaces =
        int.TryParse(args.SkipWhile(a => a != "--menus").Skip(1).FirstOrDefault(), out int askedMenus)
            ? askedMenus
            : config.Menus.MaxPlaces;
    await new PlaceMenus(
            new MenuSources(web, config.Menus.MaxPages, config.Menus.MaxTextCharacters),
            umbraco, enricher, config.Menus.MinReviews)
        .RunAsync(
            args.Contains("--apply"), SectionSelected, menuPlaces, args.Contains("--force"));
    return 0;
}

// Announces the portal's own content on Facebook and Instagram: the events of the week,
// the films that just reached the cartelera and the best-rated places a discovery run has
// added. It is free — a caption is the content the CMS already holds, arranged in a
// sentence, with no Google request and no model token — so it needs no --paid. It is also
// the one pass that publishes outside the portal, so nothing goes out without --apply;
// the scheduled "Run agent" passes it, one post per city a day after its 20:23 UTC run.
// The daily report (DailyReport): everything created in the CMS since --since (24 hours
// ago by default) — articles, establishments, events, films — what went out on the
// networks and the Google searches spent, read back from the CMS, plus the error lines
// of the day's runs the workflow gathers into --errors and the runs it lists in --runs.
// Free. It prints the report, adds it to the workflow run's summary and, with --apply
// and the SMTP of "Report", emails it.
if (args.Contains("--daily-report"))
{
    string? Option(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
    static string[] Lines(string? path) => path is not null && File.Exists(path) ? File.ReadAllLines(path) : [];
    DateTime since = DateTime.TryParse(Option("--since"), System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
        out DateTime asked)
        ? asked
        : DateTime.UtcNow.AddDays(-1);
    var report = new DailyReport(umbraco, config.Report, config.Social.SiteUrl);
    DailyReport.Report built = await report.BuildAsync(since, Lines(Option("--errors")), Lines(Option("--runs")));
    Console.WriteLine($"{built.Subject}\n\n{built.Body}");
    if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary)
    {
        await File.AppendAllTextAsync(summary, $"## {built.Subject}\n\n```text\n{built.Body}\n```\n");
    }

    if (!args.Contains("--apply"))
    {
        return 0;
    }

    if (!report.CanSend)
    {
        Console.Error.WriteLine(
            "El reporte no se envió: falta Report:To o el SMTP (Report:SmtpHost, SmtpUsername, SmtpPassword).");
        return 1;
    }

    await report.SendAsync(built);
    Console.WriteLine($"Reporte enviado a {config.Report.To}.");
    return 0;
}

// "--social-articles" is the same pass reduced to the article of the day, run right
// after it is written so it goes out while it is news.
if (args.Contains("--social") || args.Contains("--social-articles"))
{
    bool articlesOnly = args.Contains("--social-articles");
    int socialPosts =
        int.TryParse(args.SkipWhile(a => a != "--social").Skip(1).FirstOrDefault(), out int askedPosts)
            ? askedPosts
            : config.Social.MaxPostsPerPass;
    var metaClient = new MetaClient(http, config.Social);
    bool applySocial = args.Contains("--apply");
    if (applySocial && !metaClient.CanPostToFacebook)
    {
        Console.Error.WriteLine(
            "Faltan credenciales de Meta. Configura Social:PageId, Social:InstagramUserId y "
            + "Social:AccessToken (user-secrets locales, secretos del repositorio en Azure).");
        return 1;
    }

    foreach (SocialCityConfig socialCity in config.Social.Cities.Where(c => SectionSelected(c.CityPath)))
    {
        try
        {
            await new SocialSync(umbraco, metaClient, config.Social, socialCity)
                .RunAsync(applySocial, socialPosts, articlesOnly);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"! Redes sociales ({socialCity.CityPath}): {ex.Message}");
        }
    }

    return 0;
}

// Pays Meta to show one of the portal's own Instagram posts to the people of one city
// ("--promote <id> --budget 1500 --days 5 --section santo-domingo [--radius 15]").
// Without an id it lists the recent posts to pick from. It is the one pass that spends
// money on ads, so it needs --paid as well as --apply, and it never runs on its own.
if (args.Contains("--promote"))
{
    string? PromoteOption(string flag) =>
        args.SkipWhile(a => a != flag).Skip(1).FirstOrDefault() is { } value
            && !value.StartsWith("--", StringComparison.Ordinal)
                ? value
                : null;

    var metaClient = new MetaClient(http, config.Social);
    if (!metaClient.CanAdvertise)
    {
        Console.Error.WriteLine(
            "Faltan credenciales de Meta. Configura Social:PageId, Social:InstagramUserId, "
            + "Social:AccessToken (con ads_management) y Social:AdAccountId.");
        return 1;
    }

    var promotions = new SocialPromotion(umbraco, metaClient, config.Social);
    if (PromoteOption("--promote") is not { } mediaId)
    {
        await promotions.ListAsync();
        return 0;
    }

    List<SocialCityConfig> promotedCities = [.. config.Social.Cities.Where(c => SectionSelected(c.CityPath))];
    if (sections.Count == 0 || promotedCities.Count != 1)
    {
        Console.Error.WriteLine("Una promoción es para una ciudad: indica una sola con --section <ciudad>.");
        return 1;
    }

    if (!decimal.TryParse(PromoteOption("--budget"), System.Globalization.NumberStyles.Number,
            System.Globalization.CultureInfo.InvariantCulture, out decimal budget)
        || !int.TryParse(PromoteOption("--days"), out int days))
    {
        Console.Error.WriteLine("Indica --budget <monto en la moneda de la cuenta> y --days <días>.");
        return 1;
    }

    int radius = int.TryParse(PromoteOption("--radius"), out int askedRadius) ? askedRadius : 15;
    return await promotions.RunAsync(
        mediaId, promotedCities[0], budget, days, radius, args.Contains("--apply") && paid);
}

// Maintenance pass: the events the agent imported before it asked where they happen.
// Every ticket portal lists the whole country, so the section filled up with Santiago,
// Higüey and Punta Cana; each venue is looked up inside the city rectangle and the ones
// that are not there go to the recycle bin. Prints the plan without --apply.
if (args.Contains("--purge-foreign-events"))
{
    foreach (EventsCityConfig city in eventCities)
    {
        await EventSyncOf(city).PurgeForeignAsync(args.Contains("--apply"));
    }

    return 0;
}

// Plazas comerciales of a city, drafts included: the run that creates them says
// where they live (its ParentPath), so nothing here has to know the section slug.
// Cached per city — every shops run asks for the same list.
var mallsByCity = new Dictionary<string, List<KnownMall>>(StringComparer.OrdinalIgnoreCase);

string? MallsPathOf(string citySlug) => config.Runs
    .FirstOrDefault(r => r.CreatesMalls
        && r.ParentPath.Trim('/').Split('/').FirstOrDefault() == citySlug)?.ParentPath;

async Task<List<KnownMall>> MallsAsync(string citySlug)
{
    if (mallsByCity.TryGetValue(citySlug, out List<KnownMall>? cached))
    {
        return cached;
    }

    var malls = new List<KnownMall>();
    mallsByCity[citySlug] = malls;
    if (MallsPathOf(citySlug) is not string mallsPath
        || await umbraco.GetContentByPathAsync(mallsPath) is not { } mallsParent)
    {
        return malls;
    }

    Guid mallTypeId = await umbraco.GetMallDocumentTypeIdAsync();
    foreach (UmbracoClient.ChildDocument child in await umbraco.GetChildrenAsync(mallsParent.Id))
    {
        if (child.DocumentTypeId != mallTypeId)
        {
            continue;
        }

        UmbracoClient.PlaceDetail detail = await umbraco.GetPlaceDetailAsync(child.Id);
        malls.Add(new KnownMall(child.Id, child.Name, detail.Latitude, detail.Longitude));
    }

    Console.WriteLine($"Plazas comerciales de {citySlug}: {malls.Count}");
    return malls;
}

// Lists under each plaza every published place that sits inside it but lives elsewhere
// in the tree — a bank branch under its company, a restaurant under its cuisine, a
// cinema under Caribbean Cinemas. The node keeps its single home; the plaza only gains
// a reference. Runs at the end of every ingestion pass (what the agent just created as
// a draft is linked when it is created; this covers everything already published, from
// any source) and on its own through --link-malls.
async Task<int> LinkEstablishmentsAsync(bool apply)
{
    var linked = 0;
    foreach (string citySlug in config.Runs
        .Select(r => r.ParentPath.Trim('/').Split('/').First())
        .Distinct(StringComparer.OrdinalIgnoreCase))
    {
        List<KnownMall> cityMalls = await MallsAsync(citySlug);
        if (cityMalls.Count == 0)
        {
            continue;
        }

        var mallPaths = new Dictionary<Guid, string>();
        foreach (UmbracoClient.PublishedPlace mall in await umbraco.GetPublishedPlacesAsync("mall"))
        {
            mallPaths[mall.Id] = mall.Path;
        }

        // A branch of a chain is never a plaza, however Caribbean Cinemas named it.
        List<UmbracoClient.PublishedPlace> companyNodes = await umbraco.GetPublishedPlacesAsync("company");
        bool IsBranch(string path) => companyNodes
            .Any(c => path.StartsWith(c.Path, StringComparison.OrdinalIgnoreCase));

        // What each plaza already lists, so only what is missing is reported or written.
        var listed = new Dictionary<Guid, HashSet<Guid>>();
        foreach (KnownMall mall in cityMalls)
        {
            listed[mall.Id] = [.. await umbraco.GetMallEstablishmentsAsync(mall.Id)];
        }

        foreach (UmbracoClient.PublishedPlace node in await umbraco.GetPublishedPlacesAsync("place"))
        {
            if (!node.Path.Trim('/').StartsWith(citySlug, StringComparison.OrdinalIgnoreCase)
                || (node.Latitude == 0 && node.Longitude == 0)
                || !SectionSelected(node.Path))
            {
                continue;
            }

            if (MallMatching.Containing(
                    node.Name, node.Address, node.Latitude, node.Longitude, cityMalls,
                    IsBranch(node.Path)) is not { } mall)
            {
                continue;
            }

            // What already lives under the plaza is on its page through the tree.
            if (mallPaths.TryGetValue(mall.Id, out string? mallPath)
                && node.Path.StartsWith(mallPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (listed.TryGetValue(mall.Id, out HashSet<Guid>? already) && already.Contains(node.Id))
            {
                continue;
            }

            if (!apply)
            {
                linked++;
                Console.WriteLine($"  + {node.Name} -> {mall.Name}");
                continue;
            }

            try
            {
                if (await umbraco.AddMallEstablishmentAsync(mall.Id, node.Id))
                {
                    linked++;
                    Console.WriteLine($"  + {node.Name} -> {mall.Name}");
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"  ! {node.Name} -> {mall.Name}: {ex.Message}");
            }
        }
    }

    return linked;
}

// The same pass on its own, so a plaza can be filled in without an ingestion run.
if (args.Contains("--link-malls"))
{
    bool applyLinks = args.Contains("--apply");
    Console.WriteLine(applyLinks
        ? "== Enlazando establecimientos a su plaza"
        : "== Establecimientos por enlazar a su plaza (simulación; agrega --apply)");
    int count = await LinkEstablishmentsAsync(applyLinks);
    Console.WriteLine($"\n{count} establecimiento(s) {(applyLinks ? "enlazados" : "por enlazar")}.");
    return 0;
}

// Maintenance: fold one plaza into another ("--merge-mall <origen> <destino>"), for the
// pair the matcher cannot unify on its own — Google's name for a plaza the CMS already
// has under another ("Acrópolis Business Mall" beside "Acrópolis Center"). Same rule as
// every other pass here: nothing is written without --apply.
if (args.Contains("--merge-mall"))
{
    string[] names = [.. args.SkipWhile(a => a != "--merge-mall").Skip(1).Take(2)];
    if (names.Length < 2 || names.Any(n => n.StartsWith("--", StringComparison.Ordinal)))
    {
        Console.Error.WriteLine(
            "--merge-mall necesita dos nombres: el que sobra y el que se queda. "
            + "Ejemplo: dotnet run -- --merge-mall \"Acrópolis Business Mall\" \"Acrópolis Center\"");
        return 1;
    }

    bool applyMerge = args.Contains("--apply");
    foreach (string citySlug in config.Runs
        .Select(r => r.ParentPath.Trim('/').Split('/').First())
        .Distinct(StringComparer.OrdinalIgnoreCase))
    {
        List<KnownMall> cityMalls = await MallsAsync(citySlug);
        KnownMall? Find(string name) => cityMalls
            .FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));

        if (Find(names[0]) is not { } from || Find(names[1]) is not { } into)
        {
            continue;
        }

        Console.WriteLine(applyMerge
            ? $"Fundiendo '{from.Name}' en '{into.Name}'"
            : $"Se fundiría '{from.Name}' en '{into.Name}' (simulación; agrega --apply)");
        if (applyMerge)
        {
            int moved = await umbraco.MergeMallAsync(from.Id, into.Id);
            Console.WriteLine(
                $"  {moved} elemento(s) movido(s); '{from.Name}' a la papelera, "
                + $"y '{into.Name}' se quedó con los datos que le faltaban.");
        }

        return 0;
    }

    Console.Error.WriteLine(
        $"No encontré ambas plazas ('{names[0]}' y '{names[1]}') bajo la misma ciudad.");
    return 1;
}

// Maintenance: move one node under another parent ("--move-place <ruta> <ruta padre>"),
// for the file-away no rule can decide — an establishment an earlier pass parented to a
// plaza, whose real section only a human knows ("Carrefour" is a supermarket, and
// nothing stored on the node says so). The plaza it leaves keeps showing it: the
// reference goes in on the way out. Nothing is written without --apply.
if (args.Contains("--move-place"))
{
    string[] paths = [.. args.SkipWhile(a => a != "--move-place").Skip(1).Take(2)];
    if (paths.Length < 2 || paths.Any(p => p.StartsWith("--", StringComparison.Ordinal)))
    {
        Console.Error.WriteLine(
            "--move-place necesita dos rutas: la del nodo y la de su nuevo padre. Ejemplo: "
            + "dotnet run -- --move-place "
            + "/santo-domingo/tiendas/plazas-comerciales-y-malls/plaza-duarte/carrefour "
            + "/santo-domingo/tiendas/supermercados");
        return 1;
    }

    if (await umbraco.GetContentByPathAsync(paths[0]) is not { } node)
    {
        Console.Error.WriteLine($"No encontré '{paths[0]}'.");
        return 1;
    }

    if (await umbraco.GetContentByPathAsync(paths[1]) is not { } destination)
    {
        Console.Error.WriteLine($"No encontré el destino '{paths[1]}'.");
        return 1;
    }

    // The plaza it hangs from today, if any: its page would lose the establishment
    // with the move, so it gains the reference that keeps it there.
    string trimmed = paths[0].TrimEnd('/');
    (Guid Id, string Name)? currentParent =
        await umbraco.GetContentByPathAsync(trimmed[..trimmed.LastIndexOf('/')]);
    KnownMall? mall = currentParent is { } parentNode
        ? (await MallsAsync(trimmed.Trim('/').Split('/').First()))
            .FirstOrDefault(m => m.Id == parentNode.Id)
        : null;

    bool applyMove = args.Contains("--apply");
    Console.WriteLine(applyMove
        ? $"Moviendo '{node.Name}' a {paths[1]}"
        : $"Se movería '{node.Name}' a {paths[1]} (simulación; agrega --apply)");
    if (mall is not null)
    {
        Console.WriteLine($"  '{mall.Name}' lo seguirá listando por referencia");
    }

    if (applyMove)
    {
        await umbraco.MoveDocumentAsync(node.Id, destination.Id);
        if (mall is not null)
        {
            await umbraco.AddMallEstablishmentAsync(mall.Id, node.Id);
        }
    }

    return 0;
}

// Maintenance pass over the shops section: recreate with the "mall" type the plazas
// stored as one more shop, and send to the recycle bin the plaza duplicates the agent
// made. It never moves an establishment into a plaza — a place lives in the section
// that says what it is, and the plaza lists it by reference (--link-malls). Prints the
// plan and changes nothing without --apply.
if (args.Contains("--regroup-malls"))
{
    bool apply = args.Contains("--apply");
    Console.WriteLine(apply
        ? "== Revisando las plazas comerciales"
        : "== Revisión de las plazas comerciales (simulación; agrega --apply para aplicarla)");

    var duplicates = 0;
    var converted = 0;
    // --section narrows this the way it narrows every other pass: a city slug is a
    // segment of its own paths, so "--section punta-cana" reviews one city's plazas
    // and leaves the others exactly as they are.
    foreach (string citySlug in config.Runs
        .Select(r => r.ParentPath.Trim('/').Split('/').First())
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Where(SectionSelected))
    {
        List<KnownMall> malls = await MallsAsync(citySlug);
        // The category the plazas live in ("/santo-domingo/tiendas"): everything
        // filed below it is a shop that may belong to one of them.
        string? mallsPath = MallsPathOf(citySlug);
        string? shopsPath = mallsPath?[..mallsPath.LastIndexOf('/')];
        if (malls.Count == 0 || shopsPath is null
            || await umbraco.GetContentByPathAsync(shopsPath) is not { } shopsParent)
        {
            continue;
        }

        Console.WriteLine($"\n-- {shopsPath}");
        Guid placeTypeId = await umbraco.GetPlaceDocumentTypeIdAsync();
        Guid companyTypeId = await umbraco.GetDocumentTypeIdAsync("Company");
        Guid mallTypeId = await umbraco.GetMallDocumentTypeIdAsync();
        var mallIds = new HashSet<Guid>(malls.Select(m => m.Id));
        // Everything filed directly under "Plazas Comerciales y Malls" is a plaza,
        // whatever type it was created as.
        Guid plazasParentId = (await umbraco.GetContentByPathAsync(mallsPath!))!.Value.Id;

        await RegroupBelowAsync(shopsParent.Id);

        async Task RegroupBelowAsync(Guid parentId)
        {
            foreach (UmbracoClient.ChildDocument child in await umbraco.GetChildrenAsync(parentId))
            {
                // A company holds its own branches, and what an editor filed inside a
                // plaza is the plaza's own tenant: neither is a plaza mistaken for a shop.
                if (child.DocumentTypeId == companyTypeId
                    || child.DocumentTypeId == mallTypeId
                    || mallIds.Contains(parentId))
                {
                    continue;
                }

                if (child.DocumentTypeId != placeTypeId)
                {
                    await RegroupBelowAsync(child.Id);
                    continue;
                }

                UmbracoClient.PlaceDetail detail = await umbraco.GetPlaceDetailAsync(child.Id);
                if (MallMatching.Same(child.Name, detail.Latitude, detail.Longitude, malls) is { } twin)
                {
                    duplicates++;
                    // Only what the agent itself created goes away, and only to the
                    // recycle bin: a plaza someone typed in by hand may be the one
                    // with the good data, so it is theirs to judge.
                    bool agentMade = detail.Source?.StartsWith("agent", StringComparison.OrdinalIgnoreCase) == true;
                    Console.WriteLine($"  x {child.Name}: duplicado de la plaza '{twin.Name}'"
                        + (agentMade ? " → papelera" : " (creado a mano — revísalo tú)"));
                    if (apply && agentMade)
                    {
                        await umbraco.RecycleDocumentAsync(child.Id);
                    }

                    continue;
                }

                if (parentId == plazasParentId)
                {
                    converted++;
                    Console.WriteLine($"  ^ {child.Name}: plaza guardada como tienda → se recrea como plaza");
                    if (apply)
                    {
                        Guid mallId = await umbraco.ConvertPlaceToMallAsync(parentId, child.Id);
                        // Reachable as a plaza for the rest of this same pass.
                        malls.Add(new KnownMall(mallId, child.Name, detail.Latitude, detail.Longitude));
                        mallIds.Add(mallId);
                    }

                    continue;
                }

            }
        }
    }

    Console.WriteLine($"\n{converted} plaza(s) {(apply ? "recreadas" : "por recrear")} con su tipo, "
        + $"{duplicates} duplicado(s) de plazas.");
    return 0;
}

// Maintenance: the same place stored twice. Earlier passes could not see the drafts they
// had just created, so a run created "Dolce Italia" again as "Dolce Italia (1)" and once
// more as "(2)", and every copy carries the same googlePlaceId. A shared id is not proof
// on its own — the backfill used to write a plaza's id onto the branches inside it, which
// is why a bank branch can share one with the mall — so two nodes are only folded when
// they also sit in the same category and each name carries every significant word of the
// other. The survivor is the one an editor made, else the oldest (the clean slug, the URL
// that may already be linked); it takes the photo of the copy before that copy goes to the
// recycle bin, and only copies the agent created are ever recycled. A copy with children
// is left alone and reported. Prints the plan and changes nothing without --apply.
// Duplicated plazas are not this pass's business: --regroup-malls owns them.
// Maintenance: take a recommendation out of every article that makes it
// ("--drop-from-articles <ruta>[,<ruta>] [--apply]"), for a node that turns out not to be real —
// the seeded "Romeo Santos: Fórmula Tour" was recommended as a coming concert by five
// daily articles. Each language's body loses the block that links to the node (its
// heading, picture, paragraph and link, see ArticleSections), and an article whose
// cover was that block's picture takes the next one it shows. Run it before the node is
// recycled: its English address is read from the node. A mention of the name left in
// the rest of the article is printed for a person to rewrite. Plan until --apply.
if (args.Contains("--drop-from-articles"))
{
    string? dropPath = args.SkipWhile(a => a != "--drop-from-articles").Skip(1).FirstOrDefault();
    if (string.IsNullOrWhiteSpace(dropPath) || dropPath.StartsWith("--", StringComparison.Ordinal))
    {
        Console.Error.WriteLine("--drop-from-articles necesita la ruta del nodo. Ejemplo: dotnet run -- "
            + "--drop-from-articles /santo-domingo/eventos/romeo-santos-formula-tour");
        return 1;
    }

    // Several nodes at once, comma-separated: every article is read once for all of them.
    var linked = new List<string>();
    foreach (string path in dropPath.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        string spanishPath = $"/{path.Trim('/')}/";
        linked.AddRange([spanishPath, $"/en{spanishPath}"]);
        if (await umbraco.GetContentByPathAsync(spanishPath) is { } dropNode
            && await umbraco.GetPublishedItemAsync(dropNode.Id, ContentCultures.English) is { } englishNode)
        {
            linked.Add(englishNode.Path);
        }
    }

    bool applyDrop = args.Contains("--apply");
    var droppedFrom = 0;
    foreach (string culture in new[] { ContentCultures.Spanish, ContentCultures.English })
    {
        foreach (UmbracoClient.PublishedNode article in await umbraco.GetPublishedNodesAsync("article", culture))
        {
            if (article.Text.GetValueOrDefault("body") is not { } body
                || ArticleSections.Drop(body, linked) is not { Count: > 0 } removals)
            {
                continue;
            }

            droppedFrom++;
            string newBody = removals[^1].Body;
            var values = new List<object> { new { alias = "body", value = (object?)newBody } };
            Console.WriteLine($"\n{article.Path} ({culture})");
            foreach (ArticleSections.Removal removal in removals)
            {
                Console.WriteLine($"  - ## {removal.Heading}");
            }

            // The cover is shared by both languages, so the Spanish write is the one that
            // moves it; the English side shows the same pictures in the same order.
            string? cover = article.Text.GetValueOrDefault("heroImageUrl");
            if (culture == ContentCultures.Spanish && cover is not null
                && removals.Any(r => r.Image == cover))
            {
                string next = ArticleSections.FirstImage(newBody) ?? "";
                values.Add(new { alias = "heroImageUrl", value = (object?)next });
                Console.WriteLine($"  portada: {(next.Length > 0 ? next : "ninguna")}");
            }

            foreach (string heading in removals.Select(r => r.Heading).Distinct())
            {
                string firstWords = string.Join(' ', heading.Split(' ', ':').Where(w => w.Length > 0).Take(2));
                if (newBody.Contains(firstWords, StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine($"  ! el artículo todavía nombra \"{firstWords}\" fuera de la sección");
                }
            }

            if (applyDrop)
            {
                await umbraco.WriteCultureAsync(article.Id, article.Name, values, culture);
            }
        }
    }

    Console.WriteLine(applyDrop
        ? $"\n{droppedFrom} artículo(s) corregido(s)"
        : $"\n{droppedFrom} artículo(s) cambiarían (simulación; agrega --apply)");
    return 0;
}

// Maintenance: send one node to the recycle bin ("--recycle-place <ruta> [--apply]"),
// for the copy no rule can see — the same Google listing an earlier pass filed under a
// second section, which the id dedupe now keeps from coming back but nothing removes.
// Only what the agent created is recycled, and only when nothing hangs from it.
if (args.Contains("--recycle-place"))
{
    string? recyclePath = args.SkipWhile(a => a != "--recycle-place").Skip(1).FirstOrDefault();
    if (string.IsNullOrWhiteSpace(recyclePath) || recyclePath.StartsWith("--", StringComparison.Ordinal))
    {
        Console.Error.WriteLine("--recycle-place necesita la ruta del nodo. Ejemplo: dotnet run -- --recycle-place "
            + "/santo-domingo/empresas-y-servicios/remesas-y-envios/plaza-lama");
        return 1;
    }

    if (await umbraco.GetContentByPathAsync(recyclePath) is not { } doomed)
    {
        Console.Error.WriteLine($"No encontré '{recyclePath}'.");
        return 1;
    }

    UmbracoClient.PlaceDetail doomedDetail = await umbraco.GetPlaceDetailAsync(doomed.Id);
    if (doomedDetail.Source?.StartsWith("agent", StringComparison.OrdinalIgnoreCase) != true)
    {
        Console.Error.WriteLine($"'{doomed.Name}' está hecho a mano — recíclalo tú desde el backoffice.");
        return 1;
    }

    if ((await umbraco.GetChildrenAsync(doomed.Id)).Count > 0)
    {
        Console.Error.WriteLine($"'{doomed.Name}' tiene contenido dentro — no se recicla.");
        return 1;
    }

    bool applyRecycle = args.Contains("--apply");
    Console.WriteLine(applyRecycle
        ? $"Enviando '{doomed.Name}' a la papelera [{doomedDetail.GooglePlaceId}]"
        : $"Se enviaría '{doomed.Name}' a la papelera [{doomedDetail.GooglePlaceId}] (simulación; agrega --apply)");
    if (applyRecycle)
    {
        await umbraco.RecycleDocumentAsync(doomed.Id);
    }

    return 0;
}

// Maintenance: replace the main photo of one node ("--reset-photo <ruta>"), for the
// picture a free source got wrong — Commons answered "Parque Central de Santiago" with
// the Santiago de Chile metro. The photo is looked for again through the same chain
// every pass uses (Commons for a landmark, the site's own preview image, then Google),
// the old media item goes to the media recycle bin once the new one is written, and
// nothing is asked of Google without --paid: the download is billed. Only what the
// agent created; an editor's photo is changed in the backoffice. Plan until --apply.
if (args.Contains("--reset-photo"))
{
    string? resetPath = args.SkipWhile(a => a != "--reset-photo").Skip(1).FirstOrDefault();
    if (string.IsNullOrWhiteSpace(resetPath) || resetPath.StartsWith("--", StringComparison.Ordinal))
    {
        Console.Error.WriteLine("--reset-photo necesita la ruta del nodo. Ejemplo: dotnet run -- --paid --reset-photo "
            + "/santiago/atracciones/parque-central-de-santiago --apply");
        return 1;
    }

    if (await umbraco.GetContentByPathAsync(resetPath) is not { } resetTarget)
    {
        Console.Error.WriteLine($"No encontré '{resetPath}'.");
        return 1;
    }

    UmbracoClient.PublishedPlace? resetNode = (await umbraco.GetPublishedPlacesAsync())
        .Concat(await umbraco.GetPublishedPlacesAsync("mall"))
        .FirstOrDefault(n => n.Id == resetTarget.Id);
    if (resetNode is null)
    {
        Console.Error.WriteLine($"'{resetTarget.Name}' no es un lugar ni una plaza publicados.");
        return 1;
    }

    if (resetNode.Source?.StartsWith("agent", StringComparison.OrdinalIgnoreCase) != true)
    {
        Console.Error.WriteLine($"'{resetNode.Name}' está hecho a mano — cámbiale la foto desde el backoffice.");
        return 1;
    }

    Console.WriteLine($"{resetNode.Name}: foto actual {resetNode.PhotoUrl ?? "(ninguna)"}");
    Console.WriteLine("  fuentes: " + (FreePhotos.IsLandmark(resetNode.Path) ? "Commons, " : "")
        + (resetNode.Website is not null ? "imagen del sitio, " : "")
        + (paid && resetNode.GooglePlaceId is not null ? "Google" : "Google no (sin --paid o sin id de Google)"));
    if (!args.Contains("--apply"))
    {
        Console.WriteLine("  Simulación; agrega --apply para reemplazarla.");
        return 0;
    }

    Console.WriteLine(await ResetPhotoAsync(resetNode)
        ? $"  * {resetNode.Name} +foto (la anterior, a la papelera de medios)"
        : $"  ? {resetNode.Name}: sin foto en ninguna fuente; se queda la que tenía");
    return 0;
}

// Looks for a node's main photo again through the chain every pass uses and replaces the
// one it has, which goes to the media recycle bin once the new one is written. Google is
// only asked with --paid. Returns whether a new photo was written. Shared by
// --reset-photo and the credit backfill, which redoes a Google photo stored without one.
async Task<bool> ResetPhotoAsync(UmbracoClient.PublishedPlace node)
{
    string city = node.Path.Trim('/').Split('/').First();
    UmbracoClient.CityAgentConfig? cityConfig = await CityConfigAsync(city);
    UmbracoClient.Completion reset = await umbraco.CompletePlaceAsync(
        node.Id, rating: null, ratingCount: null,
        photoFactory: () => photos.UploadAsync(
            node.Name,
            paid && node.GooglePlaceId is { } placeId ? () => google.GetPhotoByIdAsync(placeId) : null,
            node.Path, website: node.Website,
            cityName: cityConfig?.CityName ?? city.Replace('-', ' '),
            cityArea: cityConfig?.Area),
        replacePhoto: true);
    return reset.Photo;
}

// Maintenance: the credit of the photos downloaded before the agent kept one
// ("--photo-credits"). Every upload now stores the author, the licence and the source on
// the media item; this catches up with the library. A Commons photo is credited in place
// for free, from the file its media name records; a Google photo cannot be traced back
// to the photo that would carry its attribution, so it is downloaded again with it —
// billed, so only with --paid — and the old one is recycled (see PhotoCredits). Scoped
// by --section; plan until --apply.
if (args.Contains("--photo-credits"))
{
    await new PhotoCredits(
            new FreePhotos(web), umbraco,
            new PlaceGalleries(google, umbraco, config.Google.GalleryPhotos, config.Google.GalleryMinReviews),
            ResetPhotoAsync)
        .RunAsync(args.Contains("--apply"), paid && google.Enabled, SectionSelected);
    return 0;
}

// Maintenance: keep the city's "Lugares excluidos" and the content in step
// ("--exclude-place <id>[,<id>...] [--note "texto"]"). The list is what stops a Google
// listing from becoming content again — a copy of a branch Google keeps twice, a shop
// answered to a remesas query — but a node sent to the papelera by hand comes back on
// the next pass unless its id is on the list, and an id on the list does nothing about
// the node already published. This does both at once: appends each id to the list of the
// city its node lives in (with the node's name as the note, so the editor knows what the
// line stands for) and sends the node to the recycle bin — only when the agent made it.
// Prints the plan and changes nothing without --apply.
if (args.Contains("--exclude-place"))
{
    string[] excludedIds = [.. args.SkipWhile(a => a != "--exclude-place").Skip(1)
        .TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal))
        .SelectMany(a => a.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))];
    if (excludedIds.Length == 0)
    {
        Console.Error.WriteLine(
            "--exclude-place necesita al menos un id de Google (separados por coma). Ejemplo: "
            + "dotnet run -- --exclude-place ChIJ...,ChIJ... --note \"tienda, no remesas\"");
        return 1;
    }

    string? note = args.SkipWhile(a => a != "--note").Skip(1).FirstOrDefault();
    bool applyExclusion = args.Contains("--apply");
    Console.WriteLine(applyExclusion
        ? "== Excluyendo lugares"
        : "== Lugares por excluir (simulación; agrega --apply para aplicarla)");

    // Plazas too, not only places: a plaza is what Google answers a "centro comercial"
    // query with, so a listing worth excluding — one with no real name, or one that is
    // the building rather than a business — is as likely to be a "mall" node as a place.
    var published = new List<UmbracoClient.PublishedPlace>();
    foreach (string contentType in new[] { "place", "mall" })
    {
        published.AddRange(await umbraco.GetPublishedPlacesAsync(contentType));
    }

    var linesByCity = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
    var recycledForExclusion = 0;
    foreach (string id in excludedIds.Distinct(StringComparer.Ordinal))
    {
        // Every node carrying the id goes: an earlier pass may have filed the same
        // listing under two sections, and the exclusion is of the listing, not of one copy.
        List<UmbracoClient.PublishedPlace> nodes = [.. published.Where(p => p.GooglePlaceId == id)];
        if (nodes.Count == 0)
        {
            Console.WriteLine($"  ? {id}: ningún lugar publicado lo lleva — agrégalo a mano en el nodo de la ciudad");
            continue;
        }

        string citySlug = nodes[0].Path.Trim('/').Split('/')[0];
        UmbracoClient.CityAgentConfig? city = await CityConfigAsync(citySlug);
        if (city?.ExcludedPlaceIds.Contains(id) == true)
        {
            Console.WriteLine($"  = {id}: ya está en la lista de '{citySlug}' ({nodes[0].Name})");
        }
        else
        {
            if (!linesByCity.TryGetValue(citySlug, out List<string>? lines))
            {
                linesByCity[citySlug] = lines = [];
            }

            lines.Add($"{id} # {nodes[0].Name}{(string.IsNullOrWhiteSpace(note) ? "" : $" — {note}")}");
            Console.WriteLine($"  + {id} a la lista de '{citySlug}' ({nodes[0].Name})");
        }

        foreach (UmbracoClient.PublishedPlace node in nodes)
        {
            if (!node.AgentMade)
            {
                Console.WriteLine($"    ? {node.Path}: hecho a mano — se queda, recíclalo tú si sobra");
                continue;
            }

            if ((await umbraco.GetChildrenAsync(node.Id)).Count > 0)
            {
                Console.WriteLine($"    ? {node.Path}: tiene contenido dentro — se queda");
                continue;
            }

            recycledForExclusion++;
            Console.WriteLine($"    x {node.Path}");
            if (applyExclusion)
            {
                try
                {
                    await umbraco.RecycleDocumentAsync(node.Id);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"    ! {node.Path}: {ex.Message}");
                }
            }
        }
    }

    if (applyExclusion)
    {
        foreach ((string citySlug, List<string> lines) in linesByCity)
        {
            if (await umbraco.GetContentByPathAsync($"/{citySlug}") is not { } cityNode)
            {
                Console.Error.WriteLine($"  ! no encontré el nodo de la ciudad '{citySlug}'");
                continue;
            }

            string current = (await umbraco.GetTextValuesAsync(cityNode.Id))
                .GetValueOrDefault("agentExcludedPlaces")?.TrimEnd() ?? "";
            string updated = string.Join('\n', current.Length == 0 ? lines : [current, .. lines]);
            await umbraco.SetTextValueAsync(cityNode.Id, "agentExcludedPlaces", updated);
            cityConfigs.Remove(citySlug);
        }
    }

    Console.WriteLine($"\n{linesByCity.Values.Sum(l => l.Count)} id(s) {(applyExclusion ? "añadidos" : "por añadir")} a la lista, "
        + $"{recycledForExclusion} nodo(s) {(applyExclusion ? "a la papelera" : "por enviar a la papelera")}.");
    return 0;
}

if (args.Contains("--purge-duplicate-places"))
{
    bool applyPurge = args.Contains("--apply");
    Console.WriteLine(applyPurge
        ? "== Depurando lugares duplicados"
        : "== Lugares duplicados (simulación; agrega --apply para aplicarla)");

    // City and category ("/santo-domingo/restaurantes"): the same restaurant filed under
    // two cuisines is one place; a branch and the plaza it stands in are not.
    static string CategoryOf(string path) =>
        string.Join('/', path.Trim('/').Split('/').Take(2));

    // The chain a branch hangs from. Every bank seeded a "Sucursal Naco", and the old
    // backfill gave several of them the same (wrong) place id: same category, same name,
    // different bank — three branches, not three copies. Longest path first so a company
    // nested under another wins over its ancestor.
    List<UmbracoClient.PublishedPlace> companiesForPurge =
        await umbraco.GetPublishedPlacesAsync("company");
    companiesForPurge.Sort((a, b) => b.Path.Length.CompareTo(a.Path.Length));
    string? CompanyPathOf(string path) => companiesForPurge
        .FirstOrDefault(c => path.StartsWith(c.Path, StringComparison.OrdinalIgnoreCase))?.Path;

    bool SamePlace(UmbracoClient.PublishedPlace a, UmbracoClient.PublishedPlace b) =>
        CategoryOf(a.Path) == CategoryOf(b.Path)
        && CompanyPathOf(a.Path) == CompanyPathOf(b.Path)
        && TextMatch.Matches(a.Name, b.Name, 1.0)
        && TextMatch.Matches(b.Name, a.Name, 1.0);

    var recycled = 0;
    var review = 0;
    foreach (IGrouping<string, UmbracoClient.PublishedPlace> sameId in
        (await umbraco.GetPublishedPlacesAsync("place"))
            .Where(p => p.GooglePlaceId is not null && SectionSelected(p.Path))
            .GroupBy(p => p.GooglePlaceId!)
            .Where(g => g.Count() > 1))
    {
        // One Google id can cover several real places (that stray plaza id), so the group
        // is split into clusters of nodes that are actually the same place.
        var clusters = new List<List<UmbracoClient.PublishedPlace>>();
        foreach (UmbracoClient.PublishedPlace node in sameId)
        {
            List<UmbracoClient.PublishedPlace>? cluster =
                clusters.FirstOrDefault(c => SamePlace(c[0], node));
            if (cluster is null)
            {
                clusters.Add([node]);
                continue;
            }

            cluster.Add(node);
        }

        foreach (List<UmbracoClient.PublishedPlace> cluster in clusters.Where(c => c.Count > 1))
        {
            List<UmbracoClient.PublishedPlace> handMade = [.. cluster.Where(n => !n.AgentMade)];
            if (handMade.Count > 1)
            {
                review++;
                Console.WriteLine($"  ? {cluster[0].Name}: {handMade.Count} copias hechas a mano — revísalas tú");
                continue;
            }

            UmbracoClient.PublishedPlace survivor =
                handMade.FirstOrDefault() ?? cluster.OrderBy(n => n.CreateDate).First();
            bool survivorHasPhoto = survivor.HasPhoto;
            Console.WriteLine($"  = se queda {survivor.Path}");

            foreach (UmbracoClient.PublishedPlace copy in cluster.Where(n => n.Id != survivor.Id))
            {
                if (!copy.AgentMade)
                {
                    review++;
                    Console.WriteLine($"    ? {copy.Path}: hecho a mano — revísalo tú");
                    continue;
                }

                if ((await umbraco.GetChildrenAsync(copy.Id)).Count > 0)
                {
                    review++;
                    Console.WriteLine($"    ? {copy.Path}: tiene contenido dentro — revísalo tú");
                    continue;
                }

                bool carriesPhoto = !survivorHasPhoto && copy.PhotoMediaKey is Guid photoKey;
                recycled++;
                // The id goes in the line: a copy Google keeps listing comes back on the
                // next pass unless it is pasted into "Lugares excluidos" on the city node.
                Console.WriteLine($"    x {copy.Path} [{copy.GooglePlaceId}]"
                    + (carriesPhoto ? " (su foto pasa al que se queda)" : ""));
                if (!applyPurge)
                {
                    continue;
                }

                try
                {
                    if (carriesPhoto)
                    {
                        await umbraco.CompletePlaceAsync(
                            survivor.Id, null, null,
                            photoFactory: () => Task.FromResult(copy.PhotoMediaKey));
                        survivorHasPhoto = true;
                    }

                    await umbraco.RecycleDocumentAsync(copy.Id);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"    ! {copy.Path}: {ex.Message}");
                }
            }
        }
    }

    // The other way the same id ends up on two nodes: until the name check went into
    // FindRatingNearAsync, the backfill accepted the closest Google result within 200 m,
    // and a branch inside a plaza shares its coordinates with the plaza — so bank
    // branches and pharmacies ended up carrying the plaza's id, its rating and its 46.000
    // reviews. The node is fine; the match is not. Clearing it lets the backfill look the
    // place up again by name, which is what the rule now demands.
    Console.WriteLine("\n-- Ids de Google prestados de una plaza");
    var cleared = 0;
    List<UmbracoClient.PublishedPlace> mallNodes = await umbraco.GetPublishedPlacesAsync("mall");
    foreach (UmbracoClient.PublishedPlace node in await umbraco.GetPublishedPlacesAsync("place"))
    {
        if (node.GooglePlaceId is null || !SectionSelected(node.Path))
        {
            continue;
        }

        // A place filed beside the plazas, or carrying a plaza's name, is a plaza stored
        // as one more shop: --regroup-malls recycles it and --merge-mall folds the pair no
        // rule can unify. Both need the id to recognise it, so this pass leaves it alone.
        static string ParentOf(string path) =>
            string.Join('/', path.Trim('/').Split('/')[..^1]);
        if (mallNodes.FirstOrDefault(m => m.GooglePlaceId == node.GooglePlaceId) is not { } mall
            || ParentOf(node.Path) == ParentOf(mall.Path)
            || (TextMatch.Matches(mall.Name, node.Name, 1.0)
                && TextMatch.Matches(node.Name, mall.Name, 1.0)))
        {
            continue;
        }

        cleared++;
        Console.WriteLine($"  x {node.Path}: lleva el id de '{mall.Name}'");
        if (applyPurge)
        {
            try
            {
                await umbraco.ClearGoogleMatchAsync(node.Id);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"    ! {node.Path}: {ex.Message}");
            }
        }
    }

    Console.WriteLine($"\n{recycled} copia(s) {(applyPurge ? "a la papelera" : "por enviar a la papelera")}, "
        + $"{cleared} id(s) de plaza {(applyPurge ? "borrados" : "por borrar")}"
        + (review > 0 ? $", {review} para revisar a mano." : "."));
    return 0;
}

// Only the discovery runs dedupe against it, and reading it costs several pages of
// the catalogue — plus it stops the run outright when the CMS cannot answer, which is
// right for a pass that would otherwise duplicate everything and pointless for one
// that creates nothing.
Dictionary<string, Guid> knownPlaceIds = discoveryEnabled
    ? await umbraco.GetKnownGooglePlaceIdsAsync()
    : [];
if (discoveryEnabled)
{
    Console.WriteLine($"Known places in CMS: {knownPlaceIds.Count}");
}

var created = 0;

// Subtrees already scanned for draft places, so the overlapping runs that share a
// parent path walk it once between them.
var scannedParents = new HashSet<Guid>();

// Umbraco numbers same-named siblings ("CachArepa (1)"), a name that says which one
// arrived second and nothing about which one it is. Chains reuse one name across
// locations, so the names already taken under each parent are kept here to catch the
// clash while both places can still be told apart by their address.
var siblingsByParent = new Dictionary<Guid, Dictionary<string, Guid>>();

async Task<Dictionary<string, Guid>> SiblingsAsync(Guid parentId)
{
    if (!siblingsByParent.TryGetValue(parentId, out Dictionary<string, Guid>? names))
    {
        names = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        foreach (UmbracoClient.ChildDocument child in await umbraco.GetChildrenAsync(parentId))
        {
            names[child.Name] = child.Id;
        }

        siblingsByParent[parentId] = names;
    }

    return names;
}

// The name a newcomer takes among its siblings. When one of them already carries the
// bare name, both get the first line of their address that says more than the name does
// ("Sonoma Bistro — Ágora Mall", "Sonoma Bistro — Calle Federico Geraldino 96"): the one
// already there was named before this twin existed, so it is renamed too, or the pair
// still reads as one place with a number stuck on it. Two branches on one corner can
// share that line, and then the qualifier tells them apart no better than the bare name
// does — both are left alone rather than repeat one name twice.
async Task<string> NameApartAsync(Dictionary<string, Guid> siblings, string baseName, string? address)
{
    if (!siblings.TryGetValue(baseName, out Guid twinId))
    {
        return baseName;
    }

    string name = baseName;
    try
    {
        string qualified = PlaceNaming.Qualified(baseName, address);
        string twinName = PlaceNaming.Qualified(baseName, await umbraco.GetPlaceAddressAsync(twinId));
        if (qualified != twinName)
        {
            name = qualified;
        }

        if (twinName != baseName && twinName != name && !siblings.ContainsKey(twinName))
        {
            await umbraco.RenameDocumentAsync(twinId, twinName);
            siblings.Remove(baseName);
            siblings[twinName] = twinId;
            Console.WriteLine($"  ~ '{baseName}' -> '{twinName}' (nombre repetido)");
        }
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"  ! renombrar '{baseName}' existente: {ex.Message}");
    }

    return name;
}

// Chains (banks, supermarkets, fast-food brands) keep one "company" node per brand
// with the logo and general info, and their branches as child places. A chain filed
// inside a cuisine subcategory ("McDonald's" under "Comida Rápida") still has to be
// found from the category above it, or the next run creates the brand a second time,
// so the lookup walks the subcategories too. Read once per category: the restaurant
// runs alone share one parent twenty times over.
var companiesByParent = new Dictionary<Guid, Dictionary<string, Guid>>();

async Task<Dictionary<string, Guid>> CompaniesAsync(Guid parentId)
{
    if (companiesByParent.TryGetValue(parentId, out Dictionary<string, Guid>? names))
    {
        return names;
    }

    Guid companyType = await umbraco.GetDocumentTypeIdAsync("Company");
    Guid subcategoryType = await umbraco.GetDocumentTypeIdAsync("Subcategory");
    names = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
    foreach (UmbracoClient.ChildDocument child in await umbraco.GetChildrenAsync(parentId))
    {
        if (child.DocumentTypeId == companyType)
        {
            names[child.Name] = child.Id;
        }
        else if (child.DocumentTypeId == subcategoryType)
        {
            foreach (UmbracoClient.ChildDocument nested in await umbraco.GetChildrenAsync(child.Id))
            {
                if (nested.DocumentTypeId == companyType)
                {
                    names[nested.Name] = nested.Id;
                }
            }
        }
    }

    companiesByParent[parentId] = names;
    return names;
}

// Maintenance: file under their chain the places an earlier pass left flat in a
// category ("--regroup-companies [--apply]", scoped by --section). A chain run creates
// its brand node on the first location it finds, so every location a *previous* run had
// already stored — a Western Union counter the Vimenca run reached first, a MoneyGram
// agent the broad "agencias de remesas" query found before the chain had a node — stays
// loose beside the company it belongs to, without its logo or its general info. This
// walks every category the config names and its subcategories, and each agent-made
// place whose name carries a sibling company's name (the same phrase rule discovery
// nests by) moves under it, renamed as a branch. A chain the config lets a run create
// (CreatesCompanies) whose node is missing is created from the first place that carries
// its name, the way the run would have. Prints the plan and changes nothing without
// --apply.
if (args.Contains("--regroup-companies"))
{
    bool applyRegroup = args.Contains("--apply");
    static string Unnumbered(string name) =>
        System.Text.RegularExpressions.Regex.Replace(name, @"\s\(\d+\)$", "");
    Console.WriteLine(applyRegroup
        ? "== Agrupando sucursales bajo sus empresas"
        : "== Sucursales por agrupar (simulación; agrega --apply para aplicarla)");

    Guid placeTypeId = await umbraco.GetDocumentTypeIdAsync("Place");
    Guid companyTypeId = await umbraco.GetDocumentTypeIdAsync("Company");
    Guid subcategoryTypeId = await umbraco.GetDocumentTypeIdAsync("Subcategory");
    var regrouped = 0;
    var companiesCreated = 0;
    var renamed = 0;
    var regroupReview = 0;
    foreach (string parentPath in config.Runs
        .Where(r => SectionSelected(r.ParentPath))
        .Select(r => r.ParentPath)
        .Distinct(StringComparer.OrdinalIgnoreCase))
    {
        if (await umbraco.GetContentByPathAsync(parentPath) is not { } category)
        {
            Console.Error.WriteLine($"  ! no encontré {parentPath}");
            continue;
        }

        List<UmbracoClient.ChildDocument> categoryChildren = await umbraco.GetChildrenAsync(category.Id);
        var containers = new List<(Guid Id, string Name, bool IsCategory, List<UmbracoClient.ChildDocument> Children)>
        {
            (category.Id, category.Name, true, categoryChildren),
        };
        foreach (UmbracoClient.ChildDocument subcategory in categoryChildren.Where(c => c.DocumentTypeId == subcategoryTypeId))
        {
            containers.Add((subcategory.Id, subcategory.Name, false, await umbraco.GetChildrenAsync(subcategory.Id)));
        }

        foreach ((Guid containerId, string containerName, bool isCategory, List<UmbracoClient.ChildDocument> children) in containers)
        {
            // Keyed by the bare name: a brand node Umbraco numbered ("Western Union (1)",
            // born beside a loose place carrying the chain's name) is still the chain's
            // node, or the chain would be created a second time beside it.
            Dictionary<string, Guid> companies = children
                .Where(c => c.DocumentTypeId == companyTypeId)
                .GroupBy(c => Unnumbered(c.Name), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

            // The chains a run is allowed to create right here.
            string[] chains = [.. config.Runs
                .Where(r => r.CreatesCompanies && !string.IsNullOrWhiteSpace(r.CompanyName)
                    && string.Equals(r.ParentPath, parentPath, StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrWhiteSpace(r.Subcategory)
                        ? isCategory
                        : string.Equals(r.Subcategory, containerName, StringComparison.OrdinalIgnoreCase)))
                .Select(r => r.CompanyName)
                .Distinct(StringComparer.OrdinalIgnoreCase)];

            var createdHere = new Dictionary<Guid, string>();
            foreach (UmbracoClient.ChildDocument loose in children.Where(c => c.DocumentTypeId == placeTypeId))
            {
                // The longest name wins when several fit: "Western Union" over "Union".
                string? chain = companies.Keys.Concat(chains)
                    .Where(c => ChainNames.NamesBranch(c, loose.Name))
                    .OrderByDescending(c => c.Length)
                    .FirstOrDefault();
                if (chain is null)
                {
                    continue;
                }

                UmbracoClient.PlaceDetail detail = await umbraco.GetPlaceDetailAsync(loose.Id);
                if (detail.Source?.StartsWith("agent", StringComparison.OrdinalIgnoreCase) != true)
                {
                    regroupReview++;
                    Console.WriteLine($"  ? '{loose.Name}' ({containerName}) parece de {chain}, pero está hecho a mano — muévelo tú");
                    continue;
                }

                bool createCompany = !companies.TryGetValue(chain, out Guid companyId);
                string branchName = BranchNaming.For(loose.Name, detail.Address, chain);
                regrouped++;
                Console.WriteLine($"  > '{loose.Name}' ({containerName}) -> {chain} como '{branchName}'"
                    + (createCompany ? " (crea la empresa)" : ""));
                if (!applyRegroup)
                {
                    if (createCompany)
                    {
                        companies[chain] = Guid.Empty;
                        companiesCreated++;
                    }

                    continue;
                }

                try
                {
                    if (createCompany)
                    {
                        // The brand node keeps what this location paid for, as it would
                        // have on the run that discovered it first.
                        Dictionary<string, string?> text = await umbraco.GetTextValuesAsync(loose.Id);
                        companyId = await umbraco.CreateDocumentAsync(containerId, companyTypeId, chain,
                            [
                                new { alias = "description", value = (object?)text.GetValueOrDefault("description") },
                                new { alias = "website", value = (object?)text.GetValueOrDefault("website") },
                            ],
                            // The brand's page has to exist in English too, or every
                            // branch under it is unreachable there. Its description
                            // comes with the next translation pass.
                            alsoInEnglish: true);
                        companies[chain] = companyId;
                        createdHere[companyId] = chain;
                        companiesCreated++;
                        Console.WriteLine($"    + empresa '{chain}'");
                    }

                    Dictionary<string, Guid> siblings = await SiblingsAsync(companyId);
                    branchName = await NameApartAsync(siblings, branchName, detail.Address);
                    await umbraco.MoveDocumentAsync(loose.Id, companyId);
                    if (branchName != loose.Name)
                    {
                        await umbraco.RenameDocumentAsync(loose.Id, branchName);
                    }

                    siblings[branchName] = loose.Id;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"    ! '{loose.Name}': {ex.Message}");
                }
            }

            // The brand node is created while the loose place still carries the bare
            // chain name beside it ("MoneyGram"), so Umbraco numbers the newcomer
            // ("MoneyGram (2)"). Once the places have moved under it the name is free
            // again, and the seeder finds the logo by that exact name. The same repair
            // covers a company an earlier apply left numbered.
            foreach (UmbracoClient.ChildDocument company in applyRegroup ? await umbraco.GetChildrenAsync(containerId) : children)
            {
                if (company.DocumentTypeId != companyTypeId)
                {
                    continue;
                }

                string bare = createdHere.TryGetValue(company.Id, out string? chainName)
                    ? chainName
                    : Unnumbered(company.Name);
                // The number may survive in one culture only: an earlier apply repaired
                // the Spanish name while the rename reached nothing else, and the English
                // page is still "Western Union (1)". A name that differs for any other
                // reason is left alone — only the numbered form of the bare name counts.
                string? numbered = bare != company.Name
                    ? company.Name
                    : (await umbraco.GetNamesAsync(company.Id)).Values
                        .FirstOrDefault(n => n != bare && Unnumbered(n) == bare);
                if (numbered is not null)
                {
                    renamed++;
                    Console.WriteLine($"  ~ empresa '{numbered}' -> '{bare}'");
                    if (applyRegroup)
                    {
                        try
                        {
                            await umbraco.RenameDocumentAsync(company.Id, bare);
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine($"    ! renombrar '{company.Name}': {ex.Message}");
                        }
                    }
                }

                // Branches Umbraco numbered ("Sucursal (1)") because an earlier pass could
                // not tell the twins apart: the first address line that says more than the
                // name does names each one now, when it names them all differently. What an
                // editor typed in keeps its name.
                foreach (IGrouping<string, UmbracoClient.ChildDocument> twins in (await umbraco.GetChildrenAsync(company.Id))
                    .Where(b => b.DocumentTypeId == placeTypeId)
                    .GroupBy(b => Unnumbered(b.Name), StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Count() > 1))
                {
                    var names = new Dictionary<Guid, string>();
                    foreach (UmbracoClient.ChildDocument twin in twins)
                    {
                        UmbracoClient.PlaceDetail twinDetail = await umbraco.GetPlaceDetailAsync(twin.Id);
                        if (twinDetail.Source?.StartsWith("agent", StringComparison.OrdinalIgnoreCase) != true)
                        {
                            names.Clear();
                            break;
                        }

                        names[twin.Id] = PlaceNaming.Qualified(twins.Key, twinDetail.Address);
                    }

                    if (names.Count == 0
                        || names.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
                    {
                        continue;
                    }

                    foreach (UmbracoClient.ChildDocument twin in twins.Where(t => t.Name != names[t.Id]))
                    {
                        renamed++;
                        Console.WriteLine($"  ~ '{twin.Name}' -> '{names[twin.Id]}' ({company.Name})");
                        if (!applyRegroup)
                        {
                            continue;
                        }

                        try
                        {
                            await umbraco.RenameDocumentAsync(twin.Id, names[twin.Id]);
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine($"    ! renombrar '{twin.Name}': {ex.Message}");
                        }
                    }
                }
            }
        }
    }

    Console.WriteLine($"\n{regrouped} sucursal(es) {(applyRegroup ? "agrupadas" : "por agrupar")}, "
        + $"{companiesCreated} empresa(s) {(applyRegroup ? "creadas" : "por crear")}, "
        + $"{renamed} nombre(s) {(applyRegroup ? "corregidos" : "por corregir")}"
        + (regroupReview > 0 ? $", {regroupReview} para mover a mano." : "."));
    return 0;
}

// What each city has already asked Google, and when: the queries this pass runs are
// written back to the city node at the end, so a pass repeated inside the cooldown
// pays for nothing it already paid for. --force asks everything again.
var queryLogs = new Dictionary<string, Dictionary<string, DateOnly>>(StringComparer.OrdinalIgnoreCase);
var queryLogsChanged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
int cooldownDays = Math.Max(0, config.Google.QueryCooldownDays);
bool forceQueries = args.Contains("--force");
DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
var skippedByCooldown = 0;

// The article of the day, one per city (DailyArticles): the day's headlines, a topic
// the city has not had and no other city got today, the places, events and films of the
// portal that answer it, and the photos cropped around their subject. Both model calls
// are billed per token, so it needs --paid; an establishment a headline names and the
// portal lacks is created through the discovery run below (one Google search, at most
// two per article). It sits here, after the discovery state is set up and before the
// discovery runs, and returns on its own: the daily workflow runs it as its own step
// after the free pass. --section picks the cities. Plan until --apply.
if (args.Contains("--daily-articles"))
{
    if (enricher is null)
    {
        Console.Error.WriteLine("--daily-articles escribe con el modelo, que se factura por token. Añade --paid.");
        return 1;
    }

    // One establishment by name: the city's query for it, filed where the plan said, and
    // only the answer that carries the name — the first, being the best known.
    Func<string, string, Task<Guid?>>? createPlace = discoveryEnabled
        ? async (sectionPath, name) =>
        {
            var taken = false;
            List<Guid> found = await DiscoverAsync(
                new RunConfig
                {
                    Query = $"{name} {{city}}",
                    ParentPath = sectionPath,
                    MaxPlaces = 5,
                    AutoCategorize = config.Runs.Any(r =>
                        r.AutoCategorize && r.ParentPath.Equals(sectionPath, StringComparison.OrdinalIgnoreCase)),
                },
                place => !taken && (taken = TextMatch.MatchesWords(name, place.Name)));
            return found.Count > 0 ? found[0] : null;
        }
        : null;
    int articleFailures = await new DailyArticles(
            umbraco, enricher, new TrendingNews(http),
            new ArticleImages(http, umbraco, enricher, config.Umbraco.BaseUrl), new ArticleWriter(umbraco))
        .RunAsync(args.Contains("--apply"), SectionSelected, CityConfigAsync, createPlace);
    await SaveQueryLogsAsync();
    return articleFailures == 0 ? 0 : 1;
}

// The daily share of Google's free tier, spent on establishments the portal does not
// have yet. Google gives 1.000 Enterprise text searches a month for free, and every
// page of a discovery query is one; so the scheduled workflow runs this after the free
// pass and each day it asks only what the month has left divided by the days the month
// has left (Google:MonthlyTextSearches), and stops before a query whose pages would not
// fit. What the month has spent is read from the query logs of every city — the same
// "Consultas ya hechas" that keep a query from being asked twice inside its cooldown —
// so a paid pass run by hand, an article's lookup and the second cron of the same day
// all count, and a day the schedule missed is spread over the days after it. The
// queries Google has never answered go first, then the ones whose cooldown ran out the
// longest ago, one city at a time in turn so every city grows; inside a city the
// config's order is kept, chain runs before the broad ones. The photos the new places
// cost from Google are the other free tier it watches (Google:MonthlyPhotoDownloads):
// once today's share is downloaded no new query starts. --section picks the cities.
// Plan until --apply: the plan reads only the CMS and prints today's queries in order.
if (args.Contains("--daily-discovery"))
{
    bool applyDaily = args.Contains("--apply");
    if (applyDaily && !discoveryEnabled)
    {
        Console.Error.WriteLine("--daily-discovery busca en Google y describe con el modelo. Añade --paid.");
        return 1;
    }

    List<RunConfig> selectedRuns = [.. config.Runs.Where(r => SectionSelected(r.ParentPath) && QuerySelected(r))];

    // Every city's log, not only the selected ones': the free tier is the account's.
    // A query is costed at the most pages its run can take, a search no run owns (the
    // article of the day looking an establishment up by name) at one.
    var pagesOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    foreach (RunConfig run in config.Runs)
    {
        (string query, _) = await QueryOfAsync(run);
        pagesOf[$"{CitySlugOf(run)}\n{query}"] = GooglePlacesClient.MaxPagesFor(run.MaxPlaces);
    }

    var monthStart = new DateOnly(today.Year, today.Month, 1);
    int spentBefore = 0, spentToday = 0;
    foreach ((string city, Dictionary<string, DateOnly> log) in queryLogs)
    {
        foreach ((string query, DateOnly asked) in log.Where(entry => entry.Value >= monthStart))
        {
            int pages = pagesOf.GetValueOrDefault($"{city}\n{query}", 1);
            if (asked == today)
            {
                spentToday += pages;
            }
            else
            {
                spentBefore += pages;
            }
        }
    }

    int daysInMonth = DateTime.DaysInMonth(today.Year, today.Month);
    int searchShare = Math.Max(0,
        (config.Google.MonthlyTextSearches - spentBefore) / (daysInMonth - today.Day + 1) - spentToday);
    int photoShare = config.Google.MonthlyPhotoDownloads / daysInMonth;
    Console.WriteLine($"\n== Descubrimiento diario: {searchShare} búsqueda(s) de texto y {photoShare} foto(s) de Google hoy"
        + $" (el mes lleva {spentBefore + spentToday} de {config.Google.MonthlyTextSearches} búsquedas)");

    // One queue per city of what is due, never asked first.
    var queues = new List<Queue<RunConfig>>();
    foreach (IGrouping<string, RunConfig> city in selectedRuns.GroupBy(CitySlugOf, StringComparer.OrdinalIgnoreCase))
    {
        var due = new List<(RunConfig Run, DateOnly Asked)>();
        foreach (RunConfig run in city)
        {
            (string query, Dictionary<string, DateOnly>? log) = await QueryOfAsync(run);
            DateOnly asked = log?.GetValueOrDefault(query) ?? default;
            if (forceQueries || cooldownDays == 0 || asked == default || today.DayNumber - asked.DayNumber >= cooldownDays)
            {
                due.Add((run, asked));
            }
        }

        Console.WriteLine($"  {city.Key}: {due.Count} consulta(s) pendiente(s)");
        queues.Add(new Queue<RunConfig>(due.OrderBy(d => d.Asked).Select(d => d.Run)));
    }

    // A plan cannot know how many pages Google will really answer, so it counts the most.
    var planned = 0;
    int Spent() => applyDaily ? google.TextSearchRequests : planned;
    var dailyFailures = 0;
    while (searchShare - Spent() > 0
        && google.PhotoDownloads < photoShare
        && queues.Any(q => q.Count > 0))
    {
        foreach (Queue<RunConfig> queue in queues.Where(q => q.Count > 0))
        {
            RunConfig run = queue.Dequeue();
            int pages = GooglePlacesClient.MaxPagesFor(run.MaxPlaces);
            if (google.PhotoDownloads >= photoShare || pages > searchShare - Spent())
            {
                continue;
            }

            if (!applyDaily)
            {
                planned += pages;
                Console.WriteLine($"  ? \"{(await QueryOfAsync(run)).Query}\" -> {run.ParentPath} (hasta {pages} página(s))");
                continue;
            }

            try
            {
                await DiscoverAsync(run);
            }
            catch (Exception ex)
            {
                dailyFailures++;
                Console.Error.WriteLine($"  ! \"{run.Query}\" -> {run.ParentPath}: {ex.Message}");
            }
        }
    }

    if (!applyDaily)
    {
        Console.WriteLine($"\nPlan: hasta {planned} búsqueda(s) de texto. Nada se pidió a Google; --apply lo ejecuta.");
        return 0;
    }

    await SaveQueryLogsAsync();
    Console.WriteLine($"\nDescubrimiento diario: {created} lugar(es) nuevo(s), "
        + $"{google.TextSearchRequests} búsqueda(s) de texto y {google.PhotoDownloads} foto(s) de Google.");

    try
    {
        Console.WriteLine("\n== Establecimientos dentro de plazas");
        Console.WriteLine($"  {await LinkEstablishmentsAsync(apply: true)} enlace(s) nuevo(s)");
    }
    catch (Exception ex)
    {
        dailyFailures++;
        Console.Error.WriteLine($"\n! Mall establishment linking failed: {ex.Message}");
    }

    return dailyFailures == 0 ? 0 : 1;
}

foreach (RunConfig run in discoveryEnabled
    ? config.Runs.Where(r => SectionSelected(r.ParentPath) && QuerySelected(r))
    : [])
{
    await DiscoverAsync(run);
}

static string CitySlugOf(RunConfig run) => run.ParentPath.Trim('/').Split('/')[0];

// The text a run asks Google in its city — "{city}" read off the city node — and that
// city's log of what it has asked and when, loaded from the node the first time a run
// of the city needs it: the node is where the pass writes today's dates back.
async Task<(string Query, Dictionary<string, DateOnly>? Log)> QueryOfAsync(RunConfig run)
{
    string citySlug = CitySlugOf(run);
    UmbracoClient.CityAgentConfig? cityConfig = await CityConfigAsync(citySlug);
    if (cityConfig is not null && !queryLogs.ContainsKey(citySlug))
    {
        queryLogs[citySlug] = new Dictionary<string, DateOnly>(cityConfig.QueryLog, StringComparer.OrdinalIgnoreCase);
    }

    return (run.Query.Replace("{city}", cityConfig?.CityName ?? citySlug.Replace('-', ' ')),
        queryLogs.GetValueOrDefault(citySlug));
}

// One discovery run: the query asked of Google and every place of its answer created,
// completed or skipped by the rules above. Returns the nodes the run created or found
// already stored. <paramref name="accept"/> narrows the answer before anything is done
// with it — the daily article asks Google for one establishment by name, and only the
// place carrying that name may become content, not the rivals Google answers it with.
async Task<List<Guid>> DiscoverAsync(RunConfig run, Func<DiscoveredPlace, bool>? accept = null)
{
    var touched = new List<Guid>();

    // /santo-domingo/bares-y-clubes → city slug "santo-domingo", category slug "bares-y-clubes".
    string[] segments = run.ParentPath.Trim('/').Split('/');
    UmbracoClient.CityAgentConfig? cityConfig = await CityConfigAsync(segments[0]);
    (string query, Dictionary<string, DateOnly>? cityLog) = await QueryOfAsync(run);

    // Google answers the same query with the same places for weeks, and every page of
    // it is billed, so a query asked recently is left alone.
    if (!forceQueries && cooldownDays > 0
        && cityLog is not null
        && cityLog.TryGetValue(query, out DateOnly asked)
        && today.DayNumber - asked.DayNumber < cooldownDays)
    {
        skippedByCooldown++;
        Console.WriteLine($"\n== Run: \"{query}\" -> {run.ParentPath}"
            + $"\n  omitida: Google la respondió hace {today.DayNumber - asked.DayNumber} día(s) "
            + $"(se repite a los {cooldownDays}; --force la fuerza)");
        return touched;
    }

    string? categoryPrompt = segments.Length > 1 && cityConfig is not null
        && cityConfig.CategoryPrompts.TryGetValue(segments[1], out string? prompt)
        ? prompt
        : null;

    Console.WriteLine($"\n== Run: \"{query}\" -> {run.ParentPath}"
        + (categoryPrompt is null ? "" : " (con prompt de categoría)"));

    (Guid Id, string Name)? parent = await umbraco.GetContentByPathAsync(run.ParentPath);
    if (parent is null)
    {
        Console.Error.WriteLine($"  Parent path not found in CMS, skipping: {run.ParentPath}");
        return touched;
    }

    // The baseline above lists published places only. The agent creates places as
    // drafts, so without this every draft from an earlier run looks new and is
    // created again. Published ids win, keeping the rating refresh on the live node.
    if (scannedParents.Add(parent.Value.Id))
    {
        Dictionary<string, Guid> drafts = await umbraco.GetDescendantPlaceIdsAsync(parent.Value.Id);
        var added = 0;
        foreach ((string googlePlaceId, Guid id) in drafts)
        {
            if (knownPlaceIds.TryAdd(googlePlaceId, id))
            {
                added++;
            }
        }

        if (added > 0)
        {
            Console.WriteLine($"  {added} lugar(es) sin publicar ya existentes bajo {run.ParentPath}");
        }
    }

    List<DiscoveredPlace> places = await google.SearchAsync(query, run.MaxPlaces, cityConfig?.Area);
    Console.WriteLine($"  Google returned {places.Count} places");
    if (accept is not null)
    {
        places = [.. places.Where(accept)];
    }

    var runCreated = 0;
    var runSkipped = 0;

    // Existing subcategories under this category, by name: the cuisines an
    // AutoCategorize run files restaurants into, and the one a Subcategory run names.
    Dictionary<string, Guid>? subcategories = null;
    Guid subcategoryTypeId = default;
    if (run.AutoCategorize || !string.IsNullOrWhiteSpace(run.Subcategory))
    {
        subcategoryTypeId = await umbraco.GetDocumentTypeIdAsync("Subcategory");
        subcategories = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        foreach (UmbracoClient.ChildDocument child in await umbraco.GetChildrenAsync(parent.Value.Id))
        {
            if (child.DocumentTypeId == subcategoryTypeId)
            {
                subcategories[child.Name] = child.Id;
            }
        }
    }

    // The cuisine of the restaurants Google types as nothing more than "restaurant".
    // Most of them are, which is what used to file them under CuisineMap.Fallback and
    // left "Otros" holding more places than every cuisine subcategory together. The
    // model answers from the name, the address and the types in one batched call for
    // the whole run — no Google request, and a handful of tokens — and only about the
    // places this run would create: what the CMS already has keeps the subcategory it
    // is in, and the maintenance pass (--recategorize-places) is what reviews those.
    Dictionary<string, string> discoveredCuisines = new(StringComparer.Ordinal);
    if (run.AutoCategorize && string.IsNullOrWhiteSpace(run.Subcategory) && enricher is not null)
    {
        List<DiscoveredPlace> generic =
            [.. places.Where(p => !knownPlaceIds.ContainsKey(p.GooglePlaceId)
                && cityConfig?.ExcludedPlaceIds.Contains(p.GooglePlaceId) != true
                && CuisineMap.IsGeneric(p.Types))];
        if (generic.Count > 0)
        {
            Dictionary<int, string> answered = await PlaceCuisines.ClassifyAsync(
                enricher,
                [.. generic.Select(p => new CuisineCandidate(p.Name, p.Address, p.Types, null))]);
            foreach ((int position, string cuisine) in answered)
            {
                discoveredCuisines[generic[position].GooglePlaceId] = cuisine;
            }
        }
    }

    // Discovered branches must land under their brand's node, never flat under the
    // category, or they lose the logo and the general info the frontend inherits.
    // Run.CompanyName pins the target explicitly; otherwise a place whose name
    // contains a company's name is nested under it.
    Guid companyTypeId = await umbraco.GetDocumentTypeIdAsync("Company");
    Dictionary<string, Guid> companies = await CompaniesAsync(parent.Value.Id);

    // Plazas comerciales of this city: the shops runs file establishments inside them,
    // the plazas run uses them to recognise a plaza it already has, and every run lists
    // what it creates inside one on that plaza's page.
    List<KnownMall> malls = await MallsAsync(segments[0]);

    // A chain run (CreatesCompanies) names the brand it looks for instead of pinning
    // it: Google answers "McDonald's en Santo Domingo" with its rivals too, and those
    // belong in the category, not under the brand. There the name match below decides
    // place by place, and the brand node is created on the first place that carries
    // the chain's name.
    Guid? pinnedCompanyId = null;
    if (!string.IsNullOrWhiteSpace(run.CompanyName) && !run.CreatesCompanies)
    {
        pinnedCompanyId = companies
            .Where(c => TextMatch.Matches(run.CompanyName, c.Key, 1.0))
            .Select(c => (Guid?)c.Value)
            .FirstOrDefault();
        if (pinnedCompanyId is null)
        {
            Console.Error.WriteLine(
                $"  Empresa '{run.CompanyName}' no existe bajo {run.ParentPath} — "
                + "créala en el backoffice (con su logo) antes de importar sus sucursales. Run omitido.");
            return touched;
        }
    }

    foreach (DiscoveredPlace place in places)
    {
        // What an editor sent to the papelera comes back on the next pass: the dedupe
        // reads the published places, so an id that is no longer in the CMS looks new.
        // The city node's "Lugares excluidos" is what says otherwise — the Google
        // listing that is a plaza, or the second listing of one branch.
        if (cityConfig?.ExcludedPlaceIds.Contains(place.GooglePlaceId) == true)
        {
            runSkipped++;
            Console.WriteLine($"  - {place.Name} (excluido en el nodo de la ciudad)");
            continue;
        }

        // A plaza comercial already stored as a "mall" node. Seeded plazas carry no
        // Google place id, so the dedupe above cannot see them and every pass would
        // add the plaza a second time — as a shop. Store the id on the plaza instead,
        // which is what the next pass and the rating backfill look it up by.
        if (!knownPlaceIds.ContainsKey(place.GooglePlaceId)
            && MallMatching.Same(place.Name, place.Latitude, place.Longitude, malls) is { } storedMall)
        {
            runSkipped++;
            knownPlaceIds[place.GooglePlaceId] = storedMall.Id;
            touched.Add(storedMall.Id);
            try
            {
                UmbracoClient.Completion filled = await umbraco.CompletePlaceAsync(
                    storedMall.Id, place.Rating, place.UserRatingCount, place.GooglePlaceId,
                    () => UploadPhotoAsync(place, run.ParentPath, cityConfig?.Area), details: place);
                Console.WriteLine($"  = {place.Name} (ya existe como plaza, id de Google guardado"
                    + (filled.Rating ? ", rating" : "") + (filled.Photo ? ", foto" : "")
                    + (filled.Filled.Count > 0 ? ", " + string.Join(", ", filled.Filled) : "") + ")");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"  ! {place.Name}: {ex.Message}");
            }

            continue;
        }

        if (knownPlaceIds.TryGetValue(place.GooglePlaceId, out Guid existingId))
        {
            runSkipped++;
            touched.Add(existingId);

            // A place the CMS already has is never skipped outright: the search answer in
            // hand carries the rating and a photo, so whatever the stored node is missing
            // is filled in here — a failed photo download on the pass that created it, or
            // a node an editor typed in without either, is repaired for free.
            try
            {
                // Rating and photo only: whether this node is a branch — which stores
                // nothing of its own and inherits its company's phone, site and hours —
                // is not something the id in hand can answer. The backfill, which reads
                // every node's path, is where the contact fields are completed.
                UmbracoClient.Completion completed = await umbraco.CompletePlaceAsync(
                    existingId, place.Rating, place.UserRatingCount,
                    photoFactory: () => UploadPhotoAsync(place, run.ParentPath, cityConfig?.Area));
                string filled = (completed.Rating ? " rating" : "") + (completed.Photo ? " foto" : "")
                    + (completed.Filled.Count > 0 ? " " + string.Join(", ", completed.Filled) : "");
                Console.WriteLine($"  = {place.Name} ({(filled.Length == 0 ? "ya en el CMS" : "completado:" + filled)})");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"  ! {place.Name}: {ex.Message}");
            }

            continue;
        }

        try
        {
            // Branches inherit description/phone/website/hours from their company,
            // so they cost no LLM tokens.
            Guid? companyId = pinnedCompanyId ?? companies
                .Where(c => ChainNames.NamesBranch(c.Key, place.Name))
                .Select(c => (Guid?)c.Value)
                .FirstOrDefault();
            Enrichment? enrichment = companyId is null
                ? await enricher!.EnrichAsync(place, categoryPrompt)
                : null;

            // Main image: first Google photo, uploaded to the Media library.
            // Photo failures never block creating the place.
            Guid? photoKey = await UploadPhotoAsync(place, run.ParentPath, cityConfig?.Area);

            // The plaza this establishment sits inside, when its address says so and its
            // coordinates agree. It never becomes the parent: a place lives in the
            // section that says what it is — a bank branch under its company, a
            // supermarket under "Supermercados" — which is what lets the plaza's page
            // group its establishments by category, and what keeps it in its own
            // section's listing. The plaza only gains a reference to it.
            KnownMall? insideMall = MallMatching.Containing(
                place.Name, place.Address, place.Latitude, place.Longitude, malls);

            Guid targetParentId = companyId ?? parent.Value.Id;
            string? cuisine = companyId is not null || subcategories is null
                ? null
                : string.IsNullOrWhiteSpace(run.Subcategory)
                    // Google's own type wins when it names a cuisine — it is free and it
                    // is what the place is filed as — and the model answers for the rest.
                    ? CuisineMap.IsGeneric(place.Types)
                        ? discoveredCuisines.GetValueOrDefault(place.GooglePlaceId, CuisineMap.Fallback)
                        : CuisineMap.SubcategoryFor(place.Types)
                    : run.Subcategory;
            if (cuisine is not null)
            {
                if (!subcategories!.TryGetValue(cuisine, out Guid subcategoryId))
                {
                    try
                    {
                        subcategoryId = await umbraco.CreateDocumentAsync(
                            parent.Value.Id, subcategoryTypeId, cuisine, [], alsoInEnglish: true);
                        Console.WriteLine($"  + subcategoría '{cuisine}'");
                    }
                    catch (Exception ex)
                    {
                        // The CMS can refuse a create it has in fact saved: a corrupt
                        // Examine index answers 500 after the row is committed. Reading
                        // the children back is what tells that apart from a create that
                        // really did not happen — without it every place after this one
                        // created the subcategory again, and the section filled up with
                        // "Spas y Masajes (1)", "(2)", "(3)". A create that saved nothing
                        // still throws, so the place is reported and the next one retries.
                        UmbracoClient.ChildDocument? saved =
                            (await umbraco.GetChildrenAsync(parent.Value.Id)).FirstOrDefault(
                                c => c.DocumentTypeId == subcategoryTypeId
                                    && string.Equals(c.Name, cuisine, StringComparison.OrdinalIgnoreCase));
                        if (saved is null)
                        {
                            throw;
                        }

                        subcategoryId = saved.Id;
                        Console.Error.WriteLine(
                            $"  ~ subcategoría '{cuisine}' ya estaba creada pese al error: {ex.Message}");
                    }

                    subcategories[cuisine] = subcategoryId;
                }

                targetParentId = subcategoryId;
            }

            // First location of a chain the run is allowed to create: the brand node
            // goes where this place was headed — the cuisine subcategory its Google
            // types name, so a burger chain lands in "Comida Rápida" and a pizza one in
            // "Pizzerías" — and keeps the description this place just paid for. Every
            // location after it is a branch that inherits and costs no tokens.
            if (companyId is null && run.CreatesCompanies
                && ChainNames.NamesBranch(run.CompanyName, place.Name))
            {
                companyId = await umbraco.CreateDocumentAsync(
                    targetParentId, companyTypeId, run.CompanyName,
                    [
                        new { alias = "description", value = (object?)enrichment?.Description },
                        new { alias = "website", value = (object?)place.Website },
                    ],
                    englishValues:
                    [
                        new { alias = "description", value = (object?)enrichment?.DescriptionEn },
                    ]);
                companies[run.CompanyName] = companyId.Value;
                targetParentId = companyId.Value;
                cuisine = null;
                Console.WriteLine($"  + empresa '{run.CompanyName}'");
            }

            string? companyName = companyId is null
                ? null
                : companies.First(c => c.Value == companyId).Key;

            string baseName = companyName is null
                ? place.Name
                : BranchNaming.For(place.Name, place.Address, companyName);
            Dictionary<string, Guid> siblings = await SiblingsAsync(targetParentId);
            string name = await NameApartAsync(siblings, baseName, place.Address);

            Guid id = await umbraco.CreatePlaceAsync(
                targetParentId, place, enrichment, photoKey, companyName, name,
                asMall: run.CreatesMalls);
            if (run.CreatesMalls)
            {
                // Reachable straight away for the shops runs that follow in this pass.
                malls.Add(new KnownMall(id, name, place.Latitude, place.Longitude));
            }

            siblings[name] = id;
            knownPlaceIds[place.GooglePlaceId] = id;
            touched.Add(id);
            created++;
            runCreated++;

            // Filed elsewhere but inside a plaza: the plaza's page lists it by reference,
            // so the visitor finds it both ways without a second copy of the data.
            if (insideMall is not null && targetParentId != insideMall.Id)
            {
                try
                {
                    await umbraco.AddMallEstablishmentAsync(insideMall.Id, id);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(
                        $"  ! enlazar {place.Name} a {insideMall.Name}: {ex.Message}");
                }
            }
            string state = config.Umbraco.PublishImmediately ? "published" : "draft";
            string target = companyName is not null
                ? $" (sucursal de {companyName})"
                : cuisine is null ? "" : $" → {cuisine}";
            if (insideMall is not null)
            {
                target += $" [en {insideMall.Name}]";
            }
            Console.WriteLine($"  + {place.Name}{target} ({state}, {id})");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  ! {place.Name} failed: {ex.Message}");
        }
    }

    // Paid for and answered: the cooldown starts now.
    if (segments.Length > 0 && queryLogs.TryGetValue(segments[0], out Dictionary<string, DateOnly>? log))
    {
        log[query] = today;
        queryLogsChanged.Add(segments[0]);
    }

    // Queries overlap on purpose (a broad one plus per-sector and per-cuisine
    // ones): the skipped count is how much of this run the others already had.
    Console.WriteLine($"  Run: {runCreated} nuevos, {runSkipped} ya en el CMS");
    return touched;
}

await SaveQueryLogsAsync();

// The agent's memory of what it has already asked Google, kept where it survives the
// container: the "Agente" tab of each city.
async Task SaveQueryLogsAsync()
{
    foreach (string citySlug in queryLogsChanged)
    {
        try
        {
            if (await umbraco.GetContentByPathAsync($"/{citySlug}") is { } cityNode)
            {
                await umbraco.SetTextValueAsync(cityNode.Id, "agentQueryLog",
                    UmbracoClient.FormatQueryLog(queryLogs[citySlug]));
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  ! registrar las consultas de {citySlug}: {ex.Message}");
        }
    }

    queryLogsChanged.Clear();
}

if (skippedByCooldown > 0)
{
    Console.WriteLine($"\n{skippedByCooldown} consulta(s) omitida(s) por el enfriamiento "
        + $"de {cooldownDays} días.");
}

Console.WriteLine($"\nDone. Created {created} place(s)" +
    (config.Umbraco.PublishImmediately ? " (publicados)." : " as drafts — review and publish them in the backoffice."));

if (publishSections)
{
    Console.WriteLine(sections.Count > 0
        ? "\n== Publicando los borradores de las secciones seleccionadas"
        : "\n== Publicando los borradores pendientes");
    var totalPublished = 0;
    foreach (string parentPath in config.Runs
        .Where(r => SectionSelected(r.ParentPath))
        .Select(r => r.ParentPath)
        .Distinct(StringComparer.OrdinalIgnoreCase))
    {
        (Guid Id, string Name)? sectionParent = await umbraco.GetContentByPathAsync(parentPath);
        if (sectionParent is null)
        {
            Console.Error.WriteLine($"  Parent path not found in CMS, skipping: {parentPath}");
            continue;
        }

        try
        {
            int publishedHere = await umbraco.PublishDraftDescendantsAsync(sectionParent.Value.Id);
            totalPublished += publishedHere;
            Console.WriteLine($"  {parentPath}: {publishedHere} publicado(s)");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  ! {parentPath}: {ex.Message}");
        }
    }

    Console.WriteLine($"  Total publicado: {totalPublished}");
}

// Which day of the refresh rotation a node belongs to. Derived from its id alone —
// FNV-1a over the sixteen bytes — so the turns are spread evenly and stay the same
// from pass to pass without storing a "last checked" date on every node.
static int RefreshBucket(Guid id, int buckets)
{
    Span<byte> bytes = stackalloc byte[16];
    id.TryWriteBytes(bytes);
    uint hash = 2166136261;
    foreach (byte b in bytes)
    {
        hash = (hash ^ b) * 16777619;
    }

    return (int)(hash % (uint)buckets);
}

// Rating and photo backfill: every published place and plaza is asked of Google what it
// is missing — a rating, a main image, the place id itself. Nodes without a stored
// googlePlaceId are matched by name and address near their coordinates, and the id found
// is stored so the next pass is one request cheaper; a node without coordinates (seeded
// or typed in by hand) is searched inside the city rectangle instead. The incomplete ones
// go first: a pass cut short must not leave them queued behind the daily rating refresh
// of the nodes that already have everything.
if (!string.IsNullOrEmpty(config.Google.ApiKey))
{
    Console.WriteLine("\n== Rating & photo backfill");

    // A branch stores only its own name ("Sucursal Zona Colonial"), which on its own
    // matches nothing on Google: the query needs the chain it belongs to. Longest path
    // first so a company nested under another wins over its ancestor.
    List<UmbracoClient.PublishedPlace> companyNodes = await umbraco.GetPublishedPlacesAsync("company");
    companyNodes.Sort((a, b) => b.Path.Length.CompareTo(a.Path.Length));
    string? CompanyOf(string path) => companyNodes
        .FirstOrDefault(c => path.StartsWith(c.Path, StringComparison.OrdinalIgnoreCase))?.Name;

    var nodes = new List<UmbracoClient.PublishedPlace>();
    foreach (string contentType in new[] { "place", "mall" })
    {
        nodes.AddRange((await umbraco.GetPublishedPlacesAsync(contentType))
            .Where(n => SectionSelected(n.Path)));
    }

    // Every one of these requests is billed, and a rating moves by hundredths in a
    // day, so the nodes that already carry everything are not all asked every pass:
    // each one falls on its own day of a rotation RatingRefreshDays long, decided by
    // its own id so nothing has to be stored to remember whose turn it is. The
    // incomplete ones are the point of the pass and are asked every time.
    int refreshDays = Math.Max(1, config.Google.RatingRefreshDays);
    int todayBucket = (DateTime.UtcNow.Date - new DateTime(2020, 1, 1)).Days % refreshDays;
    List<UmbracoClient.PublishedPlace> complete =
        [.. nodes.Where(n => !n.Incomplete && RefreshBucket(n.Id, refreshDays) == todayBucket)];

    // Stable within each half, so the order inside a section stays the tree's.
    List<UmbracoClient.PublishedPlace> ordered = [.. nodes.Where(n => n.Incomplete), .. complete];

    // A catalogue that grows, or a day the rotation lands badly, must not turn into a
    // bill nobody chose. The incomplete nodes lead, so what the ceiling drops is the
    // refresh of nodes that lose nothing by waiting for the next pass.
    int dropped = 0;
    if (config.Google.MaxBackfillRequests > 0 && ordered.Count > config.Google.MaxBackfillRequests)
    {
        dropped = ordered.Count - config.Google.MaxBackfillRequests;
        ordered = [.. ordered.Take(config.Google.MaxBackfillRequests)];
    }

    Console.WriteLine(
        $"  {nodes.Count} nodo(s) en las secciones; se consultan {ordered.Count}: "
        + $"{nodes.Count(n => n.Incomplete)} incompleto(s) y {complete.Count} del turno "
        + $"{todayBucket + 1}/{refreshDays}"
        + (dropped > 0 ? $" ({dropped} aplazado(s) por el tope de {config.Google.MaxBackfillRequests})" : ""));

    foreach (UmbracoClient.PublishedPlace node in ordered)
    {
        try
        {
            string citySlug = node.Path.Trim('/').Split('/').First();
            UmbracoClient.CityAgentConfig? nodeCity = await CityConfigAsync(citySlug);
            string? company = CompanyOf(node.Path);

            // A node that carries its id and its rating, on a day that is not its turn
            // to refresh, is only here for a picture — and a picture is answered by the
            // free sources first and, failing those, by the tier of Google that costs
            // nothing (ids and photo names). Nothing else is asked, so what used to be
            // an Enterprise request per photo is now a free one, or none at all.
            if (node.GooglePlaceId is { } photoOnlyId
                && node.HasRating
                && RefreshBucket(node.Id, refreshDays) != todayBucket)
            {
                UmbracoClient.Completion picture = await umbraco.CompletePlaceAsync(
                    node.Id, rating: null, ratingCount: null,
                    photoFactory: () => photos.UploadAsync(
                        node.Name, () => google.GetPhotoByIdAsync(photoOnlyId), node.Path,
                        website: node.Website, cityName: nodeCity?.CityName ?? citySlug.Replace('-', ' '),
                        cityArea: nodeCity?.Area));
                Console.WriteLine(picture.Photo
                    ? $"  * {node.Name} +foto"
                    : $"  ? {node.Name}: sin foto en ninguna fuente");
                continue;
            }

            string searchName = company is not null && !TextMatch.Matches(company, node.Name, 1.0)
                ? $"{company} {node.Name}"
                : node.Name;
            DiscoveredPlace? found = null;
            string? lookupFailure = null;
            try
            {
                found = node.GooglePlaceId is not null
                    ? await google.GetPlaceByIdAsync(node.GooglePlaceId)
                    : node.Latitude != 0 || node.Longitude != 0
                        ? await google.FindRatingNearAsync(
                            searchName, node.Address, node.Latitude, node.Longitude)
                        : await google.FindRatingInAreaAsync(searchName, node.Address, nodeCity?.Area);
            }
            catch (Exception ex)
            {
                lookupFailure = ex.Message;
            }

            // Google not knowing a place, or not answering at all, says nothing about
            // whether Wikimedia has a photograph of it: a node without a picture is worth
            // the free sources either way, and they cost nothing to ask.
            if (found is null)
            {
                if (!node.HasPhoto)
                {
                    UmbracoClient.Completion freeSources = await umbraco.CompletePlaceAsync(
                        node.Id, rating: null, ratingCount: null,
                        photoFactory: () => photos.UploadAsync(
                            node.Name, googlePhoto: null, node.Path, website: node.Website,
                            cityName: nodeCity?.CityName ?? citySlug.Replace('-', ' '),
                            cityArea: nodeCity?.Area));
                    if (freeSources.Photo)
                    {
                        Console.WriteLine($"  * {node.Name} +foto (fuente gratuita)");
                        continue;
                    }
                }

                Console.WriteLine(lookupFailure is null
                    ? $"  ? {node.Name}: sin match en Google, omitido"
                    : $"  ! {node.Name}: {lookupFailure}");
                continue;
            }

            // Plazas carry the same Google properties as places, so both are completed
            // the same way: whatever is missing is written, and nothing else is touched.
            // The address, phone, website and hours of that same answer are written too,
            // except on a branch, which stores nothing of its own and reads its company's.
            UmbracoClient.Completion completed = await umbraco.CompletePlaceAsync(
                node.Id, found.Rating, found.UserRatingCount,
                node.GooglePlaceId is null ? found.GooglePlaceId : null,
                () => photos.UploadAsync(
                    node.Name, () => Task.FromResult(found.Photo), node.Path, found.Types,
                    node.Website ?? found.Website, nodeCity?.CityName ?? citySlug.Replace('-', ' '),
                    nodeCity?.Area),
                details: company is null ? found : null);

            Console.WriteLine(
                $"  {(completed.Anything ? "*" : "=")} {node.Name}"
                + (found.Rating is double r ? $": ★ {r:0.0} ({found.UserRatingCount ?? 0})" : "")
                + (completed.Photo ? " +foto" : "")
                + (!node.HasPhoto && !completed.Photo ? " (sin foto en ninguna fuente)" : "")
                + (completed.Filled.Count > 0 ? $" +{string.Join(", +", completed.Filled)}" : "")
                + (node.GooglePlaceId is null ? $" ← \"{found.Name}\"" : ""));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  ! {node.Name}: {ex.Message}");
        }
    }
}

// Daily job: one sync failing must not stop the others — not the other cities either,
// so each city is its own try.
int failures = 0;
if (config.Cinemas.Enabled)
{
    var caribbean = new CaribbeanCinemasClient(http);
    var trailers = new YoutubeTrailerFinder(http);
    var reviews = new MovieRatingsClient(http, config.Cinemas.Ratings);
    foreach (CinemaCityConfig city in config.Cinemas.Cities
                 .Where(c => c.Sites.Count > 0 && SectionSelected($"{c.CityPath}/cines")))
    {
        try
        {
            await new CinemaSync(umbraco, caribbean, trailers, reviews, config.Cinemas, city)
                .RunAsync();
        }
        catch (Exception ex)
        {
            failures++;
            Console.Error.WriteLine($"\n! Cinema sync failed ({city.CityPath}): {ex.Message}");
        }
    }
}

if (config.Events.Enabled)
{
    foreach (EventsCityConfig city in eventCities.Where(c => c.Sources.Count > 0))
    {
        try
        {
            await EventSyncOf(city).RunAsync();
        }
        catch (Exception ex)
        {
            failures++;
            Console.Error.WriteLine($"\n! Event sync failed ({city.CityPath}): {ex.Message}");
        }
    }
}

// Last, so it also covers what the cinema sync just published: every published place
// that sits inside a plaza is listed on that plaza's page. The pass writes only what is
// missing, so a run with nothing new to link costs a handful of reads.
try
{
    Console.WriteLine("\n== Establecimientos dentro de plazas");
    int linkedNow = await LinkEstablishmentsAsync(apply: true);
    Console.WriteLine($"  {linkedNow} enlace(s) nuevo(s)");
}
catch (Exception ex)
{
    failures++;
    Console.Error.WriteLine($"\n! Mall establishment linking failed: {ex.Message}");
}

return failures == 0 ? 0 : 1;

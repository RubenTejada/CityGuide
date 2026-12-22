namespace CityGuide.Agent;

public class AgentConfig
{
    public UmbracoConfig Umbraco { get; set; } = new();
    public GoogleConfig Google { get; set; } = new();
    public AzureOpenAiConfig AzureOpenAI { get; set; } = new();
    public AnthropicConfig Anthropic { get; set; } = new();
    public List<RunConfig> Runs { get; set; } = [];
    public CinemasConfig Cinemas { get; set; } = new();
    public EventsConfig Events { get; set; } = new();
    public MenusConfig Menus { get; set; } = new();
    public SocialConfig Social { get; set; } = new();
    public ReportConfig Report { get; set; } = new();
    public ThrottleConfig Throttle { get; set; } = new();
}

/// <summary>
/// The daily report email (<c>--daily-report</c>). The SMTP account is the one the CMS
/// sends its notifications with; its password is a secret and belongs in user-secrets
/// locally and in the repository secrets in Azure. Without it the report is printed and
/// written to the workflow run's summary, and no email goes out.
/// </summary>
public class ReportConfig
{
    /// <summary>Who receives the report.</summary>
    public string To { get; set; } = "";

    /// <summary>The sender; empty means the SMTP account itself, which is what Gmail requires.</summary>
    public string From { get; set; } = "";

    public string SmtpHost { get; set; } = "";
    public int SmtpPort { get; set; } = 587;
    public string SmtpUsername { get; set; } = "";
    public string SmtpPassword { get; set; } = "";
}

/// <summary>
/// The menu pass. It reads the place's own site and nothing else — Google states no
/// menu and no model is asked anything — so none of this is about money: it is about
/// how far into a site the agent walks and how much of a carta is worth showing.
/// </summary>
public class MenusConfig
{
    /// <summary>How many pages of one menu are kept. A carta is two to six pages; a
    /// PDF that goes on for thirty is the catering brochure, and the viewer is not a
    /// document reader.</summary>
    public int MaxPages { get; set; } = 8;

    /// <summary>How many places one "--menus" pass covers when the command line does
    /// not say ("--menus 25"). The pass is free, but each place is a handful of
    /// requests to somebody else's site, and the throttler makes them slow on purpose.</summary>
    public int MaxPlaces { get; set; } = 25;

    /// <summary>How much of a menu page's text is put to the model. A carta runs to a
    /// few thousand characters; past this it is the page's whole site — every section of
    /// the navigation flattened — and the answer is no better for it.</summary>
    public int MaxTextCharacters { get; set; } = 24_000;

    /// <summary>How many Google reviews a place needs before the menu pass ranks it,
    /// for the same reason the gallery has one: a five-star average over five reviews
    /// is not what a section leads with.</summary>
    public int MinReviews { get; set; } = 100;
}

/// <summary>
/// Publishing the portal's own content on Facebook and Instagram. Both are reached
/// through one Graph API token: an Instagram business account is published to through
/// the Facebook Page it is linked to.
///
/// The token is a secret and belongs in user-secrets locally and in the repository
/// secrets in Azure — never in this file. Without it the pass prints its plan and
/// posts nothing, which is also what an installation that does not use social media
/// gets by leaving these empty.
/// </summary>
public class SocialConfig
{
    public bool Enabled { get; set; } = true;

    /// <summary>Numeric id of the Facebook Page the portal posts as.</summary>
    public string PageId { get; set; } = "";

    /// <summary>Id of the Instagram business account linked to that Page.</summary>
    public string InstagramUserId { get; set; } = "";

    /// <summary>A long-lived Page access token (sixty days) or a system-user token.</summary>
    public string AccessToken { get; set; } = "";

    public string ApiVersion { get; set; } = "v21.0";

    /// <summary>
    /// The ad account a promotion is billed to ("act_…" or the bare number), for
    /// <c>--promote</c>. Its token needs <c>ads_management</c> on top of what posting
    /// needs. Empty leaves the portal unable to spend anything, which is the default.
    /// </summary>
    public string AdAccountId { get; set; } = "";

    /// <summary>
    /// The most one promotion may cost, in the ad account's currency. A guard against a
    /// typed zero too many, not a budget: <c>--budget</c> above it is refused.
    /// </summary>
    public decimal MaxAdBudget { get; set; } = 3000;

    /// <summary>
    /// Public origin of the portal. Every post links to it, and every picture is
    /// handed to Meta through it: the site proxies /media from the CMS, so this is the
    /// one address that is public, branded and already serving those images.
    /// </summary>
    public string SiteUrl { get; set; } = "https://quehacerrd.com";

    /// <summary>
    /// How many posts one pass may publish per city. Small on purpose: an account that
    /// posts eight times in a minute is an account the network throttles and a feed
    /// people mute. Instagram's own ceiling is 50 in 24 hours.
    /// </summary>
    public int MaxPostsPerPass { get; set; } = 3;

    /// <summary>How far ahead an event is worth announcing.</summary>
    public int EventDaysAhead { get; set; } = 7;

    /// <summary>How recently the cinema sync must have catalogued a film for it to
    /// count as new in the cartelera.</summary>
    public int MovieDaysNew { get; set; } = 7;

    /// <summary>A place is announced when the guide would lead with it: the rating and
    /// the review count that keep a five-star average over five reviews out.</summary>
    public double MinRating { get; set; } = 4.3;

    public int MinReviews { get; set; } = 100;

    /// <summary>Hashtags every post carries, before the city's own.</summary>
    public List<string> Hashtags { get; set; } = [];

    public List<SocialCityConfig> Cities { get; set; } = [];
}

public class SocialCityConfig
{
    /// <summary>Umbraco route path of the city whose content is announced. Its node also
    /// holds the log of what has already gone out ("Publicaciones ya hechas").</summary>
    public string CityPath { get; set; } = "";

    /// <summary>Hashtags of this city, added to the shared ones.</summary>
    public List<string> Hashtags { get; set; } = [];
}

public class ThrottleConfig
{
    /// <summary>Minimum seconds between requests to the same external host
    /// (plus random jitter). The CMS host is exempt. Keep this generous — the
    /// agent is a daily batch job and must never look like a scraper attack.</summary>
    public double SecondsBetweenRequests { get; set; } = 3;
}

public class EventsConfig
{
    public bool Enabled { get; set; } = true;

    public int MaxPerSource { get; set; } = 30;

    /// <summary>One entry per city whose "eventos" section is synced. Every portal
    /// lists the whole country, so the same national source appears under several
    /// cities and each city keeps only what its rectangle contains; the scrape
    /// itself is shared (see EventSync.ScrapeCache).</summary>
    public List<EventsCityConfig> Cities { get; set; } = [];

    public VenueEventsConfig Venues { get; set; } = new();
}

/// <summary>
/// What "--venue-events" reads and how far it goes. The pass exists because a ticket
/// portal has nothing to say about a town without a box office: Juan Dolio's events
/// are the live music its bars announce on their own pages, one night a week, and
/// nobody publishes them as a listing.
/// </summary>
public class VenueEventsConfig
{
    /// <summary>How many places one pass covers when the command line does not say
    /// ("--venue-events 30"). Each place is a handful of requests to somebody else's
    /// site, and the throttler makes them slow on purpose.</summary>
    public int MaxPlaces { get; set; } = 30;

    /// <summary>How much of an agenda page's text is put to the model. A programme runs
    /// to a few thousand characters; past this it is the whole navigation flattened, and
    /// the answer is no better for it.</summary>
    public int MaxTextCharacters { get; set; } = 16_000;

    /// <summary>How many Google reviews a place needs before the pass looks at it. Zero
    /// on purpose, unlike the menu and gallery passes: a beach bar with eleven reviews
    /// is exactly the kind of place that has live music on Thursdays, and ranking it out
    /// would leave the section as empty as the portals do.</summary>
    public int MinReviews { get; set; }
}

public class EventsCityConfig
{
    /// <summary>Umbraco route path of the city whose "eventos" section is synced.</summary>
    public string CityPath { get; set; } = "";

    public List<EventSourceConfig> Sources { get; set; } = [];

    /// <summary>
    /// Where a resolved venue is created as a place, by Google type. Every portal
    /// lists the whole country, so an event only survives when its venue is inside
    /// the city; once Google has been asked that question the answer is a full
    /// place, and a venue the portal does not have yet (a bar, a theatre) is worth
    /// a page of its own. A venue whose types match no section is only used for the
    /// event's coordinates. The paths live in this city, so a venue is never filed
    /// in another city's section.
    /// </summary>
    public List<VenueSectionConfig> VenueSections { get; set; } = [];
}

public class VenueSectionConfig
{
    /// <summary>Google Places types that belong in this section.</summary>
    public List<string> Types { get; set; } = [];

    /// <summary>Umbraco route path the venue is created under.</summary>
    public string ParentPath { get; set; } = "";
}

public class EventSourceConfig
{
    public string Name { get; set; } = "";

    /// <summary>Parsing strategy: "jsonld-listing", "jsonld-detail" or "prose-detail"
    /// (read by the model, so only on a paid pass).</summary>
    public string Kind { get; set; } = "jsonld-listing";

    /// <summary>Listing page URL.</summary>
    public string Url { get; set; } = "";

    /// <summary>Regex whose group 1 captures detail-page links in the listing
    /// (kinds "jsonld-detail" and "prose-detail").</summary>
    public string LinkPattern { get; set; } = "";

    /// <summary>
    /// True when everything the source lists happens in this city — the site of the
    /// city's own chamber of commerce, against a national ticket portal — so the city
    /// rectangle is not asked. The rectangle answers for free only when the portal
    /// states coordinates; a Wix events page states an address and no coordinates, and
    /// on the free pass, with Google off, nothing could place such an event, so a
    /// national source drops it. The venue is still looked up when Google is on, for
    /// the coordinates that put the event on the map.
    /// </summary>
    public bool InCity { get; set; }

    /// <summary>
    /// True when anyone can post on the portal (AllEvents), against one that sells the
    /// tickets of what it lists. Its events are screened by the model before anything else
    /// is done with them, because half of them are travel packages and social media posts
    /// (<see cref="EventCategories.NotAnEvent"/>), so it is only read on a paid pass.
    /// </summary>
    public bool UserSubmitted { get; set; }
}

public class UmbracoConfig
{
    public string BaseUrl { get; set; } = "http://localhost:54509";
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    /// <summary>
    /// Publish what the agent writes instead of leaving it as a draft for review. On by
    /// default: a draft is invisible to the portal and to the Delivery API, so it also
    /// stays out of the rating and photo backfill until someone publishes it by hand.
    /// </summary>
    public bool PublishImmediately { get; set; } = true;
}

public class GoogleConfig
{
    public string ApiKey { get; set; } = "";

    /// <summary>How often a node that already carries everything is asked of Google
    /// again. A rating question is billed on the Enterprise tier ($20 per 1.000 place
    /// details, of which only 1.000 a month are free) and a rating moves by hundredths
    /// in a month, so refreshing the whole catalogue often buys nothing: the complete
    /// nodes are spread over this many days and each one comes up on its own day. Nodes
    /// still missing a rating or the place id are outside the rotation — they are the
    /// point of the pass and are asked every time; one that only lacks a photo is asked
    /// on the free tier instead. 1 restores the daily refresh.</summary>
    public int RatingRefreshDays { get; set; } = 30;

    /// <summary>How long a discovery query is left alone after Google answered it. The
    /// same text search returns almost the same places a month later, and every page of
    /// every query is billed at the Enterprise rate, so a pass repeated inside this
    /// window skips the queries it already paid for and only runs the ones it has not.
    /// The dates live on the city node ("Consultas ya hechas"), so the memory survives a
    /// container that does not. 0 turns the cooldown off, and --force ignores it for one
    /// pass.</summary>
    public int QueryCooldownDays { get; set; } = 30;

    /// <summary>Ceiling on the Google requests one backfill pass may spend, whatever the
    /// rotation yields. A catalogue that grows, or a day the rotation lands badly, must
    /// not turn into a bill nobody chose; what is skipped comes up on the next pass.</summary>
    public int MaxBackfillRequests { get; set; } = 400;

    /// <summary>Text Search pages the daily discovery pass ("--daily-discovery") lets the
    /// whole month spend, across every city. Google gives 1.000 Enterprise text searches
    /// a month for free; the margin below that is for what the pass cannot see in the
    /// query log — the backfill's searches by name and the event venues of a hand-run
    /// paid pass. Each day spends an even share of what the month has left.</summary>
    public int MonthlyTextSearches { get; set; } = 900;

    /// <summary>Google photo downloads one daily discovery pass may cause, as a month's
    /// worth spread over its days: a place the free sources cannot illustrate costs one
    /// ($7 per 1.000, 1.000 free a month). The pass starts no new query once today's
    /// share is spent.</summary>
    public int MonthlyPhotoDownloads { get; set; } = 900;

    /// <summary>How many photos the gallery pass downloads per place. The detail page
    /// shows a strip of six and rotates them through the main image above it, so six is
    /// what it takes to fill one and the seventh is the one extra the viewer offers.
    /// Naming a place's photos is free however many there are; each download is billed at
    /// $7 per 1.000, which is the whole cost of this pass.</summary>
    public int GalleryPhotos { get; set; } = 7;

    /// <summary>How many places one "--gallery" pass covers when the command line does
    /// not say ("--gallery 25"). A gallery is for the handful of places a section leads
    /// with, not for the catalogue: it is the only thing here billed per image.</summary>
    public int MaxGalleryPlaces { get; set; } = 10;

    /// <summary>How many Google reviews a place needs before the gallery pass ranks it.
    /// A five-star average over five reviews is not a distinction, and sorting by rating
    /// alone puts such a place above one with 4,9 over nine thousand: the floor is what
    /// makes "best rated" mean "best known and best rated". A section whose places are
    /// all below it gets no gallery rather than an arbitrary one.</summary>
    public int GalleryMinReviews { get; set; } = 100;

    /// <summary>How many places one "--facilities" pass asks Google about when the
    /// command line does not say ("--facilities 300"). Each one is a Place Details
    /// request at the Atmosphere tier, $25 per 1.000, and the best known come first.</summary>
    public int MaxFacilityPlaces { get; set; } = 100;
}

public class AzureOpenAiConfig
{
    /// <summary>Azure OpenAI endpoint, e.g. https://cityguide-openai.openai.azure.com/.
    /// When set, the agent uses Azure OpenAI instead of Anthropic.</summary>
    public string Endpoint { get; set; } = "";

    public string Deployment { get; set; } = "gpt-4.1-mini";

    public string ApiVersion { get; set; } = "2024-10-21";

    /// <summary>Optional. Empty = keyless auth, the Azure CLI login first
    /// (locally and on the GitHub runner), else a managed identity.</summary>
    public string ApiKey { get; set; } = "";
}

public class AnthropicConfig
{
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "claude-sonnet-5";
}

public class CinemasConfig
{
    public bool Enabled { get; set; } = true;

    public string CompanyName { get; set; } = "Caribbean Cinemas";

    /// <summary>One entry per city whose "cines" section is synced. The chain and the
    /// ratings keys are shared: the keys arrive as Cinemas__Ratings__* from the
    /// workflow, which a per-city list would break.</summary>
    public List<CinemaCityConfig> Cities { get; set; } = [];

    /// <summary>IMDb / Rotten Tomatoes lookup for the movie catalog.</summary>
    public MovieRatingsConfig Ratings { get; set; } = new();
}

public class CinemaCityConfig
{
    /// <summary>Umbraco route path of the city whose "cines" section is synced.</summary>
    public string CityPath { get; set; } = "";

    /// <summary>Caribbean (Indy) site ids of the cinemas in this city, with coordinate
    /// fallbacks for sites where the Caribbean API has no lat/lon. The catalogue under
    /// the city's "Cines" is exactly what these sites are showing.</summary>
    public List<CinemaSiteConfig> Sites { get; set; } = [];
}

public class MovieRatingsConfig
{
    public bool Enabled { get; set; } = true;

    /// <summary>TMDb v3 key. Resolves the Spanish release title to an IMDb id;
    /// without it only movies whose title is not translated can be matched.</summary>
    public string TmdbApiKey { get; set; } = "";

    /// <summary>OMDb key. Turns an IMDb id into the IMDb and Rotten Tomatoes
    /// scores; without it the portal links to IMDb but shows no scores.</summary>
    public string OmdbApiKey { get; set; } = "";
}

public class CinemaSiteConfig
{
    public string Id { get; set; } = "";
    public decimal Lat { get; set; }
    public decimal Lng { get; set; }
}

public class RunConfig
{
    /// <summary>Google Places text query, e.g. "restaurantes chinos en Santo Domingo".</summary>
    public string Query { get; set; } = "";

    /// <summary>Umbraco route path of the node new places are created under.</summary>
    public string ParentPath { get; set; } = "";

    public int MaxPlaces { get; set; } = 5;

    /// <summary>
    /// Optional. Name of the "company" node under ParentPath that discovered places
    /// belong to (e.g. "Banreservas"): branches are created under it instead of flat
    /// under the category, so they inherit the company logo and general info. When
    /// empty, a discovered place is still nested under an existing company whose name
    /// its own name contains.
    /// </summary>
    public string CompanyName { get; set; } = "";

    /// <summary>
    /// Chain runs: create the CompanyName node when it does not exist yet, instead of
    /// skipping the run. The fast-food brands are dozens of chains nobody is going to
    /// type into the backoffice one by one, and without the node every branch is a flat
    /// place with its own model call. The first discovered location that carries the
    /// chain's name pays that call and the company keeps its description; every branch
    /// after it inherits and costs nothing.
    /// </summary>
    public bool CreatesCompanies { get; set; }

    /// <summary>Restaurant runs only: file each discovered place into a cuisine
    /// subcategory derived from its Google types (see CuisineMap), creating the
    /// subcategory under ParentPath when it does not exist yet.</summary>
    public bool AutoCategorize { get; set; }

    /// <summary>
    /// Optional. Name of the subcategory under ParentPath every place this run
    /// discovers is filed in, created when missing. What a shop sells is what the
    /// query asks for and not what Google says about it — a perfume shop and a
    /// jeweller both come back typed as "store" — so the run names the subcategory
    /// instead of deriving it the way AutoCategorize does for restaurants. Ignored
    /// for a place nested under a company: a branch lives under its brand.
    /// </summary>
    public string Subcategory { get; set; } = "";

    /// <summary>
    /// The plazas comerciales run: discovered plazas are created as "mall" documents,
    /// the container the frontend renders with its establishments inside, instead of
    /// as one more shop. ParentPath is where the plazas of that city live, which is
    /// also where every other run looks for the plaza an establishment sits in.
    /// </summary>
    public bool CreatesMalls { get; set; }
}

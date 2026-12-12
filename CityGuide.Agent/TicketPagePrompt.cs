using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CityGuide.Agent;

/// <summary>
/// One show a ticket portal's page sells, as the page states it: the night, the hour
/// when it gives one, and the venue — which is what places it in a city, since most of
/// these pages never write the city's name ("1 de enero - Estadio Olímpico"). The city
/// is the model's answer, from the page or from what it knows of the venue, and a show
/// without one is dropped: a venue name as plain as "Estadio Olímpico" is found by
/// Google inside Santiago's rectangle as well as the capital's, and the city is what
/// tells the two apart.
/// </summary>
public record TicketEvent(
    string Name, DateOnly Date, TimeOnly? Time, string Venue, string City, string? Description);

/// <summary>
/// Reading a ticket portal's event page that states the event as prose and not as
/// data. TuBoleta, which sells the country's biggest shows — the Festival Presidente,
/// the Arena Santo Domingo, the Estadio Olímpico — publishes each one as a Wix page
/// whose only structure is a heading ("RICARDO MONTANER", "17 de abril - Arena Santo
/// Domingo") and a paragraph: no JSON-LD, no coordinates, often no year.
///
/// The model turns that into a date, an hour and a venue, and the answer is checked
/// rather than trusted, as every reader of announcements in this agent is
/// (<see cref="AgendaParsing"/>): each show quotes the sentence that dates it, the
/// quote has to be in the page and has to name that day of that month — and that year,
/// when it states one — and the venue has to be written in the page as given. The
/// year is the one thing a page like this leaves to the reader, so a date the quote
/// gives without one has to be the next time that day comes round.
/// </summary>
public static partial class TicketPagePrompt
{
    public const string ToolName = "save_ticketed_events";

    public const string ToolDescription =
        "Save the shows this ticket portal page sells, for the city guide portal.";

    /// <summary>JSON schema of the forced tool call (same shape for Anthropic
    /// input_schema and OpenAI parameters).</summary>
    public static object Schema => new
    {
        type = "object",
        properties = new
        {
            events = new
            {
                type = "array",
                description =
                    "Una función por elemento: un show que se presenta dos noches son dos "
                    + "elementos. Vacío si la página no vende ningún evento con fecha.",
                items = new
                {
                    type = "object",
                    properties = new
                    {
                        name = new
                        {
                            type = "string",
                            description =
                                "El nombre del evento como lo titula la página, con mayúsculas "
                                + "normales (\"Ricardo Montaner\", no \"RICARDO MONTANER\"). Sin "
                                + "la fecha ni el lugar.",
                        },
                        date = new
                        {
                            type = "string",
                            description = "La fecha de la función, en formato aaaa-mm-dd. Si la "
                                + "página no dice el año, es la próxima vez que llega ese día "
                                + "contando desde hoy.",
                        },
                        time = new
                        {
                            type = "string",
                            description = "La hora a la que empieza, en formato 24 h (\"20:10\"), "
                                + "solo si la página la dice.",
                        },
                        venue = new
                        {
                            type = "string",
                            description =
                                "El recinto donde se presenta, copiado tal como lo escribe la "
                                + "página (\"Arena Santo Domingo\", \"Coliseo Teo Cruz\"). El "
                                + "edificio y no la sala de dentro: de \"Sala Carlos Piantini del "
                                + "Teatro Nacional Eduardo Brito\" copia \"Teatro Nacional Eduardo "
                                + "Brito\". Si la página lo escribe de dos maneras, la más corta.",
                        },
                        city = new
                        {
                            type = "string",
                            description =
                                "La ciudad donde está el recinto, por su nombre común (\"Santo "
                                + "Domingo\", \"Santiago\", \"Punta Cana\"), no el del sector ni "
                                + "el de la provincia. Si la página no la dice, la que sabes que es la "
                                + "del recinto (el Estadio Olímpico y el Coliseo Teo Cruz están en "
                                + "Santo Domingo). \"Desconocida\" si no lo sabes.",
                        },
                        description = new
                        {
                            type = "string",
                            description =
                                "Una o dos frases en español sobre el evento, con lo que dice la "
                                + "página y nada más. Sin precios.",
                        },
                        evidence = new
                        {
                            type = "string",
                            description =
                                "La frase de la página, copiada palabra por palabra, que da el día "
                                + "y el mes de esta función. Cópiala tal cual, sin resumirla ni "
                                + "corregirla.",
                        },
                    },
                    required = new[] { "name", "date", "venue", "city", "evidence" },
                },
            },
        },
        required = new[] { "events" },
    };

    public static string UserMessage(string sourceName, string pageUrl, string pageText) =>
        $"""
        Esta es una página de {sourceName}, una boletería de la República Dominicana.
        Dirección de la página: {pageUrl}

        Saca las funciones que la página vende: el evento, su fecha, su hora y el lugar.

        Reglas, en este orden:
        1. Copia, no deduzcas. Una función necesita una fecha que la página escriba.
        2. Un evento que se presenta en varias fechas es una función por fecha.
        3. La fecha de la preventa o de la venta general no es la fecha del evento.
        4. El lugar se copia tal como aparece en la página. Si la página no dice dónde
           es, la función no va en la respuesta.
        5. Di siempre la ciudad del recinto: la que escribe la página o, si no la
           escribe, la que sabes que es. Varias ciudades tienen un "Estadio Olímpico".
        6. Por cada función copia en "evidence" la frase exacta de la página que da su
           día y su mes. Se comprueba contra la página: si no aparece tal cual, o no
           nombra ese día de ese mes, la función se descarta.

        Hoy es {DateTime.Today:yyyy-MM-dd}.

        Texto de la página:
        {pageText}
        """;

    /// <summary>
    /// The shows of the tool call, dropping what cannot be verified: a quote that is
    /// not in the page or does not name the date, a venue the page does not write, a
    /// date already past or past the horizon of <see cref="AgendaParsing.Date"/>.
    /// </summary>
    public static IReadOnlyList<TicketEvent> Parse(JsonElement input, string pageText)
    {
        if (!input.TryGetProperty("events", out JsonElement events)
            || events.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var parsed = new List<TicketEvent>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement item in events.EnumerateArray())
        {
            if (AgendaParsing.Text(item, "name") is not { Length: > 0 } name
                || AgendaParsing.Text(item, "venue") is not { Length: > 0 } venue
                || AgendaParsing.Text(item, "city") is not { Length: > 0 } city
                || TextMatch.Normalize(city) == "desconocida"
                || !AgendaParsing.Quotes(pageText, venue)
                || AgendaParsing.Date(AgendaParsing.Text(item, "date")) is not { } date)
            {
                continue;
            }

            string? evidence = AgendaParsing.Text(item, "evidence");
            if (!AgendaParsing.Quotes(pageText, evidence) || !Dates(evidence!, date))
            {
                continue;
            }

            if (!seen.Add($"{TextMatch.Normalize(name)}|{date}"))
            {
                continue;
            }

            parsed.Add(new TicketEvent(
                AgendaParsing.Cut(Capitalized(name), AgendaParsing.MaxNameLength), date,
                AgendaParsing.Time(AgendaParsing.Text(item, "time")),
                AgendaParsing.Cut(venue, AgendaParsing.MaxNameLength),
                city,
                AgendaParsing.Text(item, "description") is { Length: > 0 } summary
                    ? AgendaParsing.Cut(summary, AgendaParsing.MaxDescriptionLength)
                    : null));
            if (parsed.Count == AgendaParsing.MaxEvents)
            {
                break;
            }
        }

        return parsed;
    }

    /// <summary>
    /// Whether the quote dates the show on <paramref name="date"/>: it names that day
    /// of the month as a number of its own and the month by its Spanish name. A year it
    /// writes has to be that date's; a quote without one leaves the year to the reader,
    /// and the only reading allowed is the next time that day comes round: a page sells
    /// what is coming, never a night more than a year away it did not date.
    /// </summary>
    public static bool Dates(string evidence, DateOnly date)
    {
        string quote = AgendaParsing.Flatten(evidence);
        string month = TextMatch.Normalize(
            Spanish.DateTimeFormat.GetMonthName(date.Month));
        if (!quote.Contains(month, StringComparison.Ordinal)
            || !Numbers().Matches(quote).Any(n => int.Parse(n.Value, CultureInfo.InvariantCulture) == date.Day))
        {
            return false;
        }

        List<int> years = [.. Years().Matches(quote).Select(y => int.Parse(y.Value, CultureInfo.InvariantCulture))];
        return years.Count > 0
            ? years.Contains(date.Year)
            : date < DateOnly.FromDateTime(DateTime.Today).AddYears(1);
    }

    /// <summary>A name the page shouts ("LIL NAAY", "LA BATALLA DE LA FE 2027") in the
    /// capitals a heading uses everywhere else on the portal. The prompt asks for it
    /// and is not always obeyed; a name with a lowercase letter is left as written,
    /// since that is where "FIBA" or "DJ" keep theirs.</summary>
    public static string Capitalized(string name)
    {
        if (name.Any(char.IsLower) || !name.Any(char.IsLetter))
        {
            return name;
        }

        string[] words = Spanish.TextInfo.ToTitleCase(name.ToLower(Spanish)).Split(' ');
        for (var i = 1; i < words.Length; i++)
        {
            if (Particles.Contains(words[i]))
            {
                words[i] = words[i].ToLower(Spanish);
            }
        }

        return string.Join(' ', words);
    }

    /// <summary>The short words a Spanish title keeps in lowercase past its first word:
    /// "La Batalla de la Fe", not "La Batalla De La Fe".</summary>
    private static readonly HashSet<string> Particles = new(StringComparer.OrdinalIgnoreCase)
    {
        "de", "del", "la", "las", "el", "los", "y", "e", "en", "a", "al", "con", "por", "es",
    };

    private static readonly CultureInfo Spanish = CultureInfo.GetCultureInfo("es-DO");

    /// <summary>A day of the month: one or two digits standing on their own, so the
    /// "10" of "10 am" counts and the "2027" of a year does not.</summary>
    [GeneratedRegex(@"(?<![\d:])\d{1,2}(?![\d:])")]
    private static partial Regex Numbers();

    [GeneratedRegex(@"\b20\d{2}\b")]
    private static partial Regex Years();
}

using EasyTrade.BrokerService.Helpers;
using System.Net;
using System.Text.Json;

namespace EasyTrade.BrokerService.ProblemPatterns.OpenFeature.Providers.FeatureFlagService;

public class FeatureFlagServiceConnector(
    IConfiguration configuration,
    IHttpClientFactory httpClientFactory,
    ILogger<FeatureFlagServiceConnector> logger
) : IFeatureFlagServiceConnector
{
    /// <summary>
    /// Name of the HTTP client that reads <see cref="Constants.PortfolioInsightsEnabled"/>. It
    /// never follows a redirect, so a redirect answer stays a non-200 and the read resolves to
    /// disabled; every other flag is read through the default client.
    /// </summary>
    public const string PortfolioInsightsClientName = "portfolio-insights-flag";

    // The members that decide the portfolio insights read, as feature-flag-service names them.
    private static readonly string[] DecisionMemberNames = ["id", "enabled"];

    // Binds each member only by its exact-case name; problem-pattern reads keep the web
    // defaults, which bind a member named in any letter case.
    private static readonly JsonSerializerOptions PortfolioInsightsJsonOptions = new(
        JsonSerializerDefaults.Web
    )
    {
        PropertyNameCaseInsensitive = false,
    };

    private readonly IConfiguration _config = configuration;
    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;
    private readonly ILogger _logger = logger;
    private string FeatureFlagServiceUrl => $"{_config[Constants.FeatureFlagServiceAddress]}/v1/";

    public Task<Flag?> GetFlag(string id)
    {
        return GetFlag(id, CancellationToken.None);
    }

    public async Task<Flag?> GetFlag(string id, CancellationToken cancellationToken)
    {
        string endpoint = $"flags/{id}";
        using HttpClient client = GetHttpClient(id);
        using HttpResponseMessage response = await client.GetAsync(endpoint, cancellationToken);
        if (response.StatusCode == HttpStatusCode.OK)
        {
            // Only the portfolio insights read decodes its answer strictly; problem-pattern reads
            // keep the serializer's web defaults, unchanged. The comparison is ordinal, as the
            // flag service matches ids.
            if (id == Constants.PortfolioInsightsEnabled)
            {
                return await ReadPortfolioInsightsFlagAsync(response.Content, cancellationToken);
            }
            return await response.Content.ReadFromJsonAsync<Flag>(cancellationToken);
        }
        _logger.LogWarning("Flag with id [{id}] not found", id);
        return null;
    }

    // Reads the portfolio insights answer so that only an unambiguous one decides. The body is
    // decoded as the default read decodes it, charset and byte order mark included, then bound
    // by exact-case member names. An answer that repeats its id or enabled member, or names
    // either in another letter case, is unreadable: the web defaults would bind such a member
    // and let its last value decide. So is an answer with text that is not valid Unicode.
    private static async Task<Flag> ReadPortfolioInsightsFlagAsync(
        HttpContent content,
        CancellationToken cancellationToken
    )
    {
        JsonElement answer = await content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        // Parsing checks only the structure, and binding decodes only the members it binds, so
        // invalid UTF-8 or an escaped lone surrogate in any other member would go unread.
        try
        {
            DecodeText(answer);
        }
        catch (InvalidOperationException exception)
        {
            throw new JsonException(
                "The flag service answered with text that is not valid Unicode",
                exception
            );
        }
        if (answer.ValueKind == JsonValueKind.Object && HasAmbiguousDecisionMember(answer))
        {
            throw new JsonException(
                "The flag service answered with a repeated or case-variant id or enabled member"
            );
        }
        // A 200 whose body is the JSON literal null reads as no flag, and nothing logs it. Only
        // the portfolio insights read treats that as unreadable, so its reader logs why it fails
        // closed; problem-pattern reads keep resolving it to their default, unchanged. Any other
        // answer that is not an object fails to bind, as before.
        return answer.Deserialize<Flag>(PortfolioInsightsJsonOptions)
            ?? throw new JsonException("The flag service answered without a flag");
    }

    // Decodes every member name and string at every depth; text that is not valid Unicode throws
    // InvalidOperationException. The parser's depth limit bounds the recursion.
    private static void DecodeText(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty member in element.EnumerateObject())
                {
                    _ = member.Name;
                    DecodeText(member.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    DecodeText(item);
                }
                break;
            case JsonValueKind.String:
                _ = element.GetString();
                break;
            default:
                // Numbers, true, false and null are ASCII tokens the parser has already checked.
                break;
        }
    }

    // True when a top-level member, compared after unescaping, repeats a decision member or
    // differs from one only in letter case. Nested objects decide nothing, so they are not read.
    private static bool HasAmbiguousDecisionMember(JsonElement answer)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (JsonProperty member in answer.EnumerateObject())
        {
            string name = member.Name;
            string? decisionMember = Array.Find(
                DecisionMemberNames,
                candidate => candidate.Equals(name, StringComparison.OrdinalIgnoreCase)
            );
            if (decisionMember is null)
            {
                continue;
            }
            if (decisionMember != name || !seen.Add(name))
            {
                return true;
            }
        }
        return false;
    }

    private HttpClient GetHttpClient(string id)
    {
        // Only the portfolio insights read takes the client that never follows a redirect;
        // problem-pattern reads keep the default client. The comparison is ordinal, as the flag
        // service matches ids.
        HttpClient client =
            id == Constants.PortfolioInsightsEnabled
                ? _httpClientFactory.CreateClient(PortfolioInsightsClientName)
                : _httpClientFactory.CreateClient();
        client.BaseAddress = new Uri(FeatureFlagServiceUrl);
        return client;
    }
}

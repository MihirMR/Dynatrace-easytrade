using EasyTrade.BrokerService.Helpers;
using System.Net;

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
            return await response.Content.ReadFromJsonAsync<Flag>(cancellationToken);
        }
        _logger.LogWarning("Flag with id [{id}] not found", id);
        return null;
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

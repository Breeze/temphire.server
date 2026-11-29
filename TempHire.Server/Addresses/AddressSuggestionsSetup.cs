using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Polly;

namespace TempHire.Server.Addresses;

/// <summary>
/// The address suggestions' services, as <c>Program.cs</c> and the tests set them up: the options,
/// the cache, and the HTTP client to Photon with its resilience pipeline.
/// </summary>
public static class AddressSuggestionsSetup
{
    /// <summary>
    /// Registers <see cref="PhotonAddressSuggester"/>.  Returns the HTTP client's builder, so a test
    /// can put a stand-in for Photon underneath (<c>ConfigurePrimaryHttpMessageHandler</c>) and keep
    /// everything else as it runs in the app.
    /// </summary>
    public static IHttpClientBuilder AddPhotonAddressSuggestions(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AddressSuggestionOptions>(configuration.GetSection(AddressSuggestionOptions.SectionName));

        // The answers' cache: see PhotonAddressSuggester.SuggestAsync.
        services.AddHybridCache();

        var http = services.AddHttpClient<PhotonAddressSuggester>((provider, client) =>
        {
            client.BaseAddress = new Uri(provider.GetRequiredService<IOptions<AddressSuggestionOptions>>().Value.BaseUrl);
            // The public server asks clients to say who they are.
            client.DefaultRequestHeaders.UserAgent.ParseAdd("TempHire/1.0 (address suggestions)");
        });

        // What happens when Photon is slow or down (Microsoft.Extensions.Http.Resilience, on Polly):
        //  - a timeout per request, after which the user gets no suggestions and goes on typing;
        //  - a circuit breaker: once most recent requests have failed, Photon isn't asked at all for a
        //    while, so a server that is down doesn't make every keystroke wait for the timeout.
        // No retries: a suggestion that comes late is no use, the next keystroke asks again anyway.
        http.AddResilienceHandler("photon", (pipeline, context) =>
        {
            var options = context.ServiceProvider.GetRequiredService<IOptions<AddressSuggestionOptions>>().Value;
            pipeline
                .AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
                {
                    FailureRatio = 0.5,
                    MinimumThroughput = options.CircuitBreakerMinimumRequests,
                    SamplingDuration = TimeSpan.FromSeconds(30),
                    BreakDuration = options.CircuitBreakerBreakDuration,
                })
                // Inside the circuit breaker, so a timeout counts as a failure.
                .AddTimeout(options.Timeout);
        });

        return http;
    }
}

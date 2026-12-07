using Microsoft.Extensions.Logging;
using System.Net.Http.Json;
using System.Text.Json;

namespace MareSynchronos.WebAPI;

public sealed partial class ApiController
{
    public sealed record TermsOfServiceData(string? Revision, string? EffectiveDate, TermsOfServiceSection?[]? Sections);
    public sealed record TermsOfServiceSection(string? Heading, TermsOfServiceParagraph?[]? Paragraphs);
    public sealed record TermsOfServiceParagraph(string? Text, TermsOfServiceBullet?[]? Bullets);
    public sealed record TermsOfServiceBullet(string? Text, string?[]? SubBullets);

    private static readonly JsonSerializerOptions TermsOfServiceJsonOptions = new(JsonSerializerDefaults.Web)
    {
        AllowTrailingCommas = true, // cause of Python habits, just leave it
    };

    private volatile Task<(string ServiceUrl, TermsOfServiceData? Document)>? _termsOfServiceRequest;

    public (TermsOfServiceData? Document, bool IsLoading) TermsOfService
    {
        get
        {
            var request = _termsOfServiceRequest;
            if (request?.IsCompletedSuccessfully == true && string.Equals(request.Result.ServiceUrl, _serverManager.RealApiUrl, StringComparison.Ordinal))
            {
                return (request.Result.Document, false);
            }

            return (null, request?.IsCompleted == false);
        }
    }

    private async Task<(string ServiceUrl, TermsOfServiceData? Document)> FetchTermsOfServiceAsync(string serviceUrl, CancellationToken cancellationToken)
    {
        var previous = _termsOfServiceRequest;
        var cached = previous?.IsCompletedSuccessfully == true && string.Equals(previous.Result.ServiceUrl, serviceUrl, StringComparison.Ordinal) ? previous.Result.Document : null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            var endpoint = new UriBuilder(serviceUrl);
            endpoint.Scheme = endpoint.Scheme switch
            {
                "ws" => Uri.UriSchemeHttp,
                "wss" => Uri.UriSchemeHttps,
                _ => endpoint.Scheme,
            };
            endpoint.Path = endpoint.Path.TrimEnd('/') + "/terms-of-service";
            endpoint.Query = string.Empty;
            endpoint.Fragment = string.Empty;

            var document = await _httpClientProvider.GetHttpClient().GetFromJsonAsync<TermsOfServiceData>(endpoint.Uri, TermsOfServiceJsonOptions, timeout.Token).ConfigureAwait(false);

            return (serviceUrl, document?.Sections != null ? document : cached);
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                Logger.LogDebug(ex, "Could not load Terms of Service");
            }

            return (serviceUrl, cached);
        }
    }
}

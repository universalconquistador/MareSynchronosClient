using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MareSynchronos.WebAPI;

public sealed partial class ApiController
{
    public sealed record MotdMessage(int Sequence, DateTimeOffset ValidStart, DateTimeOffset ValidEnd, string Title, string Text)
    {
        public bool IsValidAt(DateTimeOffset now) => ValidStart <= now && now < ValidEnd;
    }

    public sealed record MotdFeed(string ServiceUrl, CancellationToken ConnectionToken, IReadOnlyList<MotdMessage> Messages);

    public Task<MotdFeed?>? MotdRequest => _motdRequest;

    // the version is the body style so we can in the future change the formats/different formats of the motd based on need
    private sealed record MotdEntry(int Version, int Sequence, [property: JsonPropertyName("valid_start")] DateTimeOffset ValidStart, [property: JsonPropertyName("valid_end")] DateTimeOffset ValidEnd, string? Body);

    private sealed record MotdBody(string? Title, string? Text);

    private volatile Task<MotdFeed?>? _motdRequest;
    
    private async Task<MotdFeed?> FetchMotdAsync(string serviceUrl, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            var endpoint = GetServiceDocumentUri(serviceUrl, "motd");
            // this pulls from an endpoint on the server
            var document = await _httpClientProvider.GetHttpClient().GetFromJsonAsync<JsonElement>(endpoint, ServiceDocumentJsonOptions, timeout.Token).ConfigureAwait(false);
            if (document.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            List<MotdMessage> messages = [];
            foreach (var item in document.EnumerateArray())
            {
                try
                {
                    var entry = item.Deserialize<MotdEntry>(ServiceDocumentJsonOptions);
                    if (entry is not { Version: 1, Sequence: > 0, Body: not null } || entry.ValidStart == default || entry.ValidStart >= entry.ValidEnd)
                    {
                        continue;
                    }

                    var body = JsonSerializer.Deserialize<MotdBody>(Convert.FromBase64String(entry.Body), ServiceDocumentJsonOptions);
                    if (body != null && !string.IsNullOrWhiteSpace(body.Title) && !string.IsNullOrWhiteSpace(body.Text))
                    {
                        messages.Add(new(entry.Sequence, entry.ValidStart, entry.ValidEnd, body.Title, body.Text));
                    }
                }
                catch (Exception ex) when (ex is JsonException or FormatException)
                {
                    // if one entry is bad, don't skip the others
                }
            }

            return new MotdFeed(serviceUrl, cancellationToken, messages.OrderBy(message => message.Sequence).ToArray());
        }
        catch (Exception)
        {
            return null;
        }
    }
}
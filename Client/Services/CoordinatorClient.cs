using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;

namespace TeamConnect.Client.Services;

public sealed class CoordinatorClient : IDisposable
{
    private readonly HttpClient _httpClient;

    public CoordinatorClient()
    {
        var handler = new HttpClientHandler
        {
            UseDefaultCredentials = true,
            PreAuthenticate = true
        };
        _httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
    }

    public async Task<CoordinatorCatalog> GetCatalogAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var coordinatorUri)
            || (coordinatorUri.Scheme != Uri.UriSchemeHttps && !(coordinatorUri.IsLoopback && coordinatorUri.Scheme == Uri.UriSchemeHttp))
            || !string.IsNullOrEmpty(coordinatorUri.UserInfo))
            throw new InvalidOperationException("Enter an HTTPS coordinator URL. HTTP is allowed only for localhost during development.");

        var endpoint = new Uri(coordinatorUri, "api/v1/catalog");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException("The coordinator rejected your Windows account or you do not have access to its shared folders.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<CoordinatorCatalog>(cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("The coordinator returned an empty catalog.");
    }

    public void Dispose() => _httpClient.Dispose();
}

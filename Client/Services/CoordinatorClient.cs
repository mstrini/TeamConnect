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
        var coordinatorUri = CreateCoordinatorUri(baseUrl);
        var endpoint = new Uri(coordinatorUri, "api/v1/catalog");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        EnsureAuthorized(response);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<CoordinatorCatalog>(cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("The coordinator returned an empty catalog.");
    }

    public async Task<string> UpdateReservationMessageAsync(string baseUrl, string folderId, Guid machineId, string message, CancellationToken cancellationToken = default)
    {
        var coordinatorUri = CreateCoordinatorUri(baseUrl);
        var endpoint = new Uri(coordinatorUri, $"api/v1/folders/{Uri.EscapeDataString(folderId)}/machines/{machineId:D}/reservation");
        using var response = await _httpClient.PutAsJsonAsync(endpoint, new CoordinatorReservationUpdateRequest { Message = message }, cancellationToken);
        EnsureAuthorized(response);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CoordinatorReservationResponse>(cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("The coordinator returned an empty reservation response.")).Message;
    }

    /// <summary>Asks the coordinator (which asks the agent) for the current state and announces the intent to connect.</summary>
    public async Task<CoordinatorConnectCheckResponse> CheckConnectAsync(string baseUrl, string folderId, Guid machineId, CancellationToken cancellationToken = default)
    {
        var endpoint = new Uri(CreateCoordinatorUri(baseUrl), $"api/v1/folders/{Uri.EscapeDataString(folderId)}/machines/{machineId:D}/connect-check");
        using var response = await _httpClient.PostAsJsonAsync(endpoint, new CoordinatorConnectCheckRequest { ClientName = Environment.MachineName }, cancellationToken);
        EnsureAuthorized(response);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<CoordinatorConnectCheckResponse>(cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("The coordinator returned an empty connect check.");
    }

    public async Task ReleaseConnectIntentAsync(string baseUrl, string folderId, Guid machineId, CancellationToken cancellationToken = default)
    {
        var endpoint = new Uri(CreateCoordinatorUri(baseUrl), $"api/v1/folders/{Uri.EscapeDataString(folderId)}/machines/{machineId:D}/connect-intent");
        using var response = await _httpClient.DeleteAsync(endpoint, cancellationToken);
    }

    private static Uri CreateCoordinatorUri(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var coordinatorUri)
            || (coordinatorUri.Scheme != Uri.UriSchemeHttps && !(coordinatorUri.IsLoopback && coordinatorUri.Scheme == Uri.UriSchemeHttp))
            || !string.IsNullOrEmpty(coordinatorUri.UserInfo))
            throw new InvalidOperationException("Enter an HTTPS coordinator URL. HTTP is allowed only for localhost during development.");
        return coordinatorUri;
    }

    private static void EnsureAuthorized(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException("The coordinator rejected your Windows account or you do not have access to its shared folders.");
    }

    public void Dispose() => _httpClient.Dispose();
}

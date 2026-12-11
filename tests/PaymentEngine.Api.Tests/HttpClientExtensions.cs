using System.Net;
using System.Net.Http.Json;

namespace PaymentEngine.Api.Tests;

internal static class HttpClientExtensions
{
    public static Task<HttpResponseMessage> PostTransferAsync(
        this HttpClient client,
        object request,
        string idempotencyKey)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "/api/transfers")
        {
            Content = JsonContent.Create(request)
        };

        message.Headers.Add("Idempotency-Key", idempotencyKey);
        return client.SendAsync(message);
    }
}

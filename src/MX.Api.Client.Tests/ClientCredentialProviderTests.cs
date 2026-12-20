using System.Net;
using System.Text;
using System.Diagnostics.CodeAnalysis;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Identity;
using MX.Api.Client.Auth;
using MX.Api.Client.Configuration;
using Xunit;

namespace MX.Api.Client.Tests;

public class ClientCredentialProviderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetTokenCredentialAsync_PreservesSecretForLaterTokenRequest(bool disposeOptions)
    {
        const string secret = "synthetic-secret+with/special=characters";
        using var options = new ClientCredentialAuthenticationOptions
        {
            TenantId = "11111111-1111-1111-1111-111111111111",
            ClientId = "22222222-2222-2222-2222-222222222222"
        };
        options.SetClientSecret(secret);
        using var handler = new TokenEndpointHandler();
        using var httpClient = new HttpClient(handler);
        var credentialOptions = new ClientSecretCredentialOptions
        {
            DisableInstanceDiscovery = true,
            Transport = new HttpClientTransport(httpClient)
        };
        var provider = new ClientCredentialProvider(null, options, credentialOptions);

        var credential = await provider.GetTokenCredentialAsync();
        Assert.Equal(secret, options.GetClientSecretAsString());
        if (disposeOptions)
        {
            options.Dispose();
            Assert.False(options.HasClientSecret);
        }

        var token = await credential.GetTokenAsync(
            new TokenRequestContext(["https://example.com/.default"]), CancellationToken.None);

        Assert.Equal("synthetic-access-token", token.Token);
        Assert.Equal(secret, handler.ClientSecret);
    }

    private sealed class TokenEndpointHandler : HttpMessageHandler
    {
        public string? ClientSecret { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                return JsonResponse("""
                    {"token_endpoint":"https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111/oauth2/v2.0/token",
                     "authorization_endpoint":"https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111/oauth2/v2.0/authorize",
                     "issuer":"https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111/v2.0"}
                    """);
            }

            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            ClientSecret = body.Split('&')
                .Select(part => part.Split('=', 2))
                .Where(pair => pair.Length == 2 && pair[0] == "client_secret")
                .Select(pair => WebUtility.UrlDecode(pair[1]))
                .Single();
            return JsonResponse("""{"access_token":"synthetic-access-token","token_type":"Bearer","expires_in":3600}""");
        }

        private static HttpResponseMessage JsonResponse([StringSyntax(StringSyntaxAttribute.Json)] string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }
}

using System.Net;
using System.Security.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MX.Api.Client.Auth;
using MX.Api.Client.Configuration;
using Polly;
using Polly.Retry;
using RestSharp;
using MX.Api.Client.Extensions;

namespace MX.Api.Client;

/// <summary>
/// Base class for API clients providing common functionality for REST API calls.
/// This class handles authentication, retries, and error management for REST API operations.
/// </summary>
/// <typeparam name="TOptions">The type of options for this client</typeparam>
public class BaseApi<TOptions>
    where TOptions : ApiClientOptionsBase
{
    private static readonly Action<ILogger, HttpStatusCode, TimeSpan, int, Exception?> LogRetryWithStatusCode =
        LoggerMessage.Define<HttpStatusCode, TimeSpan, int>(
            LogLevel.Warning,
            new EventId(1, nameof(LogRetryWithStatusCode)),
            "Request failed with {StatusCode}. Waiting {Timespan} before next retry. Retry attempt {RetryCount}");

    private static readonly Action<ILogger, TimeSpan, int, Exception?> LogRetryWithNullResponse =
        LoggerMessage.Define<TimeSpan, int>(
            LogLevel.Warning,
            new EventId(2, nameof(LogRetryWithNullResponse)),
            "Request failed with null response. Waiting {Timespan} before next retry. Retry attempt {RetryCount}");

    private static readonly Action<ILogger, Exception?> LogNoAuthenticationOptionsConfigured =
        LoggerMessage.Define(
            LogLevel.Debug,
            new EventId(3, nameof(LogNoAuthenticationOptionsConfigured)),
            "No authentication options configured");

    private static readonly Action<ILogger, string, Exception?> LogUnsupportedAuthenticationType =
        LoggerMessage.Define<string>(
            LogLevel.Warning,
            new EventId(4, nameof(LogUnsupportedAuthenticationType)),
            "Unsupported authentication type: {AuthenticationType}");

    private static readonly Action<ILogger, Exception?> LogApiKeyAddedAsQueryParameter =
        LoggerMessage.Define(
            LogLevel.Debug,
            new EventId(5, nameof(LogApiKeyAddedAsQueryParameter)),
            "Added API key authentication as query parameter");

    private static readonly Action<ILogger, Exception?> LogApiKeyAddedAsHeader =
        LoggerMessage.Define(
            LogLevel.Debug,
            new EventId(6, nameof(LogApiKeyAddedAsHeader)),
            "Added API key authentication as header");

    private static readonly Action<ILogger, Exception?> LogApiKeyRequestedButNotConfigured =
        LoggerMessage.Define(
            LogLevel.Warning,
            new EventId(7, nameof(LogApiKeyRequestedButNotConfigured)),
            "API key authentication requested but no API key is configured");

    private static readonly Action<ILogger, string, Exception?> LogEntraTokenAddedForAudience =
        LoggerMessage.Define<string>(
            LogLevel.Debug,
            new EventId(8, nameof(LogEntraTokenAddedForAudience)),
            "Added Entra ID token authentication for audience '{Audience}'");

    private static readonly Action<ILogger, string, Exception?> LogFailedToGetTokenForAudience =
        LoggerMessage.Define<string>(
            LogLevel.Error,
            new EventId(9, nameof(LogFailedToGetTokenForAudience)),
            "Failed to get authentication token for audience '{Audience}'");

    private static readonly Action<ILogger, Method, string, Exception?> LogReceivedNullResponse =
        LoggerMessage.Define<Method, string>(
            LogLevel.Error,
            new EventId(10, nameof(LogReceivedNullResponse)),
            "Received null response for {Method} to '{Resource}'");

    private static readonly Action<ILogger, string, Exception?> LogRequestCanceled =
        LoggerMessage.Define<string>(
            LogLevel.Information,
            new EventId(11, nameof(LogRequestCanceled)),
            "Request to '{Resource}' was canceled");

    private static readonly Action<ILogger, Method, string, Exception?> LogUnexpectedErrorExecutingRequest =
        LoggerMessage.Define<Method, string>(
            LogLevel.Error,
            new EventId(12, nameof(LogUnexpectedErrorExecutingRequest)),
            "Unexpected error executing {Method} request to '{Resource}'");

    private static readonly Action<ILogger, HttpStatusCode, Method, string, string?, Exception?> LogHttpError =
        LoggerMessage.Define<HttpStatusCode, Method, string, string?>(
            LogLevel.Error,
            new EventId(13, nameof(LogHttpError)),
            "HTTP error {StatusCode} for {Method} to '{Resource}': {Content}");

    private const string AuthorizationHeaderName = "Authorization";
    private const string BearerTokenPrefix = "Bearer ";

    private readonly ILogger<BaseApi<TOptions>> logger;
    private readonly IApiTokenProvider? apiTokenProvider;
    private readonly IRestClientService restClientService;
    private readonly int maxRetryCount;
    private readonly AsyncRetryPolicy<RestResponse> retryPolicy;

    private static readonly HttpStatusCode[] SuccessStatusCodes = [HttpStatusCode.OK, HttpStatusCode.Created, HttpStatusCode.NoContent, HttpStatusCode.NotFound];
    private static readonly HttpStatusCode[] NoRetryStatusCodes = [HttpStatusCode.OK, HttpStatusCode.Created, HttpStatusCode.NoContent, HttpStatusCode.NotFound, HttpStatusCode.Unauthorized, HttpStatusCode.BadRequest, HttpStatusCode.UnprocessableEntity];

    /// <summary>
    /// The strongly-typed options for this client
    /// </summary>
    protected TOptions Options { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="BaseApi{TOptions}"/> class.
    /// </summary>
    /// <param name="logger">The logger instance.</param>
    /// <param name="apiTokenProvider">The optional API token provider (required for Entra ID authentication).</param>
    /// <param name="restClientService">The REST client service.</param>
    /// <param name="options">The strongly-typed API client options.</param>
    /// <exception cref="ArgumentNullException">Thrown when any required dependency is null.</exception>
    /// <exception cref="ArgumentException">Thrown when required options are missing.</exception>
    public BaseApi(
        ILogger<BaseApi<TOptions>> logger,
        IApiTokenProvider? apiTokenProvider,
        IRestClientService restClientService,
        TOptions options)
    {
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.apiTokenProvider = apiTokenProvider;
        this.restClientService = restClientService ?? throw new ArgumentNullException(nameof(restClientService));

        ArgumentNullException.ThrowIfNull(options);

        // Validate the options
        options.Validate();

        if (options.AuthenticationOptions.OfType<EntraIdAuthenticationOptions>().Any() && apiTokenProvider == null)
        {
            throw new ArgumentException("IApiTokenProvider must be provided when using Entra ID authentication", nameof(apiTokenProvider));
        }

        Options = options;

        // Configure retry policy
        maxRetryCount = Options.MaxRetryCount > 0 ? Options.MaxRetryCount : 3;
        retryPolicy = CreateRetryPolicy(maxRetryCount);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BaseApi{TOptions}"/> class using IOptions.
    /// </summary>
    /// <param name="logger">The logger instance.</param>
    /// <param name="apiTokenProvider">The optional API token provider (required for Entra ID authentication).</param>
    /// <param name="restClientService">The REST client service.</param>
    /// <param name="options">The strongly-typed API client options.</param>
    /// <exception cref="ArgumentNullException">Thrown when any required dependency is null.</exception>
    /// <exception cref="ArgumentException">Thrown when required options are missing.</exception>
    public BaseApi(
        ILogger<BaseApi<TOptions>> logger,
        IApiTokenProvider? apiTokenProvider,
        IRestClientService restClientService,
        IOptions<TOptions> options)
        : this(logger, apiTokenProvider, restClientService, options?.Value ??
            throw new ArgumentNullException(nameof(options)))
    {
    }



    /// <summary>
    /// Creates a retry policy with exponential backoff for handling transient failures.
    /// </summary>
    /// <param name="retryCount">The maximum number of retry attempts.</param>
    /// <param name="shouldRetryResponse">An optional predicate that can veto retries for eligible non-null responses.</param>
    /// <returns>A configured retry policy.</returns>
    private AsyncRetryPolicy<RestResponse> CreateRetryPolicy(int retryCount, Func<RestResponse, bool>? shouldRetryResponse = null)
    {
        return Policy
            .HandleResult<RestResponse>(r =>
                r is null || (!NoRetryStatusCodes.Contains(r.StatusCode)
                    && (shouldRetryResponse is null || shouldRetryResponse(r))))
            .WaitAndRetryAsync(
                retryCount,
                retryAttempt => TimeSpan.FromSeconds(Math.Pow(2, retryAttempt)),
                (response, timespan, attemptCount, context) =>
                {
                    if (response?.Result is not null)
                    {
                        LogRetryWithStatusCode(logger, response.Result.StatusCode, timespan, attemptCount, null);
                    }
                    else
                    {
                        LogRetryWithNullResponse(logger, timespan, attemptCount, null);
                    }

                    return Task.CompletedTask;
                }
            );
    }

    /// <summary>
    /// Creates a new REST request with the appropriate headers and authentication.
    /// </summary>
    /// <param name="resource">The API resource path.</param>
    /// <param name="method">The HTTP method to use.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>A configured REST request object.</returns>
    /// <exception cref="ArgumentException">Thrown if the resource is null or empty.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    /// <exception cref="AuthenticationException">Thrown when authentication token acquisition fails.</exception>
    public async Task<RestRequest> CreateRequestAsync(string resource, Method method, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(resource))
        {
            throw new ArgumentException("Resource cannot be null or empty", nameof(resource));
        }

        // Check for cancellation before proceeding
        cancellationToken.ThrowIfCancellationRequested();

        var request = new RestRequest(resource, method);

        // Apply authentication based on the configured authentication type
        await ApplyAuthenticationAsync(request, cancellationToken).ConfigureAwait(false);

        return request;
    }

    /// <summary>
    /// Applies all configured authentication methods to the request.
    /// </summary>
    /// <param name="request">The request to authenticate.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">Thrown when authentication is not properly configured.</exception>
    /// <exception cref="AuthenticationException">Thrown when authentication token acquisition fails.</exception>
    private async Task ApplyAuthenticationAsync(RestRequest request, CancellationToken cancellationToken)
    {
        if (Options.AuthenticationOptions == null || Options.AuthenticationOptions.Count == 0)
        {
            LogNoAuthenticationOptionsConfigured(logger, null);
            return;
        }

        foreach (var authOption in Options.AuthenticationOptions)
        {
            switch (authOption)
            {
                case ApiKeyAuthenticationOptions apiKeyOptions:
                    ApplyApiKeyAuthentication(request, apiKeyOptions);
                    break;

                case EntraIdAuthenticationOptions entraIdOptions:
                    await ApplyEntraIdAuthenticationAsync(request, entraIdOptions, cancellationToken).ConfigureAwait(false);
                    break;

                default:
                    LogUnsupportedAuthenticationType(logger, authOption.GetType().Name, null);
                    break;
            }
        }
    }

    /// <summary>
    /// Applies API key authentication to the request.
    /// </summary>
    /// <param name="request">The request to authenticate.</param>
    /// <param name="options">The API key authentication options.</param>
    private void ApplyApiKeyAuthentication(RestRequest request, ApiKeyAuthenticationOptions options)
    {
        var apiKey = options.GetApiKeyAsString();
        if (!string.IsNullOrEmpty(apiKey))
        {
            if (options.Location == ApiKeyLocation.QueryParameter)
            {
                _ = request.AddQueryParameter(options.HeaderName, apiKey);
                LogApiKeyAddedAsQueryParameter(logger, null);
            }
            else
            {
                _ = request.AddHeader(options.HeaderName, apiKey);
                LogApiKeyAddedAsHeader(logger, null);
            }
        }
        else
        {
            LogApiKeyRequestedButNotConfigured(logger, null);
        }
    }

    /// <summary>
    /// Applies Entra ID token authentication to the request.
    /// </summary>
    /// <param name="request">The request to authenticate.</param>
    /// <param name="options">The Entra ID authentication options.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">Thrown when apiTokenProvider is not available.</exception>
    /// <exception cref="AuthenticationException">Thrown when token acquisition fails.</exception>
    private async Task ApplyEntraIdAuthenticationAsync(
        RestRequest request,
        EntraIdAuthenticationOptions options,
        CancellationToken cancellationToken)
    {
        try
        {
            if (apiTokenProvider == null)
            {
                throw new InvalidOperationException("IApiTokenProvider not available for Entra ID authentication");
            }

            var accessToken = await apiTokenProvider.GetAccessTokenAsync(options.ApiAudience, cancellationToken).ConfigureAwait(false);
            _ = request.AddHeader(AuthorizationHeaderName, $"{BearerTokenPrefix}{accessToken}");
            LogEntraTokenAddedForAudience(logger, options.ApiAudience, null);
        }
        catch (AuthenticationException ex)
        {
            LogFailedToGetTokenForAudience(logger, options.ApiAudience, ex);
            throw;
        }
    }

    /// <summary>
    /// Executes the REST request and handles errors and retries.
    /// </summary>
    /// <param name="request">The REST request to execute.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>A task representing the asynchronous operation, containing the REST response.</returns>
    /// <exception cref="ArgumentNullException">Thrown if the request is null.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    /// <exception cref="HttpRequestException">Thrown when the request fails with an unexpected status code.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the request fails due to validation errors.</exception>
    public Task<RestResponse> ExecuteAsync(RestRequest request, CancellationToken cancellationToken = default) =>
        ExecuteCoreAsync(request, retryPolicy, cancellationToken);

    /// <summary>
    /// Executes the REST request with a response predicate that can veto retries for this call only.
    /// </summary>
    /// <param name="request">The REST request to execute.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <param name="shouldRetryResponse">
    /// A predicate invoked only for non-null responses that the default policy would retry.
    /// Return false to stop retrying that response, or true to retain the default retry behavior.
    /// </param>
    /// <returns>A task representing the asynchronous operation, containing the REST response.</returns>
    /// <remarks>
    /// The predicate cannot make an otherwise non-retryable response retryable or suppress null-response retries.
    /// Retry count and backoff are unchanged. Responses still undergo normal error handling, including when a retry
    /// is vetoed. Predicate exceptions propagate to the caller. Other calls on this client are unaffected.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown if the request or predicate is null.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    /// <exception cref="HttpRequestException">Thrown when the request fails with an unexpected status code.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the request fails due to validation errors.</exception>
    public async Task<RestResponse> ExecuteAsync(
        RestRequest request,
        CancellationToken cancellationToken,
        Func<RestResponse, bool> shouldRetryResponse)
    {
        ArgumentNullException.ThrowIfNull(shouldRetryResponse);

        return await ExecuteCoreAsync(
            request, CreateRetryPolicy(maxRetryCount, shouldRetryResponse), cancellationToken).ConfigureAwait(false);
    }

    private async Task<RestResponse> ExecuteCoreAsync(
        RestRequest request,
        AsyncRetryPolicy<RestResponse> requestRetryPolicy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            // Execute the request with retry policy
            var response = await requestRetryPolicy.ExecuteAsync(
                async (token) => await restClientService.ExecuteAsync(Options.BaseUrl, request, token).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);

            // Ensure response is not null to prevent NullReferenceException
            if (response is null)
            {
                LogReceivedNullResponse(logger, request.Method, request.Resource, null);
                throw new HttpRequestException($"Failed {request.Method} to '{request.Resource}' - received null response");
            }

            return HandleResponse(response, request);
        }
        catch (OperationCanceledException)
        {
            LogRequestCanceled(logger, request.Resource, null);
            throw;
        }
        catch (HttpRequestException)
        {
            // Re-throw HttpRequestException - already logged
            throw;
        }
        catch (InvalidOperationException)
        {
            // Re-throw InvalidOperationException - already logged
            throw;
        }
        catch (Exception ex)
        {
            LogUnexpectedErrorExecutingRequest(logger, request.Method, request.Resource, ex);
            throw;
        }
    }

    /// <summary>
    /// Handles the REST response and processes according to status code.
    /// </summary>
    /// <param name="response">The REST response to handle.</param>
    /// <param name="request">The original request for context in error messages.</param>
    /// <returns>The response if successful.</returns>
    /// <exception cref="HttpRequestException">Thrown when a non-successful status code is returned.</exception>
    private RestResponse HandleResponse(RestResponse response, RestRequest request)
    {
        if (SuccessStatusCodes.Contains(response.StatusCode))
        {
            return response;
        }
        else
        {
            LogHttpError(logger, response.StatusCode, request.Method, request.Resource, response.Content, null);
            throw new ApiHttpRequestException(
                $"Failed {request.Method} to '{request.Resource}' with status code {response.StatusCode}: {response.Content}",
                response.StatusCode,
                response.ToApiResult().Result);
        }
    }


}

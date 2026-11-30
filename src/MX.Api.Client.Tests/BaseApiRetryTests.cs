using System.Net;
using Microsoft.Extensions.Logging;
using Moq;
using MX.Api.Abstractions;
using MX.Api.Client.Configuration;
using MX.Api.Client.Extensions;
using Newtonsoft.Json;
using RestSharp;
using Xunit;

namespace MX.Api.Client.Tests;

public class BaseApiRetryTests
{
    private const string PermanentConflictCode = "PERMANENT_CONFLICT";
    private readonly Mock<ILogger<BaseApi<ApiClientOptions>>> _loggerMock = new();
    private readonly Mock<IRestClientService> _serviceMock = new();

    [Fact]
    public async Task ExecuteAsync_VetoedConflict_SendsOnceAndRetainsStructuredFailure()
    {
        var client = CreateClient();
        var request = new RestRequest("progress", Method.Put).AddJsonBody(new { ExpectedVersion = 42 });
        SetupResponse(CreateConflict(PermanentConflictCode));

        var failure = await Assert.ThrowsAsync<ApiHttpRequestException>(() =>
            client.ExecuteAsync(request, default, ShouldRetryResponse));

        Assert.Equal(HttpStatusCode.Conflict, failure.StatusCode);
        var error = Assert.Single(failure.ErrorResponse!.Errors!);
        Assert.Equal(PermanentConflictCode, error.Code);
        Assert.Equal("ExpectedVersion", error.Target);
        VerifySends(request, 1);
        VerifyLog(1, Times.Never());
        VerifyLog(13, Times.Once());
    }

    [Theory]
    [InlineData("LOCK_CONTENTION")]
    [InlineData("UNKNOWN_CONFLICT")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("<html>Conflict</html>")]
    public async Task ExecuteAsync_UnclassifiedConflict_KeepsRetrying(string? errorOrContent)
    {
        var client = CreateClient();
        var request = new RestRequest("progress", Method.Put);
        var conflict = errorOrContent is "LOCK_CONTENTION" or "UNKNOWN_CONFLICT"
            ? CreateConflict(errorOrContent)
            : new RestResponse { StatusCode = HttpStatusCode.Conflict, Content = errorOrContent };
        var success = new RestResponse { StatusCode = HttpStatusCode.OK };
        _serviceMock.SetupSequence(service => service.ExecuteAsync(
            It.IsAny<string>(), request, It.IsAny<CancellationToken>()))
            .ReturnsAsync(conflict)
            .ReturnsAsync(success);

        var response = await client.ExecuteAsync(request, default, ShouldRetryResponse);

        Assert.Same(success, response);
        VerifySends(request, 2);
        VerifyLog(1, Times.Once());
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task ExecuteAsync_UnrelatedTransientFailure_KeepsRetrying(HttpStatusCode status)
    {
        var client = CreateClient();
        var request = new RestRequest("other-operation", Method.Post);
        var success = new RestResponse { StatusCode = HttpStatusCode.OK };
        _serviceMock.SetupSequence(service => service.ExecuteAsync(
            It.IsAny<string>(), request, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RestResponse { StatusCode = status })
            .ReturnsAsync(success);

        var response = await client.ExecuteAsync(request, default, ShouldRetryResponse);

        Assert.Same(success, response);
        VerifySends(request, 2);
    }

    [Fact]
    public async Task ExecuteAsync_PermanentConflictAfterContention_VetoesOnlyTheLaterResponse()
    {
        var client = CreateClient(3);
        var request = new RestRequest("progress", Method.Put);
        _serviceMock.SetupSequence(service => service.ExecuteAsync(
            It.IsAny<string>(), request, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateConflict("LOCK_CONTENTION"))
            .ReturnsAsync(CreateConflict(PermanentConflictCode))
            .ReturnsAsync(new RestResponse { StatusCode = HttpStatusCode.OK });

        var failure = await Assert.ThrowsAsync<ApiHttpRequestException>(() =>
            client.ExecuteAsync(request, default, ShouldRetryResponse));

        Assert.Equal(PermanentConflictCode, Assert.Single(failure.ErrorResponse!.Errors!).Code);
        VerifySends(request, 2);
        VerifyLog(1, Times.Once());
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Created)]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task ExecuteAsync_RetryPredicateCannotBroadenDefaultPolicy(HttpStatusCode status)
    {
        var client = CreateClient();
        var request = new RestRequest("resource");
        var expected = new RestResponse { StatusCode = status };
        SetupResponse(expected);
        var predicateCalled = false;
        bool AllowRetry(RestResponse response)
        {
            predicateCalled = true;
            return true;
        }

        if (status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.UnprocessableEntity)
        {
            var failure = await Assert.ThrowsAsync<ApiHttpRequestException>(() =>
                client.ExecuteAsync(request, default, AllowRetry));
            Assert.Equal(status, failure.StatusCode);
        }
        else
        {
            Assert.Same(expected, await client.ExecuteAsync(request, default, AllowRetry));
        }

        Assert.False(predicateCalled);
        VerifySends(request, 1);
    }

    [Fact]
    public async Task ExecuteAsync_NullResponse_CannotBeVetoed()
    {
        var client = CreateClient();
        var request = new RestRequest("resource");
        var success = new RestResponse { StatusCode = HttpStatusCode.OK };
        _serviceMock.SetupSequence(service => service.ExecuteAsync(
            It.IsAny<string>(), request, It.IsAny<CancellationToken>()))
            .ReturnsAsync((RestResponse)null!)
            .ReturnsAsync(success);
        var predicateCalled = false;

        var response = await client.ExecuteAsync(request, default, _ =>
        {
            predicateCalled = true;
            return false;
        });

        Assert.Same(success, response);
        Assert.False(predicateCalled);
        VerifySends(request, 2);
        VerifyLog(2, Times.Once());
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(1, 2)]
    public async Task ExecuteAsync_AllowedRetries_PreserveConfiguredCountAndExhaustedError(int maxRetryCount, int sends)
    {
        var client = CreateClient(maxRetryCount);
        var request = new RestRequest("progress", Method.Put);
        SetupResponse(CreateConflict("LOCK_CONTENTION"));

        var failure = await Assert.ThrowsAsync<ApiHttpRequestException>(() =>
            client.ExecuteAsync(request, default, ShouldRetryResponse));

        Assert.Equal("LOCK_CONTENTION", Assert.Single(failure.ErrorResponse!.Errors!).Code);
        VerifySends(request, sends);
        VerifyLog(1, Times.Exactly(sends - 1));
        VerifyLog(13, Times.Once());
    }

    [Fact]
    public async Task ExecuteAsync_VetoIsIsolatedFromConcurrentDefaultAndFilteredCalls()
    {
        var client = CreateClient();
        var defaultRequest = new RestRequest("default", Method.Put);
        var allowedRequest = new RestRequest("allowed", Method.Put);
        var vetoedRequest = new RestRequest("vetoed", Method.Put);
        var success = new RestResponse { StatusCode = HttpStatusCode.OK };
        foreach (var request in new[] { defaultRequest, allowedRequest })
        {
            _serviceMock.SetupSequence(service => service.ExecuteAsync(
                It.IsAny<string>(), request, It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateConflict(PermanentConflictCode))
                .ReturnsAsync(success);
        }
        _serviceMock.Setup(service => service.ExecuteAsync(
            It.IsAny<string>(), vetoedRequest, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateConflict(PermanentConflictCode));

        var defaultCall = client.ExecuteAsync(defaultRequest, default);
        var allowedCall = client.ExecuteAsync(allowedRequest, default, _ => true);
        var failure = await Assert.ThrowsAsync<ApiHttpRequestException>(() =>
            client.ExecuteAsync(vetoedRequest, default, ShouldRetryResponse));
        var responses = await Task.WhenAll(defaultCall, allowedCall);

        Assert.Equal(HttpStatusCode.Conflict, failure.StatusCode);
        Assert.All(responses, response => Assert.Same(success, response));
        VerifySends(defaultRequest, 2);
        VerifySends(allowedRequest, 2);
        VerifySends(vetoedRequest, 1);
    }

    [Fact]
    public async Task ExecuteAsync_AlreadyCanceled_DoesNotSendOrInvokePredicate()
    {
        var client = CreateClient();
        var request = new RestRequest("progress", Method.Put);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var predicateCalled = false;

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.ExecuteAsync(request, cancellation.Token, _ =>
            {
                predicateCalled = true;
                return true;
            }));

        Assert.False(predicateCalled);
        VerifySends(request, 0);
    }

    [Fact]
    public async Task ExecuteAsync_CanceledDuringBackoff_DoesNotSendAgain()
    {
        var client = CreateClient();
        var request = new RestRequest("progress", Method.Put);
        using var cancellation = new CancellationTokenSource();
        _serviceMock.Setup(service => service.ExecuteAsync(
            It.IsAny<string>(), request, cancellation.Token))
            .ReturnsAsync(CreateConflict("LOCK_CONTENTION"));

        var execution = client.ExecuteAsync(request, cancellation.Token, ShouldRetryResponse);
        cancellation.Cancel();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);

        VerifySends(request, 1);
        VerifyLog(11, Times.Once());
    }

    [Fact]
    public async Task ExecuteAsync_PredicateThrows_PropagatesWithoutRetryOrFallback()
    {
        var client = CreateClient();
        var request = new RestRequest("progress", Method.Put);
        SetupResponse(CreateConflict(PermanentConflictCode));
        var expected = new FormatException("Invalid consumer classifier.");

        var failure = await Assert.ThrowsAsync<FormatException>(() =>
            client.ExecuteAsync(request, default, _ => throw expected));

        Assert.Same(expected, failure);
        VerifySends(request, 1);
        VerifyLog(12, Times.Once());
    }

    [Fact]
    public async Task ExecuteAsync_NullPredicate_IsRejectedBeforeSending()
    {
        var client = CreateClient();
        var request = new RestRequest("progress", Method.Put);

        var failure = await Assert.ThrowsAsync<ArgumentNullException>(() =>
            client.ExecuteAsync(request, default, null!));

        Assert.Equal("shouldRetryResponse", failure.ParamName);
        VerifySends(request, 0);
    }

    private BaseApi<ApiClientOptions> CreateClient(int maxRetryCount = 1)
    {
        _loggerMock.Setup(logger => logger.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        return new(_loggerMock.Object, null, _serviceMock.Object,
            new ApiClientOptions { BaseUrl = "https://api.example.com", MaxRetryCount = maxRetryCount });
    }

    private void SetupResponse(RestResponse response) =>
        _serviceMock.Setup(service => service.ExecuteAsync(
            It.IsAny<string>(), It.IsAny<RestRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

    private void VerifySends(RestRequest request, int sends) =>
        _serviceMock.Verify(service => service.ExecuteAsync(
            "https://api.example.com", request, It.IsAny<CancellationToken>()), Times.Exactly(sends));

    private void VerifyLog(int eventId, Times times) =>
        _loggerMock.Verify(logger => logger.Log(
            It.IsAny<LogLevel>(),
            It.Is<EventId>(value => value.Id == eventId),
            It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), times);

    private static RestResponse CreateConflict(string code) =>
        new()
        {
            StatusCode = HttpStatusCode.Conflict,
            Content = JsonConvert.SerializeObject(new ApiResponse(
                new ApiError(code, "Synthetic conflict.", "ExpectedVersion")))
        };

    private static bool ShouldRetryResponse(RestResponse response) =>
        response.StatusCode != HttpStatusCode.Conflict ||
        response.ToApiResult().Result?.Errors?.Any(error => error.Code == PermanentConflictCode) != true;
}

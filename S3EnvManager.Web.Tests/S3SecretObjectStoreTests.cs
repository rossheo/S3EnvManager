using System.Net;
using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using S3EnvManager.Web.Services;

namespace S3EnvManager.Web.Tests;

/// <summary>실 S3 없이, SDK가 실제로 보내는 조건부 쓰기 헤더와 오류 응답 변환을 검증한다.</summary>
public class S3SecretObjectStoreTests
{
	[Fact]
	public async Task PutAsync_SendsIfMatch_WhenOverwriting_AndIfNoneMatch_WhenCreating()
	{
		var handler = new StubHandler(HttpStatusCode.OK, "");
		var store = CreateStore(handler);

		var result = await store.PutAsync("bucket", "app/dev.env", "content", expectedETag: "abc");
		Assert.Equal("new", result.ETag);
		Assert.Equal("\"abc\"", handler.LastIfMatch);
		Assert.Null(handler.LastIfNoneMatch);

		await store.PutAsync("bucket", "app/dev.env", "content", expectedETag: null);
		Assert.Null(handler.LastIfMatch);
		Assert.Equal("*", handler.LastIfNoneMatch);
	}

	[Theory]
	[InlineData(HttpStatusCode.PreconditionFailed, "PreconditionFailed")]
	[InlineData(HttpStatusCode.Conflict, "ConditionalRequestConflict")]
	[InlineData(HttpStatusCode.NotFound, "NoSuchKey")]
	public async Task PutAsync_ThrowsChanged_WhenPreconditionFails(HttpStatusCode status, string code)
	{
		var store = CreateStore(new StubHandler(status, $"<Error><Code>{code}</Code></Error>"));
		await Assert.ThrowsAsync<SecretObjectChangedException>(
			() => store.PutAsync("bucket", "app/dev.env", "content", expectedETag: "abc"));
	}

	[Fact]
	public async Task PutAsync_DoesNotTreatMissingBucketAsChanged()
	{
		var store = CreateStore(
			new StubHandler(HttpStatusCode.NotFound, "<Error><Code>NoSuchBucket</Code></Error>"));
		await Assert.ThrowsAnyAsync<AmazonS3Exception>(
			() => store.PutAsync("bucket", "app/dev.env", "content", expectedETag: "abc"));
	}

	private static S3SecretObjectStore CreateStore(StubHandler handler) =>
		new(new StubClientProvider(new AmazonS3Client(
			new BasicAWSCredentials("test", "test"),
			new AmazonS3Config
			{
				ServiceURL = "https://s3.test.local",
				ForcePathStyle = true,
				MaxErrorRetry = 0,
				HttpClientFactory = new StubHttpClientFactory(handler),
			})));

	private sealed class StubClientProvider(IAmazonS3 client) : IAmazonS3ClientProvider
	{
		public IAmazonS3 GetClient() => client;
	}

	private sealed class StubHttpClientFactory(HttpMessageHandler handler) : HttpClientFactory
	{
		public override HttpClient CreateHttpClient(IClientConfig clientConfig) =>
			new(handler, disposeHandler: false);

		public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;
	}

	private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
	{
		public string? LastIfMatch { get; private set; }
		public string? LastIfNoneMatch { get; private set; }

		protected override Task<HttpResponseMessage> SendAsync(
			HttpRequestMessage request, CancellationToken cancellationToken)
		{
			LastIfMatch = ReadHeader(request, "If-Match");
			LastIfNoneMatch = ReadHeader(request, "If-None-Match");
			var response = new HttpResponseMessage(status)
			{
				Content = new StringContent(body, Encoding.UTF8, "application/xml"),
			};
			response.Headers.TryAddWithoutValidation("ETag", "\"new\"");
			return Task.FromResult(response);
		}

		private static string? ReadHeader(HttpRequestMessage request, string name) =>
			request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;
	}
}
